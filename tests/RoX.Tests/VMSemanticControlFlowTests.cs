using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

public sealed class VMSemanticControlFlowTests
{
    [Fact]
    public async Task VirtualizeAsync_LowersNestedConditionalAccessThroughSemanticIr()
    {
        const string source = """
            namespace Demo;

            public sealed class Node
            {
                public Node(string name, Node next)
                {
                    Name = name;
                    Next = next;
                }

                public string Name { get; }
                public Node Next { get; }
            }

            public static class Sample
            {
                private static int _trace;
                private static readonly Node _node =
                    new Node("root", new Node("rox", null));
                private static readonly Node _leaf = new Node("leaf", null);

                private static Node Find(int digit, int kind)
                {
                    _trace = _trace * 10 + digit;
                    return kind == 1 ? _node : kind == 2 ? _leaf : null;
                }

                public static int Run()
                {
                    _trace = 0;
                    string present = Find(1, 1)?.Next?.Name ?? "x";
                    string intermediate = Find(2, 2)?.Next?.Name ?? "middle";
                    string absent = Find(3, 0)?.Next?.Name ?? "missing";
                    return _trace * 1000
                        + present.Length * 100
                        + intermediate.Length * 10
                        + absent.Length;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var sourceDocument = project.Documents.Single();
        var root = await sourceDocument.GetSyntaxRootAsync();
        var model = await sourceDocument.GetSemanticModelAsync();
        var run = root!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Run");

        Assert.True(VMMethodFilter.IsStructuralCandidate(run));
        Assert.False(VMMethodFilter.IsEligible(run, model!));

        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution,
            "Demo.Sample",
            "Run");
        var virtualized = await new VMObfuscator
        {
            Probability = 100,
            MinStatements = 3,
        }.VirtualizeAsync(project.Solution);

        Assert.Equal(123367, original);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());
        Assert.Equal(
            original,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized,
                "Demo.Sample",
                "Run"));

        var rewrittenRoot = await virtualized.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs")
            .GetSyntaxRootAsync();
        var rewrittenRun = rewrittenRoot!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Run");
        Assert.DoesNotContain("Find(", rewrittenRun.Body!.ToString());
    }

    [Fact]
    public async Task VirtualizeAsync_LowersConditionalReducedExtensionCalls()
    {
        const string source = """
            namespace Demo;

            public static class TextExtensions
            {
                public static string Wrap(this string value, string left, string right)
                {
                    return left + value + right;
                }
            }

            public static class Sample
            {
                private static int _trace;

                private static string Find(int digit, bool present)
                {
                    _trace = _trace * 10 + digit;
                    return present ? "rox" : null;
                }

                public static int Run()
                {
                    _trace = 0;
                    string present = Find(1, true)?.Wrap("<", ">") ?? "none";
                    string absent = Find(2, false)?.Wrap("[", "]") ?? "none";
                    return _trace * 1000 + present.Length * 10 + absent.Length;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var sourceDocument = project.Documents.Single();
        var root = await sourceDocument.GetSyntaxRootAsync();
        var model = await sourceDocument.GetSemanticModelAsync();
        var run = root!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Run");
        Assert.False(VMMethodFilter.IsEligible(run, model!));

        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution,
            "Demo.Sample",
            "Run");
        var virtualized = await new VMObfuscator
        {
            Probability = 100,
            MinStatements = 3,
        }.VirtualizeAsync(project.Solution);

        Assert.Equal(12054, original);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());
        Assert.Equal(
            original,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized,
                "Demo.Sample",
                "Run"));

        var rewrittenRoot = await virtualized.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs")
            .GetSyntaxRootAsync();
        var rewrittenRun = rewrittenRoot!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Run");
        Assert.DoesNotContain("Wrap(", rewrittenRun.Body!.ToString());
    }

    [Fact]
    public async Task VirtualizeAsync_DistinguishesGenericReducedExtensionInstantiations()
    {
        const string source = """
            namespace Demo;

            public static class TextExtensions
            {
                public static string Kind<T>(this string value)
                {
                    return value + typeof(T).Name;
                }
            }

            public static class Sample
            {
                private static int _trace;

                private static string Find(int digit)
                {
                    _trace = _trace * 10 + digit;
                    return "rox";
                }

                public static int Run()
                {
                    _trace = 0;
                    string first = Find(1)?.Kind<int>() ?? "none";
                    string second = Find(2)?.Kind<string>() ?? "none";
                    return _trace * 100 + first.Length * 10 + second.Length;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var virtualized = await new VMObfuscator
        {
            Probability = 100,
            MinStatements = 3,
        }.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());
        Assert.Equal(
            1289,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized,
                "Demo.Sample",
                "Run"));

        var rewrittenRoot = await virtualized.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs")
            .GetSyntaxRootAsync();
        var rewrittenRun = rewrittenRoot!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Run");
        Assert.DoesNotContain("Kind<", rewrittenRun.Body!.ToString());
    }

    [Fact]
    public async Task VirtualizeAsync_LowersInstanceReceiverAndMethodParameters()
    {
        const string source = """
            namespace Demo;

            public sealed class Node
            {
                public Node(string name, Node next)
                {
                    Name = name;
                    Next = next;
                }

                public string Name { get; }
                public Node Next { get; }
            }

            public sealed class Sample
            {
                private readonly Node _node =
                    new Node("root", new Node("rox", null));
                private int _trace;

                private Node Find(int digit, bool present)
                {
                    _trace = _trace * 10 + digit;
                    return present ? _node : null;
                }

                public int Compute(int scale, string fallback, bool present)
                {
                    _trace = 0;
                    string name = Find(1, present)?.Next?.Name ?? fallback;
                    int trace = _trace;
                    return trace * scale + name.Length;
                }

                public static int Run()
                {
                    return new Sample().Compute(100, "missing", true) * 1000
                        + new Sample().Compute(10, "none", false);
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution,
            "Demo.Sample",
            "Run");
        var virtualized = await new VMObfuscator
        {
            Probability = 100,
            MinStatements = 3,
        }.VirtualizeAsync(project.Solution);

        Assert.Equal(103014, original);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());
        Assert.Equal(
            original,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized,
                "Demo.Sample",
                "Run"));

        var rewrittenRoot = await virtualized.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs")
            .GetSyntaxRootAsync();
        var rewrittenCompute = rewrittenRoot!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Compute");
        Assert.DoesNotContain("Find(", rewrittenCompute.Body!.ToString());
    }

    [Fact]
    public async Task VirtualizeAsync_RetainsUnsupportedNullableConditionalChain()
    {
        const string source = """
            namespace Demo;

            public static class Sample
            {
                private static int _trace;

                private static string Find(int digit, bool present)
                {
                    _trace = _trace * 10 + digit;
                    return present ? "rox" : null;
                }

                public static int Run()
                {
                    _trace = 0;
                    int length = Find(1, false)?.Trim()?.Length ?? 7;
                    return _trace * 10 + length;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution,
            "Demo.Sample",
            "Run");
        var virtualized = await new VMObfuscator
        {
            Probability = 100,
            MinStatements = 3,
        }.VirtualizeAsync(project.Solution);

        Assert.Equal(17, original);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Single(virtualized.Projects.Single().Documents);
        Assert.Equal(
            original,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized,
                "Demo.Sample",
                "Run"));

        var unchangedRoot = await virtualized.Projects.Single().Documents.Single()
            .GetSyntaxRootAsync();
        var unchangedRun = unchangedRoot!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Run");
        Assert.Contains("Find(", unchangedRun.Body!.ToString());
    }
}
