using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.CodeFixes;
using Xunit;

namespace RoX.Tests;

/// <summary>
/// fix-unbraced gives every if and else body braces. Found while writing
/// the pass examples: when the if body had none, the pass braced it and stopped,
/// so the else body and anything nested stayed unbraced, and the statement after the
/// if ended up on the same line as it.
/// </summary>
public sealed class FixUnbracedTests
{
    private const string Source = """
        public static class C
        {
            public static int Fee(int amount)
            {
                int fee = amount / 20;
                if (fee < 2)
                    fee = 2;
                else
                    fee = fee + 1;
                return fee;
            }

            public static int Chain(int value)
            {
                // leading comment stays with the if
                if (value < 0)
                    return -1; // negative
                else if (value == 0)
                    return 0;
                else
                    return 1;
            }

            public static int Nested(int a, int b)
            {
                int total = 0;
                if (a > 0)
                    if (b > 0)
                        total = a + b;
                    else
                        total = a;
                return total;
            }

            public static int OneLine(int value)
            {
                if (value > 5) value = 5; else value = value + 1;
                return value;
            }

            public static int Braced(int value)
            {
                if (value > 5)
                {
                    value = 5;
                }
                else
                {
                    value = value + 1;
                }

                return value;
            }

            public static int Run()
            {
                return Fee(100) * 10000 + Fee(10) * 1000 + (Chain(-3) + Chain(0) + Chain(9) + 1) * 100
                    + Nested(2, 3) * 10 + Nested(2, -1) + OneLine(9) + OneLine(1) + Braced(9) + Braced(1);
            }
        }
        """;

    [Fact]
    public async Task FixAsync_BracesEveryIfAndElseBody()
    {
        var project = TestWorkspaceBuilder.CreateProject(Source);
        var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "C", "Run");

        var rewritten = await FixUnbracedIfStatements.FixAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(rewritten, "C", "Run"));

        var root = await rewritten.Projects.Single().Documents.Single().GetSyntaxRootAsync();
        Assert.All(
            root!.DescendantNodes().OfType<IfStatementSyntax>(),
            statement => Assert.IsType<BlockSyntax>(statement.Statement));

        // An `else if` stays an else-if chain; every other else body is a block.
        Assert.All(
            root.DescendantNodes().OfType<ElseClauseSyntax>(),
            clause => Assert.True(clause.Statement is BlockSyntax or IfStatementSyntax));
    }

    [Fact]
    public async Task FixAsync_KeepsLayoutAndCommentsAroundTheStatement()
    {
        var project = TestWorkspaceBuilder.CreateProject(Source);
        var rewritten = await FixUnbracedIfStatements.FixAsync(project.Solution);
        var text = (await rewritten.Projects.Single().Documents.Single().GetTextAsync()).ToString();

        // The statement after an if keeps its own line.
        Assert.DoesNotMatch(@";[ \t]+return fee;", text);
        Assert.Matches(@"\}\r?\n[ \t]+return fee;", text);

        // Comments stay where they were.
        Assert.Contains("// leading comment stays with the if", text);
        Assert.Matches(@"return -1; // negative\r?\n", text);

        // The braces take the indentation of the if they belong to.
        Assert.Matches(@"\r?\n        if \(fee < 2\)\r?\n        \{\r?\n            fee = 2;\r?\n        \}\r?\n        else\r?\n        \{\r?\n            fee = fee \+ 1;\r?\n        \}\r?\n", text);

        // A one-line if stays on one line.
        Assert.Contains("if (value > 5) { value = 5; } else { value = value + 1; }", text);

        // Already braced code is not touched.
        var before = CSharpSyntaxTree.ParseText(Source).GetRoot().DescendantNodes()
            .OfType<MethodDeclarationSyntax>().Single(method => method.Identifier.ValueText == "Braced").ToFullString();
        Assert.Contains(before.Trim(), text);
    }

    // A directive between the condition and the end of the body cannot be put inside
    // one pair of braces without changing which branch owns the closing brace.
    [Fact]
    public async Task FixAsync_LeavesABodyWithPreprocessorDirectivesAsWritten()
    {
        const string source = """
            public static class C
            {
                public static int Pick(int value)
                {
                    if (value > 0)
            #if NEVER_DEFINED
                        value = 100;
            #else
                        value = 7;
            #endif
                    return value;
                }

                public static int Run()
                {
                    return Pick(1) * 10 + Pick(-1);
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewritten = await FixUnbracedIfStatements.FixAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        Assert.Equal(69, await TestWorkspaceBuilder.CompileAndInvokeAsync(rewritten, "C", "Run"));
        Assert.Equal(source, (await rewritten.Projects.Single().Documents.Single().GetTextAsync()).ToString());
    }
}
