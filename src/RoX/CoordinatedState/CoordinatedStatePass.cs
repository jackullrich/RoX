using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using RoX.ControlFlow;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.CoordinatedState
{
    public sealed class CoordinatedStatePass : IObfuscationPass
    {
        public string Name => "Coordinated Generated State";
        public string CliName => "coordinated-state";
        public string Description => "Shares invocation-local dispatcher state with bounded string and integer decoders";
        public bool EnabledByDefault => false;
        public AttributeTargetingSupport AttributeTargeting => AttributeTargetingSupport.Targetable;
        public int CoordinatedMethods { get; private set; }
        public int SharedStrings { get; private set; }
        public int SharedIntegers { get; private set; }
        public string? SkipReason { get; private set; }

        public async Task<Solution> ExecuteAsync(PassContext context)
        {
            CoordinatedMethods = SharedStrings = SharedIntegers = 0;
            SkipReason = null;
            var options = context.GetOptions<CoordinatedStateOptions>();
            if (options.MaxStatements is < 2 or > 64) throw new ArgumentOutOfRangeException(nameof(options.MaxStatements));
            if (options.MaxSites is < 2 or > 128) throw new ArgumentOutOfRangeException(nameof(options.MaxSites));
            // Do this once before injecting our own Intern call. Pool observation is
            // process-global, so a source observer in another project matters too.
            if (await HasInternObserver(context))
            {
                SkipReason = "Source observes the string intern pool, or the solution contains unsupported source languages.";
                Console.WriteLine("[!] coordinated-state: " + SkipReason);
                return context.Solution;
            }
            var solution = context.Solution;
            foreach (var projectId in solution.ProjectIds)
            {
                var project = solution.GetProject(projectId)!;
                var compilation = await project.GetCompilationAsync(context.CancellationToken);
                if (compilation == null || compilation.GetDiagnostics(context.CancellationToken)
                    .Any(d => d.Severity == DiagnosticSeverity.Error)) continue;
                var helpers = new CoordinatedHelpers(compilation);
                var candidate = solution;
                int methods = 0, strings = 0, integers = 0;
                foreach (var documentId in context.GetPassInputDocuments(projectId))
                {
                    var document = project.GetDocument(documentId);
                    if (document == null) continue;
                    var root = await document.GetSyntaxRootAsync(context.CancellationToken);
                    var model = await document.GetSemanticModelAsync(context.CancellationToken);
                    if (root == null || model == null || BasicBlockSourceContracts.HasDocumentContract(root, model)) continue;
                    var replacements = new Dictionary<MethodDeclarationSyntax, MethodDeclarationSyntax>();
                    var renderer = new ControlFlowFlattener(null, documentId, model, new ControlFlowOptions
                    {
                        Loop = ControlFlowLoop.While, Condition = ControlFlowCondition.StateNotEqual
                    });
                    foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
                    {
                        if (!context.TargetPolicy.IsSelected(documentId, method, model, CliName, false)) continue;
                        var plan = CoordinatedValuePlan.TryCreate(method, model, options, helpers);
                        if (plan == null) continue;
                        var graph = BasicBlockGraph.TryCreate(method, model, 256, plan);
                        if (graph == null) continue;
                        // Definite assignment on the original method prevents reads
                        // before its initializer. Empty avoids an added nullable
                        // warning from a hoisted string's default-value placeholder.
                        for (int i = 0; i < graph.Preamble.Count; i++)
                            if (graph.Preamble[i] is LocalDeclarationStatementSyntax declaration
                                && declaration.Declaration.Type.ToString() is "string" or "global::System.String")
                                graph.Preamble[i] = declaration.ReplaceNodes(declaration.Declaration.Variables,
                                    (variable, _) => variable.WithInitializer(EqualsValueClause(ParseExpression("string.Empty"))));
                        helpers.Reserve(plan);
                        replacements.Add(method, method.WithBody(renderer.FlattenGraph(method, graph, plan))
                            .WithAdditionalAnnotations(Formatter.Annotation));
                        methods++; strings += plan.Strings; integers += plan.Integers;
                    }
                    if (replacements.Count == 0) continue;
                    var changed = root.ReplaceNodes(replacements.Keys, (original, _) => replacements[original]);
                    changed = Formatter.Format(changed, Formatter.Annotation, solution.Workspace, cancellationToken: context.CancellationToken);
                    var parsed = CSharpSyntaxTree.ParseText(changed.ToFullString(), (CSharpParseOptions)project.ParseOptions!,
                        cancellationToken: context.CancellationToken);
                    candidate = candidate.WithDocumentSyntaxRoot(documentId, await parsed.GetRootAsync(context.CancellationToken));
                }
                if (methods == 0) continue;
                var helper = context.AddGeneratedDocument(candidate.GetProject(projectId)!, "CoordinatedState.g.cs", helpers.Source());
                candidate = helper.Project.Solution;
                var output = await candidate.GetProject(projectId)!.GetCompilationAsync(context.CancellationToken);
                if (output == null || output.GetDiagnostics(context.CancellationToken).Any(d => d.Severity == DiagnosticSeverity.Error)) continue;
                var baselineWarnings = compilation.GetDiagnostics(context.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Warning)
                    .GroupBy(d => d.Id + ":" + d.GetMessage()).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
                if (output.GetDiagnostics(context.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Warning)
                    .GroupBy(d => d.Id + ":" + d.GetMessage()).Any(g => g.Count() > baselineWarnings.GetValueOrDefault(g.Key))) continue;
                var helperModel = await helper.GetSemanticModelAsync(context.CancellationToken);
                var helperRoot = await helper.GetSyntaxRootAsync(context.CancellationToken);
                var core = output.GetSpecialType(SpecialType.System_Object).ContainingAssembly;
                if (helperRoot == null || helperModel == null || helperRoot.DescendantNodes().OfType<MethodDeclarationSyntax>()
                    .Any(m => helperModel.GetDeclaredSymbol(m)?.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString()
                        == "System.Runtime.CompilerServices.MethodImplAttribute"
                        && SymbolEqualityComparer.Default.Equals(a.AttributeClass.ContainingAssembly, core)
                        && a.ConstructorArguments is [{ Value: { } flags }]
                        && Convert.ToInt32(flags, System.Globalization.CultureInfo.InvariantCulture)
                            == (int)System.Runtime.CompilerServices.MethodImplOptions.NoInlining) != true)) continue;
                solution = candidate;
                CoordinatedMethods += methods; SharedStrings += strings; SharedIntegers += integers;
            }
            Console.WriteLine($"[+] Coordinated {CoordinatedMethods} method(s), {SharedStrings} string(s), {SharedIntegers} integer(s)");
            return solution;
        }

        private static async Task<bool> HasInternObserver(PassContext context)
        {
            foreach (var project in context.Solution.Projects)
            {
                if (project.Language != LanguageNames.CSharp) return true;
                foreach (var document in project.Documents)
                {
                    var root = await document.GetSyntaxRootAsync(context.CancellationToken);
                    var model = await document.GetSemanticModelAsync(context.CancellationToken);
                    if (root == null || model == null) return true;
                    foreach (var name in root.DescendantNodes().OfType<SimpleNameSyntax>()
                        .Where(n => n.Identifier.ValueText is "Intern" or "IsInterned"))
                    {
                        var symbol = model.GetSymbolInfo(name, context.CancellationToken);
                        if (ObservesPool(symbol.Symbol) || symbol.CandidateSymbols.Any(ObservesPool)) return true;
                    }
                }
            }
            return false;
        }
        private static bool ObservesPool(ISymbol? symbol) => symbol is IMethodSymbol method
            && method.ContainingType.SpecialType == SpecialType.System_String && method.Name is "Intern" or "IsInterned";
    }
}
