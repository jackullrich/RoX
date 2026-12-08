using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.ControlFlow;
using Xunit;

namespace RoX.Tests;

public sealed class ControlFlowTests
{
    // A method with enough executable statements to actually be flattened.
    private const string FlattenableSource = """
        namespace Demo
        {
            public sealed class Worker
            {
                public int Run(int a)
                {
                    int acc = a;
                    acc = acc + 1;
                    acc = acc * 2;
                    System.Console.WriteLine(acc);
                    return acc;
                }
            }
        }
        """;

    [Fact]
    public async Task RunPass_PreservesUsingDeclarations()
    {
        // The variable hoister must not split "using var" into a bare declaration
        // plus assignment — that would drop the using and its deterministic
        // Dispose() at scope end.
        const string source = """
            using System;

            namespace Demo;

            public sealed class Worker
            {
                public int Run()
                {
                    using var d = new Resource();
                    int a = 1;
                    int b = a + 2;
                    return b + d.Value;
                }
            }

            public sealed class Resource : IDisposable
            {
                public int Value => 10;
                public void Dispose() { }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var result = new ControlFlowPass().RunPass(project.Solution);

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result);
        Assert.Empty(errors);

        var root = await result.Projects.Single().Documents.First().GetSyntaxRootAsync();
        var usingDeclarations = root!.DescendantNodes()
            .OfType<LocalDeclarationStatementSyntax>()
            .Count(d => d.UsingKeyword.RawKind == (int)SyntaxKind.UsingKeyword);

        Assert.Equal(1, usingDeclarations);
    }

    [Fact]
    public async Task RunPass_LeavesMethodsWhosePatternVariablesEscapeTheirStatement()
    {
        // `if (x is not { } y) throw ...;` declares y for the rest of the method.
        // Flattening moved each statement into its own, shuffled switch section, so
        // later uses of y came before its declaration (CS0841) or were unassigned
        // (CS0165). Such methods are left alone; a pattern variable that stays inside
        // its own statement does not block flattening.
        const string source = """
            using System;

            namespace Demo;

            public static class Sample
            {
                private static int? _start;

                public static int Pause(int position)
                {
                    if (_start is not { } start)
                        throw new InvalidOperationException("inactive");
                    if (position > start)
                        position -= start;
                    _start = null;
                    return position;
                }

                public static string Describe(object value)
                {
                    if (!(value is string text))
                        return "other";
                    var upper = text.ToUpperInvariant();
                    var length = upper.Length;
                    return upper + length;
                }

                public static string FromDeclaration(object value)
                {
                    var isText = value is string text && text.Length > 0;
                    var label = isText ? "text" : "other";
                    text = label + "!";
                    return text;
                }

                public static int Contained(object value)
                {
                    int total = 1;
                    if (value is int number)
                    {
                        total += number;
                    }
                    total *= 2;
                    return total;
                }

                public static string Run()
                {
                    _start = 3;
                    return Pause(10) + "|" + Describe("abc") + "|" + Describe(4)
                        + "|" + FromDeclaration("x") + "|" + Contained(5) + "|" + Contained("no");
                }
            }
            """;

        var original = TestWorkspaceBuilder.CreateProject(source).Solution;
        var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(original, "Demo.Sample", "Run");
        Assert.Equal("7|ABC3|other|text!|12|2", expected);

        var result = new ControlFlowPass().RunPass(original);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result));

        var root = await result.Projects.Single().Documents.First().GetSyntaxRootAsync();
        bool IsFlattened(string methodName) => root!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == methodName)
            .Body!.Statements.Any(statement => statement is WhileStatementSyntax or ForStatementSyntax or DoStatementSyntax);

        Assert.False(IsFlattened("Pause"));
        Assert.False(IsFlattened("Describe"));
        Assert.False(IsFlattened("FromDeclaration"));
        Assert.True(IsFlattened("Contained"));

        Assert.Equal(
            expected,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(result, "Demo.Sample", "Run"));
    }

    [Fact]
    public async Task RunPass_DoesNotHoistRefLikeOrRefLocals()
    {
        // Splitting `Span<char> buffer = stackalloc char[n];` into a declaration and a
        // later assignment is rejected by the compiler (CS8353), a hoisted span can no
        // longer hold a reference to another local (CS8352), and a ref local cannot be
        // declared without its referent. Methods with such locals are left alone, as
        // are ref-returning methods, which have no `default` value to return.
        const string source = """
            using System;

            namespace Demo;

            public static class Sample
            {
                private static readonly int[] Cells = new int[4];

                public static string Stack(int length)
                {
                    Span<char> buffer = stackalloc char[length];
                    buffer.Fill('x');
                    var text = new string(buffer);
                    return text + length;
                }

                public static int Slice(int seed)
                {
                    Span<int> all = stackalloc int[3];
                    Span<int> tail = all.Slice(1);
                    tail[0] = seed;
                    return all[1] + all.Length;
                }

                public static int RefLocal(int[] values)
                {
                    ref int first = ref values[0];
                    first = 5;
                    int copy = first + 1;
                    return copy + values[0];
                }

                public static ref int Cell(int index)
                {
                    index = index < 0 ? 0 : index;
                    index = index % Cells.Length;
                    Cells[index]++;
                    return ref Cells[index];
                }

                public static string Run()
                {
                    Cell(6) += 10;
                    return Stack(3) + "|" + Slice(7) + "|" + RefLocal(new[] { 1, 2 }) + "|" + Cells[2];
                }
            }
            """;

        var original = TestWorkspaceBuilder.CreateProject(source).Solution;
        var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(original, "Demo.Sample", "Run");
        Assert.Equal("xxx3|10|11|11", expected);

        var result = new ControlFlowPass().RunPass(original);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result));

        Assert.Equal(
            expected,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(result, "Demo.Sample", "Run"));
    }

    [Fact]
    public async Task RunPass_PreservesConditionalDirectiveRegions()
    {
        // A disabled #if region inside a flattenable method is "disabled text" trivia.
        // Flattening must not relocate statements and drop the matching #endif (CS1027) —
        // methods containing conditional directives are left unobfuscated. (Found by
        // obfuscating MoreLINQ's ToDataTable.cs, which has a #if DYNAMIC_CODE_FALLBACK.)
        const string source =
            "namespace Demo;\n" +
            "public sealed class Worker\n" +
            "{\n" +
            "    public int Compute(int n)\n" +
            "    {\n" +
            "        int total = n;\n" +
            "#if SOME_UNDEFINED_SYMBOL\n" +
            "        total = -1;\n" +
            "        return total;\n" +
            "#endif\n" +
            "        int a = total + 1;\n" +
            "        int b = a * 2;\n" +
            "        total = a + b;\n" +
            "        System.Console.WriteLine(total);\n" +
            "        return total;\n" +
            "    }\n" +
            "}\n";

        var project = TestWorkspaceBuilder.CreateProject(source);
        var result = new ControlFlowPass().RunPass(project.Solution);

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result);
        Assert.Empty(errors);

        // #if / #endif must remain balanced in the emitted source.
        var text = (await result.Projects.Single().Documents.First().GetTextAsync()).ToString();
        Assert.Equal(
            System.Text.RegularExpressions.Regex.Matches(text, @"(?m)^\s*#if\b").Count,
            System.Text.RegularExpressions.Regex.Matches(text, @"(?m)^\s*#endif\b").Count);
    }

    [Fact]
    public async Task RunPass_PreservesBlockDocumentationTriviaInUnchangedMethod()
    {
        // Seatbelt contains this nonstandard documentation-comment form inside an
        // iterator. Normalizing the entire compilation unit after flattening a
        // different method used to turn the declaration below into a line comment.
        const string source = """
            using System.Collections.Generic;

            namespace Demo;

            public sealed class Worker
            {
                public IEnumerable<int> Enumerate()
                {
                    /**
                     * Values used by the iterator.
                     **/
                    IDictionary<uint, string> values = new Dictionary<uint, string>();
                    yield return values.Count;
                }

                public int Compute(int value)
                {
                    int result = value;
                    result += 1;
                    result *= 2;
                    System.Console.WriteLine(result);
                    return result;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var result = new ControlFlowPass().RunPass(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result));

        var document = result.Projects.Single().Documents.Single();
        var text = (await document.GetTextAsync()).ToString();
        var root = await document.GetSyntaxRootAsync();

        Assert.DoesNotContain("//////IDictionary", text);
        Assert.Contains(
            root!.DescendantNodes().OfType<VariableDeclaratorSyntax>(),
            variable => variable.Identifier.ValueText == "values");
    }

    [Fact]
    public async Task RunPass_PreservesConstLocals()
    {
        // Hoisting a const local would strip 'const' and break any constant
        // reference to it.
        const string source = """
            namespace Demo;

            public sealed class Worker
            {
                public int Classify(int value)
                {
                    const int threshold = 10;
                    int doubled = value * 2;
                    int result = doubled + threshold;
                    return result;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var result = new ControlFlowPass().RunPass(project.Solution);

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result);
        Assert.Empty(errors);

        var root = await result.Projects.Single().Documents.First().GetSyntaxRootAsync();
        var constLocals = root!.DescendantNodes()
            .OfType<LocalDeclarationStatementSyntax>()
            .Count(d => d.Modifiers.Any(m => m.RawKind == (int)SyntaxKind.ConstKeyword));

        Assert.Equal(1, constLocals);
    }

    [Fact]
    public async Task RunPass_EmitsWellSpacedSuppressionDirective()
    {
        var project = TestWorkspaceBuilder.CreateProject(FlattenableSource);
        var result = new ControlFlowPass().RunPass(project.Solution);

        var text = (await result.Projects.Single().Documents.First().GetTextAsync()).ToString();

        // Directive tokens must be spaced (a prior bug glued them: "#pragmawarningdisable").
        Assert.Contains("#pragma warning disable CS0162", text);
        Assert.DoesNotContain("#pragmawarningdisable", text);
    }

    [Fact]
    public async Task RunPass_FlattenedOutputCompilesOnCSharp73()
    {
        // The flattener emits typed default(T), valid in every C# version, so the
        // output compiles even when the project targets C# 7.3 (.NET Framework).
        var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3, FlattenableSource);
        var result = new ControlFlowPass().RunPass(project.Solution);

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result);
        Assert.Empty(errors);

        // No C# 8 null-forgiving operator in the output.
        var root = await result.Projects.Single().Documents.First().GetSyntaxRootAsync();
        Assert.DoesNotContain(
            root!.DescendantNodes(),
            n => n.RawKind == (int)SyntaxKind.SuppressNullableWarningExpression);
    }
}
