using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;

using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.VMObfuscation
{
    public sealed class MethodStubRewriter : CSharpSyntaxRewriter
    {
        private readonly Dictionary<string, MethodStubInfo> _stubs;
        private readonly SemanticModel _model;

        public int RewrittenCount { get; private set; }

        public MethodStubRewriter(Dictionary<string, MethodStubInfo> stubs, SemanticModel model)
        {
            _stubs = stubs;
            _model = model;
        }

        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            if (node.Body == null)
                return base.VisitMethodDeclaration(node);

            var symbol = _model.GetDeclaredSymbol(node);
            if (symbol == null)
                return base.VisitMethodDeclaration(node);

            var key = GetMethodKey(symbol);
            if (!_stubs.TryGetValue(key, out var stub))
                return base.VisitMethodDeclaration(node);

            RewrittenCount++;

            // Build the Exec call
            var execCall = stub.BuildExecCallExpression();

            StatementSyntax statement;
            if (symbol.ReturnsVoid)
            {
                // void method: just call Exec(...)
                statement = ExpressionStatement(execCall)
                    .WithLeadingTrivia(TriviaList(ElasticSpace))
                    .WithTrailingTrivia(TriviaList(ElasticLineFeed));
            }
            else
            {
                // Non-void: return (ReturnType)Exec(...)
                var returnType = CallTableBuilder.FormatType(symbol.ReturnType);

                var castExpr = CastExpression(
                    ParseTypeName(returnType),
                    execCall);

                statement = ReturnStatement(castExpr)
                    .WithLeadingTrivia(TriviaList(ElasticSpace))
                    .WithTrailingTrivia(TriviaList(ElasticLineFeed));
            }

            // Keep the trivia outside the original braces. A directive after the method
            // (#endif closing a region around it) sits in the next token's leading
            // trivia and needs the line break the old closing brace ended with. Trivia
            // inside the braces goes with the body: eligibility rejects a body with
            // conditional directives, and the closing brace's leading trivia is dropped
            // whenever it holds a directive of any other kind.
            var oldBody = node.Body;
            var closeLeading = oldBody.CloseBraceToken.LeadingTrivia;
            var newBody = Block(SingletonList(statement))
                .WithOpenBraceToken(Token(
                    oldBody.OpenBraceToken.LeadingTrivia,
                    SyntaxKind.OpenBraceToken,
                    TriviaList(ElasticLineFeed)))
                .WithCloseBraceToken(Token(
                    closeLeading.Any(trivia => trivia.IsDirective) ? TriviaList() : closeLeading,
                    SyntaxKind.CloseBraceToken,
                    oldBody.CloseBraceToken.TrailingTrivia));

            return node
                .WithBody(newBody)
                .WithExpressionBody(null)
                .WithSemicolonToken(default);
        }

        // Two methods of one type must never share a key. When they did, the stub of
        // the virtualized one was applied to both, and the pass refused its whole output
        // because the compiled and replaced counts differed. IncludeExplicitInterface
        // keeps `int I.M()` apart from a public `int M()`.
        private static readonly SymbolDisplayFormat MethodKeyFormat = new(
            globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
            memberOptions: SymbolDisplayMemberOptions.IncludeContainingType
                | SymbolDisplayMemberOptions.IncludeParameters
                | SymbolDisplayMemberOptions.IncludeExplicitInterface,
            // IncludeParamsRefOut keeps M(int) apart from M(ref int) and M(in int).
            parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut,
            miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

        internal static string GetMethodKey(IMethodSymbol symbol)
        {
            return symbol.ToDisplayString(MethodKeyFormat);
        }
    }

    public sealed class MethodStubInfo
    {
        public string InterpreterClassName { get; init; } = "";
        public string ExecMethodName { get; init; } = "";
        public string DataClassName { get; init; } = "";
        public int MethodIndex { get; init; }
        public int NumLocals { get; init; }
        public int MaxStack { get; init; }
        public bool IsStatic { get; init; }
        public List<string> ParameterNames { get; init; } = new();

        public InvocationExpressionSyntax BuildExecCallExpression()
        {
            // Build args array: new object[] { this, param0, param1, ... }
            // or for static: new object[] { param0, param1, ... }
            var argsElements = new List<ExpressionSyntax>();
            if (!IsStatic)
                argsElements.Add(ThisExpression());

            foreach (var paramName in ParameterNames)
                argsElements.Add(IdentifierName(paramName));

            var argsArray = ArrayCreationExpression(
                    ArrayType(
                        PredefinedType(Token(SyntaxKind.ObjectKeyword)))
                        .WithRankSpecifiers(SingletonList(
                            ArrayRankSpecifier(SingletonSeparatedList<ExpressionSyntax>(
                                OmittedArraySizeExpression())))),
                    InitializerExpression(
                        SyntaxKind.ArrayInitializerExpression,
                        SeparatedList(argsElements)))
                // Generated syntax is written without necessarily running Formatter. Keep
                // the lexical separator explicit so serialization cannot produce `newobject`.
                .WithNewKeyword(Token(SyntaxKind.NewKeyword).WithTrailingTrivia(Space));

            var arguments = new List<ArgumentSyntax>
            {
                Argument(MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
                    IdentifierName(DataClassName), IdentifierName($"_bc_{MethodIndex}"))),
                Argument(MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
                    IdentifierName(DataClassName), IdentifierName($"_key_{MethodIndex}"))),
                Argument(argsArray),
                Argument(MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
                    IdentifierName(DataClassName), IdentifierName($"_str_{MethodIndex}"))),
                Argument(MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
                    IdentifierName(DataClassName), IdentifierName($"_ct_{MethodIndex}"))),
                Argument(MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
                    IdentifierName(DataClassName), IdentifierName($"_types_{MethodIndex}"))),
                Argument(MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
                    IdentifierName(DataClassName), IdentifierName($"_ex_{MethodIndex}"))),
                Argument(LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(NumLocals))),
                Argument(LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(MaxStack))),
            };

            return InvocationExpression(
                MemberAccessExpression(
                    SyntaxKind.SimpleMemberAccessExpression,
                    IdentifierName(InterpreterClassName),
                    IdentifierName(ExecMethodName)),
                ArgumentList(SeparatedList(arguments)));
        }
    }
}
