using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.NamespaceFlattening;
using RoX.RoXRenamer;
using Xunit;

namespace RoX.Tests;

public sealed class RenameSafetyRobustnessTests
{
    [Fact]
    public async Task RenameAsync_BalancedMode_PreservesProtectedOverrideRenameFamilyDriver()
    {
        const string source = """
            using System.Reflection;

            namespace Demo;

            internal class BaseTarget
            {
                protected virtual int Hidden() => 1;
            }

            internal sealed class DerivedTarget : BaseTarget
            {
                protected override int Hidden() => 7;

                internal int InvokeHidden()
                {
                    var method = typeof(DerivedTarget).GetMethod(
                        "Hidden",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    return (int)method!.Invoke(this, null)!;
                }
            }

            internal static class Entry
            {
                public static int Main() => new DerivedTarget().InvokeHidden();
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewritten = await RenameBalancedSequentialAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        Assert.Equal(7, await CompileAndInvokeMainAsync(rewritten));

        var methodNames = await GetMethodDeclarationNamesAsync(rewritten);
        Assert.Equal(2, methodNames.Count(name => name == "Hidden"));
    }

    [Fact]
    public async Task RenameAsync_BalancedMode_PreservesCrossProjectPrivateGetMethodTarget()
    {
        var solution = TestWorkspaceBuilder.CreateSolution(
            new TestWorkspaceBuilder.TestProjectSpec(
                "Contracts",
                new[]
                {
                    """
                    namespace Contracts;

                    public sealed class ReflectTarget
                    {
                        private int Hidden() => 11;
                    }
                    """
                }),
            new TestWorkspaceBuilder.TestProjectSpec(
                "Consumer",
                new[]
                {
                    """
                    using System.Reflection;
                    using Contracts;

                    namespace Consumer;

                    internal static class Lookup
                    {
                        internal static MethodInfo? Find() =>
                            typeof(ReflectTarget).GetMethod(
                                "Hidden",
                                BindingFlags.Instance | BindingFlags.NonPublic);
                    }
                    """
                },
                new[] { "Contracts" }));

        var analysis = await ReflectionContractAnalyzer.AnalyzeAsync(
            solution,
            RenameSafetyMode.Balanced);
        var contracts = solution.Projects.Single(project => project.Name == "Contracts");
        var target = await GetRequiredTypeAsync(contracts, "Contracts.ReflectTarget");
        var hidden = GetRequiredMember<IMethodSymbol>(target, "Hidden");

        Assert.True(analysis.ShouldPreserve(hidden));

        var rewritten = await RenameBalancedSequentialAsync(solution);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));

        var contractMethods = await GetMethodDeclarationNamesAsync(
            rewritten.Projects.Single(project => project.Name == "Contracts"));
        Assert.Contains("Hidden", contractMethods);
    }

    [Fact]
    public async Task RenameAsync_BalancedMode_PreservesPropertyNamedByGetterMetadataName()
    {
        const string source = """
            using System.Reflection;

            namespace Demo;

            internal sealed class Target
            {
                private int Value { get; } = 37;

                internal int Read()
                {
                    var getter = typeof(Target).GetMethod(
                        "get_Value",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    return (int)getter!.Invoke(this, null)!;
                }
            }

            internal static class Entry
            {
                public static int Main() => new Target().Read();
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var analysis = await ReflectionContractAnalyzer.AnalyzeAsync(
            project.Solution,
            RenameSafetyMode.Balanced);
        var target = await GetRequiredTypeAsync(project, "Demo.Target");
        var value = GetRequiredMember<IPropertySymbol>(target, "Value");

        Assert.True(analysis.ShouldPreserve(value));

        var rewritten = await RenameBalancedSequentialAsync(project.Solution);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        Assert.Equal(37, await CompileAndInvokeMainAsync(rewritten));
    }

    [Fact]
    public async Task RenameAsync_BalancedSequentialMode_DoesNotCollideWithPreservedN0()
    {
        const string source = """
            using System.Reflection;

            namespace Demo;

            internal sealed class CollisionTarget
            {
                private int n0() => 40;
                private int Other() => 2;

                internal int Execute()
                {
                    var preserved = typeof(CollisionTarget).GetMethod(
                        "n0",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    return (int)preserved!.Invoke(this, null)! + Other();
                }
            }

            internal static class Entry
            {
                public static int Main() => new CollisionTarget().Execute();
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewritten = await RenameBalancedSequentialAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        Assert.Equal(42, await CompileAndInvokeMainAsync(rewritten));

        var methodNames = await GetMethodDeclarationNamesAsync(rewritten);
        Assert.Equal(1, methodNames.Count(name => name == "n0"));
        Assert.DoesNotContain("Other", methodNames);
    }

    [Fact]
    public async Task RenameAsync_BalancedMode_PreservesTypeAndNamespaceObservedByNameAndFullName()
    {
        const string source = """
            namespace Demo.Inner;

            internal sealed class RuntimeNamed
            {
            }

            internal static class Entry
            {
                public static string Main() =>
                    typeof(RuntimeNamed).Name + "|" + typeof(RuntimeNamed).FullName;
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var analysis = await ReflectionContractAnalyzer.AnalyzeAsync(
            project.Solution,
            RenameSafetyMode.Balanced);
        var runtimeNamed = await GetRequiredTypeAsync(project, "Demo.Inner.RuntimeNamed");

        Assert.True(analysis.ShouldPreserve(runtimeNamed));
        Assert.True(analysis.ShouldPreserve(runtimeNamed.ContainingNamespace));

        var rewritten = await RenameBalancedSequentialAsync(project.Solution);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        Assert.Equal(
            "RuntimeNamed|Demo.Inner.RuntimeNamed",
            await CompileAndInvokeMainAsync(rewritten));
    }

    [Fact]
    public async Task AnalyzeAsync_BalancedMode_KeepsSerializerIgnoreAttributesFamilySpecific()
    {
        const string source = """
            using System.IO;
            using System.Text.Json;
            using System.Text.Json.Serialization;
            using System.Xml.Serialization;

            namespace Demo;

            internal sealed class Payload
            {
                [JsonIgnore]
                public string VisibleToXml { get; set; } = "xml";

                [XmlIgnore]
                public string VisibleToJson { get; set; } = "json";

                [JsonIgnore, XmlIgnore]
                public string IgnoredByBoth { get; set; } = "ignored";
            }

            internal static class Sink
            {
                internal static void Write()
                {
                    _ = JsonSerializer.Serialize(new Payload());
                    new XmlSerializer(typeof(Payload)).Serialize(Stream.Null, new Payload());
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var analysis = await ReflectionContractAnalyzer.AnalyzeAsync(
            project.Solution,
            RenameSafetyMode.Balanced);
        var payload = await GetRequiredTypeAsync(project, "Demo.Payload");
        var visibleToXml = GetRequiredMember<IPropertySymbol>(payload, "VisibleToXml");
        var visibleToJson = GetRequiredMember<IPropertySymbol>(payload, "VisibleToJson");
        var ignoredByBoth = GetRequiredMember<IPropertySymbol>(payload, "IgnoredByBoth");

        Assert.True(analysis.ShouldPreserve(visibleToXml));
        Assert.True(analysis.ShouldPreserve(visibleToJson));
        Assert.False(analysis.ShouldPreserve(ignoredByBoth));
    }

    [Fact]
    public async Task RenameAsync_BalancedMode_PreservesInternalDtoConstructorParameterContract()
    {
        const string source = """
            using System.Text.Json;
            using System.Text.Json.Serialization;

            namespace Demo;

            internal sealed class Payload
            {
                public string Value { get; }

                [JsonConstructor]
                public Payload(string value)
                {
                    Value = value;
                }
            }

            internal static class Entry
            {
                public static string Main() =>
                    JsonSerializer.Deserialize<Payload>("{\"Value\":\"ok\"}")!.Value;
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var analysis = await ReflectionContractAnalyzer.AnalyzeAsync(
            project.Solution,
            RenameSafetyMode.Balanced);
        var payload = await GetRequiredTypeAsync(project, "Demo.Payload");
        var constructor = payload.InstanceConstructors.Single(
            candidate => candidate.Parameters.Length == 1);

        Assert.True(analysis.ShouldPreserve(constructor.Parameters[0]));

        var rewritten = await RenameBalancedSequentialAsync(project.Solution);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        Assert.Equal("ok", await CompileAndInvokeMainAsync(rewritten));
    }

    [Fact]
    public async Task Pipeline_BalancedMode_SkipsNamespaceFlatteningWhenNamesAreProtected()
    {
        const string source = """
            namespace Demo.Kept;

            public sealed class Contract
            {
                public int Value { get; set; }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var pipeline = ObfuscationPipeline.Build(
            new IObfuscationPass[]
            {
                new NamespaceFlattenObfuscationPass(),
                new RenamerPass()
            },
            enableOnly: new[] { "ns-flatten", "rename" });
        var context = new PassContext { Solution = project.Solution };
        context.SetOptions(new RenamerOptions
        {
            Mode = RenameMode.Sequential,
            SafetyMode = RenameSafetyMode.Balanced
        });

        await pipeline.ExecuteAsync(context);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(context.Solution));
        var text = string.Join(
            "\n",
            await Task.WhenAll(context.Solution.Projects.Single().Documents
                .Select(async document => (await document.GetTextAsync()).ToString())));
        Assert.Contains("namespace Demo.Kept", text);
    }

    [Fact]
    public async Task AnalyzeAsync_BalancedMode_HandlesRuntimeReflectionAndAssemblyTypeEnumeration()
    {
        const string source = """
            using System;
            using System.Reflection;

            namespace Demo;

            internal sealed class Target
            {
                private void Hidden() { }
            }

            internal static class Lookup
            {
                internal static void Inspect()
                {
                    _ = typeof(Target).GetRuntimeMethod("Hidden", Type.EmptyTypes);
                    _ = Assembly.GetExecutingAssembly().GetTypes();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var analysis = await ReflectionContractAnalyzer.AnalyzeAsync(
            project.Solution,
            RenameSafetyMode.Balanced);
        var target = await GetRequiredTypeAsync(project, "Demo.Target");
        var hidden = GetRequiredMember<IMethodSymbol>(target, "Hidden");

        Assert.True(analysis.ShouldPreserve(hidden));
        Assert.True(analysis.ShouldPreserve(target));
        Assert.True(analysis.ShouldPreserve(target.ContainingNamespace));
    }

    [Fact]
    public async Task AnalyzeAsync_BalancedMode_PreservesNameofAliasesAndInferredProjectionNames()
    {
        const string source = """
            using System.Text.Json;
            using System.Text.Json.Serialization;

            namespace Demo;

            internal sealed class Payload
            {
                [JsonIgnore]
                public string AliasSource { get; set; } = "alias";

                [JsonPropertyName(nameof(AliasSource))]
                public string ExplicitAlias { get; set; } = "explicit";

                [JsonIgnore]
                public string Projected { get; set; } = "projected";
            }

            internal static class Sink
            {
                internal static string Write(Payload payload) =>
                    JsonSerializer.Serialize(new { payload.Projected });
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var analysis = await ReflectionContractAnalyzer.AnalyzeAsync(
            project.Solution,
            RenameSafetyMode.Balanced);
        var payload = await GetRequiredTypeAsync(project, "Demo.Payload");

        Assert.True(analysis.ShouldPreserve(
            GetRequiredMember<IPropertySymbol>(payload, "AliasSource")));
        Assert.True(analysis.ShouldPreserve(
            GetRequiredMember<IPropertySymbol>(payload, "Projected")));
        Assert.False(analysis.ShouldPreserve(
            GetRequiredMember<IPropertySymbol>(payload, "ExplicitAlias")));
    }

    [Theory]
    [InlineData("return assembly.GetTypes().Where(t => typeof(Payload).IsAssignableFrom(t)).ToArray();")]
    [InlineData("""
        var selected = new List<Type>();
        foreach (var type in assembly.GetTypes())
        {
            if (!type.IsSubclassOf(typeof(Payload)) || type.IsAbstract)
                continue;
            selected.Add(type);
        }
        return selected.ToArray();
        """)]
    public async Task RenameAsync_AssemblyEnumeration_PreservesOnlyTheFilteredTypeFamily(string discover)
    {
        var project = TestWorkspaceBuilder.CreateProject($$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Reflection;

            namespace Demo;

            internal abstract class Payload { }
            internal sealed class Example : Payload { }
            internal sealed class Helper { }

            internal static class Entry
            {
                public static Type[] Main()
                {
                    var assembly = Assembly.GetExecutingAssembly();
                    {{discover}}
                }
            }
            """);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(project.Solution));

        var rewritten = await RenameBalancedSequentialAsync(project.Solution);
        var after = (Type[])(await CompileAndInvokeMainAsync(rewritten))!;
        var before = (Type[])(await CompileAndInvokeMainAsync(project.Solution))!;
        Assert.Contains(after, type => type.FullName == "Demo.Example");
        Assert.Equal(before.Select(type => type.FullName).Order(), after.Select(type => type.FullName).Order());

        var compilation = await rewritten.Projects.Single().GetCompilationAsync();
        Assert.Null(compilation!.GetTypeByMetadataName("Demo.Helper"));
    }

    [Theory]
    [InlineData("return assembly.GetTypes();")]
    [InlineData("return assembly.GetTypes().Where(t => typeof(object).IsAssignableFrom(t)).ToArray();")]
    [InlineData("return assembly.GetTypes().Where(t => Accept(t) && typeof(Payload).IsAssignableFrom(t)).ToArray();")]
    [InlineData("return supplied.GetTypes().Where(t => typeof(Payload).IsAssignableFrom(t)).ToArray();")]
    [InlineData("""
        assembly = supplied;
        return assembly.GetTypes().Where(t => typeof(Payload).IsAssignableFrom(t)).ToArray();
        """)]
    [InlineData("""
        foreach (var type in assembly.GetTypes())
        {
            if (!Accept(type) || !type.IsSubclassOf(typeof(Payload)))
                continue;
            return new[] { type };
        }
        return Type.EmptyTypes;
        """)]
    public async Task AnalyzeAsync_AssemblyEnumeration_PreservesUnprovedCandidates(string discover)
    {
        var project = TestWorkspaceBuilder.CreateProject($$"""
            using System;
            using System.Linq;
            using System.Reflection;

            internal class Payload { }
            internal sealed class Helper { }
            internal interface Contract { }

            internal static class Entry
            {
                private static bool Accept(Type candidate) => candidate.Name.Length != 0;

                internal static Type[] Discover(Assembly supplied)
                {
                    var assembly = Assembly.GetExecutingAssembly();
                    {{discover}}
                }
            }
            """);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(project.Solution));

        var analysis = await ReflectionContractAnalyzer.AnalyzeAsync(project.Solution);
        foreach (var name in new[] { "Helper", "Contract" })
        {
            var candidate = await GetRequiredTypeAsync(project, name);
            Assert.Contains(analysis.GetReasons(candidate), reason =>
                reason.Kind == RenameSafetyReasonKind.ReflectionTypeName && reason.Api == "System.Reflection.Assembly.GetTypes");
        }
    }

    [Theory]
    [InlineData("payload.GetType().ToString()", "Demo.Example")]
    [InlineData("type.ToString()", "Demo.Example")]
    [InlineData("type.FullName", "Demo.Example")]
    [InlineData("type.Name", "Example")]
    public async Task RenameAsync_RuntimeTypeName_PreservesTheSourceHierarchy(string observation, string expected)
    {
        var project = TestWorkspaceBuilder.CreateProject($$"""
            namespace Demo;

            internal abstract class Payload { }
            internal sealed class Example : Payload { }
            internal sealed class Helper { }

            internal static class Entry
            {
                private static string Observe(Payload payload)
                {
                    var type = payload.GetType();
                    return {{observation}};
                }

                public static string Main() => Observe(new Example());
            }
            """);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(project.Solution));

        var rewritten = await RenameBalancedSequentialAsync(project.Solution);
        Assert.Equal(expected, await CompileAndInvokeMainAsync(rewritten));

        var compilation = await rewritten.Projects.Single().GetCompilationAsync();
        Assert.Null(compilation!.GetTypeByMetadataName("Demo.Helper"));
    }

    [Theory]
    [InlineData("type = typeof(Other);", "Other")]
    [InlineData("Replace(ref type);", "Other")]
    [InlineData("void Mutate() => type = typeof(Other); Mutate();", "Other")]
    [InlineData("type = new Generic<Other>().GetType();", "Generic`1[Other]")]
    public async Task RenameAsync_RuntimeTypeName_PreservesFallbackForMutableTypeLocals(string mutation, string expected)
    {
        var project = TestWorkspaceBuilder.CreateProject($$"""
            using System;

            internal sealed class Payload { }
            internal sealed class Other { }
            internal sealed class Generic<T> { }

            internal static class Entry
            {
                private static void Replace(ref Type type) => type = typeof(Other);

                public static string Main()
                {
                    var type = new Payload().GetType();
                    {{mutation}}
                    return type.ToString();
                }
            }
            """);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(project.Solution));

        var rewritten = await RenameBalancedSequentialAsync(project.Solution);
        Assert.Equal(expected, await CompileAndInvokeMainAsync(rewritten));
    }

    [Fact]
    public async Task RenameAsync_RuntimeTypeName_PreservesGenericRuntimeArguments()
    {
        const string source = """
            internal abstract class Payload { }
            internal sealed class Example<T> : Payload { }
            internal sealed class Other { }

            internal static class Entry
            {
                private static string Observe(Payload payload) => payload.GetType().ToString();

                public static string Main() => Observe(new Example<Other>());
            }
            """;
        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewritten = await RenameBalancedSequentialAsync(project.Solution);
        Assert.Equal("Example`1[Other]", await CompileAndInvokeMainAsync(rewritten));
    }


    [Fact]
    public async Task AnalyzeAsync_RuntimeTypeName_PreservesFallbackForAnExternallyExtensibleReceiver()
    {
        const string source = """
            public abstract class Payload { }
            internal sealed class Other { }

            public static class Entry
            {
                public static string Observe(Payload payload) => payload.GetType().ToString();
            }
            """;
        var project = TestWorkspaceBuilder.CreateProject(source);
        var analysis = await ReflectionContractAnalyzer.AnalyzeAsync(project.Solution);
        var other = await GetRequiredTypeAsync(project, "Other");

        Assert.Contains(analysis.GetReasons(other), reason =>
            reason.Kind == RenameSafetyReasonKind.ReflectionTypeName && reason.Api == "System.Type.ToString");
    }

    private static Task<Solution> RenameBalancedSequentialAsync(Solution solution)
    {
        return new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            solution,
            new RenamerOptions
            {
                Mode = RenameMode.Sequential,
                SafetyMode = RenameSafetyMode.Balanced
            });
    }

    private static async Task<INamedTypeSymbol> GetRequiredTypeAsync(
        Project project,
        string metadataName)
    {
        var compilation = await project.GetCompilationAsync()
            ?? throw new InvalidOperationException("Failed to create compilation.");
        return compilation.GetTypeByMetadataName(metadataName)
            ?? throw new InvalidOperationException($"Type '{metadataName}' was not found.");
    }

    private static TSymbol GetRequiredMember<TSymbol>(
        INamedTypeSymbol containingType,
        string name)
        where TSymbol : class, ISymbol
    {
        return containingType.GetMembers(name).OfType<TSymbol>().Single();
    }

    private static async Task<string[]> GetMethodDeclarationNamesAsync(Solution solution)
    {
        var roots = await Task.WhenAll(
            solution.Projects
                .SelectMany(project => project.Documents)
                .Select(document => document.GetSyntaxRootAsync()));
        return roots
            .Where(root => root != null)
            .SelectMany(root => root!.DescendantNodes().OfType<MethodDeclarationSyntax>())
            .Select(method => method.Identifier.ValueText)
            .ToArray();
    }

    private static async Task<string[]> GetMethodDeclarationNamesAsync(Project project)
    {
        var roots = await Task.WhenAll(
            project.Documents.Select(document => document.GetSyntaxRootAsync()));
        return roots
            .Where(root => root != null)
            .SelectMany(root => root!.DescendantNodes().OfType<MethodDeclarationSyntax>())
            .Select(method => method.Identifier.ValueText)
            .ToArray();
    }

    private static async Task<object?> CompileAndInvokeMainAsync(Solution solution)
    {
        var project = solution.Projects.Single();
        var compilation = await project.GetCompilationAsync()
            ?? throw new InvalidOperationException("Failed to create compilation.");
        compilation = compilation.WithAssemblyName(
            "RoXRenameSafetyRobustness_" + Guid.NewGuid().ToString("N"));

        using var peStream = new MemoryStream();
        var emitResult = compilation.Emit(peStream);
        if (!emitResult.Success)
        {
            var errors = string.Join(
                "\n",
                emitResult.Diagnostics.Where(
                    diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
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
