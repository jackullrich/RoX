using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.RoXRenamer;
using Xunit;

namespace RoX.Tests;

/// <summary>
/// Renamer bugs found by running Newtonsoft.Json's test suite against obfuscated
/// output (scripts/Test-CorpusRuntime.ps1).
/// </summary>
public sealed class RenamerCorpusRegressionTests
{
    // Newtonsoft.Json declares internal polyfill attributes in
    // `namespace System.Diagnostics.CodeAnalysis`. That namespace merges with the
    // framework's, and renaming it sent every `using System.Diagnostics.CodeAnalysis;`
    // away from the framework attributes (CS0246 on [RequiresUnreferencedCode]).
    [Theory]
    [InlineData(RenameSafetyMode.Balanced)]
    [InlineData(RenameSafetyMode.Aggressive)]
    public async Task RenameAsync_KeepsSourceNamespaceSharedWithFramework(RenameSafetyMode safetyMode)
    {
        const string polyfill = """
            namespace System.Diagnostics.CodeAnalysis
            {
                [AttributeUsage(AttributeTargets.All)]
                internal sealed class LocalPolyfillAttribute : Attribute { }
            }
            """;
        const string user = """
            using System.Diagnostics.CodeAnalysis;

            namespace Demo.Inner
            {
                internal static class Api
                {
                    [return: LocalPolyfill]
                    [SuppressMessage("Category", "Id")]
                    internal static string Name() => "n";
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(polyfill, user);
        var rewritten = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions { SafetyMode = safetyMode });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        var namespaces = await GetNamespaceNamesAsync(rewritten);
        Assert.Contains("System.Diagnostics.CodeAnalysis", namespaces);
        // The polyfill type keeps its name too (see the CallerArgumentExpression test).
        var text = await GetAllTextAsync(rewritten);
        Assert.Contains("LocalPolyfillAttribute", text);
    }

    // Found by review: a polyfill the compiler recognizes by full name still compiled
    // after renaming but lost its meaning. A renamed CallerArgumentExpressionAttribute
    // makes the caller pass the default value instead of the argument's text.
    [Theory]
    [InlineData(RenameSafetyMode.Balanced)]
    [InlineData(RenameSafetyMode.Aggressive)]
    public async Task RenameAsync_KeepsCompilerRecognizedPolyfillNames(RenameSafetyMode safetyMode)
    {
        const string polyfill = """
            namespace System.Runtime.CompilerServices
            {
                [AttributeUsage(AttributeTargets.Parameter)]
                internal sealed class CallerArgumentExpressionAttribute : Attribute
                {
                    public CallerArgumentExpressionAttribute(string parameterName) { ParameterName = parameterName; }
                    public string ParameterName { get; }
                }
            }
            """;
        const string user = """
            using System.Runtime.CompilerServices;

            namespace Demo
            {
                public static class Api
                {
                    private static string Describe(int value, [CallerArgumentExpression("value")] string text = "none")
                        => text;

                    public static string Run() => Describe(1 + 2);
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(polyfill, user);
        Assert.Equal("1 + 2", await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Demo.Api", "Run"));

        var rewritten = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions { SafetyMode = safetyMode });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        var text = await GetAllTextAsync(rewritten);
        Assert.Contains("CallerArgumentExpressionAttribute", text);
        Assert.DoesNotContain("Describe", text); // ordinary members are still renamed
        if (safetyMode == RenameSafetyMode.Balanced) // public Demo.Api.Run keeps its name
            Assert.Equal("1 + 2", await TestWorkspaceBuilder.CompileAndInvokeAsync(rewritten, "Demo.Api", "Run"));
    }

    // The parameter a [CallerArgumentExpression] names is kept with the framework's own
    // attribute too, for methods and for indexers.
    [Fact]
    public async Task RenameAsync_KeepsParameterNamedByFrameworkCallerArgumentExpression()
    {
        const string source = """
            using System.Runtime.CompilerServices;

            namespace Demo
            {
                internal sealed class Grid
                {
                    public string this[int cell, [CallerArgumentExpression("cell")] string text = "none"] => text;
                }

                public static class Api
                {
                    private static string Describe(int value, [CallerArgumentExpression("value")] string text = "none")
                        => text;

                    public static string Run() => Describe(1 + 2) + "|" + new Grid()[3 * 4];
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        Assert.Equal("1 + 2|3 * 4", await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Demo.Api", "Run"));

        var rewritten = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions { SafetyMode = RenameSafetyMode.Balanced });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        Assert.DoesNotContain("Describe", await GetAllTextAsync(rewritten));
        Assert.Equal("1 + 2|3 * 4", await TestWorkspaceBuilder.CompileAndInvokeAsync(rewritten, "Demo.Api", "Run"));
    }

    // Newtonsoft.Json JContainer.RemoveItemAt: `throw new ArgumentOutOfRangeException(
    // nameof(index), ...)` reported ParamName 'g0e0UF1n3V' after the internal method's
    // parameter was renamed, and four upstream tests read that name back.
    [Theory]
    [InlineData(RenameSafetyMode.Balanced, true)]
    [InlineData(RenameSafetyMode.Strict, true)]
    [InlineData(RenameSafetyMode.Aggressive, false)]
    public async Task RenameAsync_KeepsParameterNamedAsExceptionParamName(RenameSafetyMode safetyMode, bool kept)
    {
        const string source = """
            namespace Demo
            {
                internal sealed class Items
                {
                    internal void RemoveItemAt(int index)
                    {
                        if (index < 0)
                            throw new System.ArgumentOutOfRangeException(nameof(index), "Index is less than 0.");
                    }

                    internal void Merge(object content, int count)
                    {
                        throw new System.ArgumentException("Bad content.", nameof(content));
                    }

                    internal int Other(int unrelated) => unrelated;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewritten = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions { SafetyMode = safetyMode });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        var text = await GetAllTextAsync(rewritten);
        Assert.Equal(kept, text.Contains("nameof(index)"));
        Assert.Equal(kept, text.Contains("nameof(content)"));
        Assert.DoesNotContain("unrelated", text);
        Assert.DoesNotContain("count", text);
    }

    // The polyfill rule covers the namespaces the compiler reads, not every System.*
    // library: types under a namespace like System.Reactive are still renamed.
    [Fact]
    public async Task RenameAsync_StillRenamesLibraryTypesUnderSystemPrefix()
    {
        const string source = """
            namespace System.Reactive.Local
            {
                internal sealed class LocalSubject
                {
                    internal int Value() => 1;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewritten = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions { SafetyMode = RenameSafetyMode.Aggressive });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        Assert.DoesNotContain("LocalSubject", await GetAllTextAsync(rewritten));
    }

    // Found while testing the next case: members the compiler binds by pattern (foreach,
    // await, deconstruction, ref struct using, handler methods) were renamed and the
    // output no longer compiled (CS1579, CS8129, CS1674, CS1061).
    [Theory]
    [InlineData(RenameSafetyMode.Balanced)]
    [InlineData(RenameSafetyMode.Aggressive)]
    public async Task RenameAsync_KeepsCompilerPatternMemberNames(RenameSafetyMode safetyMode)
    {
        const string source = """
            using System;
            using System.Runtime.CompilerServices;

            namespace Demo
            {
                internal sealed class Range3 { public Walker GetEnumerator() => new Walker(); }
                internal struct Walker { private int _i; public int Current => _i; public bool MoveNext() { _i++; return _i <= 3; } }
                internal readonly struct Pair { public readonly int A, B; public Pair(int a, int b) { A = a; B = b; } public void Deconstruct(out int a, out int b) { a = A; b = B; } }
                internal sealed class Waiter : INotifyCompletion { public bool IsCompleted => true; public int GetResult() => 5; public void OnCompleted(Action a) { a(); } }
                internal sealed class Awaitable { public Waiter GetAwaiter() => new Waiter(); }
                internal ref struct Scope { public void Dispose() { } }
                internal sealed class Row { private readonly int[] _cells = { 7, 8, 9 }; public int Length => _cells.Length; public int this[int index] => _cells[index]; }
                // Found by review: Bag.Add takes its name from IBag.Add, where the
                // collection-initializer pattern is not visible.
                internal interface IBag { void Add(int value); }
                internal sealed class Bag : IBag, System.Collections.IEnumerable
                {
                    public int Sum;
                    public void Add(int value) { Sum += value; }
                    public System.Collections.IEnumerator GetEnumerator() => Array.Empty<int>().GetEnumerator();
                }

                public static class Api
                {
                    private static async System.Threading.Tasks.Task<int> RunAsync()
                    {
                        int total = 0;
                        foreach (var v in new Range3()) total += v;
                        var (x, y) = new Pair(1, 2);
                        using (var s = new Scope()) { }
                        total += await new Awaitable();
                        return total + x + y + new Row()[^1] + new Bag { 4, 5 }.Sum;
                    }

                    public static int Run() => RunAsync().GetAwaiter().GetResult();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        Assert.Equal(32, await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Demo.Api", "Run"));

        var rewritten = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions { SafetyMode = safetyMode });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        Assert.DoesNotContain("Range3", await GetAllTextAsync(rewritten));
        if (safetyMode == RenameSafetyMode.Balanced)
            Assert.Equal(32, await TestWorkspaceBuilder.CompileAndInvokeAsync(rewritten, "Demo.Api", "Run"));
    }

    // Found by review: [InterpolatedStringHandlerArgument("target")] names a parameter
    // by string. Renamed, the build fails with CS8945 and CS8949.
    [Theory]
    [InlineData(RenameSafetyMode.Balanced)]
    [InlineData(RenameSafetyMode.Aggressive)]
    public async Task RenameAsync_KeepsParameterNamedByInterpolatedStringHandlerArgument(RenameSafetyMode safetyMode)
    {
        const string source = """
            using System.Runtime.CompilerServices;
            using System.Text;

            namespace Demo
            {
                [InterpolatedStringHandler]
                internal ref struct BuilderHandler
                {
                    private readonly StringBuilder _builder;

                    public BuilderHandler(int literalLength, int formattedCount, StringBuilder target)
                    {
                        _builder = target;
                    }

                    public void AppendLiteral(string text) => _builder.Append(text);

                    public void AppendFormatted<T>(T value) => _builder.Append(value);
                }

                internal static class Writer
                {
                    internal static StringBuilder Write(StringBuilder target, [InterpolatedStringHandlerArgument("target")] ref BuilderHandler handler)
                        => target;
                }

                public static class Api
                {
                    public static string Run()
                    {
                        var builder = new StringBuilder();
                        int count = 4;
                        Writer.Write(builder, $"n={count}");
                        return builder.ToString();
                    }
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        Assert.Equal("n=4", await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Demo.Api", "Run"));

        var rewritten = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions { SafetyMode = safetyMode });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        Assert.DoesNotContain("Writer", await GetAllTextAsync(rewritten));
        if (safetyMode == RenameSafetyMode.Balanced)
            Assert.Equal("n=4", await TestWorkspaceBuilder.CompileAndInvokeAsync(rewritten, "Demo.Api", "Run"));
    }

    // Found by review: only the names the compiler can look up are kept in a polyfill
    // namespace. Parameters and locals of a type in `namespace System` are renamed.
    [Fact]
    public async Task RenameAsync_RenamesParametersAndLocalsInsidePolyfillNamespaces()
    {
        const string source = """
            namespace System
            {
                internal static class LocalVowelCounter
                {
                    internal static int CountVowels(string sentence)
                    {
                        int vowelTotal = 0;
                        foreach (char letter in sentence)
                            if ("aeiou".IndexOf(letter) >= 0) vowelTotal++;
                        return vowelTotal;
                    }
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewritten = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions { SafetyMode = RenameSafetyMode.Aggressive });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        var text = await GetAllTextAsync(rewritten);
        Assert.Contains("LocalVowelCounter", text);
        Assert.Contains("CountVowels", text);
        Assert.DoesNotContain("sentence", text);
        Assert.DoesNotContain("vowelTotal", text);
        Assert.DoesNotContain("letter", text);
    }

    [Fact]
    public async Task RenameAsync_StillRenamesSourceOnlyNamespaces()
    {
        const string source = """
            namespace Demo.Inner
            {
                internal static class Api
                {
                    internal static int Value() => 1;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewritten = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions { SafetyMode = RenameSafetyMode.Aggressive });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        Assert.DoesNotContain("Demo.Inner", await GetNamespaceNamesAsync(rewritten));
    }

    // Newtonsoft.Json loaded without restored references: `IEnumerable` did not
    // resolve, so Roslyn reported no implementation link for
    // `IEnumerator IEnumerable.GetEnumerator()` and the renamer renamed it
    // (`IEnumerable.oElkBeHQTo()`, CS0539 once references were back).
    [Fact]
    public async Task RenameAsync_KeepsExplicitImplementationOfUnresolvedInterface()
    {
        const string source = """
            namespace Demo
            {
                internal sealed class Bag : IMissingEnumerable
                {
                    IMissingEnumerator IMissingEnumerable.GetEnumerator() => null;
                    int IMissingEnumerable.Count => 0;
                    event System.EventHandler IMissingEnumerable.Changed { add { } remove { } }
                    internal int Local() => 1;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewritten = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions { SafetyMode = RenameSafetyMode.Aggressive });

        var root = await rewritten.Projects.Single().Documents.Single().GetSyntaxRootAsync();
        var explicitNames = root!.DescendantNodes()
            .Select(node => node switch
            {
                MethodDeclarationSyntax { ExplicitInterfaceSpecifier: not null } method => method.Identifier.ValueText,
                BasePropertyDeclarationSyntax { ExplicitInterfaceSpecifier: not null } property => property switch
                {
                    PropertyDeclarationSyntax p => p.Identifier.ValueText,
                    EventDeclarationSyntax e => e.Identifier.ValueText,
                    _ => null,
                },
                _ => null,
            })
            .Where(name => name != null)
            .ToList();
        Assert.Equal(new[] { "GetEnumerator", "Count", "Changed" }, explicitNames);
        Assert.DoesNotContain("Local", await GetAllTextAsync(rewritten));
    }

    private static async Task<System.Collections.Generic.List<string>> GetNamespaceNamesAsync(Solution solution)
    {
        var names = new System.Collections.Generic.List<string>();
        foreach (var document in solution.Projects.Single().Documents)
        {
            var root = await document.GetSyntaxRootAsync();
            names.AddRange(root!.DescendantNodes()
                .OfType<BaseNamespaceDeclarationSyntax>()
                .Select(declaration => declaration.Name.ToString()));
            names.AddRange(root.DescendantNodes()
                .OfType<UsingDirectiveSyntax>()
                .Select(directive => directive.NamespaceOrType.ToString()));
        }

        return names;
    }

    private static async Task<string> GetAllTextAsync(Solution solution)
    {
        var texts = await Task.WhenAll(solution.Projects.Single().Documents
            .Select(async document => (await document.GetTextAsync()).ToString()));
        return string.Join("\n", texts);
    }
}
