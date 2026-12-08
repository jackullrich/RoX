using System.Linq;
using Xunit;

namespace RoX.Tests;

public sealed class ObfuscationAttributeStripperTests
{
    [Fact]
    public async System.Threading.Tasks.Task StripAsync_RemovesOnlyConsumedBclAttributesAndPreservesTrivia()
    {
        const string source = """
            using System;
            using System.Reflection;
            using BclDirective = System.Reflection.ObfuscationAttribute;

            namespace Demo
            {
                [AttributeUsage(AttributeTargets.All)]
                public sealed class ObfuscationAttribute : Attribute { }

                /* keep-before */ [Obfuscation] // fake stays
                [BclDirective(Exclude = false, Feature = "vm")] // consumed-vm
                [System.Obsolete]
                public class StripVm { }

                [BclDirective(Exclude = false, Feature = "rename", StripAfterObfuscation = false)]
                public class KeepStripFalse { }

                [BclDirective(Exclude = false, Feature = "future")]
                public class KeepUnknown { }

                [BclDirective(Exclude = false, Feature = "default")]
                public class StripDefault { }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var stripped = await ObfuscationAttributeStripper.StripAsync(
            project.Solution,
            new[] { "vm", "rename" });
        var text = (await stripped.Projects.Single().Documents.Single().GetTextAsync()).ToString();

        Assert.Contains("/* keep-before */", text);
        Assert.Contains("// fake stays", text);
        Assert.Contains("[Obfuscation]", text);
        Assert.Contains("[System.Obsolete]", text);
        Assert.Contains("// consumed-vm", text);
        Assert.DoesNotContain("Feature = \"default\"", text);
        Assert.Contains("Feature = \"rename\"", text);
        Assert.Contains("StripAfterObfuscation = false", text);
        Assert.Contains("Feature = \"future\"", text);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(stripped));
    }

    [Fact]
    public async System.Threading.Tasks.Task StripAsync_RemovesRecognizedAssemblyAndMixedListAttributes()
    {
        const string source = """
            using System;
            using System.Reflection;
            [assembly: Obfuscation(Exclude = false, Feature = "all")]

            namespace Demo;

            [Serializable, Obfuscation(Exclude = false, Feature = "vm")]
            public class C { }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var stripped = await ObfuscationAttributeStripper.StripAsync(
            project.Solution,
            new[] { (CliName: "vm", EnabledByDefault: true) });
        var text = (await stripped.Projects.Single().Documents.Single().GetTextAsync()).ToString();

        Assert.DoesNotContain("assembly: Obfuscation", text);
        Assert.Contains("Serializable", text);
        Assert.DoesNotContain("Feature = \"vm\"", text);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(stripped));
    }

    [Fact]
    public async System.Threading.Tasks.Task StripAsync_TupleFeaturesOnlyConsumeFeaturesThatCouldRun()
    {
        const string source = """
            using System.Reflection;

            namespace Demo;

            [Obfuscation(Exclude = false, Feature = null)]
            public class StripNullAsAll { }

            [Obfuscation(Exclude = false, Feature = "default")]
            public class KeepDefault { }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var stripped = await ObfuscationAttributeStripper.StripAsync(
            project.Solution,
            new[] { (CliName: "vm", EnabledByDefault: false) });
        var text = (await stripped.Projects.Single().Documents.Single().GetTextAsync()).ToString();

        Assert.DoesNotContain("Feature = null", text);
        Assert.Contains("Feature = \"default\"", text);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(stripped));
    }
}
