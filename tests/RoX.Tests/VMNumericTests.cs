using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

public sealed class VMNumericTests
{
    [Theory]
    [InlineData("byte x = 255; byte old = x++; x += 1; return old + \":\" + x + \":\" + ((object)x).GetType().Name;")]
    [InlineData("sbyte x = 127; x++; short y = -32768; y--; return x + \":\" + y;")]
    [InlineData("ushort x = 65535; x++; char y = (char)65535; y++; return x + \":\" + (int)y;")]
    [InlineData("uint x = uint.MaxValue; uint y = x * 17u; y >>= 3; return y + \":\" + (x > 2147483648u);")]
    [InlineData("ulong x = ulong.MaxValue; ulong y = x / 3UL; y ^= 0x8000000000000000UL; return y + \":\" + (x >> 63);")]
    [InlineData("uint x = 0; uint old = x--; uint inverse = ~x; return old + \":\" + inverse + \":\" + (-x);")]
    [InlineData("double x = -1.9; int y = (int)x; int n = 257; byte z = (byte)n; return y + \":\" + z;")]
    [InlineData("long x = 4294967295L; int y = (int)x; uint z = (uint)y; return y + \":\" + z;")]
    [InlineData("byte[] a = new byte[] { 255, 128 }; a[0]++; a[1] += 129; return a[0] + \":\" + a[1];")]
    [InlineData("char x = 'z'; int y = x + 1; char z = default(char); return y + \":\" + (int)z;")]
    public async Task NumericOperationsMatchSerializedRuntime(string body)
    {
        var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3,
            "public static class Sample { public static string Run() { " + body + " } }");
        var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Sample", "Run");
        var vm = new VMObfuscator { MinStatements = 1 };
        var output = await vm.VirtualizeAsync(project.Solution);
        Assert.Equal(1, vm.LastReport.Virtualized);
        foreach (var document in output.Projects.Single().Documents)
        {
            var root = await document.GetSyntaxRootAsync();
            output = output.WithDocumentText(document.Id, SourceText.From(root!.NormalizeWhitespace().ToFullString()));
        }
        Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(output, "Sample", "Run"));
    }

    [Fact]
    public async Task ProjectCheckedArithmeticPreservesOverflow()
    {
        var project = TestWorkspaceBuilder.CreateProject("""
            public static class Sample {
                public static int Add(int x) { int n = x; int y = n + 1; return y; }
                public static string Run() => Catch();
                public static string Catch() { try { return Add(int.MaxValue).ToString(); } catch (System.OverflowException) { return "overflow"; } }
            }
            """);
        var options = (CSharpCompilationOptions)project.CompilationOptions!;
        project = project.WithCompilationOptions(options.WithOverflowChecks(true));
        var vm = new VMObfuscator();
        var output = await vm.VirtualizeAsync(project.Solution);
        Assert.Contains(vm.LastReport.Methods, m => m.Method.Contains("Add") && m.Status == "virtualized");
        Assert.Equal("overflow", await TestWorkspaceBuilder.CompileAndInvokeAsync(output, "Sample", "Run"));
    }

    [Fact]
    public async Task NullableNumericOperationsRemainUnchanged()
    {
        var project = TestWorkspaceBuilder.CreateProject("public static class Sample { public static uint? Run() { uint? n = null; uint? x = n + 1; return x; } }");
        var vm = new VMObfuscator();
        var output = await vm.VirtualizeAsync(project.Solution);
        Assert.Equal(0, vm.LastReport.Virtualized);
        Assert.Null(await TestWorkspaceBuilder.CompileAndInvokeAsync(output, "Sample", "Run"));
    }

    [Fact]
    public async Task SemanticFrontendPreservesUnsignedOperationsAlongsideReferenceChains()
    {
        var project = TestWorkspaceBuilder.CreateProject("""
            public sealed class Node { public Node Next; public string Name; }
            public static class Sample {
                public static string Run() {
                    Node node = null;
                    string name = node?.Next?.Name ?? "none";
                    uint value = uint.MaxValue;
                    uint mixed = (value >> 1) ^ 17u;
                    return name + mixed;
                }
            }
            """);
        var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Sample", "Run");
        var vm = new VMObfuscator();
        var output = await vm.VirtualizeAsync(project.Solution);
        Assert.Contains(vm.LastReport.Methods, m => m.Status == "virtualized" && m.Frontend == "semantic");
        Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(output, "Sample", "Run"));
    }
}
