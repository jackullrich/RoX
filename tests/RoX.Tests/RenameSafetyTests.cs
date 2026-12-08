using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.RoXRenamer;
using RoX.StringEncryption;
using Xunit;

namespace RoX.Tests;

public sealed class RenameSafetyTests
{
    private const string SeatbeltStyleEnumSource = """
        using System;

        namespace Demo;

        internal enum CommandGroup
        {
            All,
            Remote,
            User
        }

        internal static class SeatbeltCli
        {
            public static string Main()
            {
                var all = (CommandGroup)Enum.Parse(typeof(CommandGroup), "All", true);
                var remote = (CommandGroup)Enum.Parse(typeof(CommandGroup), "remote", true);

                if (all != CommandGroup.All || remote != CommandGroup.Remote)
                    return "parse-failed";

                return string.Join(",", Enum.GetNames(typeof(CommandGroup)));
            }
        }
        """;

    [Fact]
    public async Task AnalyzeAsync_DefaultBalancedMode_PreservesSeatbeltStyleEnumNames()
    {
        var project = TestWorkspaceBuilder.CreateProject(SeatbeltStyleEnumSource);
        var analysis = await ReflectionContractAnalyzer.AnalyzeAsync(project.Solution);
        var commandGroup = await GetRequiredTypeAsync(project, "Demo.CommandGroup");

        Assert.Equal(RenameSafetyMode.Balanced, analysis.Mode);
        foreach (var memberName in new[] { "All", "Remote", "User" })
        {
            var member = GetRequiredMember<IFieldSymbol>(commandGroup, memberName);
            Assert.True(analysis.ShouldPreserve(member));
            Assert.NotEmpty(analysis.GetReasons(member));
        }
    }

    [Fact]
    public async Task AnalyzeAsync_AggressiveMode_DoesNotPreserveEnumNames()
    {
        var project = TestWorkspaceBuilder.CreateProject(SeatbeltStyleEnumSource);
        var analysis = await ReflectionContractAnalyzer.AnalyzeAsync(
            project.Solution,
            RenameSafetyMode.Aggressive);
        var commandGroup = await GetRequiredTypeAsync(project, "Demo.CommandGroup");

        Assert.Equal(RenameSafetyMode.Aggressive, analysis.Mode);
        foreach (var memberName in new[] { "All", "Remote", "User" })
        {
            var member = GetRequiredMember<IFieldSymbol>(commandGroup, memberName);
            Assert.False(analysis.ShouldPreserve(member));
            Assert.Empty(analysis.GetReasons(member));
        }
    }

    [Fact]
    public async Task RenameAsync_BalancedMode_PreservesSeatbeltStyleEnumRuntimeContract()
    {
        var project = TestWorkspaceBuilder.CreateProject(SeatbeltStyleEnumSource);
        var rewritten = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions
            {
                Mode = RenameMode.Sequential,
                SafetyMode = RenameSafetyMode.Balanced
            });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        Assert.Equal(
            new[] { "All", "Remote", "User" },
            await GetEnumMemberNamesAsync(rewritten));
        Assert.Equal("All,Remote,User", await CompileAndInvokeMainAsync(rewritten));
    }

    [Fact]
    public async Task RenameAsync_AggressiveMode_RenamesEnumMembers()
    {
        var project = TestWorkspaceBuilder.CreateProject(SeatbeltStyleEnumSource);
        var rewritten = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions
            {
                Mode = RenameMode.Sequential,
                SafetyMode = RenameSafetyMode.Aggressive
            });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        var memberNames = await GetEnumMemberNamesAsync(rewritten);
        Assert.Equal(3, memberNames.Length);
        Assert.DoesNotContain("All", memberNames);
        Assert.DoesNotContain("Remote", memberNames);
        Assert.DoesNotContain("User", memberNames);
    }

    [Fact]
    public async Task Pipeline_AnalyzesContractsBeforeStringEncryption_AndWritesAuditReport()
    {
        const string source = """
            using System.Reflection;

            namespace Demo;

            internal sealed class Target
            {
                private int Hidden() => 7;
            }

            public static class Consumer
            {
                public static int Execute()
                {
                    var method = typeof(Target).GetMethod(
                        "Hidden",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    return (int)method!.Invoke(new Target(), null)!;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var reportPath = Path.Combine(
            Path.GetTempPath(),
            "rox-rename-safety-" + Guid.NewGuid() + ".json");

        try
        {
            var pipeline = ObfuscationPipeline.Build(new IObfuscationPass[]
            {
                new StringEncryptionPass(),
                new RenamerPass()
            });
            var context = new PassContext { Solution = project.Solution };
            context.SetOptions(new RenamerOptions
            {
                Mode = RenameMode.Sequential,
                SafetyMode = RenameSafetyMode.Balanced,
                SafetyReportPath = reportPath
            });

            await pipeline.ExecuteAsync(context);

            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(context.Solution));
            Assert.Equal(
                7,
                await TestWorkspaceBuilder.CompileAndInvokeAsync(
                    context.Solution,
                    "Demo.Consumer",
                    "Execute"));

            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath));
            Assert.Equal("balanced", report.RootElement.GetProperty("mode").GetString());
            Assert.Contains(
                report.RootElement.GetProperty("preservedSymbols").EnumerateArray(),
                entry => entry.GetProperty("reasons").EnumerateArray().Any(
                    reason => reason.GetProperty("kind").GetString() == "ReflectionMemberName"));
        }
        finally
        {
            if (File.Exists(reportPath))
                File.Delete(reportPath);
        }
    }

    [Fact]
    public async Task AnalyzeAsync_BalancedMode_PreservesConstantGetMethodAndGetPropertyTargets()
    {
        const string source = """
            using System.Reflection;

            namespace Demo;

            internal sealed class Target
            {
                private void Run() { }
                private int Value { get; set; }
                private int Hidden { get; set; }
            }

            internal static class Consumer
            {
                internal static void Inspect()
                {
                    _ = typeof(Target).GetMethod(
                        "Run",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    _ = typeof(Target).GetProperty(
                        "Value",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var analysis = await ReflectionContractAnalyzer.AnalyzeAsync(
            project.Solution,
            RenameSafetyMode.Balanced);
        var target = await GetRequiredTypeAsync(project, "Demo.Target");
        var run = GetRequiredMember<IMethodSymbol>(target, "Run");
        var value = GetRequiredMember<IPropertySymbol>(target, "Value");
        var hidden = GetRequiredMember<IPropertySymbol>(target, "Hidden");

        Assert.True(analysis.ShouldPreserve(run));
        Assert.True(analysis.ShouldPreserve(value));
        Assert.NotEmpty(analysis.GetReasons(run));
        Assert.NotEmpty(analysis.GetReasons(value));
        Assert.False(analysis.ShouldPreserve(hidden));
    }

    [Fact]
    public async Task AnalyzeAsync_BalancedMode_DistinguishesIdentityAndStringActivatorOverloads()
    {
        const string source = """
            using System;

            namespace Demo;

            internal sealed class ShapeOnly
            {
            }

            internal sealed class NamedTarget
            {
            }

            internal static class Factory
            {
                internal static void Create()
                {
                    _ = Activator.CreateInstance(typeof(ShapeOnly));
                    _ = Activator.CreateInstance("RoX.TestProject", "Demo.NamedTarget");
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var analysis = await ReflectionContractAnalyzer.AnalyzeAsync(
            project.Solution,
            RenameSafetyMode.Balanced);
        var shapeOnly = await GetRequiredTypeAsync(project, "Demo.ShapeOnly");
        var namedTarget = await GetRequiredTypeAsync(project, "Demo.NamedTarget");
        var compilation = await GetRequiredCompilationAsync(project);
        var demoNamespace = compilation.Assembly.GlobalNamespace
            .GetNamespaceMembers()
            .Single(symbol => symbol.Name == "Demo");

        Assert.False(analysis.ShouldPreserve(shapeOnly));
        Assert.True(analysis.ShouldPreserve(namedTarget));
        Assert.True(analysis.ShouldPreserve(demoNamespace));
    }

    [Fact]
    public async Task AnalyzeAsync_DynamicMemberName_ReportsDiagnosticAndStrictModePreservesCandidates()
    {
        const string source = """
            using System.Reflection;

            namespace Demo;

            internal sealed class Target
            {
                private void First() { }
                private void Second() { }
            }

            internal static class Lookup
            {
                internal static MethodInfo? Resolve(string name) =>
                    typeof(Target).GetMethod(
                        name,
                        BindingFlags.Instance | BindingFlags.NonPublic);
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var balanced = await ReflectionContractAnalyzer.AnalyzeAsync(
            project.Solution,
            RenameSafetyMode.Balanced);
        var strict = await ReflectionContractAnalyzer.AnalyzeAsync(
            project.Solution,
            RenameSafetyMode.Strict);
        var target = await GetRequiredTypeAsync(project, "Demo.Target");
        var first = GetRequiredMember<IMethodSymbol>(target, "First");
        var second = GetRequiredMember<IMethodSymbol>(target, "Second");

        Assert.Contains(
            balanced.Diagnostics,
            diagnostic => diagnostic.Message.Contains("GetMethod", StringComparison.Ordinal));
        Assert.Contains(
            strict.Diagnostics,
            diagnostic => diagnostic.Message.Contains("GetMethod", StringComparison.Ordinal));

        Assert.False(balanced.ShouldPreserve(first));
        Assert.False(balanced.ShouldPreserve(second));
        Assert.True(strict.ShouldPreserve(first));
        Assert.True(strict.ShouldPreserve(second));
    }

    [Fact]
    public async Task AnalyzeAsync_CompatibilityModes_PreserveExternallyVisibleApiSurface()
    {
        const string source = """
            namespace Demo;

            public class Contract
            {
                public int Value { get; set; }
                protected void Extend() { }
                internal void InternalOnly() { }
                private void Secret() { }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var balanced = await ReflectionContractAnalyzer.AnalyzeAsync(
            project.Solution,
            RenameSafetyMode.Balanced);
        var strict = await ReflectionContractAnalyzer.AnalyzeAsync(
            project.Solution,
            RenameSafetyMode.Strict);
        var aggressive = await ReflectionContractAnalyzer.AnalyzeAsync(
            project.Solution,
            RenameSafetyMode.Aggressive);
        var contract = await GetRequiredTypeAsync(project, "Demo.Contract");
        var value = GetRequiredMember<IPropertySymbol>(contract, "Value");
        var extend = GetRequiredMember<IMethodSymbol>(contract, "Extend");
        var internalOnly = GetRequiredMember<IMethodSymbol>(contract, "InternalOnly");
        var secret = GetRequiredMember<IMethodSymbol>(contract, "Secret");

        foreach (var compatible in new[] { balanced, strict })
        {
            Assert.True(compatible.ShouldPreserve(contract));
            Assert.True(compatible.ShouldPreserve(value));
            Assert.True(compatible.ShouldPreserve(extend));
            Assert.False(compatible.ShouldPreserve(internalOnly));
            Assert.False(compatible.ShouldPreserve(secret));
        }

        Assert.False(aggressive.ShouldPreserve(contract));
        Assert.False(aggressive.ShouldPreserve(value));
        Assert.False(aggressive.ShouldPreserve(extend));
    }

    [Fact]
    public async Task AnalyzeAsync_BalancedMode_PreservesImplicitSerializationNamesOnly()
    {
        const string source = """
            using System.Text.Json;
            using System.Text.Json.Serialization;

            namespace Demo;

            internal sealed class Payload
            {
                public string ImplicitName { get; set; } = "implicit";

                [JsonPropertyName("wire_name")]
                public string ExplicitName { get; set; } = "explicit";

                [JsonIgnore]
                public string IgnoredName { get; set; } = "ignored";
            }

            internal static class JsonSink
            {
                internal static string Write() =>
                    JsonSerializer.Serialize(new Payload());
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var analysis = await ReflectionContractAnalyzer.AnalyzeAsync(
            project.Solution,
            RenameSafetyMode.Balanced);
        var payload = await GetRequiredTypeAsync(project, "Demo.Payload");
        var implicitName = GetRequiredMember<IPropertySymbol>(payload, "ImplicitName");
        var explicitName = GetRequiredMember<IPropertySymbol>(payload, "ExplicitName");
        var ignoredName = GetRequiredMember<IPropertySymbol>(payload, "IgnoredName");

        Assert.True(analysis.ShouldPreserve(implicitName));
        Assert.False(analysis.ShouldPreserve(explicitName));
        Assert.False(analysis.ShouldPreserve(ignoredName));
    }

    private static async Task<Compilation> GetRequiredCompilationAsync(Project project)
        => await project.GetCompilationAsync()
            ?? throw new InvalidOperationException("Failed to create compilation.");

    private static async Task<INamedTypeSymbol> GetRequiredTypeAsync(
        Project project,
        string metadataName)
    {
        var compilation = await GetRequiredCompilationAsync(project);
        return compilation.GetTypeByMetadataName(metadataName)
            ?? throw new InvalidOperationException($"Type '{metadataName}' was not found.");
    }

    private static TSymbol GetRequiredMember<TSymbol>(
        INamedTypeSymbol containingType,
        string name)
        where TSymbol : class, ISymbol
        => containingType.GetMembers(name).OfType<TSymbol>().Single();

    private static async Task<string[]> GetEnumMemberNamesAsync(Solution solution)
    {
        var roots = await Task.WhenAll(
            solution.Projects
                .SelectMany(project => project.Documents)
                .Select(document => document.GetSyntaxRootAsync()));

        return roots
            .Where(root => root != null)
            .SelectMany(root => root!.DescendantNodes().OfType<EnumMemberDeclarationSyntax>())
            .Select(member => member.Identifier.ValueText)
            .ToArray();
    }

    private static async Task<object?> CompileAndInvokeMainAsync(Solution solution)
    {
        var project = solution.Projects.Single();
        var compilation = await project.GetCompilationAsync()
            ?? throw new InvalidOperationException("Failed to create compilation.");
        compilation = compilation.WithAssemblyName("RoXRenameSafety_" + Guid.NewGuid().ToString("N"));

        using var peStream = new MemoryStream();
        var emitResult = compilation.Emit(peStream);
        if (!emitResult.Success)
        {
            var errors = string.Join(
                "\n",
                emitResult.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
            throw new InvalidOperationException($"Emit failed:\n{errors}");
        }

        var assembly = Assembly.Load(peStream.ToArray());
        var main = assembly.GetTypes()
            .SelectMany(type => type.GetMethods(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            .Single(method => method.Name == "Main" && method.GetParameters().Length == 0);

        return main.Invoke(null, null);
    }
}
