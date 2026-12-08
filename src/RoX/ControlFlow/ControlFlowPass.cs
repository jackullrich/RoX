using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Formatting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.ControlFlow
{
    public class ControlFlowPass
    {
        public ControlFlowPass() : this(new ControlFlowOptions())
        {
        }

        public ControlFlowPass(ControlFlowOptions options)
        {
            ApplyOptions(options);
        }

        public bool SuppressWarnings { get; set; } = true;
        public ControlFlowOptions Options { get; private set; } = new ControlFlowOptions();

        public class MethodPrepareVarDeclInfo
        {
            public MethodPrepareVarDeclInfo()
            {
                NodesNewInit = new List<SyntaxNode>();
                NodesToReplace = new List<SyntaxNode>();
                NodesToReplaceAssgn = new List<SyntaxNode>();
            }

            public SyntaxNode NodeHead { get; set; } = null!;
            public List<SyntaxNode> NodesToReplace { get; set; }
            public List<SyntaxNode> NodesToReplaceAssgn { get; set; }
            public List<SyntaxNode> NodesNewInit { get; set; }
        }

        public class MethodBodyPrepareVariableDeclarations : CSharpSyntaxRewriter
        {
            private SemanticModel ctx;
            private readonly ObfuscationTargetPolicy? _targetPolicy;
            private readonly DocumentId? _documentId;

            public MethodBodyPrepareVariableDeclarations(SemanticModel ctx)
                : this(ctx, targetPolicy: null, documentId: null)
            {
            }

            public MethodBodyPrepareVariableDeclarations(
                SemanticModel ctx,
                ObfuscationTargetPolicy? targetPolicy,
                DocumentId? documentId) : base()
            {
                if (targetPolicy != null && documentId == null)
                    throw new ArgumentNullException(nameof(documentId));

                MethodPrepareInfo = new List<MethodPrepareVarDeclInfo>();
                this.ctx = ctx;
                _targetPolicy = targetPolicy;
                _documentId = documentId;
            }

            public List<MethodPrepareVarDeclInfo> MethodPrepareInfo;

            public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
            {
                if (_targetPolicy != null
                    && !_targetPolicy.IsSelected(
                        _documentId,
                        node,
                        ctx,
                        "control-flow",
                        enabledByDefault: true))
                {
                    return base.VisitMethodDeclaration(node);
                }

                // Don't hoist out of methods with conditional preprocessor directives —
                // relocating statements drops the matching #endif (CS1027). The flattener
                // skips them too, so they're left unobfuscated by this pass.
                if (node.Body != null && !ControlFlowFlattener.ContainsConditionalDirectives(node.Body))
                {
                    var prepareInfo = new MethodPrepareVarDeclInfo();
                    var notNullNodeHead = node.Body.Statements.FirstOrDefault();

                    if (notNullNodeHead != null)
                    {
                        prepareInfo.NodeHead = notNullNodeHead;

                        foreach (var item in node.Body.Statements.OfType<LocalDeclarationStatementSyntax>())
                        {
                            if (item is LocalDeclarationStatementSyntax)
                            {
                                var lds = item as LocalDeclarationStatementSyntax;

                                // Never hoist 'using'/'await using' declarations — splitting
                                // them into a bare declaration + assignment drops the using and
                                // with it deterministic Dispose() at scope end. Likewise never
                                // hoist 'const' locals, which would lose compile-time constness.
                                if (lds.UsingKeyword.IsKind(SyntaxKind.UsingKeyword)
                                    || lds.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword)
                                    || lds.Modifiers.Any(SyntaxKind.ConstKeyword))
                                {
                                    continue;
                                }

                                var ldsDecl = lds.Declaration;

                                if (ldsDecl.Variables.Any() && ldsDecl.Variables.Count <= 1)
                                {
                                    var v = ldsDecl.Variables[0];

                                    if (v.Initializer != null)
                                    {
                                        // `ref`/`scoped` locals cannot be declared apart
                                        // from their initializer, and `stackalloc` is only
                                        // a Span in a declaration initializer (CS8353).
                                        if (ldsDecl.Type is RefTypeSyntax or ScopedTypeSyntax
                                            || v.Initializer.Value.DescendantNodesAndSelf().Any(n =>
                                                n is StackAllocArrayCreationExpressionSyntax
                                                    or ImplicitStackAllocArrayCreationExpressionSyntax))
                                        {
                                            continue;
                                        }

                                        var sym = ctx.GetSymbolInfo(ldsDecl.Type).Symbol;
                                        if (sym == null) continue;

                                        // A ref struct local takes its escape scope from its
                                        // initializer. Declared bare at the top of the method
                                        // it could no longer be assigned a value that refers
                                        // to another local (CS8352).
                                        if (sym is ITypeSymbol { IsRefLikeType: true })
                                            continue;
                                        var typename = sym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

                                        if (typename.Contains("anonymous"))
                                        {
                                            // Can't express anonymous types as explicit declarations — skip this one
                                            continue;
                                        }

                                        var newLocDecl = LocalDeclarationStatement(
                                           VariableDeclaration(
                                            ParseTypeName(typename)
                                               ).WithVariables(SingletonSeparatedList(VariableDeclarator(v.Identifier)))
                                            );

                                        ExpressionStatementSyntax assgn;

                                        if (ldsDecl.Type.IsKind(SyntaxKind.ArrayType))
                                        {
                                            if (v.Initializer.Value.IsKind(SyntaxKind.ArrayInitializerExpression))
                                            {
                                                assgn = ExpressionStatement(
                                                    AssignmentExpression(
                                                        SyntaxKind.SimpleAssignmentExpression, IdentifierName(v.Identifier.Text),
                                                        ArrayCreationExpression(
                                                            (ArrayTypeSyntax)ldsDecl.Type,
                                                            (InitializerExpressionSyntax)v.Initializer.Value)
                                                        )
                                                    );
                                            }
                                            else
                                            {
                                                assgn = ExpressionStatement(
                                                    AssignmentExpression(
                                                        SyntaxKind.SimpleAssignmentExpression, IdentifierName(v.Identifier.Text),
                                                        v.Initializer.Value
                                                    )
                                                    );
                                            }
                                        }
                                        else
                                        {
                                            assgn = ExpressionStatement(
                                            AssignmentExpression(
                                                SyntaxKind.SimpleAssignmentExpression, IdentifierName(v.Identifier.Text), v.Initializer.Value
                                                )
                                            );
                                        }

                                        // If defined already, don't add
                                        bool shouldNotAddDuplicate = false;

                                        foreach (var n in prepareInfo.NodesNewInit)
                                        {
                                            if (n is LocalDeclarationStatementSyntax ldsNode)
                                            {
                                                if (ldsNode.Declaration.Variables.Any())
                                                {
                                                    var nodeV = ldsNode.Declaration.Variables[0];

                                                    if (nodeV != null)
                                                    {
                                                        if (nodeV.Identifier.Text == newLocDecl.Declaration.Variables[0].Identifier.Text)
                                                        {
                                                            shouldNotAddDuplicate = true;
                                                            break;
                                                        }
                                                    }
                                                }
                                            }
                                        }

                                        if (!shouldNotAddDuplicate)
                                        {
                                            prepareInfo.NodesNewInit.Add(newLocDecl);
                                        }

                                        prepareInfo.NodesToReplaceAssgn.Add(assgn);
                                        prepareInfo.NodesToReplace.Add(item);
                                    }
                                }
                                else
                                {
                                    // Multi-declarator (int x, y = ...) — skip, leave in place
                                    continue;
                                }
                            }
                        }

                        if (CanApplyPreparation(node, prepareInfo))
                            MethodPrepareInfo.Add(prepareInfo);
                    }
                }
                return base.VisitMethodDeclaration(node);
            }

            private static bool CanApplyPreparation(
                MethodDeclarationSyntax method,
                MethodPrepareVarDeclInfo prepareInfo)
            {
                if (method.Body == null || prepareInfo.NodesToReplace.Count == 0)
                    return false;

                var initializedDeclarationCount = method.Body.Statements
                    .OfType<LocalDeclarationStatementSyntax>()
                    .Where(statement => !statement.Modifiers.Any(SyntaxKind.ConstKeyword))
                    .Count(statement => statement.Declaration.Variables
                        .Any(variable => variable.Initializer != null));
                if (prepareInfo.NodesToReplace.Count != initializedDeclarationCount)
                    return false;

                if (method.Modifiers.Any(SyntaxKind.AsyncKeyword)
                    || method.ParameterList.Parameters.Any(parameter =>
                        parameter.Modifiers.Any(SyntaxKind.OutKeyword))
                    || method.Body.DescendantNodes().Any(node =>
                        node is YieldStatementSyntax
                        or GotoStatementSyntax
                        or LabeledStatementSyntax))
                {
                    return false;
                }

                if (method.Body.Statements
                    .Where(statement => statement is not LocalDeclarationStatementSyntax)
                    .Any(statement => statement.DescendantNodes().OfType<DeclarationExpressionSyntax>().Any())
                    || method.Body.Statements.OfType<LocalDeclarationStatementSyntax>()
                        .Any(declaration => declaration.Declaration.Type is RefTypeSyntax or ScopedTypeSyntax
                            || declaration.Modifiers.Any(SyntaxKind.ScopedKeyword)))
                {
                    return false;
                }

                // The flattener refuses these as well; do not hoist for nothing.
                if (ControlFlowFlattener.HasEscapingExpressionVariable(method.Body.Statements)
                    || method.ReturnType is RefTypeSyntax)
                {
                    return false;
                }

                var prospectiveExecutableCount = method.Body.Statements.Count(statement =>
                    statement is not LocalDeclarationStatementSyntax
                    && statement is not LocalFunctionStatementSyntax)
                    + prepareInfo.NodesToReplace.Count;
                return prospectiveExecutableCount >= 3;
            }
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
            Options.Validate();
            if (Options.BasicBlocks)
                return await BasicBlockControlFlow.RunAsync(solution, Options, targetPolicy, cancellationToken);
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

                    var docText = await doc.GetTextAsync(cancellationToken);
                    if (IsDataHeavyConstantHelper(docText.ToString()))
                        continue;

                    var docRoot = await doc.GetSyntaxRootAsync(cancellationToken);
                    var docModel = await doc.GetSemanticModelAsync(cancellationToken);
                    if (docRoot == null || docModel == null)
                        continue;

                    var mtdVtor = new MethodBodyPrepareVariableDeclarations(
                        docModel,
                        targetPolicy,
                        docId);
                    var _ = mtdVtor.Visit(docRoot);

                    SyntaxNode hoistedRoot = docRoot;
                    SemanticModel flattenModel = docModel;

                    var hoistedAny = mtdVtor.MethodPrepareInfo.Any(
                        info => info.NodesToReplace.Count > 0);
                    if (hoistedAny)
                    {
                        var documentEditor = await DocumentEditor.CreateAsync(doc, cancellationToken);

                        foreach (var pi in mtdVtor.MethodPrepareInfo)
                        {
                            documentEditor.InsertBefore(pi.NodeHead, pi.NodesNewInit);

                            for (int i = 0; i < pi.NodesToReplace.Count; i++)
                            {
                                var x = pi.NodesToReplace[i];
                                var y = pi.NodesToReplaceAssgn[i];

                                documentEditor.ReplaceNode(x, y);
                            }
                        }

                        var newDoc = documentEditor.GetChangedDocument();
                        var editedRoot = await newDoc.GetSyntaxRootAsync(cancellationToken);
                        var editedModel = await newDoc.GetSemanticModelAsync(cancellationToken);
                        if (editedRoot == null || editedModel == null)
                            continue;
                        hoistedRoot = editedRoot;
                        flattenModel = editedModel;
                    }

                    // Step 2: Flatten control flow into a hierarchical dispatcher.
                    var flattener = new ControlFlowFlattener(
                        targetPolicy,
                        docId,
                        flattenModel,
                        Options);
                    var flattenedRoot = flattener.Visit(hoistedRoot);
                    if (flattenedRoot == null)
                        continue;

                    if (!hoistedAny && flattener.FlattenedCount == 0)
                        continue;

                    // Format the transformed tree without normalizing its structured trivia.
                    // NormalizeWhitespace can reinterpret nonstandard documentation comments
                    // inside method bodies (for example, /** ... **/) and absorb the following
                    // statement into the comment, producing invalid source.
                    var normalizedRoot = Formatter.Format(flattenedRoot, newSln.Workspace);

                    // Step 3: Optionally inject directives to suppress warnings introduced by
                    // obfuscation passes. Keep this limited to pragmas that are valid across
                    // older non-SDK projects such as Rubeus.
                    if (SuppressWarnings)
                    {
                        var firstToken = normalizedRoot.GetFirstToken();
                        if (firstToken != default)
                        {
                            var directiveTrivia = ParseLeadingTrivia(
                                "#pragma warning disable CS0162\r\n");
                            var newLeadingTrivia = directiveTrivia.AddRange(firstToken.LeadingTrivia);
                            normalizedRoot = normalizedRoot.ReplaceToken(
                                firstToken, firstToken.WithLeadingTrivia(newLeadingTrivia));
                        }
                    }

                    newSln = newSln.WithDocumentSyntaxRoot(docId, normalizedRoot);
                }
            }

            return newSln;
        }

        internal static bool IsDataHeavyConstantHelper(string text)
        {
            return text.Length > 250_000
                && text.Contains("private static readonly uint[] _p", StringComparison.Ordinal)
                && text.Contains("private static readonly uint[] _cm", StringComparison.Ordinal)
                && text.Contains("private static readonly uint[] _sa", StringComparison.Ordinal)
                && text.Contains("private static readonly byte[] _mk", StringComparison.Ordinal);
        }

        internal void ApplyOptions(ControlFlowOptions options)
        {
            options.Validate();
            Options = options;
            SuppressWarnings = options.SuppressWarnings;
        }
    }

    public sealed class ControlFlowObfuscationPass : IObfuscationPass
    {
        public string Name => "Control Flow Flattening";
        public string CliName => "control-flow";
        public string Description => "Flattens control flow into varied hierarchical dispatch loops with split state";
        public bool EnabledByDefault => true;
        public PassPhase Phase => PassPhase.Structure;
        public AttributeTargetingSupport AttributeTargeting
            => AttributeTargetingSupport.Targetable;

        public async Task<Solution> ExecuteAsync(PassContext context)
        {
            var options = context.GetOptions<ControlFlowOptions>();
            var pass = new ControlFlowPass(options);
            return await pass.RunPassAsync(
                context.Solution,
                context.CancellationToken,
                context.TargetPolicy);
        }
    }
}
