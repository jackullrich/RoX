using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.ControlFlow;
using Xunit;

namespace RoX.Tests;

[Collection("Global RNG")]
public sealed class ControlFlowVariationTests
{
    private const string Source = """
        using System;
        public static class Worker
        {
            private static int effects;
            private static int value;
            private sealed class Resource : IDisposable
            {
                public void Dispose() { effects += 100; }
            }
            private static int Compute(int input)
            {
                int result = input;
                result += 2;
                if (input < 0) return result;
                for (int i = 0; i < input; i++)
                {
                    if (i == 1) continue;
                    if (i == 5) break;
                    result += i;
                }
                try
                {
                    using (var resource = new Resource())
                    {
                        result *= 3;
                        if (input == 3) throw new InvalidOperationException();
                        if (input == 4) return result;
                    }
                }
                catch (InvalidOperationException) { result = -10; }
                finally { effects += 7; }
                switch (input) { case 2: result += 20; break; default: result += 1; break; }
                return result;
            }
            private static void FallThrough()
            {
                effects += 1;
                effects *= 2;
                effects += 3;
            }
            private static ref int Reference()
            {
                value = 4;
                value += 3;
                return ref value;
            }
            public static int Run()
            {
                int sum = 0;
                effects = 0;
                for (int i = -2; i < 9; i++) sum += Compute(i);
                FallThrough();
                Reference() += 5;
                return sum + effects + value;
            }
        }
        """;

    public static IEnumerable<object[]> Variants()
    {
        int variant = 0;
        foreach (var shape in new[] { ControlFlowDispatcher.Switch, ControlFlowDispatcher.IfElse, ControlFlowDispatcher.Mixed })
        foreach (var loop in new[] { ControlFlowLoop.While, ControlFlowLoop.For, ControlFlowLoop.DoWhile })
        foreach (var condition in new[] { ControlFlowCondition.True, ControlFlowCondition.StateNotEqual, ControlFlowCondition.StateNonNegative })
        {
            yield return new object[] { shape, loop, condition, 1 + variant % 4, 1 + (variant / 4) % 4 };
            variant++;
        }
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public async Task Variants_PreserveRuntimeBehaviorAfterSerialization(
        ControlFlowDispatcher shape, ControlFlowLoop loop, ControlFlowCondition condition, int depth, int shares)
    {
        try
        {
            RNG.Seed(1701 + depth * 10 + shares);
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3, Source);
            project = project.WithCompilationOptions(((CSharpCompilationOptions)project.CompilationOptions!).WithOverflowChecks(true));
            var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Worker", "Run");
            var result = await new ControlFlowPass(new ControlFlowOptions
            {
                Dispatcher = shape, Loop = loop, Condition = condition, Depth = depth, StateVariables = shares
            }).RunPassAsync(project.Solution);

            var root = (await result.GetDocument(project.DocumentIds.Single())!.GetSyntaxRootAsync())!;
            var method = root.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "Compute");
            var generatedLoop = method.Body!.Statements.Single(IsLoop);
            Assert.Equal(loop switch
            {
                ControlFlowLoop.For => SyntaxKind.ForStatement,
                ControlFlowLoop.DoWhile => SyntaxKind.DoStatement,
                _ => SyntaxKind.WhileStatement
            }, generatedLoop.Kind());
            Assert.Equal(shares, method.Body.Statements.OfType<LocalDeclarationStatementSyntax>()
                .Count(d => d.Declaration.Variables.Single().Identifier.ValueText.StartsWith("_", StringComparison.Ordinal)));
            if (shape == ControlFlowDispatcher.IfElse)
                Assert.DoesNotContain(generatedLoop.DescendantNodes().OfType<SwitchStatementSyntax>(),
                    s => s.Expression is ParenthesizedExpressionSyntax);
            if (shape == ControlFlowDispatcher.Switch)
                Assert.Contains(generatedLoop.DescendantNodes().OfType<SwitchStatementSyntax>(),
                    s => s.Expression is ParenthesizedExpressionSyntax);

            result = await ReparseAsync(result);
            Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(result, "Worker", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task MixedDefaults_AreReproducibleAndVaryAcrossSeeds()
    {
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(Source);
            async Task<string> Transform(int seed)
            {
                RNG.Seed(seed);
                var result = await new ControlFlowPass().RunPassAsync(project.Solution);
                return (await result.GetDocument(project.DocumentIds.Single())!.GetTextAsync()).ToString();
            }
            var first = await Transform(42);
            Assert.Equal(first, await Transform(42));
            Assert.NotEqual(first, await Transform(43));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task Depth_AddsRoutingLevelsWithoutDuplicatingOriginalStatements()
    {
        var counts = new List<int>();
        for (int depth = 1; depth <= 4; depth++)
        {
            var project = TestWorkspaceBuilder.CreateProject(Source);
            var result = await new ControlFlowPass(new ControlFlowOptions
            {
                Dispatcher = ControlFlowDispatcher.Switch, Depth = depth
            }).RunPassAsync(project.Solution);
            var root = (await result.GetDocument(project.DocumentIds.Single())!.GetSyntaxRootAsync())!;
            var method = root.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "Compute");
            counts.Add(method.DescendantNodes().OfType<IfStatementSyntax>().Count(s =>
                s.Condition is BinaryExpressionSyntax comparison && comparison.Left is ParenthesizedExpressionSyntax));
            Assert.Single(method.DescendantNodes().OfType<UsingStatementSyntax>());
        }
        Assert.Equal(0, counts[0]);
        Assert.True(counts.Zip(counts.Skip(1)).All(pair => pair.First < pair.Second));
    }

    [Theory]
    [InlineData("int x = 1; if (!(o is int n)) return 0; x += n; return x;")]
    [InlineData("int x = int.TryParse(\"4\", out int n) ? n : 0; x++; x += n; return x;")]
    [InlineData("int x = 1; ref int r = ref x; r++; x++; return x;")]
    public async Task UnsupportedLocalScopes_AreLeftUnchanged(string body)
    {
        var project = TestWorkspaceBuilder.CreateProject("public static class Worker { public static int Run(object o) { " + body + " } }");
        var result = await new ControlFlowPass().RunPassAsync(project.Solution);
        Assert.Same(project.Solution, result);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(5, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 5)]
    public void InvalidBounds_AreRejected(int depth, int shares)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ControlFlowPass(new ControlFlowOptions { Depth = depth, StateVariables = shares }));
    }

    [Fact]
    public void UndefinedEnumValues_AreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ControlFlowPass(new ControlFlowOptions { Dispatcher = (ControlFlowDispatcher)999 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ControlFlowPass(new ControlFlowOptions { Loop = (ControlFlowLoop)999 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ControlFlowPass(new ControlFlowOptions { Condition = (ControlFlowCondition)999 }));
    }

    private static bool IsLoop(StatementSyntax statement)
        => statement is WhileStatementSyntax or ForStatementSyntax or DoStatementSyntax;

    private static async Task<Solution> ReparseAsync(Solution solution)
    {
        foreach (var document in solution.Projects.Single().Documents.ToArray())
        {
            var text = await document.GetTextAsync();
            var reparsed = CSharpSyntaxTree.ParseText(text, (CSharpParseOptions)document.Project.ParseOptions!);
            solution = solution.WithDocumentSyntaxRoot(document.Id, await reparsed.GetRootAsync());
        }
        return solution;
    }
}
