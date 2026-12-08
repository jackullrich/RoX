using System.Linq;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using RoX.RoXRenamer;
using Xunit;

namespace RoX.Tests;

public sealed class RenamerTests
{
    [Fact]
    public async Task RenameAsync_RequireMode_RenamesSelectedMethodAndTypeOnly()
    {
        const string source = """
            using System.Reflection;

            namespace Demo;

            public static class MethodTargets
            {
                [Obfuscation(Exclude = false, Feature = "rename", StripAfterObfuscation = false)]
                public static int SelectedMethod(int selectedParameter)
                {
                    var selectedLocal = selectedParameter + 1;
                    return selectedLocal;
                }

                public static int UnselectedSibling(int siblingParameter)
                {
                    var siblingLocal = siblingParameter + 2;
                    return siblingLocal;
                }
            }

            [Obfuscation(Exclude = false, Feature = "rename", StripAfterObfuscation = false)]
            public static class SelectedType
            {
                public static int TypeMember(int typeParameter)
                {
                    var typeLocal = typeParameter + 3;
                    return typeLocal;
                }
            }

            public static class UnselectedType
            {
                public static int UnselectedTypeMember() => 4;
            }

            public static class Caller
            {
                public static int Call() =>
                    MethodTargets.SelectedMethod(1) +
                    MethodTargets.UnselectedSibling(2) +
                    SelectedType.TypeMember(3) +
                    UnselectedType.UnselectedTypeMember();
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var policy = new ObfuscationTargetPolicy(
            new SymbolFilterConfig(),
            ObfuscationAttributeMode.Require);
        var rewrittenSolution = await new RoX.RoXRenamer.RoXRenamer(
            new SymbolFilterConfig(),
            policy).RenameAsync(
                project.Solution,
                new RenamerOptions
                {
                    Mode = RenameMode.Sequential,
                    SafetyMode = RenameSafetyMode.Aggressive
                });

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution);
        Assert.Empty(errors);

        var identifiers = (await rewrittenSolution.Projects.Single().Documents.Single()
                .GetSyntaxRootAsync())!
            .DescendantTokens()
            .Where(token => token.RawKind == (int)SyntaxKind.IdentifierToken)
            .Select(token => token.ValueText)
            .ToArray();

        Assert.DoesNotContain("SelectedMethod", identifiers);
        Assert.DoesNotContain("selectedParameter", identifiers);
        Assert.DoesNotContain("selectedLocal", identifiers);
        Assert.DoesNotContain("SelectedType", identifiers);
        Assert.DoesNotContain("TypeMember", identifiers);
        Assert.DoesNotContain("typeParameter", identifiers);
        Assert.DoesNotContain("typeLocal", identifiers);

        Assert.Contains("MethodTargets", identifiers);
        Assert.Contains("UnselectedSibling", identifiers);
        Assert.Contains("siblingParameter", identifiers);
        Assert.Contains("siblingLocal", identifiers);
        Assert.Contains("UnselectedType", identifiers);
        Assert.Contains("UnselectedTypeMember", identifiers);
        Assert.Contains("Caller", identifiers);
        Assert.Contains("Call", identifiers);
    }

    [Fact]
    public async Task RenameAsync_RenamesCrossDocumentAndLocalSymbolsWithoutBreakingCompilation()
    {
        const string source1 = """
            namespace Demo;

            public class Greeter
            {
                public string GetMessage(int input)
                {
                    var localValue = Helper.Build(input);
                    return localValue;
                }
            }
            """;

        const string source2 = """
            namespace Demo;

            internal static class Helper
            {
                internal static string Build(int amount)
                {
                    return new string('a', amount);
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source1, source2);
        var rewrittenSolution = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions { SafetyMode = RenameSafetyMode.Aggressive });

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution);
        Assert.Empty(errors);

        var identifierTokens = (await Task.WhenAll(
                rewrittenSolution.Projects.Single().Documents.Select(document => document.GetSyntaxRootAsync())))
            .Where(root => root != null)
            .SelectMany(root => root!.DescendantTokens())
            .Where(token => token.RawKind == (int)SyntaxKind.IdentifierToken)
            .Select(token => token.ValueText)
            .ToList();

        Assert.DoesNotContain("Greeter", identifierTokens);
        Assert.DoesNotContain("GetMessage", identifierTokens);
        Assert.DoesNotContain("Helper", identifierTokens);
        Assert.DoesNotContain("Build", identifierTokens);
        Assert.DoesNotContain("input", identifierTokens);
        Assert.DoesNotContain("localValue", identifierTokens);
        Assert.DoesNotContain("amount", identifierTokens);
    }

    [Fact]
    public async Task RenameAsync_DoesNotPatchDisabledTextWhenPreservedDeclarationSharesName()
    {
        const string source = """
            using System.Reflection;

            public class Base
            {
                protected object Agent = new();

                public static FieldInfo FindAgent() =>
                    typeof(Base).GetField("Agent", BindingFlags.Instance | BindingFlags.NonPublic)!;
            }

            public class Derived : Base
            {
                public int Active()
                {
                    int Agent = 1;
                    return Agent;
                }

            #if HTTP
                public object Conditional() => Agent;
            #endif
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewritten = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions
            {
                Mode = RenameMode.Sequential,
                SafetyMode = RenameSafetyMode.Balanced,
            });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        var text = await GetAllTextAsync(rewritten);
        Assert.Contains("Conditional() => Agent", text);
    }

    [Fact]
    public async Task RenameAsync_UpdatesNamedArgumentLabelsWithParameters()
    {
        const string source = """
            namespace Demo;

            internal static class Extensions
            {
                internal static int Add(this int value, int amount = 1)
                {
                    return value + amount;
                }
            }

            internal static class Sample
            {
                internal static int Run()
                {
                    return 2.Add(amount: 3);
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewrittenSolution = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions
            {
                Mode = RenameMode.Sequential,
                SafetyMode = RenameSafetyMode.Aggressive
            });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution));
        var text = await GetAllTextAsync(rewrittenSolution);
        Assert.DoesNotContain("value:", text);
        Assert.DoesNotContain("amount:", text);
    }

    [Theory]
    [InlineData(RenameSafetyMode.Balanced)]
    [InlineData(RenameSafetyMode.Aggressive)]
    public async Task RenameAsync_KeepsRecordPositionalMembersConsistent(RenameSafetyMode safetyMode)
    {
        // A positional record parameter also declares a property of the same name.
        // Renaming only the parameter renamed the property declaration while every
        // `.Value`, `{ Value: ... }`, `with { Value = ... }` and bare `Value` use kept
        // the old name (CS1061 / CS0117 / CS0103).
        const string source = """
            namespace Demo;

            internal abstract record Node(string? Origin = null)
            {
                internal abstract int Weight { get; }
            }

            internal sealed record Leaf(int Value, string Label, string? Origin = null) : Node(Origin)
            {
                internal Leaf(int seedValue) : this(seedValue, "auto")
                {
                }

                internal override int Weight => Value;

                internal string Describe() => Label + ":" + Value;
            }

            internal readonly record struct Pair(int Left, int Right)
            {
                internal bool Wider(Pair other) =>
                    Left != other.Left ? Left > other.Left : Right > other.Right;
            }

            internal sealed record Tagged(string Tag)
            {
                internal string Tag { get; } = Tag.Trim();
            }

            internal sealed class Counter(int start)
            {
                internal int Next() => start + 1;
            }

            public static class Program
            {
                public static string Run()
                {
                    var leaf = new Leaf(Value: 3, Label: "leaf");
                    var copy = leaf with { Value = 4 };
                    var (value, label, _) = copy;
                    var matches = copy is { Value: 4, Label: "leaf" };
                    var pair = new Pair(1, 2) { Right = 5 };
                    return leaf.Describe()
                        + "|" + copy.Weight
                        + "|" + value + label
                        + "|" + matches
                        + "|" + pair.Wider(new Pair(1, 4))
                        + "|" + new Leaf(9).Describe()
                        + "|" + new Counter(start: 6).Next()
                        + "|" + new Tagged(" tag ").Tag
                        + "|" + new Tagged(" tag ").Equals(new Tagged("tag"));
                }
            }
            """;

        var original = TestWorkspaceBuilder.CreateProject(source).Solution;
        var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(original, "Demo.Program", "Run");
        Assert.Equal("leaf:3|4|4leaf|True|True|auto:9|7|tag|True", expected);

        var config = new RoX.SymbolFilterConfig();
        config.ExcludeNamespaces.Add("Demo");
        config.ExcludeTypes.Add("Demo.Program");
        config.ExcludeMethods.Add("Demo.Program.Run");

        var rewrittenSolution = await new RoX.RoXRenamer.RoXRenamer(config).RenameAsync(
            original,
            new RenamerOptions
            {
                Mode = RenameMode.Sequential,
                SafetyMode = safetyMode
            });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution));

        // Members that are not tied to a positional parameter are still renamed.
        var text = await GetAllTextAsync(rewrittenSolution);
        Assert.DoesNotContain("Describe", text);
        Assert.DoesNotContain("Wider", text);
        Assert.DoesNotContain("seedValue", text);
        Assert.DoesNotContain("start", text);

        Assert.Equal(
            expected,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(rewrittenSolution, "Demo.Program", "Run"));
    }

    [Fact]
    public async Task RenameAsync_KeepsInferredTupleAndAnonymousMemberNames()
    {
        // `(id, index)` and `new { holder.Count }` take their member names from the
        // identifiers used. Renaming those identifiers silently renamed the members,
        // while `x.id` and `anon.Count` kept the old names (CS1061). The inferred name
        // is now written out, which also keeps anonymous type names stable at run time.
        const string source = """
            using System.Linq;

            namespace Demo;

            internal sealed class Holder
            {
                internal int Count { get; set; }
            }

            public static class Program
            {
                public static string Run()
                {
                    var ids = new[] { "a", "b" };
                    var lookup = ids
                        .Select((id, index) => (id, index))
                        .ToDictionary(x => x.id, x => x.index);

                    var holder = new Holder { Count = 5 };
                    var anonymous = new { holder.Count, ids.Length, first = ids[0] };
                    var pair = (holder.Count, total: 7);
                    (int a, int b) named = (holder.Count, lookup["b"]);

                    int left;
                    int right;
                    (left, right) = (holder.Count, 2);

                    return lookup["b"]
                        + "|" + anonymous.Count + anonymous.Length + anonymous.first
                        + "|" + pair.Count + pair.total
                        + "|" + named.a + named.b
                        + "|" + left + right
                        + "|" + anonymous;
                }
            }
            """;

        var original = TestWorkspaceBuilder.CreateProject(source).Solution;
        var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(original, "Demo.Program", "Run");
        Assert.Equal("1|52a|57|51|52|{ Count = 5, Length = 2, first = a }", expected);

        var config = new RoX.SymbolFilterConfig();
        config.ExcludeNamespaces.Add("Demo");
        config.ExcludeTypes.Add("Demo.Program");
        config.ExcludeMethods.Add("Demo.Program.Run");

        var rewrittenSolution = await new RoX.RoXRenamer.RoXRenamer(config).RenameAsync(
            original,
            new RenamerOptions
            {
                Mode = RenameMode.Sequential,
                SafetyMode = RenameSafetyMode.Aggressive
            });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution));

        // An explicit name that the target type overrides is a warning (CS8123), which
        // would fail warnings-as-errors builds; names are only written where they apply.
        var compilation = (await rewrittenSolution.Projects.Single().GetCompilationAsync())!;
        Assert.DoesNotContain(compilation.GetDiagnostics(), diagnostic => diagnostic.Id == "CS8123");

        var text = await GetAllTextAsync(rewrittenSolution);
        Assert.DoesNotContain("holder", text);
        Assert.DoesNotContain("lookup", text);
        Assert.Contains("id:", text);
        Assert.Contains("index:", text);
        Assert.Contains("Count =", text);

        Assert.Equal(
            expected,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(rewrittenSolution, "Demo.Program", "Run"));
    }

    [Fact]
    public async Task RenameAsync_UpdatesNamedArgumentLabelsAcrossProjects()
    {
        // A named argument in one project must follow a parameter renamed in the
        // project that declares it, for methods, constructors, delegates and indexers
        // alike; otherwise the call no longer binds (CS1739).
        var solution = TestWorkspaceBuilder.CreateSolution(
            new TestWorkspaceBuilder.TestProjectSpec(
                "Library",
                new[]
                {
                    """
                    using System.Runtime.CompilerServices;

                    [assembly: InternalsVisibleTo("Consumer")]

                    namespace Library;

                    internal delegate int Scale(int value, int factor);

                    internal sealed class Block
                    {
                        internal Block(int id, string? terminator)
                        {
                            Id = id;
                            Terminator = terminator;
                        }

                        internal int Id { get; }
                        internal string? Terminator { get; }

                        internal int this[int offset, int scale] => (Id + offset) * scale;
                    }

                    internal static class Paths
                    {
                        internal static string Report(string configured, int solutionIndex, int solutionCount)
                        {
                            return configured + ":" + solutionIndex + "/" + solutionCount;
                        }

                        internal static T Pick<T>(T first, T second, bool useSecond = false)
                        {
                            return useSecond ? second : first;
                        }
                    }
                    """
                }),
            new TestWorkspaceBuilder.TestProjectSpec(
                "Consumer",
                new[]
                {
                    """
                    using Library;

                    namespace Consumer;

                    public static class Program
                    {
                        public static string Run()
                        {
                            var block = new Block(3, terminator: null);
                            Scale scale = (value, factor) => value * factor;
                            return Paths.Report("report", solutionIndex: 0, solutionCount: 1)
                                + "|" + (block.Terminator ?? "none")
                                + "|" + block[scale: 2, offset: 4]
                                + "|" + scale(factor: 5, value: 6)
                                + "|" + Paths.Pick(first: "a", second: "b", useSecond: true);
                        }
                    }
                    """
                },
                new[] { "Library" }));

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(solution));

        var rewrittenSolution = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            solution,
            new RenamerOptions
            {
                Mode = RenameMode.Sequential,
                SafetyMode = RenameSafetyMode.Aggressive
            });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution));

        var text = await GetAllTextAsync(rewrittenSolution);
        foreach (var label in new[]
            {
                "terminator", "solutionIndex", "solutionCount", "offset", "scale:",
                "factor", "useSecond"
            })
        {
            Assert.DoesNotContain(label, text);
        }
    }

    [Fact]
    public async Task RenameAsync_PreservesMethodsAndParametersForUnresolvedNamedCalls()
    {
        const string source = """
            using System.Threading;

            namespace Demo;

            internal static class Extensions
            {
                internal static int ToArrayAsync(this string items,
                    CancellationToken cancellationToken = default)
                {
                    return items.Length;
                }
            }

            internal static class Sample
            {
                internal static int Run(MissingMetadataType items)
                {
                    return items.ToArrayAsync(cancellationToken: default);
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewrittenSolution = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions
            {
                Mode = RenameMode.Sequential,
                SafetyMode = RenameSafetyMode.Aggressive
            });

        var text = await GetAllTextAsync(rewrittenSolution);
        Assert.Equal(2, text.Split("ToArrayAsync").Length - 1);
        Assert.Contains("CancellationToken cancellationToken", text);
        Assert.Contains("cancellationToken:", text);
    }

    [Fact]
    public async Task RenameAsync_UpdatesConstructorsOverridesInterfacesAndAttributes()
    {
        const string source = """
            using System;

            namespace Demo;

            public interface ICommand
            {
                void Execute();
            }

            public class MarkerAttribute : Attribute
            {
                public MarkerAttribute()
                {
                }
            }

            public class BaseRunner
            {
                public virtual string Run()
                {
                    return "base";
                }
            }

            [Marker]
            public class Worker : BaseRunner, ICommand
            {
                public Worker()
                {
                }

                public override string Run()
                {
                    return "worker";
                }

                public void Execute()
                {
                }
            }

            public static class Entry
            {
                public static string Invoke()
                {
                    ICommand command = new Worker();
                    command.Execute();
                    return new Worker().Run();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewrittenSolution = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions { SafetyMode = RenameSafetyMode.Aggressive });

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution);
        Assert.Empty(errors);

        var identifierTokens = (await Task.WhenAll(
                rewrittenSolution.Projects.Single().Documents.Select(document => document.GetSyntaxRootAsync())))
            .Where(root => root != null)
            .SelectMany(root => root!.DescendantTokens())
            .Where(token => token.RawKind == (int)SyntaxKind.IdentifierToken)
            .Select(token => token.ValueText)
            .ToList();

        Assert.DoesNotContain("Worker", identifierTokens);
        Assert.DoesNotContain("Run", identifierTokens);
        Assert.DoesNotContain("Execute", identifierTokens);
        Assert.DoesNotContain("Marker", identifierTokens);
    }

    [Fact]
    public async Task RenameAsync_SupportsSequentialUnicodeAndSeededRandomModes()
    {
        const string source = """
            namespace Demo;

            public class Greeter
            {
                public string Build(int amount)
                {
                    var localValue = new string('a', amount);
                    return localValue;
                }
            }
            """;

        var sequentialProject = TestWorkspaceBuilder.CreateProject(source);
        var sequentialSolution = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            sequentialProject.Solution,
            new RenamerOptions
            {
                Mode = RenameMode.Sequential,
                SafetyMode = RenameSafetyMode.Aggressive
            });

        var sequentialErrors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(sequentialSolution);
        Assert.Empty(sequentialErrors);

        var sequentialText = await GetAllTextAsync(sequentialSolution);
        Assert.Contains("n0", sequentialText);

        var unicodeProject = TestWorkspaceBuilder.CreateProject(source);
        var unicodeSolution = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            unicodeProject.Solution,
            new RenamerOptions
            {
                Mode = RenameMode.Unicode,
                SafetyMode = RenameSafetyMode.Aggressive
            });

        var unicodeErrors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(unicodeSolution);
        Assert.Empty(unicodeErrors);

        var unicodeTokens = (await Task.WhenAll(
                unicodeSolution.Projects.Single().Documents.Select(document => document.GetSyntaxRootAsync())))
            .Where(root => root != null)
            .SelectMany(root => root!.DescendantTokens())
            .Where(token => token.RawKind == (int)SyntaxKind.IdentifierToken)
            .Select(token => token.ValueText)
            .ToList();
        Assert.Contains(unicodeTokens, token => token.Any(ch => ch > 127));

        var seededA = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            TestWorkspaceBuilder.CreateProject(source).Solution,
            new RenamerOptions
            {
                Mode = RenameMode.Random,
                SafetyMode = RenameSafetyMode.Aggressive,
                Seed = "stable"
            });
        var seededB = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            TestWorkspaceBuilder.CreateProject(source).Solution,
            new RenamerOptions
            {
                Mode = RenameMode.Random,
                SafetyMode = RenameSafetyMode.Aggressive,
                Seed = "stable"
            });

        Assert.Equal(await GetAllTextAsync(seededA), await GetAllTextAsync(seededB));

        await Assert.ThrowsAsync<System.InvalidOperationException>(() =>
            new RoX.RoXRenamer.RoXRenamer().RenameAsync(
                TestWorkspaceBuilder.CreateProject(source).Solution,
                new RenamerOptions { Mode = RenameMode.Reversible }));
    }

    [Fact]
    public async Task RenameAsync_ExportsImportsAndValidatesJsonMaps()
    {
        const string source = """
            namespace Demo;

            public static class Worker
            {
                public static int Run(int input)
                {
                    var localValue = input + 1;
                    return localValue;
                }
            }
            """;

        var mapPath = Path.Combine(Path.GetTempPath(), "rox-map-" + System.Guid.NewGuid() + ".json");
        var importedMapPath = Path.Combine(Path.GetTempPath(), "rox-map-" + System.Guid.NewGuid() + ".json");
        var invalidMapPath = Path.Combine(Path.GetTempPath(), "rox-map-" + System.Guid.NewGuid() + ".json");

        try
        {
            await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
                TestWorkspaceBuilder.CreateProject(source).Solution,
                new RenamerOptions
                {
                    Mode = RenameMode.Sequential,
                    SafetyMode = RenameSafetyMode.Aggressive,
                    MapOutPath = mapPath
                });

            using var json = JsonDocument.Parse(File.ReadAllText(mapPath));
            Assert.Equal(1, json.RootElement.GetProperty("version").GetInt32());
            Assert.Equal("RoX", json.RootElement.GetProperty("tool").GetString());
            Assert.True(json.RootElement.GetProperty("entries").GetArrayLength() > 0);

            await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
                TestWorkspaceBuilder.CreateProject(source).Solution,
                new RenamerOptions
                {
                    Mode = RenameMode.Random,
                    SafetyMode = RenameSafetyMode.Aggressive,
                    MapInPath = mapPath,
                    MapOutPath = importedMapPath
                });

            using var originalMap = JsonDocument.Parse(File.ReadAllText(mapPath));
            using var reusedMap = JsonDocument.Parse(File.ReadAllText(importedMapPath));
            var originalEntries = originalMap.RootElement.GetProperty("entries")
                .EnumerateArray()
                .ToDictionary(
                    entry => entry.GetProperty("symbolKey").GetString()!,
                    entry => entry.GetProperty("newName").GetString()!);
            var reusedEntries = reusedMap.RootElement.GetProperty("entries")
                .EnumerateArray()
                .ToDictionary(
                    entry => entry.GetProperty("symbolKey").GetString()!,
                    entry => entry.GetProperty("newName").GetString()!);

            Assert.Equal(originalEntries, reusedEntries);

            File.WriteAllText(invalidMapPath, """
                {
                  "version": 1,
                  "tool": "RoX",
                  "mode": "random",
                  "entries": [
                    { "symbolKey": "a", "kind": "Method", "category": "Method", "originalName": "A", "originalDisplay": "A", "newName": "dup" },
                    { "symbolKey": "b", "kind": "Method", "category": "Method", "originalName": "B", "originalDisplay": "B", "newName": "dup" }
                  ]
                }
                """);

            await Assert.ThrowsAsync<System.InvalidOperationException>(() =>
                new RoX.RoXRenamer.RoXRenamer().RenameAsync(
                    TestWorkspaceBuilder.CreateProject(source).Solution,
                    new RenamerOptions { MapInPath = invalidMapPath }));
        }
        finally
        {
            if (File.Exists(mapPath)) File.Delete(mapPath);
            if (File.Exists(importedMapPath)) File.Delete(importedMapPath);
            if (File.Exists(invalidMapPath)) File.Delete(invalidMapPath);
        }
    }

    private static async Task<string> GetAllTextAsync(Microsoft.CodeAnalysis.Solution solution)
    {
        var texts = await Task.WhenAll(solution.Projects.SelectMany(project => project.Documents)
            .Select(async document => (await document.GetTextAsync()).ToString()));
        return string.Join("\n", texts);
    }
}
