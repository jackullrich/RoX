using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

[Collection("Global RNG")]
public sealed class VMInstructionDiversityTests
{
    [Fact]
    public async Task ImmediateForms_PreserveAllBitsAtDifferentOffsets()
    {
        try
        {
            RNG.Seed(1337);
            var mapping=VMOpcodeMapping.GenerateRandom(VMInstructionProfile.Diverse);
            var execute=await Interpreter(mapping);
            var forms=new HashSet<byte>();
            int[] values={int.MinValue,int.MaxValue,-1,0,1,-123456789,0x12345678};
            for(int trial=0;trial<64;trial++)
            foreach(int value in values)
            {
                var builder=new BytecodeBuilder(mapping);
                int prefix=trial%9;
                for(int i=0;i<prefix;i++) builder.Emit(VMOpcode.NOP);
                builder.EmitI4(VMOpcode.LDC_I4,value);
                builder.Emit(VMOpcode.RET);
                byte[] code=builder.Finish();
                forms.Add(code[prefix]);
                Assert.Equal(prefix+6,code.Length);
                Assert.Equal(VMOpcode.LDC_I4,mapping.GetOpcode(code[prefix]));
                Assert.Equal(value,Run(execute,code));
            }
            Assert.Equal(3,forms.Count);
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData(VMOpcode.BR,true)]
    [InlineData(VMOpcode.BRTRUE,true)]
    [InlineData(VMOpcode.BRTRUE,false)]
    [InlineData(VMOpcode.BRFALSE,true)]
    [InlineData(VMOpcode.BRFALSE,false)]
    public async Task BranchAliases_PreserveBothConditionalOutcomes(VMOpcode branch,bool value)
    {
        try
        {
            RNG.Seed(42);
            var mapping=VMOpcodeMapping.GenerateRandom(VMInstructionProfile.Diverse);
            var execute=await Interpreter(mapping);
            var forms=new HashSet<byte>();
            for(int trial=0;trial<64;trial++)
            {
                var builder=new BytecodeBuilder(mapping);
                int target=builder.AllocLabel();
                if(branch!=VMOpcode.BR) builder.Emit(value?VMOpcode.LDC_TRUE:VMOpcode.LDC_FALSE);
                int position=builder.Position;
                builder.EmitBranch(branch,target);
                builder.EmitI4(VMOpcode.LDC_I4,-99);
                builder.Emit(VMOpcode.RET);
                builder.MarkLabel(target);
                builder.EmitI4(VMOpcode.LDC_I4,42);
                builder.Emit(VMOpcode.RET);
                byte[] code=builder.Finish();
                forms.Add(code[position]);
                bool taken=branch==VMOpcode.BR || (branch==VMOpcode.BRTRUE?value:!value);
                Assert.Equal(taken?42:-99,Run(execute,code));
            }
            Assert.Equal(2,forms.Count);
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public void RelativeBackEdgeNearAddressLimit_DecodesToOriginalTarget()
    {
        try
        {
            RNG.Seed(42);
            var mapping=VMOpcodeMapping.GenerateRandom(VMInstructionProfile.Diverse);
            bool sawRelative=false;
            for(int trial=0;trial<32;trial++)
            {
                var builder=new BytecodeBuilder(mapping);
                int target=builder.AllocLabel();
                builder.MarkLabel(target);
                for(int i=0;i<65530;i++)builder.Emit(VMOpcode.NOP);
                builder.EmitBranch(VMOpcode.BR,target);
                byte[] code=builder.Finish();
                int operand=(code[65531]<<8)|code[65532];
                if(code[65530]==mapping.RelativeBranches[VMOpcode.BR])
                {
                    sawRelative=true;
                    Assert.Equal(0,(65533+operand)&65535);
                }
                else Assert.Equal(0,operand);
                builder.EmitI4(VMOpcode.LDC_I4,1);
                Assert.Throws<InvalidOperationException>(()=>builder.Finish());
            }
            Assert.True(sawRelative);
        }
        finally { RNG.Reset(); }
    }

    private const string Source="""
        using System;
        public class Node {public Node Next; public string Text;}
        public static class Work
        {
            static int Effects;
            public static int Loop(int n)
            {
                int sum=0;
                for(int i=0;i<n;i++){if(i==2)continue;sum+=i;if(i==7)break;}
                return sum;
            }
            public static string Chain(Node node)
            {
                string text=node?.Next?.Text??"missing";
                return text;
            }
            public static int Cleanup(int n)
            {
                try {if(n<0)throw new ArgumentException();return Loop(n);}
                catch(ArgumentException){return -9;}
                finally{Effects++;}
            }
            public static uint Numeric(uint n,long x,float f,double d)
            {
                uint value=n+0xF1234567u;
                long wide=x-1234567890123L;
                float single=f+1.25f;
                double real=d-2.5;
                return value+(uint)wide+(uint)single+(uint)real;
            }
            public static string Run()=>Cleanup(-1)+":"+Cleanup(9)+":"+Effects+":"+Chain(null)+":"
                +Chain(new Node{Next=new Node{Text="ok"}})+":"+Numeric(0xF1234567u,1234567890130L,3.25f,8.5);
        }
        """;

    [Theory]
    [InlineData(1)]
    [InlineData(42)]
    [InlineData(1337)]
    public async Task BothFrontendsAndCleanup_PreserveSerializedRuntime(int seed)
    {
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp12,Source);
            var expected=await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution,"Work","Run");
            RNG.Seed(seed);
            var vm=new VMObfuscator { InstructionProfile=VMInstructionProfile.Diverse,MinStatements=1 };
            var output=await Reparse(await vm.VirtualizeAsync(project.Solution));
            Assert.DoesNotContain(vm.LastReport.Methods,m=>m.Status=="compiler-failure");
            Assert.Contains(vm.LastReport.Methods,m=>m.Status=="virtualized"&&m.Frontend=="legacy");
            Assert.Contains(vm.LastReport.Methods,m=>m.Status=="virtualized"&&m.Frontend=="semantic");
            Assert.Contains(vm.LastReport.Methods,m=>m.Status=="virtualized"&&m.Method.Contains("Cleanup"));
            Assert.Equal(expected,await TestWorkspaceBuilder.CompileAndInvokeAsync(output,"Work","Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task WidthsAndExceptionMetadata_MatchPlainCompilation()
    {
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp12,Source);
            var document=project.Documents.Single();
            var root=await document.GetSyntaxRootAsync();
            var model=await document.GetSemanticModelAsync();
            var method=root!.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m=>m.Identifier.ValueText=="Cleanup");
            RNG.Seed(42);
            var plain=new VMCompiler(model!,VMOpcodeMapping.GenerateRandom()).Compile(method);
            RNG.Seed(42);
            var diverse=new VMCompiler(model!,VMOpcodeMapping.GenerateRandom(VMInstructionProfile.Diverse)).Compile(method);
            Assert.NotEmpty(plain.ExceptionTable);
            Assert.Equal(plain.ExceptionTable,diverse.ExceptionTable);
            Assert.Equal(plain.Bytecode.Length,diverse.Bytecode.Length);
            Assert.Equal(plain.NumLocals,diverse.NumLocals);
            Assert.Equal(plain.MaxStack,diverse.MaxStack);
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task SeedTargetingAndUnsupportedEligibility_ArePreserved()
    {
        const string input="public static class Work { public static int Selected(int n){int x=n+1; while(x<5)x++; return x;} public static int Outside(int n){int x=n+1;return x;} public static decimal Unsupported(decimal n){decimal x=n+1;return x;} public static int Run()=>Selected(1)+Outside(1); }";
        async Task<Solution> Transform(int seed)
        {
            var project=TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3,input);
            var context=new PassContext {Solution=project.Solution,Targets=new TargetSelectorSet(new[]{
                TargetSelector.Parse("M:Work.Selected(System.Int32)",new[]{"vm"}),TargetSelector.Parse("M:Work.Unsupported(System.Decimal)",new[]{"vm"})})};
            context.SetOptions(new VMOptions {InstructionProfile=VMInstructionProfile.Diverse,MinStatements=1});
            RNG.Seed(seed);
            return await new VMObfuscationPass().ExecuteAsync(context);
        }
        async Task<string> Text(Solution solution)
        {
            string text="";
            foreach(var doc in solution.Projects.Single().Documents.OrderBy(d=>d.Name,StringComparer.Ordinal))text+=await doc.GetTextAsync();
            return text;
        }
        try
        {
            var first=await Transform(42);
            Assert.Equal(await Text(first),await Text(await Transform(42)));
            Assert.NotEqual(await Text(first),await Text(await Transform(43)));
            Assert.Equal(7,await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(first),"Work","Run"));
            var root=await first.Projects.Single().Documents.First().GetSyntaxRootAsync();
            Assert.DoesNotContain(root!.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m=>m.Identifier.ValueText=="Outside").DescendantNodes(),n=>n is ArrayCreationExpressionSyntax);
            Assert.Equal("{decimal x=n+1;return x;}",root.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m=>m.Identifier.ValueText=="Unsupported").Body!.ToString());
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData(VMOpcode.BRTRUE,false)]
    [InlineData(VMOpcode.BRTRUE,true)]
    [InlineData(VMOpcode.BRFALSE,false)]
    [InlineData(VMOpcode.BRFALSE,true)]
    public async Task ReferenceBranchAliases_UseNullTruth(VMOpcode branch,bool nonNull)
    {
        try
        {
            RNG.Seed(42);
            var mapping=VMOpcodeMapping.GenerateRandom(VMInstructionProfile.Diverse);
            var execute=await Interpreter(mapping);
            var forms=new HashSet<byte>();
            for(int trial=0;trial<32;trial++)
            {
                var builder=new BytecodeBuilder(mapping);
                int target=builder.AllocLabel();
                builder.EmitByte(VMOpcode.LDARG,0);
                builder.EmitBranch(branch,target);
                builder.EmitI4(VMOpcode.LDC_I4,-99);builder.Emit(VMOpcode.RET);
                builder.MarkLabel(target);
                builder.EmitI4(VMOpcode.LDC_I4,42);builder.Emit(VMOpcode.RET);
                byte[] code=builder.Finish();forms.Add(code[2]);
                bool taken=branch==VMOpcode.BRTRUE?nonNull:!nonNull;
                Assert.Equal(taken?42:-99,Run(execute,code,args:new object[]{nonNull?new object():null!}));
            }
            Assert.Equal(2,forms.Count);
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task AddressLimitEdges_ExecuteForwardAndTerminatingBackEdges()
    {
        try
        {
            RNG.Seed(1337);
            var mapping=VMOpcodeMapping.GenerateRandom(VMInstructionProfile.Diverse);
            var execute=await Interpreter(mapping);
            bool sawForward=false,sawBack=false;
            for(int trial=0;trial<16;trial++)
            {
                var forward=new BytecodeBuilder(mapping);
                int end=forward.AllocLabel();forward.EmitBranch(VMOpcode.BR,end);
                while(forward.Position<65520)forward.Emit(VMOpcode.NOP);
                forward.MarkLabel(end);forward.EmitI4(VMOpcode.LDC_I4,42);forward.Emit(VMOpcode.RET);
                byte[] code=forward.Finish();sawForward|=code[0]==mapping.RelativeBranches[VMOpcode.BR];
                Assert.Equal(42,Run(execute,code));
                var back=new BytecodeBuilder(mapping);
                back.EmitI4(VMOpcode.LDC_I4,0);back.EmitByte(VMOpcode.STLOC,0);
                int top=back.AllocLabel();back.MarkLabel(top);
                while(back.Position<65510)back.Emit(VMOpcode.NOP);
                back.EmitByte(VMOpcode.LDLOC,0);back.EmitI4(VMOpcode.LDC_I4,1);back.Emit(VMOpcode.ADD);back.EmitByte(VMOpcode.STLOC,0);
                back.EmitByte(VMOpcode.LDLOC,0);back.EmitI4(VMOpcode.LDC_I4,2);back.Emit(VMOpcode.CLT);
                int position=back.Position;back.EmitBranch(VMOpcode.BRTRUE,top);
                back.EmitByte(VMOpcode.LDLOC,0);back.Emit(VMOpcode.RET);
                code=back.Finish();sawBack|=code[position]==mapping.RelativeBranches[VMOpcode.BRTRUE];
                Assert.Equal(65534,code.Length);Assert.Equal(2,Run(execute,code,locals:1));
            }
            Assert.True(sawForward&&sawBack);
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task NeighboringPasses_PreserveDiverseVmRuntime()
    {
        const string input="public static class Work { public static int Compute(int n){int v=7;while(n>0){v+=n;n--;}return v;} public static int Run()=>Compute(3);}";
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3,input);
            var context=new PassContext {Solution=project.Solution};
            context.SetOptions(new VMOptions {InstructionProfile=VMInstructionProfile.Diverse,MinStatements=1});
            var pipeline=ObfuscationPipeline.Build(ObfuscationPipeline.CreateDefaultRegistry(),
                enableOnly:new[]{"vm","delegate-proxy","string-encrypt","const-encode","control-flow","rename"});
            RNG.Seed(42);await pipeline.ExecuteAsync(context);
            Assert.Equal(13,await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(context.Solution),"Work","Run"));
        }
        finally { RNG.Reset(); }
    }

    private static async Task<MethodInfo> Interpreter(VMOpcodeMapping mapping)
    {
        var (unit,name)=InterpreterSyntaxGen.Generate(mapping);
        var project=TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3,unit.NormalizeWhitespace().ToFullString());
        project=project.WithCompilationOptions(((CSharpCompilationOptions)project.CompilationOptions!).WithOverflowChecks(true));
        var compilation=(await project.GetCompilationAsync())!;
        using var pe=new MemoryStream();
        var result=compilation.Emit(pe);
        Assert.True(result.Success,string.Join("\n",result.Diagnostics));
        return Assembly.Load(pe.ToArray()).GetType(name)!.GetMethods(BindingFlags.NonPublic|BindingFlags.Static).Single();
    }
    private static object? Run(MethodInfo execute,byte[] code,int locals=0,object[]? args=null)=>execute.Invoke(null,new object[]{code,new byte[code.Length],
        args??Array.Empty<object>(),Array.Empty<string>(),Array.Empty<Func<object[],object>>(),Array.Empty<Type>(),Array.Empty<int>(),locals,8});
    private static async Task<Solution> Reparse(Solution solution)
    {
        foreach(var doc in solution.Projects.Single().Documents.ToArray())
            solution=solution.WithDocumentSyntaxRoot(doc.Id,CSharpSyntaxTree.ParseText(await doc.GetTextAsync(),
                (CSharpParseOptions)doc.Project.ParseOptions!).GetRoot());
        return solution;
    }
}
