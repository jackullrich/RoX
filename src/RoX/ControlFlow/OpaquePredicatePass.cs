using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.ControlFlow
{
    public class WrappableStatementCollector : CSharpSyntaxWalker
    {
        private readonly List<SyntaxNode> wrappableNodes = new List<SyntaxNode>();
        private readonly ObfuscationTargetPolicy? _targetPolicy;
        private readonly DocumentId? _documentId;
        private readonly SemanticModel? _semanticModel;

        public WrappableStatementCollector()
            : this(targetPolicy: null, documentId: null, semanticModel: null)
        {
        }

        public WrappableStatementCollector(
            ObfuscationTargetPolicy? targetPolicy,
            DocumentId? documentId,
            SemanticModel? semanticModel)
        {
            if (targetPolicy != null && documentId == null)
                throw new ArgumentNullException(nameof(documentId));
            if (targetPolicy != null && semanticModel == null)
                throw new ArgumentNullException(nameof(semanticModel));

            _targetPolicy = targetPolicy;
            _documentId = documentId;
            _semanticModel = semanticModel;
        }

        public List<SyntaxNode> GetNodes() => wrappableNodes;

        private static readonly HashSet<Type> WrappableTypes = new HashSet<Type>
        {
            typeof(ExpressionStatementSyntax),
            typeof(IfStatementSyntax),
            typeof(ForStatementSyntax),
            typeof(ForEachStatementSyntax),
            typeof(WhileStatementSyntax),
            typeof(DoStatementSyntax),
            typeof(TryStatementSyntax),
            typeof(SwitchStatementSyntax),
            typeof(LockStatementSyntax),
            typeof(UsingStatementSyntax),
        };

        private static bool IsInsideFinallyBlock(SyntaxNode node)
        {
            var parent = node.Parent;
            while (parent != null)
            {
                if (parent is FinallyClauseSyntax)
                    return true;
                if (parent is MethodDeclarationSyntax || parent is ConstructorDeclarationSyntax)
                    break;
                parent = parent.Parent;
            }
            return false;
        }

        public override void VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            if (_targetPolicy != null
                && !_targetPolicy.IsSelected(
                    _documentId,
                    node,
                    _semanticModel,
                    "opaque-pred",
                    enabledByDefault: false))
            {
                return;
            }

            if (node.Body != null)
            {
                foreach (var stmt in node.Body.Statements)
                {
                    if (ShouldCollect(stmt))
                        wrappableNodes.Add(stmt);
                }
            }
            // Don't recurse into nested methods — only top-level
        }

        public override void VisitConstructorDeclaration(ConstructorDeclarationSyntax node)
        {
            // Don't collect constructor body statements — field init must always execute
        }

        private bool ShouldCollect(StatementSyntax stmt)
        {
            if (!WrappableTypes.Contains(stmt.GetType()))
                return false;

            // Skip flow control statements
            if (stmt is ReturnStatementSyntax || stmt is ThrowStatementSyntax
                || stmt is BreakStatementSyntax || stmt is ContinueStatementSyntax
                || stmt is YieldStatementSyntax)
                return false;

            // Skip local declarations — breaks definite assignment
            if (stmt is LocalDeclarationStatementSyntax)
                return false;

            // Skip statements with a preprocessor directive inside them: wrapping
            // normalizes the statement's whitespace. Directives in its leading trivia
            // are fine, because EncapsulateStatement keeps that trivia outside the new
            // block, so "#if DEBUG stmt; #endif" still brackets the whole wrapper.
            if (stmt.ContainsDirectives && stmt.WithoutLeadingTrivia().ContainsDirectives)
                return false;

            // Skip statements in finally blocks
            if (IsInsideFinallyBlock(stmt))
                return false;

            // Skip statements containing return/throw — wrapping them in if/else
            // makes the compiler unable to see the guaranteed return path
            if (stmt.DescendantNodes().Any(n => n is ReturnStatementSyntax || n is ThrowStatementSyntax))
                return false;

            // Skip statements containing out var / inline declarations — wrapping
            // moves the declaration into a nested scope, making it invisible outside.
            // Pattern variables leak the same way: after
            // `if (!(o is T value)) yield break;` the next statement reads `value`.
            if (stmt.DescendantNodes().Any(n => n is DeclarationExpressionSyntax
                    or SingleVariableDesignationSyntax
                    or ParenthesizedVariableDesignationSyntax))
                return false;

            return true;
        }
    }

    public class OpaquePredicatePass
    {
        public int WrappedCount { get; private set; }
        public int EligibleCount { get; private set; }

        public int WrapProbability { get; set; } = 65;

        internal void ApplyOptions(OpaquePredicateOptions options)
        {
            WrapProbability = options.WrapProbability;
        }

        private SyntaxNode WrapInPredicate(SyntaxNode node, SemanticModel ctx)
        {
            EligibleCount++;

            if (!RNG.Roll(WrapProbability))
                return node;

            // Skip statements containing out keywords
            if (node.DescendantTokens().Any(tok => tok.IsKind(SyntaxKind.OutKeyword)))
                return node;

            // Check all assignment expressions in this statement — if any target
            // a local variable, wrapping in if/else breaks definite assignment
            foreach (var assignment in node.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>())
            {
                var sym = ctx.GetSymbolInfo(assignment.Left);

                if (sym.Symbol != null && sym.Symbol.Kind == SymbolKind.Local)
                    return node;

                if (sym.Symbol is IParameterSymbol param && param.RefKind == RefKind.Out)
                    return node;

                if (assignment.Ancestors().OfType<ConstructorDeclarationSyntax>().Any())
                    return node;
            }

            var scopeContext = Poly.ScopeCollector.Collect(ctx, node);

            return PredicateGenerator.EncapsulateStatement(
                (StatementSyntax)node, true, RNG.NextInt32(1), RNG.NextInt32(2),
                scopeContext);
        }

        public Solution RunPass(Solution solution)
        {
            return RunPassAsync(solution).GetAwaiter().GetResult();
        }

        public async Task<Solution> RunPassAsync(
            Solution solution,
            CancellationToken cancellationToken = default)
        {
            return await RunPassAsync(solution, cancellationToken, targetPolicy: null);
        }

        public async Task<Solution> RunPassAsync(
            Solution solution,
            CancellationToken cancellationToken,
            ObfuscationTargetPolicy? targetPolicy)
        {
            Solution newSln = solution;

            foreach (var projId in newSln.ProjectIds)
            {
                var proj = newSln.GetProject(projId);
                if (proj == null)
                    continue;

                foreach (var docId in proj.DocumentIds)
                {
                    var doc = newSln.GetDocument(docId);
                    if (doc == null)
                        continue;

                    var docRoot = await doc.GetSyntaxRootAsync(cancellationToken);
                    var docModel = await doc.GetSemanticModelAsync(cancellationToken);
                    if (docRoot == null || docModel == null)
                        continue;

                    var collector = new WrappableStatementCollector(
                        targetPolicy,
                        docId,
                        docModel);
                    collector.Visit(docRoot);

                    var nodes = collector.GetNodes();

                    if (nodes.Any())
                    {
                        var newDocRoot = docRoot.ReplaceNodes(nodes,
                            (orig, _) =>
                            {
                                var result = WrapInPredicate(orig, docModel);
                                if (result != orig) WrappedCount++;
                                return result;
                            });

                        newSln = newSln.WithDocumentSyntaxRoot(docId, newDocRoot);
                    }
                }
            }

            return newSln;
        }
    }

    public sealed class OpaquePredicateObfuscationPass : IObfuscationPass
    {
        public string Name => "Opaque Predicates";
        public string CliName => "opaque-pred";
        public string Description => "Wraps eligible statements in always-true conditionals";
        public bool EnabledByDefault => false;
        public PassPhase Phase => PassPhase.Structure;
        public AttributeTargetingSupport AttributeTargeting
            => AttributeTargetingSupport.Targetable;

        public async Task<Solution> ExecuteAsync(PassContext context)
        {
            var options = context.GetOptions<OpaquePredicateOptions>();
            var pass = new OpaquePredicatePass();
            pass.ApplyOptions(options);
            var result = await pass.RunPassAsync(
                context.Solution,
                context.CancellationToken,
                context.TargetPolicy);
            Console.WriteLine($"[+] Wrapped {pass.WrappedCount} / {pass.EligibleCount} eligible statements in opaque predicates");
            return result;
        }
    }
}
