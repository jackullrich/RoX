using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace RoX.CodeFixes
{
    public class FixUnbracedIfStatements
    {
        class UnbracedIfStatementVisitor : CSharpSyntaxRewriter
        {
            private readonly ObfuscationTargetPolicy? _targetPolicy;
            private readonly DocumentId? _documentId;
            private readonly SemanticModel? _semanticModel;

            public UnbracedIfStatementVisitor(
                ObfuscationTargetPolicy? targetPolicy = null,
                DocumentId? documentId = null,
                SemanticModel? semanticModel = null)
            {
                _targetPolicy = targetPolicy;
                _documentId = documentId;
                _semanticModel = semanticModel;
            }

            private bool IsSelected(SyntaxNode node)
                => _targetPolicy == null
                    || _targetPolicy.IsSelected(
                        _documentId,
                        node,
                        _semanticModel,
                        "fix-unbraced",
                        enabledByDefault: true);

            // Children are visited first, so the else of an unbraced if and an if
            // nested in an unbraced body are reached too. Returning as soon as the
            // if body was braced left both of those as written.
            public override SyntaxNode? VisitElseClause(ElseClauseSyntax node)
            {
                var visited = (ElseClauseSyntax)base.VisitElseClause(node)!;

                // `else if` is one chain, not an if nested in an else body.
                if (!IsSelected(node) || visited.Statement is BlockSyntax or IfStatementSyntax)
                    return visited;

                var block = WrapInBlock(visited.Statement, visited.ElseKeyword, visited.ElseKeyword.LeadingTrivia);
                return block == null ? visited : visited.WithStatement(block);
            }

            public override SyntaxNode? VisitIfStatement(IfStatementSyntax node)
            {
                var visited = (IfStatementSyntax)base.VisitIfStatement(node)!;
                if (!IsSelected(node) || visited.Statement is BlockSyntax)
                    return visited;

                // In `else if (...)` the line starts at `else`, which carries the indentation.
                var lineStart = node.Parent is ElseClauseSyntax owner
                    ? owner.ElseKeyword.LeadingTrivia
                    : visited.IfKeyword.LeadingTrivia;
                var block = WrapInBlock(visited.Statement, visited.CloseParenToken, lineStart);
                return block == null ? visited : visited.WithStatement(block);
            }

            /// <summary>
            /// Puts braces around an embedded statement without moving anything else:
            /// the statement keeps its own line, indentation and comments, and the
            /// braces take the indentation of the line the if or else starts on.
            /// Returns null when the statement carries a preprocessor directive,
            /// because one pair of braces cannot enclose a body that `#if` splits.
            /// </summary>
            private static BlockSyntax? WrapInBlock(
                StatementSyntax statement,
                SyntaxToken previousToken,
                SyntaxTriviaList lineStart)
            {
                if (statement.ContainsDirectives)
                    return null;

                var endOfLine = previousToken.TrailingTrivia.LastOrDefault(trivia => trivia.IsKind(SyntaxKind.EndOfLineTrivia));
                if (!endOfLine.IsKind(SyntaxKind.EndOfLineTrivia))
                {
                    // if (a) b;  becomes  if (a) { b; }
                    return SyntaxFactory.Block(
                        SyntaxFactory.Token(default, SyntaxKind.OpenBraceToken, SyntaxFactory.TriviaList(SyntaxFactory.Space)),
                        SyntaxFactory.SingletonList(statement.WithLeadingTrivia().WithTrailingTrivia(SyntaxFactory.Space)),
                        SyntaxFactory.Token(default, SyntaxKind.CloseBraceToken, statement.GetTrailingTrivia()));
                }

                var indentation = lineStart.LastOrDefault(trivia => trivia.IsKind(SyntaxKind.WhitespaceTrivia));
                var braceLeading = indentation.IsKind(SyntaxKind.WhitespaceTrivia)
                    ? SyntaxFactory.TriviaList(indentation)
                    : default;

                // The closing brace ends the line the statement ended. When the
                // statement did not end one (`a; else`), it gets a line of its own
                // and the brace is followed by what followed the statement.
                var trailing = statement.GetTrailingTrivia();
                var endsLine = trailing.Any(SyntaxKind.EndOfLineTrivia);
                return SyntaxFactory.Block(
                    SyntaxFactory.Token(braceLeading, SyntaxKind.OpenBraceToken, SyntaxFactory.TriviaList(endOfLine)),
                    SyntaxFactory.SingletonList(endsLine ? statement : statement.WithTrailingTrivia(endOfLine)),
                    SyntaxFactory.Token(
                        braceLeading,
                        SyntaxKind.CloseBraceToken,
                        endsLine ? SyntaxFactory.TriviaList(endOfLine) : trailing));
            }
        }

        private static async Task<Solution> RunFixAsync(
            Solution solution,
            ObfuscationTargetPolicy? targetPolicy = null,
            CancellationToken cancellationToken = default)
        {
            Solution newSln = solution;

            foreach (var projId in newSln.ProjectIds)
            {
                var proj = newSln.GetProject(projId);
                if (proj == null) continue;

                foreach (var docId in proj.DocumentIds)
                {
                    var doc = newSln.GetDocument(docId);
                    if (doc == null) continue;

                    var docRoot = await doc.GetSyntaxRootAsync(cancellationToken);
                    if (docRoot == null) continue;

                    var semanticModel = targetPolicy == null
                        ? null
                        : await doc.GetSemanticModelAsync(cancellationToken);
                    if (targetPolicy != null && semanticModel == null)
                        continue;

                    var visitor = new UnbracedIfStatementVisitor(
                        targetPolicy,
                        docId,
                        semanticModel);
                    var upd = visitor.Visit(docRoot);
                    if (upd != null)
                        newSln = newSln.WithDocumentSyntaxRoot(docId, upd);
                }
            }

            return newSln;
        }

        public static async Task<Solution> FixAsync(Solution sln)
        {
            return await RunFixAsync(sln);
        }

        public static async Task<Solution> FixAsync(
            Solution solution,
            ObfuscationTargetPolicy targetPolicy,
            CancellationToken cancellationToken = default)
        {
            return await RunFixAsync(solution, targetPolicy, cancellationToken);
        }
    }

    public sealed class FixUnbracedIfStatementsPass : IObfuscationPass
    {
        public string Name => "Fix Unbraced If Statements";
        public string CliName => "fix-unbraced";
        public string Description => "Wraps unbraced if/else statements with braces (preprocessing)";
        public bool EnabledByDefault => true;
        public PassPhase Phase => PassPhase.Prepare;
        public AttributeTargetingSupport AttributeTargeting
            => AttributeTargetingSupport.Targetable;

        public async Task<Solution> ExecuteAsync(PassContext context)
        {
            var result = await FixUnbracedIfStatements.FixAsync(
                context.Solution,
                context.TargetPolicy,
                context.CancellationToken);
            return result;
        }
    }
}
