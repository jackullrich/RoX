using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.VMObfuscation.IR;
using Xunit;

namespace RoX.Tests;

public sealed class VMIRVerifierTests
{
    private const string Source = """
        namespace Demo;

        public static class Sample
        {
            public static int Compute(bool flag)
            {
                int result = 0;
                return flag ? 1 : result;
            }
        }
        """;

    [Fact]
    public async Task Verify_AcceptsWellTypedFunction()
    {
        var symbols = await GetSymbolsAsync();
        var intType = VMIRType.FromSymbol(symbols.Method.ReturnType);
        var constant = new VMValue(new VMValueId(0), intType);
        var loaded = new VMValue(new VMValueId(1), intType);
        var local = new VMIRLocal(
            new VMLocalId(0),
            intType,
            symbols.Local,
            IsTemporary: false);
        var location = new VMLocalLocation(local.Id, intType);
        var block = new VMBlock(
            new VMBlockId(0),
            new VMInstruction[]
            {
                new VMConstantInstruction(constant, 42),
                new VMStoreInstruction(location, constant.Id),
                new VMLoadInstruction(loaded, location),
            },
            new VMReturnTerminator(loaded.Id));
        var function = new VMIRFunction(
            symbols.Method,
            intType,
            block.Id,
            new[] { block },
            new[] { constant, loaded },
            new[] { local });

        var result = VMIRVerifier.Verify(function);

        Assert.True(result.IsValid);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public async Task Verify_RejectsMissingBlockTarget()
    {
        var symbols = await GetSymbolsAsync();
        var entry = new VMBlock(
            new VMBlockId(0),
            Enumerable.Empty<VMInstruction>(),
            new VMGotoTerminator(new VMBlockId(99)));
        var function = CreateFunction(symbols.Method, entry);

        AssertSingleError(function, "VMIR018");
    }

    [Fact]
    public async Task Verify_RejectsNonBooleanBranchCondition()
    {
        var symbols = await GetSymbolsAsync();
        var intType = VMIRType.FromSymbol(symbols.Method.ReturnType);
        var condition = new VMValue(new VMValueId(0), intType);
        var whenTrue = new VMValue(new VMValueId(1), intType);
        var whenFalse = new VMValue(new VMValueId(2), intType);
        var entry = new VMBlock(
            new VMBlockId(0),
            new VMInstruction[] { new VMConstantInstruction(condition, 1) },
            new VMBranchTerminator(
                condition.Id,
                new VMBlockId(1),
                new VMBlockId(2)));
        var trueBlock = new VMBlock(
            new VMBlockId(1),
            new VMInstruction[] { new VMConstantInstruction(whenTrue, 10) },
            new VMReturnTerminator(whenTrue.Id));
        var falseBlock = new VMBlock(
            new VMBlockId(2),
            new VMInstruction[] { new VMConstantInstruction(whenFalse, 20) },
            new VMReturnTerminator(whenFalse.Id));
        var function = new VMIRFunction(
            symbols.Method,
            intType,
            entry.Id,
            new[] { entry, trueBlock, falseBlock },
            new[] { condition, whenTrue, whenFalse });

        AssertSingleError(function, "VMIR019");
    }

    [Fact]
    public async Task Verify_RejectsValueWithoutDefinition()
    {
        var symbols = await GetSymbolsAsync();
        var intType = VMIRType.FromSymbol(symbols.Method.ReturnType);
        var undefined = new VMValue(new VMValueId(0), intType);
        var entry = new VMBlock(
            new VMBlockId(0),
            Enumerable.Empty<VMInstruction>(),
            new VMReturnTerminator(undefined.Id));
        var function = new VMIRFunction(
            symbols.Method,
            intType,
            entry.Id,
            new[] { entry },
            new[] { undefined });

        AssertSingleError(function, "VMIR014");
    }

    [Fact]
    public async Task Verify_RejectsStoreWithMismatchedType()
    {
        var symbols = await GetSymbolsAsync();
        var intType = VMIRType.FromSymbol(symbols.Method.ReturnType);
        var stringSymbol = symbols.Compilation
            .GetSpecialType(SpecialType.System_String);
        var stringType = VMIRType.FromSymbol(stringSymbol);
        var text = new VMValue(new VMValueId(0), stringType);
        var returnValue = new VMValue(new VMValueId(1), intType);
        var local = new VMIRLocal(
            new VMLocalId(0),
            intType,
            symbols.Local,
            IsTemporary: false);
        var entry = new VMBlock(
            new VMBlockId(0),
            new VMInstruction[]
            {
                new VMConstantInstruction(text, "not an integer"),
                new VMStoreInstruction(
                    new VMLocalLocation(local.Id, intType),
                    text.Id),
                new VMConstantInstruction(returnValue, 0),
            },
            new VMReturnTerminator(returnValue.Id));
        var function = new VMIRFunction(
            symbols.Method,
            intType,
            entry.Id,
            new[] { entry },
            new[] { text, returnValue },
            new[] { local });

        AssertSingleError(function, "VMIR013");
    }

    [Fact]
    public async Task Verify_RejectsBlockWithoutTerminator()
    {
        var symbols = await GetSymbolsAsync();
        var entry = new VMBlock(
            new VMBlockId(0),
            Enumerable.Empty<VMInstruction>(),
            terminator: null);
        var function = CreateFunction(symbols.Method, entry);

        AssertSingleError(function, "VMIR017");
    }

    [Fact]
    public async Task Verify_RejectsUseBeforeDefinitionInSameBlock()
    {
        var symbols = await GetSymbolsAsync();
        var intType = VMIRType.FromSymbol(symbols.Method.ReturnType);
        var source = new VMValue(new VMValueId(0), intType);
        var copy = new VMValue(new VMValueId(1), intType);
        var entry = new VMBlock(
            new VMBlockId(0),
            new VMInstruction[]
            {
                new VMCopyInstruction(copy, source.Id),
                new VMConstantInstruction(source, 42),
            },
            new VMReturnTerminator(copy.Id));
        var function = new VMIRFunction(
            symbols.Method,
            intType,
            entry.Id,
            new[] { entry },
            new[] { source, copy });

        AssertSingleError(function, "VMIR033");
    }

    [Fact]
    public async Task Verify_RejectsBranchLocalValueUsedAfterMerge()
    {
        var symbols = await GetSymbolsAsync();
        var intType = VMIRType.FromSymbol(symbols.Method.ReturnType);
        var boolType = VMIRType.FromSymbol(
            symbols.Compilation.GetSpecialType(SpecialType.System_Boolean));
        var condition = new VMValue(new VMValueId(0), boolType);
        var branchValue = new VMValue(new VMValueId(1), intType);
        var entry = new VMBlock(
            new VMBlockId(0),
            new VMInstruction[] { new VMConstantInstruction(condition, true) },
            new VMBranchTerminator(
                condition.Id,
                new VMBlockId(1),
                new VMBlockId(2)));
        var whenTrue = new VMBlock(
            new VMBlockId(1),
            new VMInstruction[] { new VMConstantInstruction(branchValue, 42) },
            new VMGotoTerminator(new VMBlockId(3)));
        var whenFalse = new VMBlock(
            new VMBlockId(2),
            Enumerable.Empty<VMInstruction>(),
            new VMGotoTerminator(new VMBlockId(3)));
        var merge = new VMBlock(
            new VMBlockId(3),
            Enumerable.Empty<VMInstruction>(),
            new VMReturnTerminator(branchValue.Id));
        var function = new VMIRFunction(
            symbols.Method,
            intType,
            entry.Id,
            new[] { entry, whenTrue, whenFalse, merge },
            new[] { condition, branchValue });

        AssertSingleError(function, "VMIR032");
    }

    private static VMIRFunction CreateFunction(IMethodSymbol method, VMBlock entry)
    {
        return new VMIRFunction(
            method,
            VMIRType.FromSymbol(method.ReturnType),
            entry.Id,
            new[] { entry },
            Enumerable.Empty<VMValue>());
    }

    private static void AssertSingleError(VMIRFunction function, string expectedCode)
    {
        var result = VMIRVerifier.Verify(function);
        var diagnostic = Assert.Single(result.Diagnostics);

        Assert.False(result.IsValid);
        Assert.Equal(VMVerificationSeverity.Error, diagnostic.Severity);
        Assert.Equal(expectedCode, diagnostic.Code);
    }

    private static async Task<TestSymbols> GetSymbolsAsync()
    {
        var project = TestWorkspaceBuilder.CreateProject(Source);
        var document = project.Documents.Single();
        var root = await document.GetSyntaxRootAsync();
        var model = await document.GetSemanticModelAsync();
        var semanticModel = model
            ?? throw new System.InvalidOperationException("Failed to create semantic model.");

        var methodSyntax = root!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Compute");
        var localSyntax = methodSyntax.DescendantNodes()
            .OfType<VariableDeclaratorSyntax>()
            .Single(variable => variable.Identifier.ValueText == "result");

        return new TestSymbols(
            (IMethodSymbol)semanticModel.GetDeclaredSymbol(methodSyntax)!,
            (ILocalSymbol)semanticModel.GetDeclaredSymbol(localSyntax)!,
            semanticModel.Compilation);
    }

    private sealed record TestSymbols(
        IMethodSymbol Method,
        ILocalSymbol Local,
        Compilation Compilation);
}
