using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Linq;
using System.Threading.Tasks;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.CodeFixes
{
    public class FixUnintializedVariables
    {
        class UnitializedVaraibleVisitor : CSharpSyntaxRewriter
        {
            public override SyntaxNode? VisitLocalDeclarationStatement(LocalDeclarationStatementSyntax node)
            {
                var decl = node.Declaration;

                if (decl.Variables.Where(v => v.Initializer == null).Any())
                {
                    var newNode = decl;
                    var vv = new SeparatedSyntaxList<VariableDeclaratorSyntax>();

                    for (int i = 0; i < decl.Variables.Count; i++)
                    {
                        var v = decl.Variables[i];

                        // Only add an initializer to declarators that lack one — never
                        // overwrite an existing initializer (that would silently replace
                        // the real value, e.g. `int x = 5, y;` losing the 5).
                        if (v.Initializer == null)
                        {
                            v = v.WithInitializer(EqualsValueClause(
                                    LiteralExpression(
                                        SyntaxKind.DefaultLiteralExpression,
                                        Token(SyntaxKind.DefaultKeyword))));
                        }

                        vv = vv.Add(v);
                    }

                    newNode = newNode.WithVariables(vv);
                    var ret = node.WithDeclaration(newNode);
                    return ret;
                }

                return base.VisitLocalDeclarationStatement(node);
            }
        }

        private static async Task<Solution> RunFixAsync(Solution solution)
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

                    var docRoot = await doc.GetSyntaxRootAsync();
                    if (docRoot == null) continue;

                    var visitor = new UnitializedVaraibleVisitor();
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
    }
}
