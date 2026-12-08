using System.Linq;
using System.Threading.Tasks;
using RoX.NamespaceFlattening;
using RoX.RoXRenamer;
using RoX.StringEncryption;
using Xunit;
using Renamer = RoX.RoXRenamer.RoXRenamer;

namespace RoX.Tests;

public sealed class PipelineIntegrationTests
{
    [Theory]
    [InlineData(ObfuscationAttributeMode.Honor)]
    [InlineData(ObfuscationAttributeMode.Require)]
    public async Task AttributeAwareModes_SkipGlobalPassesAndOnlyStripExecutedFeatures(
        ObfuscationAttributeMode mode)
    {
        const string source = """
            using System.Reflection;
            [assembly: Obfuscation(Exclude = false, Feature = "global-feature")]

            [Obfuscation(Exclude = false, Feature = "target-feature")]
            public class C { }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var global = new RecordingPass("global-feature", AttributeTargetingSupport.GlobalOnly);
        var target = new RecordingPass("target-feature", AttributeTargetingSupport.Targetable);
        var pipeline = ObfuscationPipeline.Build(new IObfuscationPass[] { global, target });
        var context = new PassContext
        {
            Solution = project.Solution,
            AttributeMode = mode,
        };

        await pipeline.ExecuteAsync(context);

        Assert.Equal(0, global.ExecutionCount);
        Assert.Equal(1, target.ExecutionCount);
        var text = (await context.Solution.Projects.Single().Documents.Single()
            .GetTextAsync()).ToString();
        Assert.Contains("global-feature", text);
        Assert.DoesNotContain("target-feature", text);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(context.Solution));
    }

    [Fact]
    public void DefaultRegistry_RunsCodeGeneratingPassesBeforeLateObfuscators()
    {
        var order = ObfuscationPipeline.CreateDefaultRegistry()
            .Select(pass => pass.CliName)
            .ToList();

        int IndexOf(string name) => order.IndexOf(name);

        var codeGeneratingPasses = new[]
        {
            "vm",
            "pinvoke",
            "delegate-proxy",
            "runtime-arithmetic",
            "encoded-locals",
            "string-encrypt",
            "const-encode",
        };

        var lateObfuscators = new[]
        {
            "opaque-pred",
            "control-flow",
            "ns-flatten",
            "rename",
        };

        foreach (var generated in codeGeneratingPasses)
        {
            foreach (var late in lateObfuscators)
                Assert.True(IndexOf(generated) < IndexOf(late), $"{generated} should run before {late}");
        }

        Assert.True(IndexOf("string-encrypt") < IndexOf("const-encode"));
    }

    [Fact]
    public async Task RenameAndStringEncrypt_MultiProjectSolution_StillCompiles()
    {
        const string librarySource = """
            namespace Support;

            public static class MessageFactory
            {
                public static string BuildMessage(string name)
                {
                    var local = "Hello, " + name;
                    return $"{local}!";
                }
            }
            """;

        const string appSource = """
            using Support;

            namespace Consumer;

            public static class Runner
            {
                public static string Execute(string user = "fallback")
                {
                    return MessageFactory.BuildMessage(user);
                }
            }
            """;

        var solution = TestWorkspaceBuilder.CreateSolution(
            new TestWorkspaceBuilder.TestProjectSpec(
                "Support",
                new[] { librarySource }),
            new TestWorkspaceBuilder.TestProjectSpec(
                "Consumer",
                new[] { appSource },
                new[] { "Support" }));

        solution = await new Renamer().RenameAsync(
            solution,
            new RenamerOptions { SafetyMode = RenameSafetyMode.Aggressive });
        solution = await new StringEncryptor().EncryptAsync(solution);

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(solution);
        Assert.Empty(errors);

        var supportProject = solution.Projects.Single(project => project.Name == "Support");
        var consumerProject = solution.Projects.Single(project => project.Name == "Consumer");
        Assert.Equal(2, supportProject.Documents.Count());
        Assert.Single(consumerProject.Documents);

        var allText = string.Join(
            "\n",
            await Task.WhenAll(solution.Projects.SelectMany(project => project.Documents)
                .Select(async document => (await document.GetTextAsync()).ToString())));

        Assert.DoesNotContain("Hello, ", allText);
        Assert.Contains("\"fallback\"", allText);
    }

    [Fact]
    public async Task NamespaceFlattenAndRename_RewritesGlobalAliasGeneratedTypeReferences()
    {
        const string modelSource = """
            namespace Asn1;

            public sealed class AsnElt
            {
                public int Value { get; set; }

                public static AsnElt Make()
                {
                    return new AsnElt { Value = 7 };
                }
            }
            """;

        const string generatedHelperSource = """
            internal static class ProxyHost
            {
                public static global::Asn1.AsnElt Build()
                {
                    return global::Asn1.AsnElt.Make();
                }

                public static int Read(global::System.Collections.Generic.List<global::Asn1.AsnElt> items)
                {
                    return items[0].Value;
                }

                public static global::System.Collections.Generic.List<global::Asn1.AsnElt>.Enumerator GetListEnumerator(global::System.Collections.Generic.List<global::Asn1.AsnElt> items)
                {
                    return items.GetEnumerator();
                }

                public static global::System.Collections.Generic.SortedDictionary<global::System.Byte[], global::Asn1.AsnElt>.ValueCollection.Enumerator GetDictionaryEnumerator(global::System.Collections.Generic.SortedDictionary<global::System.Byte[], global::Asn1.AsnElt>.ValueCollection items)
                {
                    return items.GetEnumerator();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(modelSource, generatedHelperSource);
        var solution = await new NamespaceFlattenPass().FlattenAsync(project.Solution);
        solution = await new Renamer().RenameAsync(
            solution,
            new RenamerOptions { SafetyMode = RenameSafetyMode.Aggressive });

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(solution);
        Assert.Empty(errors);

        var allText = string.Join(
            "\n",
            await Task.WhenAll(solution.Projects.Single().Documents
                .Select(async document => (await document.GetTextAsync()).ToString())));

        Assert.DoesNotContain(".Asn1.", allText);
    }

    [Fact]
    public async Task NamespaceFlattenAndRename_RewritesRelativeProjectNamespaceTypeReferences()
    {
        const string ndrSource = """
            namespace Rubeus.Ndr;

            public sealed class _GROUP_MEMBERSHIP
            {
                public int Value { get; set; }
            }
            """;

        const string ndrMarshalSource = """
            namespace Rubeus.Ndr.Marshal;

            public sealed class NdrBuffer
            {
            }
            """;

        const string forgeSource = """
            using System;
            using System.Runtime.InteropServices;

            namespace Rubeus;

            public sealed class ForgeTickets
            {
                public sealed class Interop
                {
                    public enum TicketFlags
                    {
                        Forwardable = 1
                    }
                }

                public static object Make()
                {
                    var item = new Ndr._GROUP_MEMBERSHIP();
                    item.Value = 7;
                    return item;
                }

                public static Interop.TicketFlags Flags()
                {
                    return Interop.TicketFlags.Forwardable;
                }

                public static int MarshalSize()
                {
                    return Marshal.SizeOf(typeof(int));
                }

                public static int Bounds(int left, int right)
                {
                    return Math.Max(left, Math.Min(right, 10));
                }

                public static object Buffer()
                {
                    return new Ndr.Marshal.NdrBuffer();
                }

                public static global::System.Collections.Generic.List<Ndr._GROUP_MEMBERSHIP>.Enumerator Enumerate(global::System.Collections.Generic.List<Ndr._GROUP_MEMBERSHIP> items)
                {
                    return items.GetEnumerator();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(ndrSource, ndrMarshalSource, forgeSource);
        var solution = await new NamespaceFlattenPass().FlattenAsync(project.Solution);
        solution = await new Renamer().RenameAsync(
            solution,
            new RenamerOptions { SafetyMode = RenameSafetyMode.Aggressive });

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(solution);
        Assert.Empty(errors);

        var allText = string.Join(
            "\n",
            await Task.WhenAll(solution.Projects.Single().Documents
                .Select(async document => (await document.GetTextAsync()).ToString())));

        Assert.DoesNotContain("Ndr.", allText);
    }

    private sealed class RecordingPass : IObfuscationPass
    {
        public RecordingPass(string cliName, AttributeTargetingSupport targeting)
        {
            CliName = cliName;
            AttributeTargeting = targeting;
        }

        public string Name => CliName;
        public string CliName { get; }
        public string Description => "Test pass";
        public bool EnabledByDefault => true;
        public AttributeTargetingSupport AttributeTargeting { get; }
        public int ExecutionCount { get; private set; }

        public Task<Microsoft.CodeAnalysis.Solution> ExecuteAsync(PassContext context)
        {
            ExecutionCount++;
            return Task.FromResult(context.Solution);
        }
    }
}
