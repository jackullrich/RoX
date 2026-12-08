using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace RoX.Tests;

public sealed class ObfuscationTargetPolicyTests
{
    [Fact]
    public async System.Threading.Tasks.Task Modes_UseExpectedBaselinesAndDirectives()
    {
        const string source = """
            using System.Reflection;
            namespace Demo;

            public class C
            {
                [Obfuscation(Exclude = false, Feature = "vm")]
                public void Included() { }

                [Obfuscation(Exclude = true, Feature = "vm")]
                public void Excluded() { }

                public void Unmarked() { }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var (document, model, root) = await GetDocumentPartsAsync(project);
        var included = GetMethodSymbol(model, root, "Included");
        var excluded = GetMethodSymbol(model, root, "Excluded");
        var unmarked = GetMethodSymbol(model, root, "Unmarked");

        var ignore = new ObfuscationTargetPolicy(new SymbolFilterConfig(), ObfuscationAttributeMode.Ignore);
        Assert.True(ignore.IsSelected(document.Id, included, "vm", enabledByDefault: true));
        Assert.True(ignore.IsSelected(document.Id, excluded, "vm", enabledByDefault: true));

        var honor = new ObfuscationTargetPolicy(new SymbolFilterConfig(), ObfuscationAttributeMode.Honor);
        Assert.True(honor.IsSelected(document.Id, included, "vm", enabledByDefault: true));
        Assert.False(honor.IsSelected(document.Id, excluded, "vm", enabledByDefault: true));
        Assert.True(honor.IsSelected(document.Id, unmarked, "vm", enabledByDefault: true));

        var require = new ObfuscationTargetPolicy(new SymbolFilterConfig(), ObfuscationAttributeMode.Require);
        Assert.True(require.IsSelected(document.Id, included, "vm", enabledByDefault: true));
        Assert.False(require.IsSelected(document.Id, excluded, "vm", enabledByDefault: true));
        Assert.False(require.IsSelected(document.Id, unmarked, "vm", enabledByDefault: true));
    }

    [Fact]
    public async System.Threading.Tasks.Task ScopeAndFeaturePrecedence_AreDeterministic()
    {
        const string source = """
            using System.Reflection;
            [assembly: Obfuscation(Exclude = true, Feature = "vm")]

            namespace Demo;

            [Obfuscation(Exclude = false, Feature = "all", ApplyToMembers = true)]
            public class C
            {
                [Obfuscation(Exclude = true, Feature = "all")]
                [Obfuscation(Exclude = false, Feature = "vm")]
                public void ExactInclude() { }

                [Obfuscation(Exclude = false, Feature = "vm")]
                [Obfuscation(Exclude = true, Feature = "vm")]
                public void EqualRankConflict() { }

                public void TypeBeatsAssembly() { }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var (document, model, root) = await GetDocumentPartsAsync(project);
        var policy = new ObfuscationTargetPolicy(
            new SymbolFilterConfig(),
            ObfuscationAttributeMode.Require);

        Assert.True(policy.IsSelected(
            document.Id,
            GetMethodSymbol(model, root, "ExactInclude"),
            "vm",
            enabledByDefault: true));
        Assert.False(policy.IsSelected(
            document.Id,
            GetMethodSymbol(model, root, "EqualRankConflict"),
            "vm",
            enabledByDefault: true));
        Assert.True(policy.IsSelected(
            document.Id,
            GetMethodSymbol(model, root, "TypeBeatsAssembly"),
            "vm",
            enabledByDefault: true));
    }

    [Fact]
    public async System.Threading.Tasks.Task AssociatedMember_BeatsContainingType()
    {
        const string source = """
            using System.Reflection;
            namespace Demo;

            [Obfuscation(Exclude = false, Feature = "vm", ApplyToMembers = true)]
            public class C
            {
                [Obfuscation(Exclude = true, Feature = "vm")]
                public int Value { get; set; }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var (document, model, root) = await GetDocumentPartsAsync(project);
        var property = root.DescendantNodes().OfType<PropertyDeclarationSyntax>().Single();
        var propertySymbol = (IPropertySymbol)model.GetDeclaredSymbol(property)!;
        var getter = propertySymbol.GetMethod!;
        var policy = new ObfuscationTargetPolicy(
            new SymbolFilterConfig(),
            ObfuscationAttributeMode.Require);

        Assert.False(policy.IsSelected(document.Id, getter, "vm", enabledByDefault: true));
    }

    [Fact]
    public async System.Threading.Tasks.Task ApplyToMembers_NestingAndNoBaseInheritance_AreHonored()
    {
        const string source = """
            using System.Reflection;
            namespace Demo;

            [Obfuscation(Exclude = false, Feature = "vm", ApplyToMembers = false)]
            public class DirectOnly
            {
                public void Member() { }
            }

            [Obfuscation(Exclude = false, Feature = "vm", ApplyToMembers = true)]
            public class Outer
            {
                public class Inner
                {
                    public void NestedMember() { }
                }
            }

            [Obfuscation(Exclude = false, Feature = "vm", ApplyToMembers = true)]
            public class Base { }

            public class Derived : Base
            {
                public void DerivedMember() { }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var (document, model, root) = await GetDocumentPartsAsync(project);
        var directOnly = (INamedTypeSymbol)model.GetDeclaredSymbol(
            root.DescendantNodes().OfType<ClassDeclarationSyntax>()
                .Single(type => type.Identifier.ValueText == "DirectOnly"))!;
        var policy = new ObfuscationTargetPolicy(
            new SymbolFilterConfig(),
            ObfuscationAttributeMode.Require);

        Assert.True(policy.IsSelected(document.Id, directOnly, "vm", enabledByDefault: true));
        Assert.False(policy.IsSelected(
            document.Id,
            GetMethodSymbol(model, root, "Member"),
            "vm",
            enabledByDefault: true));
        Assert.True(policy.IsSelected(
            document.Id,
            GetMethodSymbol(model, root, "NestedMember"),
            "vm",
            enabledByDefault: true));
        Assert.False(policy.IsSelected(
            document.Id,
            GetMethodSymbol(model, root, "DerivedMember"),
            "vm",
            enabledByDefault: true));
    }

    [Fact]
    public async System.Threading.Tasks.Task AssemblyApplyToMembersFalse_SelectsTypesButNotTheirMembers()
    {
        const string source = """
            using System.Reflection;
            [assembly: Obfuscation(Exclude = false, Feature = "vm", ApplyToMembers = false)]

            namespace Demo;
            public class C
            {
                public void Run() { }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var (document, model, root) = await GetDocumentPartsAsync(project);
        var type = (INamedTypeSymbol)model.GetDeclaredSymbol(
            root.DescendantNodes().OfType<ClassDeclarationSyntax>().Single())!;
        var method = GetMethodSymbol(model, root, "Run");
        var policy = new ObfuscationTargetPolicy(
            new SymbolFilterConfig(),
            ObfuscationAttributeMode.Require);

        Assert.True(policy.IsSelected(document.Id, type, "vm", enabledByDefault: false));
        Assert.False(policy.IsSelected(document.Id, method, "vm", enabledByDefault: false));
    }

    [Fact]
    public void UndefinedAttributeMode_IsRejected()
    {
        Assert.Throws<System.ArgumentOutOfRangeException>(() =>
            new ObfuscationTargetPolicy(
                new SymbolFilterConfig(),
                (ObfuscationAttributeMode)999));
    }

    [Fact]
    public async System.Threading.Tasks.Task PartialTypeAttribute_SelectsMembersInOtherDocuments()
    {
        var project = TestWorkspaceBuilder.CreateProject(
            """
            using System.Reflection;
            namespace Demo;
            [Obfuscation(Exclude = false, Feature = "vm", ApplyToMembers = true)]
            public partial class C { }
            """,
            """
            namespace Demo;
            public partial class C { public void Run() { } }
            """);
        var second = project.Documents.Last();
        var model = (await second.GetSemanticModelAsync())!;
        var root = (await second.GetSyntaxRootAsync())!;
        var run = GetMethodSymbol(model, root, "Run");
        var policy = new ObfuscationTargetPolicy(
            new SymbolFilterConfig(),
            ObfuscationAttributeMode.Require);

        Assert.True(policy.IsSelected(second.Id, run, "vm", enabledByDefault: true));
    }

    [Fact]
    public async System.Threading.Tasks.Task PartialMethodDirectives_AreCombinedAtEqualRank()
    {
        const string source = """
            using System.Reflection;
            namespace Demo;
            public partial class C
            {
                [Obfuscation(Exclude = false, Feature = "vm")]
                partial void Included();
                partial void Included() { }

                [Obfuscation(Exclude = false, Feature = "vm")]
                partial void Conflict();
                [Obfuscation(Exclude = true, Feature = "vm")]
                partial void Conflict() { }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var (document, model, root) = await GetDocumentPartsAsync(project);
        var implementations = root.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Where(method => method.Body != null)
            .ToDictionary(
                method => method.Identifier.ValueText,
                method => (IMethodSymbol)model.GetDeclaredSymbol(method)!);
        var policy = new ObfuscationTargetPolicy(
            new SymbolFilterConfig(),
            ObfuscationAttributeMode.Require);

        Assert.True(policy.IsSelected(
            document.Id,
            implementations["Included"],
            "vm",
            enabledByDefault: true));
        Assert.False(policy.IsSelected(
            document.Id,
            implementations["Conflict"],
            "vm",
            enabledByDefault: true));
    }

    [Fact]
    public async System.Threading.Tasks.Task DefaultFeature_OnlyAppliesToDefaultPasses()
    {
        const string source = """
            using System.Reflection;
            namespace Demo;
            public class C
            {
                [Obfuscation(Exclude = false, Feature = "default")]
                public void Run() { }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var (document, model, root) = await GetDocumentPartsAsync(project);
        var run = GetMethodSymbol(model, root, "Run");
        var policy = new ObfuscationTargetPolicy(
            new SymbolFilterConfig(),
            ObfuscationAttributeMode.Require);

        Assert.True(policy.IsSelected(document.Id, run, "vm", enabledByDefault: true));
        Assert.False(policy.IsSelected(document.Id, run, "vm", enabledByDefault: false));
    }

    [Fact]
    public async System.Threading.Tasks.Task CliScopes_AreHierarchicalAndExcludesVeto()
    {
        const string source = """
            namespace Demo.Sub;
            public class Outer
            {
                public class Inner
                {
                    public void Run() { }
                    public void Stop() { }
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var (document, model, root) = await GetDocumentPartsAsync(project);
        var filters = new SymbolFilterConfig();
        filters.IncludeNamespaces.Add("Demo");
        filters.IncludeTypes.Add("Demo.Sub.Outer");
        filters.IncludeMethods.Add("*Run");
        var policy = new ObfuscationTargetPolicy(filters, ObfuscationAttributeMode.Ignore);

        Assert.True(policy.IsSelected(
            document.Id,
            GetMethodSymbol(model, root, "Run"),
            "vm",
            enabledByDefault: true));
        Assert.False(policy.IsSelected(
            document.Id,
            GetMethodSymbol(model, root, "Stop"),
            "vm",
            enabledByDefault: true));

        filters.ExcludeTypes.Add("*Inner");
        Assert.False(policy.IsSelected(
            document.Id,
            GetMethodSymbol(model, root, "Run"),
            "vm",
            enabledByDefault: true));
    }

    [Fact]
    public async System.Threading.Tasks.Task SyntaxOverload_UsesLexicalOwnerNotReferencedSymbol()
    {
        const string source = """
            using System.Reflection;
            namespace Demo;
            public class C
            {
                public static void Callee() { }

                [Obfuscation(Exclude = false, Feature = "delegate-proxy")]
                public static void Caller() { Callee(); }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var (document, model, root) = await GetDocumentPartsAsync(project);
        var invocation = root.DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
        var policy = new ObfuscationTargetPolicy(
            new SymbolFilterConfig(),
            ObfuscationAttributeMode.Require);

        Assert.True(policy.IsSelected(
            document.Id,
            invocation,
            model,
            "delegate-proxy",
            enabledByDefault: true));
    }

    [Fact]
    public void RegisteredGeneratedDocuments_AreAlwaysSelected()
    {
        var project = TestWorkspaceBuilder.CreateProject("public class C { }");
        var context = new PassContext
        {
            Solution = project.Solution,
            AttributeMode = ObfuscationAttributeMode.Require,
            SymbolFilter = new SymbolFilterConfig
            {
                IncludeMethods = { "No.Match" },
            },
        };
        context.InitializeTargetPolicy(project.Solution);

        var generatedId = DocumentId.CreateNewId(project.Id);
        context.RegisterGeneratedDocument(generatedId);

        Assert.True(context.TargetPolicy.IsSelected(
            generatedId,
            symbol: null,
            "vm",
            enabledByDefault: true));
    }

    private static async System.Threading.Tasks.Task<(Document Document, SemanticModel Model, SyntaxNode Root)>
        GetDocumentPartsAsync(Project project)
    {
        var document = project.Documents.Single();
        return (document, (await document.GetSemanticModelAsync())!, (await document.GetSyntaxRootAsync())!);
    }

    private static IMethodSymbol GetMethodSymbol(
        SemanticModel model,
        SyntaxNode root,
        string methodName)
    {
        var declaration = root.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == methodName);
        return (IMethodSymbol)model.GetDeclaredSymbol(declaration)!;
    }
}
