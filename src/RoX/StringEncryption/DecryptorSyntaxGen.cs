using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.StringEncryption
{
    public readonly record struct DecryptorDescriptor(string ClassName, string MethodName);

    public static class DecryptorSyntaxGen
    {
        /// <summary>
        /// Generate a full CompilationUnit containing the decryptor class for the given cipher.
        /// </summary>
        public static CompilationUnitSyntax GenerateDecryptorUnit(
            CipherPipeline cipher,
            DecryptorDescriptor descriptor)
        {
            var method = GenerateDecryptMethod(cipher, descriptor);

            var classDecl = ClassDeclaration(descriptor.ClassName)
                .AddModifiers(
                    Token(SyntaxKind.InternalKeyword),
                    Token(SyntaxKind.StaticKeyword))
                .AddMembers(method);

            return CompilationUnit()
                .AddMembers(classDecl)
                .NormalizeWhitespace();
        }

        /// <summary>
        /// Build: RoXStringDecryptor.GetString("encrypted-base64", "key-base64")
        /// </summary>
        public static InvocationExpressionSyntax BuildDecryptorInvocation(
            string encryptedBase64,
            string keyBase64,
            DecryptorDescriptor descriptor)
        {
            return InvocationExpression(
                MemberAccessExpression(
                    SyntaxKind.SimpleMemberAccessExpression,
                    IdentifierName(descriptor.ClassName),
                    IdentifierName(descriptor.MethodName)))
            .WithArgumentList(
                ArgumentList(
                    SeparatedList<ArgumentSyntax>(
                        new SyntaxNodeOrToken[]
                        {
                            Argument(LiteralExpression(
                                SyntaxKind.StringLiteralExpression,
                                Literal(encryptedBase64))),
                            Token(SyntaxKind.CommaToken),
                            Argument(LiteralExpression(
                                SyntaxKind.StringLiteralExpression,
                                Literal(keyBase64)))
                        })));
        }

        public static ElementAccessExpressionSyntax BuildDecryptorCharInvocation(
            string encryptedBase64,
            string keyBase64,
            DecryptorDescriptor descriptor)
        {
            return ElementAccessExpression(
                BuildDecryptorInvocation(encryptedBase64, keyBase64, descriptor),
                BracketedArgumentList(
                    SingletonSeparatedList(
                        Argument(
                            LiteralExpression(
                                SyntaxKind.NumericLiteralExpression,
                                Literal(0))))));
        }

        /// <summary>
        /// Build: string.Format(RoXStringDecryptor.GetString(...), arg0, arg1, ...)
        /// Used for interpolated string encryption.
        /// </summary>
        public static InvocationExpressionSyntax BuildStringFormatInvocation(
            string encryptedFormatBase64,
            string keyBase64,
            IReadOnlyList<ExpressionSyntax> arguments,
            DecryptorDescriptor descriptor)
        {
            var allArgs = new List<SyntaxNodeOrToken>();

            // First argument: the decrypted format string
            allArgs.Add(Argument(BuildDecryptorInvocation(encryptedFormatBase64, keyBase64, descriptor)));

            // Subsequent arguments: the interpolation expressions
            foreach (var arg in arguments)
            {
                allArgs.Add(Token(SyntaxKind.CommaToken));
                allArgs.Add(Argument(arg));
            }

            return InvocationExpression(
                MemberAccessExpression(
                    SyntaxKind.SimpleMemberAccessExpression,
                    PredefinedType(Token(SyntaxKind.StringKeyword)),
                    IdentifierName("Format")))
            .WithArgumentList(
                ArgumentList(
                    SeparatedList<ArgumentSyntax>(allArgs)));
        }

        // ── private helpers ──────────────────────────────────────────────

        private static MethodDeclarationSyntax GenerateDecryptMethod(
            CipherPipeline cipher,
            DecryptorDescriptor descriptor)
        {
            // Parameters: string bufferBase64, string keyBase64
            var bufferParam = Parameter(Identifier("bufferBase64"))
                .WithType(PredefinedType(Token(SyntaxKind.StringKeyword)));

            var keyParam = Parameter(Identifier("keyBase64"))
                .WithType(PredefinedType(Token(SyntaxKind.StringKeyword)));

            // Build the for-loop body statements
            var loopBody = new List<StatementSyntax>();

            // buffer[i] expression — reused in each statement
            var bufferIndexer = ElementAccessExpression(
                IdentifierName("buffer"),
                BracketedArgumentList(
                    SingletonSeparatedList(Argument(IdentifierName("i")))));

            // Apply inverse ops (reversed forward ops, each inverted)
            foreach (var inverseOp in cipher.InverseOps)
            {
                loopBody.Add(GenerateInverseOpStatement(inverseOp, bufferIndexer));
            }

            // XOR with per-string key: buffer[i] ^= key[i % key.Length]
            loopBody.Add(
                ExpressionStatement(
                    AssignmentExpression(
                        SyntaxKind.ExclusiveOrAssignmentExpression,
                        bufferIndexer,
                        ElementAccessExpression(
                            IdentifierName("key"),
                            BracketedArgumentList(
                                SingletonSeparatedList(
                                    Argument(
                                        BinaryExpression(
                                            SyntaxKind.ModuloExpression,
                                            IdentifierName("i"),
                                            MemberAccessExpression(
                                                SyntaxKind.SimpleMemberAccessExpression,
                                                IdentifierName("key"),
                                                IdentifierName("Length"))))))))));

            // for (int i = 0; i < buffer.Length; i++) { ... }
            var forStatement = ForStatement(Block(loopBody))
                .WithDeclaration(
                    VariableDeclaration(PredefinedType(Token(SyntaxKind.IntKeyword)))
                        .WithVariables(SingletonSeparatedList(
                            VariableDeclarator(Identifier("i"))
                                .WithInitializer(EqualsValueClause(
                                    LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(0)))))))
                .WithCondition(
                    BinaryExpression(
                        SyntaxKind.LessThanExpression,
                        IdentifierName("i"),
                        MemberAccessExpression(
                            SyntaxKind.SimpleMemberAccessExpression,
                            IdentifierName("buffer"),
                            IdentifierName("Length"))))
                .WithIncrementors(SingletonSeparatedList<ExpressionSyntax>(
                    PostfixUnaryExpression(SyntaxKind.PostIncrementExpression, IdentifierName("i"))));

            // return System.Text.Encoding.Unicode.GetString(buffer);
            var returnStatement = ReturnStatement(
                InvocationExpression(
                    MemberAccessExpression(
                        SyntaxKind.SimpleMemberAccessExpression,
                        MemberAccessExpression(
                            SyntaxKind.SimpleMemberAccessExpression,
                            MemberAccessExpression(
                                SyntaxKind.SimpleMemberAccessExpression,
                                MemberAccessExpression(
                                    SyntaxKind.SimpleMemberAccessExpression,
                                    IdentifierName("System"),
                                    IdentifierName("Text")),
                                IdentifierName("Encoding")),
                            IdentifierName("Unicode")),
                        IdentifierName("GetString")))
                .WithArgumentList(
                    ArgumentList(SingletonSeparatedList(
                        Argument(IdentifierName("buffer"))))));

            var bufferDecl = LocalDeclarationStatement(
                VariableDeclaration(
                    ArrayType(PredefinedType(Token(SyntaxKind.ByteKeyword)))
                        .WithRankSpecifiers(SingletonList(
                            ArrayRankSpecifier(
                                SingletonSeparatedList<ExpressionSyntax>(
                                    OmittedArraySizeExpression())))))
                .WithVariables(
                    SingletonSeparatedList(
                        VariableDeclarator(Identifier("buffer"))
                            .WithInitializer(
                                EqualsValueClause(
                                    InvocationExpression(
                                        MemberAccessExpression(
                                            SyntaxKind.SimpleMemberAccessExpression,
                                            MemberAccessExpression(
                                                SyntaxKind.SimpleMemberAccessExpression,
                                                IdentifierName("System"),
                                                IdentifierName("Convert")),
                                            IdentifierName("FromBase64String")))
                                    .WithArgumentList(
                                        ArgumentList(
                                            SingletonSeparatedList(
                                                Argument(IdentifierName("bufferBase64"))))))))));

            var keyDecl = LocalDeclarationStatement(
                VariableDeclaration(
                    ArrayType(PredefinedType(Token(SyntaxKind.ByteKeyword)))
                        .WithRankSpecifiers(SingletonList(
                            ArrayRankSpecifier(
                                SingletonSeparatedList<ExpressionSyntax>(
                                    OmittedArraySizeExpression())))))
                .WithVariables(
                    SingletonSeparatedList(
                        VariableDeclarator(Identifier("key"))
                            .WithInitializer(
                                EqualsValueClause(
                                    InvocationExpression(
                                        MemberAccessExpression(
                                            SyntaxKind.SimpleMemberAccessExpression,
                                            MemberAccessExpression(
                                                SyntaxKind.SimpleMemberAccessExpression,
                                                IdentifierName("System"),
                                                IdentifierName("Convert")),
                                            IdentifierName("FromBase64String")))
                                    .WithArgumentList(
                                        ArgumentList(
                                            SingletonSeparatedList(
                                                Argument(IdentifierName("keyBase64"))))))))));

            var body = Block(bufferDecl, keyDecl, forStatement, returnStatement);

            return MethodDeclaration(
                    PredefinedType(Token(SyntaxKind.StringKeyword)),
                    Identifier(descriptor.MethodName))
                .AddModifiers(
                    Token(SyntaxKind.InternalKeyword),
                    Token(SyntaxKind.StaticKeyword))
                .AddParameterListParameters(bufferParam, keyParam)
                .WithBody(body);
        }

        /// <summary>
        /// Generate a single statement: buffer[i] = (byte)(buffer[i] OP operand);
        /// </summary>
        private static StatementSyntax GenerateInverseOpStatement(
            CipherOp inverseOp,
            ExpressionSyntax bufferIndexer)
        {
            ExpressionSyntax innerExpr = inverseOp.Kind switch
            {
                CipherOpKind.XorConst => BinaryExpression(
                    SyntaxKind.ExclusiveOrExpression,
                    bufferIndexer,
                    LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(inverseOp.Operand))),

                CipherOpKind.AddConst => BinaryExpression(
                    SyntaxKind.AddExpression,
                    bufferIndexer,
                    LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(inverseOp.Operand))),

                CipherOpKind.SubConst => BinaryExpression(
                    SyntaxKind.SubtractExpression,
                    bufferIndexer,
                    LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(inverseOp.Operand))),

                CipherOpKind.Not => PrefixUnaryExpression(
                    SyntaxKind.BitwiseNotExpression,
                    bufferIndexer),

                // (buffer[i] << n) | (buffer[i] >> (8 - n))
                CipherOpKind.RotateLeft => BinaryExpression(
                    SyntaxKind.BitwiseOrExpression,
                    ParenthesizedExpression(BinaryExpression(
                        SyntaxKind.LeftShiftExpression,
                        bufferIndexer,
                        LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(inverseOp.Operand)))),
                    ParenthesizedExpression(BinaryExpression(
                        SyntaxKind.RightShiftExpression,
                        bufferIndexer,
                        LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(8 - inverseOp.Operand))))),

                // (buffer[i] >> n) | (buffer[i] << (8 - n))
                CipherOpKind.RotateRight => BinaryExpression(
                    SyntaxKind.BitwiseOrExpression,
                    ParenthesizedExpression(BinaryExpression(
                        SyntaxKind.RightShiftExpression,
                        bufferIndexer,
                        LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(inverseOp.Operand)))),
                    ParenthesizedExpression(BinaryExpression(
                        SyntaxKind.LeftShiftExpression,
                        bufferIndexer,
                        LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(8 - inverseOp.Operand))))),

                _ => bufferIndexer
            };

            // buffer[i] = (byte)(innerExpr);
            return ExpressionStatement(
                AssignmentExpression(
                    SyntaxKind.SimpleAssignmentExpression,
                    bufferIndexer,
                    CastExpression(
                        PredefinedType(Token(SyntaxKind.ByteKeyword)),
                        ParenthesizedExpression(innerExpr))));
        }
    }
}
