using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace RoX.Tests;

public sealed class TargetSelectorTests
{
    private static readonly string[] PassNames = { "rename", "vm", "string-encrypt", "fix-unbraced", "ns-flatten", "asm-info" };

    private const string Source = """
        namespace Demo
        {
            public class Program
            {
                static string F = "field";
                public int P { get; set; }
                public void Run() { var a = "run0"; }
                public void Run(int x) { var b = "run1"; }
                public void Gen<T>() { }
            }

            public class Other
            {
                public int G;
            public string Name() => "n";
                public void M() { }
            }
        }
        """;

    private static TargetSelectorSet Targets(params string[] texts)
        => new(texts.Select(text => TargetSelector.Parse(text, PassNames)));

    private static async Task<(Document Document, Compilation Compilation)> CreateAsync()
    {
        var project = TestWorkspaceBuilder.CreateProject(Source);
        var document = project.Documents.Single();
        return (document, (await project.GetCompilationAsync())!);
    }

    private static ISymbol Symbol(Compilation compilation, string id)
        => DocumentationCommentId.GetFirstSymbolForDeclarationId(id, compilation)
            ?? throw new InvalidOperationException(id);

    private static ObfuscationTargetPolicy Policy(Document document, TargetSelectorSet targets)
    {
        var policy = new ObfuscationTargetPolicy(new SymbolFilterConfig(), ObfuscationAttributeMode.Ignore, targets);
        policy.Reset(document.Project.Solution);
        return policy;
    }

    [Theory]
    [InlineData("*", null, TargetSelectorKind.All, "*")]
    [InlineData("M:Demo.Program.Run(System.Int32)", null, TargetSelectorKind.Symbol, "M:Demo.Program.Run(System.Int32)")]
    [InlineData("VM=T:Demo.Other", "vm", TargetSelectorKind.Symbol, "T:Demo.Other")]
    [InlineData(@"file:src\Core\Crypto.cs", null, TargetSelectorKind.File, "src/Core/Crypto.cs")]
    [InlineData("file:a=b.cs", null, TargetSelectorKind.File, "a=b.cs")]
    [InlineData("rename=project:Core*", "rename", TargetSelectorKind.Project, "Core*")]
    public void Parse_RecognizesEveryForm(string text, string? pass, TargetSelectorKind kind, string pattern)
    {
        var selector = TargetSelector.Parse(text, PassNames);

        Assert.Equal(pass, selector.Pass);
        Assert.Equal(kind, selector.Kind);
        Assert.Equal(pattern, selector.Pattern);
    }

    [Theory]
    [InlineData("Demo.Program.Run", "expected '*'")]
    [InlineData("nope=T:Demo.Other", "unknown pass 'nope'")]
    [InlineData("file:", "expected '*'")]
    public void Parse_RejectsMalformedSelectors(string text, string message)
    {
        var ex = Assert.Throws<FormatException>(() => TargetSelector.Parse(text, PassNames));
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public async Task MethodTarget_SelectsOnlyThatOverloadAndItsBody()
    {
        var (document, compilation) = await CreateAsync();
        var policy = Policy(document, Targets("M:Demo.Program.Run(System.Int32)"));

        bool Selected(string id) => policy.IsSelected(document.Id, Symbol(compilation, id), "rename", enabledByDefault: true);

        Assert.True(Selected("M:Demo.Program.Run(System.Int32)"));
        Assert.False(Selected("M:Demo.Program.Run"));
        Assert.False(Selected("T:Demo.Program"));
        Assert.False(Selected("F:Demo.Program.F"));
        Assert.False(Selected("T:Demo.Other"));
        Assert.False(Selected("F:Demo.Other.G"));
        Assert.False(Selected("M:Demo.Other.M"));

        // Non-void methods use the compiler form, without Roslyn's "~ReturnType" suffix.
        var name = Policy(document, Targets("M:Demo.Other.Name"));
        Assert.True(name.IsSelected(document.Id, Symbol(compilation, "M:Demo.Other.Name"), "rename", true));

        // Syntax is owned by its enclosing declaration: the body literal is in scope,
        // the field initializer is not.
        var root = (await document.GetSyntaxRootAsync())!;
        var model = (await document.GetSemanticModelAsync())!;
        bool LiteralSelected(string text) => policy.IsSelected(
            document.Id,
            root.DescendantNodes().OfType<LiteralExpressionSyntax>().Single(literal => literal.Token.ValueText == text),
            model,
            "string-encrypt",
            enabledByDefault: true);

        Assert.True(LiteralSelected("run1"));
        Assert.False(LiteralSelected("run0"));
        Assert.False(LiteralSelected("field"));
    }

    [Fact]
    public async Task GenericIdsAndGlobs_Match()
    {
        var (document, compilation) = await CreateAsync();

        var generic = Policy(document, Targets("M:Demo.Program.Gen``1"));
        Assert.True(generic.IsSelected(document.Id, Symbol(compilation, "M:Demo.Program.Gen``1"), "rename", true));

        var overloads = Policy(document, Targets("M:Demo.Program.Run*"));
        Assert.True(overloads.IsSelected(document.Id, Symbol(compilation, "M:Demo.Program.Run"), "rename", true));
        Assert.True(overloads.IsSelected(document.Id, Symbol(compilation, "M:Demo.Program.Run(System.Int32)"), "rename", true));
        Assert.False(overloads.IsSelected(document.Id, Symbol(compilation, "M:Demo.Program.Gen``1"), "rename", true));
    }

    [Fact]
    public async Task TypeAndPropertyTargets_CoverTheirMembersAndAccessors()
    {
        var (document, compilation) = await CreateAsync();

        var type = Policy(document, Targets("T:Demo.Program"));
        Assert.True(type.IsSelected(document.Id, Symbol(compilation, "T:Demo.Program"), "rename", true));
        Assert.True(type.IsSelected(document.Id, Symbol(compilation, "F:Demo.Program.F"), "rename", true));
        Assert.False(type.IsSelected(document.Id, Symbol(compilation, "T:Demo.Other"), "rename", true));

        var property = Policy(document, Targets("P:Demo.Program.P"));
        Assert.True(property.IsSelected(document.Id, Symbol(compilation, "M:Demo.Program.get_P"), "rename", true));
    }

    [Fact]
    public async Task PassPrefixedTargets_ScopeOnlyThatPass_AndFixUnbracedFollowsTheUnion()
    {
        var (document, compilation) = await CreateAsync();
        var targets = Targets("vm=T:Demo.Other", "rename=M:Demo.Program.Run");
        var policy = Policy(document, targets);
        var otherMethod = Symbol(compilation, "M:Demo.Other.M");
        var run = Symbol(compilation, "M:Demo.Program.Run");

        Assert.True(policy.IsSelected(document.Id, otherMethod, "vm", true));
        Assert.False(policy.IsSelected(document.Id, otherMethod, "rename", true));
        Assert.True(policy.IsSelected(document.Id, run, "rename", true));
        Assert.False(policy.IsSelected(document.Id, run, "vm", true));
        Assert.True(policy.IsSelected(document.Id, otherMethod, "fix-unbraced", true));
        Assert.True(policy.IsSelected(document.Id, run, "fix-unbraced", true));

        Assert.Empty(targets.For("string-encrypt"));
    }

    // `--target project:Lib --target asm-info=*` is how a run obfuscates one library and
    // still randomizes assembly metadata. The asm-info selector covers no statements,
    // so it must not widen fix-unbraced to the rest of the run (corpus-runtime.md).
    [Fact]
    public async Task FixUnbraced_IgnoresSelectorsOfMetadataAndNamespacePasses()
    {
        var (document, compilation) = await CreateAsync();
        var targets = Targets("T:Demo.Other", "asm-info=*", "ns-flatten=*");
        var policy = Policy(document, targets);

        Assert.True(policy.IsSelected(document.Id, Symbol(compilation, "M:Demo.Other.M"), "fix-unbraced", true));
        Assert.False(policy.IsSelected(document.Id, Symbol(compilation, "M:Demo.Program.Run"), "fix-unbraced", true));
        Assert.False(targets.CoversEverything("fix-unbraced"));
        Assert.True(targets.CoversEverything("asm-info"));
    }

    [Fact]
    public async Task FileAndProjectTargets_MatchDocumentsAndSymbolDeclarations()
    {
        var solution = TestWorkspaceBuilder.CreateSolution(
            new("Core", new[] { "namespace Core { public class Crypto { public void Derive() { } } }" }),
            new("App", new[] { "namespace App { public class Main { public void Go() { } } }" }));
        foreach (var project in solution.Projects.ToList())
        {
            var document = project.Documents.Single();
            solution = solution.WithDocumentFilePath(document.Id, $"/repo/src/{project.Name}/{project.Name}Code.cs");
        }

        var core = solution.Projects.Single(project => project.Name == "Core");
        var app = solution.Projects.Single(project => project.Name == "App");
        var coreDocument = core.Documents.Single();
        var appDocument = app.Documents.Single();
        var derive = Symbol((await core.GetCompilationAsync())!, "M:Core.Crypto.Derive");

        foreach (var selector in new[] { "file:CoreCode.cs", "file:src/Core/*", "project:Co*" })
        {
            var policy = new ObfuscationTargetPolicy(
                new SymbolFilterConfig(), ObfuscationAttributeMode.Ignore, Targets(selector), "/repo");
            policy.Reset(solution);

            Assert.True(policy.IsSelected(coreDocument.Id, symbol: null, "rename", true), selector);
            Assert.False(policy.IsSelected(appDocument.Id, symbol: null, "rename", true), selector);
            Assert.True(policy.IsSelected(documentId: null, derive, "rename", true), selector);
        }
    }

    [Fact]
    public async Task Resolve_ReportsUnmatchedSelectorsWithSuggestions()
    {
        var (document, _) = await CreateAsync();
        var targets = Targets("M:Demo.Program.Run(System.String)", "T:Demo.Missing*", "M:Demo.Other.Nam", "M:Demo.Other.Name", "project:RoX.*");

        var unmatched = await targets.ResolveAsync(document.Project.Solution, "", CancellationToken.None);

        Assert.Equal(new[] { "M:Demo.Program.Run(System.String)", "T:Demo.Missing*", "M:Demo.Other.Nam" }, unmatched.Select(selector => selector.Text));
        Assert.Equal(unmatched, targets.Unmatched);
        // Other overloads rank ahead of the rest of the containing type.
        Assert.Equal(
            new[] { "M:Demo.Program.Run", "M:Demo.Program.Run(System.Int32)" },
            targets.GetSuggestions(unmatched[0]).Take(2));
        Assert.Contains("M:Demo.Program.Gen``1", targets.GetSuggestions(unmatched[0]));
        Assert.Contains("M:Demo.Other.Name", targets.GetSuggestions(unmatched[2]));

        // Plans list what each selector named directly.
        Assert.Equal(new[] { "M:Demo.Other.Name" }, targets.GetMatches(targets.Selectors[3]));
        Assert.Equal(new[] { "RoX.TestProject" }, targets.GetMatches(targets.Selectors[4]));
        Assert.Empty(targets.GetMatches(unmatched[0]));
    }

    [Fact]
    public void SkipReason_ExplainsPassesOutsideTheTargets()
    {
        var registry = ObfuscationPipeline.CreateDefaultRegistry();
        var rename = registry.Single(pass => pass.CliName == "rename");
        var flatten = registry.Single(pass => pass.CliName == "ns-flatten");
        var vm = registry.Single(pass => pass.CliName == "vm");

        Assert.Null(ObfuscationPipeline.GetTargetSkipReason(flatten, TargetSelectorSet.Empty));

        var scoped = Targets("rename=T:Demo.Other");
        Assert.Null(ObfuscationPipeline.GetTargetSkipReason(rename, scoped));
        Assert.Equal("no --target applies to it", ObfuscationPipeline.GetTargetSkipReason(vm, scoped));

        Assert.Contains("ns-flatten=*", ObfuscationPipeline.GetTargetSkipReason(flatten, Targets("T:Demo.Other")));
        Assert.Null(ObfuscationPipeline.GetTargetSkipReason(flatten, Targets("ns-flatten=*")));

        // Attribute-mode skips come first; --target cannot re-enable a global pass there.
        Assert.Contains("--attribute-mode", ObfuscationPipeline.GetSkipReason(flatten, ObfuscationAttributeMode.Honor, Targets("*")));
        Assert.Null(ObfuscationPipeline.GetSkipReason(rename, ObfuscationAttributeMode.Honor, scoped));
    }

    [Fact]
    public async Task Pipeline_RenamesOnlyTheTargetedOverload()
    {
        // Internal, so the public-API rename-safety rule does not keep the names.
        var project = TestWorkspaceBuilder.CreateProject(Source.Replace("public ", "internal "));
        var pipeline = ObfuscationPipeline.Build(ObfuscationPipeline.CreateDefaultRegistry(), new[] { "rename" }, null);
        var context = new PassContext
        {
            Solution = project.Solution,
            Targets = Targets("M:Demo.Program.Run(System.Int32)"),
        };

        await pipeline.ExecuteAsync(context);

        var text = (await context.Solution.Projects.Single().Documents.Single().GetTextAsync()).ToString();
        Assert.Contains("namespace Demo", text);
        Assert.Contains("internal class Program", text);
        Assert.Contains("internal void Run() { var a", text);
        // Word boundary: a random new name may itself start with "x" (`int xotDn3BdTh`).
        Assert.DoesNotMatch(@"\bint x\b", text);
        Assert.DoesNotContain("Run(int x)", text);
        Assert.Contains("internal void M()", text);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(context.Solution));
    }
}
