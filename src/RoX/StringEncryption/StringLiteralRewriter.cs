using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace RoX.StringEncryption
{
    public sealed class StringLiteralRewriter : CSharpSyntaxRewriter
    {
        private readonly CipherPipeline? _legacyCipher;
        private readonly DecryptorDescriptor _legacyDescriptor;
        private readonly SemanticModel? _model;
        private readonly StringHelperRegistry? _registry;
        private readonly StringEncryptionOptions _options;
        private readonly DocumentId? _documentId;
        private readonly ObfuscationTargetPolicy? _targetPolicy;
        private readonly bool _legacyMode;
        private StringRewriteScope? _currentScope;
        private int _replacedCount;

        public int ReplacedCount => _replacedCount;

        public StringLiteralRewriter(
            CipherPipeline cipher,
            DecryptorDescriptor descriptor,
            SemanticModel? model = null)
            : this(cipher, descriptor, model, documentId: null, targetPolicy: null)
        {
        }

        public StringLiteralRewriter(
            CipherPipeline cipher,
            DecryptorDescriptor descriptor,
            SemanticModel? model,
            DocumentId? documentId,
            ObfuscationTargetPolicy? targetPolicy)
        {
            _legacyCipher = cipher;
            _legacyDescriptor = descriptor;
            _model = model;
            _documentId = documentId;
            _targetPolicy = targetPolicy;
            _options = new StringEncryptionOptions { Profile = StringEncryptionProfile.Legacy };
            _legacyMode = true;
        }

        internal StringLiteralRewriter(
            SemanticModel model,
            StringHelperRegistry registry,
            StringEncryptionOptions options,
            DocumentId documentId,
            ObfuscationTargetPolicy? targetPolicy)
        {
            _model = model;
            _registry = registry;
            _options = options;
            _documentId = documentId;
            _targetPolicy = targetPolicy;
        }

        public override SyntaxNode? VisitBlock(BlockSyntax node)
        {
            if (_legacyMode || _registry == null)
                return base.VisitBlock(node);

            var statements = new List<StatementSyntax>();
            foreach (var statement in node.Statements)
            {
                if (ShouldSuppressStatementScope(statement))
                {
                    statements.Add((StatementSyntax)VisitWithScope(null, statement)!);
                    continue;
                }

                var scope = _registry.CreateScope();
                var rewritten = (StatementSyntax)VisitWithScope(scope, statement)!;
                if (scope.Used)
                    statements.AddRange(scope.BuildDeclarations(_registry.ClassName));
                statements.Add(rewritten);
            }

            return node.WithStatements(SyntaxFactory.List(statements));
        }

        public override SyntaxNode? VisitBinaryExpression(BinaryExpressionSyntax node)
        {
            if (!_legacyMode
                && _registry != null
                && TryGetBinaryStringComparison(node, out var literal, out var other, out var mode)
                && IsStringTyped(other)
                && IsSelected(node)
                && RNG.Roll(_options.CompareProbability))
            {
                var visitedOther = (ExpressionSyntax)Visit(other)!;
                _replacedCount++;
                return _registry.BuildCompareExpression(
                        literal.Token.ValueText,
                        visitedOther,
                        mode,
                        ScopeFor(node))
                    .WithTriviaFrom(node);
            }

            return base.VisitBinaryExpression(node);
        }

        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            if (!_legacyMode
                && _registry != null
                && _model != null
                && IsSelected(node))
            {
                if (TryRewriteEqualsInvocation(node, out var equalsRewrite))
                    return equalsRewrite;

                if (RNG.Roll(_options.SinkProbability)
                    && StringHelperRegistry.TryCreateSinkTarget(
                        _model,
                        node,
                        out var sinkTarget,
                        out var literalArgumentIndex,
                        out var instanceExpression))
                {
                    var literal = (LiteralExpressionSyntax)node.ArgumentList.Arguments[literalArgumentIndex].Expression;
                    var forwarded = new List<ExpressionSyntax>();

                    if (!sinkTarget.IsStatic && instanceExpression != null)
                        forwarded.Add((ExpressionSyntax)Visit(instanceExpression)!);

                    for (var i = 0; i < node.ArgumentList.Arguments.Count; i++)
                    {
                        if (i == literalArgumentIndex)
                            continue;

                        forwarded.Add((ExpressionSyntax)Visit(node.ArgumentList.Arguments[i].Expression)!);
                    }

                    _replacedCount++;
                    return _registry.BuildSinkInvocation(
                            sinkTarget,
                            literal.Token.ValueText,
                            forwarded,
                            ScopeFor(node))
                        .WithTriviaFrom(node);
                }
            }

            return base.VisitInvocationExpression(node);
        }

        public override SyntaxNode? VisitLiteralExpression(LiteralExpressionSyntax node)
        {
            if (StringEncryptionFilter.ShouldSkip(node))
                return base.VisitLiteralExpression(node);

            if (!IsSelected(node))
                return base.VisitLiteralExpression(node);

            bool isCharacterLiteral = node.IsKind(SyntaxKind.CharacterLiteralExpression);
            string plainText = node.Token.ValueText;

            _replacedCount++;

            if (_legacyMode)
                return BuildLegacyLiteralExpression(plainText, isCharacterLiteral);

            if (_registry == null)
                return node;

            return isCharacterLiteral
                ? _registry.BuildCharExpression(plainText, ScopeFor(node)).WithTriviaFrom(node)
                : _registry.BuildStringExpression(plainText, ScopeFor(node)).WithTriviaFrom(node);
        }

        public override SyntaxNode? VisitInterpolatedStringExpression(InterpolatedStringExpressionSyntax node)
        {
            if (_model == null || !InterpolationContracts.HasTrustedDefaultHandler(_model.Compilation))
                return node;

            if (StringEncryptionFilter.ShouldSkip(node))
                return base.VisitInterpolatedStringExpression(node);

            if (!IsSelected(node))
                return base.VisitInterpolatedStringExpression(node);

            // Converting to string.Format(...) yields a string. If the interpolated
            // string is consumed as FormattableString / IFormattable (e.g. EF Core's
            // FromSqlInterpolated, or culture-deferred formatting) this changes
            // behavior or fails to compile, so leave those untouched.
            if (IsFormattableTarget(node))
                return base.VisitInterpolatedStringExpression(node);

            var formatBuilder = new StringBuilder();
            var interpolationExpressions = new List<ExpressionSyntax>();

            // In `$"..."` and `$@"..."` a literal brace is written doubled and the
            // text token keeps it doubled, which is already what a composite format
            // string needs. Raw strings (`$"""..."""`) hold braces as plain text, so
            // only there do they have to be escaped for string.Format.
            var isRaw = node.StringStartToken.IsKind(SyntaxKind.InterpolatedSingleLineRawStringStartToken)
                || node.StringStartToken.IsKind(SyntaxKind.InterpolatedMultiLineRawStringStartToken);

            foreach (var content in node.Contents)
            {
                if (content is InterpolatedStringTextSyntax textPart)
                {
                    var text = textPart.TextToken.ValueText;
                    formatBuilder.Append(isRaw
                        ? text.Replace("{", "{{").Replace("}", "}}")
                        : text);
                }
                else if (content is InterpolationSyntax interp)
                {
                    formatBuilder.Append('{');
                    formatBuilder.Append(interpolationExpressions.Count);

                    if (interp.AlignmentClause != null)
                    {
                        // The alignment is written into the format string as a number,
                        // so it must be known now; `{x,Width}` would otherwise leave
                        // the name `Width` in the format string.
                        if (_model?.GetConstantValue(interp.AlignmentClause.Value).Value is not int alignment)
                            return base.VisitInterpolatedStringExpression(node);

                        formatBuilder.Append(',');
                        formatBuilder.Append(alignment.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }

                    if (interp.FormatClause != null)
                    {
                        // A brace inside a format specifier cannot be carried into a
                        // composite format item unchanged.
                        var format = interp.FormatClause.FormatStringToken.ValueText;
                        if (format.Contains('{') || format.Contains('}'))
                            return base.VisitInterpolatedStringExpression(node);

                        formatBuilder.Append(':');
                        formatBuilder.Append(format);
                    }

                    formatBuilder.Append('}');
                    interpolationExpressions.Add(interp.Expression);
                }
            }

            string formatString = formatBuilder.ToString();
            if (string.IsNullOrEmpty(formatString))
                return node;

            _replacedCount++;

            if (_legacyMode)
                return BuildLegacyStringFormatInvocation(formatString, interpolationExpressions);

            if (_registry == null)
                return node;

            var formatExpression = _registry.BuildStringExpression(formatString, ScopeFor(node));
            var visitedArgs = interpolationExpressions
                .Select(expression => (ExpressionSyntax)Visit(expression)!)
                .ToList();

            return BuildStringFormatInvocation(formatExpression, visitedArgs).WithTriviaFrom(node);
        }

        public override SyntaxNode? VisitInterpolation(InterpolationSyntax node)
        {
            var visited = (InterpolationSyntax)base.VisitInterpolation(node)!;

            // When a literal/comparison inside an interpolation hole is rewritten to a
            // helper call, the resulting expression often starts with a `global::`
            // qualifier. Inside an interpolation hole the first unparenthesized ':'
            // begins a format specifier, so `{global::Helper.X()}` parses as expression
            // `global` with format `:Helper...` (CS0103). Parenthesizing the rewritten
            // expression keeps the ':' out of format-specifier position.
            if (!ReferenceEquals(visited.Expression, node.Expression)
                && visited.Expression is not ParenthesizedExpressionSyntax)
            {
                return visited.WithExpression(
                    SyntaxFactory.ParenthesizedExpression(visited.Expression));
            }

            return visited;
        }

        public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node)
        {
            return VisitWithTemporaryScope(null, () => base.VisitParenthesizedLambdaExpression(node));
        }

        public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node)
        {
            return VisitWithTemporaryScope(null, () => base.VisitSimpleLambdaExpression(node));
        }

        public override SyntaxNode? VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node)
        {
            return VisitWithTemporaryScope(null, () => base.VisitAnonymousMethodExpression(node));
        }

        public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node)
        {
            return VisitWithTemporaryScope(null, () => base.VisitLocalFunctionStatement(node));
        }

        /// <summary>
        /// The statement scope, when a state-bound wrapper may stand in for
        /// <paramref name="node"/>. The scope is a rolling key shared by every
        /// state-bound call in the statement, so it is only usable where the call is
        /// proven to run exactly once per statement; otherwise the caller gets null
        /// and emits a self-contained wrapper.
        /// </summary>
        private StringRewriteScope? ScopeFor(SyntaxNode node)
        {
            return _currentScope != null && EvaluationOrder.RunsOncePerStatement(node, _model)
                ? _currentScope
                : null;
        }

        private SyntaxNode? VisitWithScope(StringRewriteScope? scope, SyntaxNode node)
        {
            var previous = _currentScope;
            _currentScope = scope;
            try
            {
                return Visit(node);
            }
            finally
            {
                _currentScope = previous;
            }
        }

        private SyntaxNode? VisitWithTemporaryScope(StringRewriteScope? scope, Func<SyntaxNode?> visit)
        {
            var previous = _currentScope;
            _currentScope = scope;
            try
            {
                return visit();
            }
            finally
            {
                _currentScope = previous;
            }
        }

        private bool IsSelected(SyntaxNode node)
        {
            if (_targetPolicy == null)
                return true;

            if (_documentId == null || _model == null)
                return false;

            return _targetPolicy.IsSelected(
                _documentId,
                node,
                _model,
                "string-encrypt",
                enabledByDefault: true);
        }

        private bool TryRewriteEqualsInvocation(
            InvocationExpressionSyntax node,
            out ExpressionSyntax rewritten)
        {
            rewritten = node;

            if (!RNG.Roll(_options.CompareProbability))
                return false;

            if (node.ArgumentList.Arguments.Count != 1
                || node.ArgumentList.Arguments[0].NameColon != null
                || node.Expression is not MemberAccessExpressionSyntax memberAccess
                || memberAccess.Name.Identifier.ValueText != "Equals")
            {
                return false;
            }

            var argument = node.ArgumentList.Arguments[0].Expression;
            var receiver = memberAccess.Expression;

            if (receiver is LiteralExpressionSyntax receiverLiteral
                && receiverLiteral.IsKind(SyntaxKind.StringLiteralExpression)
                && !StringEncryptionFilter.ShouldSkip(receiverLiteral)
                && argument is not LiteralExpressionSyntax
                && IsStringTyped(argument))
            {
                var visitedArgument = (ExpressionSyntax)Visit(argument)!;
                _replacedCount++;
                rewritten = _registry!.BuildCompareExpression(
                        receiverLiteral.Token.ValueText,
                        visitedArgument,
                        CompareProxyMode.LiteralEquals,
                        ScopeFor(node))
                    .WithTriviaFrom(node);
                return true;
            }

            if (argument is LiteralExpressionSyntax argumentLiteral
                && argumentLiteral.IsKind(SyntaxKind.StringLiteralExpression)
                && !StringEncryptionFilter.ShouldSkip(argumentLiteral)
                && receiver is not LiteralExpressionSyntax
                && IsStringTyped(receiver))
            {
                var visitedReceiver = (ExpressionSyntax)Visit(receiver)!;
                _replacedCount++;
                rewritten = _registry!.BuildCompareExpression(
                        argumentLiteral.Token.ValueText,
                        visitedReceiver,
                        CompareProxyMode.InstanceEquals,
                        ScopeFor(node))
                    .WithTriviaFrom(node);
                return true;
            }

            return false;
        }

        private static bool TryGetBinaryStringComparison(
            BinaryExpressionSyntax node,
            out LiteralExpressionSyntax literal,
            out ExpressionSyntax other,
            out CompareProxyMode mode)
        {
            literal = null!;
            other = null!;
            mode = CompareProxyMode.BinaryEquals;

            if (!node.IsKind(SyntaxKind.EqualsExpression) && !node.IsKind(SyntaxKind.NotEqualsExpression))
                return false;

            mode = node.IsKind(SyntaxKind.NotEqualsExpression)
                ? CompareProxyMode.BinaryNotEquals
                : CompareProxyMode.BinaryEquals;

            if (node.Left is LiteralExpressionSyntax leftLiteral
                && leftLiteral.IsKind(SyntaxKind.StringLiteralExpression)
                && !StringEncryptionFilter.ShouldSkip(leftLiteral)
                && node.Right is not LiteralExpressionSyntax)
            {
                literal = leftLiteral;
                other = node.Right;
                return true;
            }

            if (node.Right is LiteralExpressionSyntax rightLiteral
                && rightLiteral.IsKind(SyntaxKind.StringLiteralExpression)
                && !StringEncryptionFilter.ShouldSkip(rightLiteral)
                && node.Left is not LiteralExpressionSyntax)
            {
                literal = rightLiteral;
                other = node.Left;
                return true;
            }

            return false;
        }

        private SyntaxNode BuildLegacyLiteralExpression(string plainText, bool isCharacterLiteral)
        {
            var (encryptedBase64, keyBase64) = EncryptLegacy(plainText);
            return isCharacterLiteral
                ? DecryptorSyntaxGen.BuildDecryptorCharInvocation(encryptedBase64, keyBase64, _legacyDescriptor)
                : DecryptorSyntaxGen.BuildDecryptorInvocation(encryptedBase64, keyBase64, _legacyDescriptor);
        }

        private InvocationExpressionSyntax BuildLegacyStringFormatInvocation(
            string formatString,
            IReadOnlyList<ExpressionSyntax> arguments)
        {
            var (encryptedBase64, keyBase64) = EncryptLegacy(formatString);
            return DecryptorSyntaxGen.BuildStringFormatInvocation(
                encryptedBase64,
                keyBase64,
                arguments,
                _legacyDescriptor);
        }

        private (string encryptedBase64, string keyBase64) EncryptLegacy(string plainText)
        {
            int keySize = RNG.NextInt32(4, 17);
            byte[] key = new byte[keySize];
            RNG.NextBytes(key);

            byte[] encrypted = _legacyCipher!.Encrypt(plainText, key);
            return (Convert.ToBase64String(encrypted), Convert.ToBase64String(key));
        }

        private static InvocationExpressionSyntax BuildStringFormatInvocation(
            ExpressionSyntax formatExpression,
            IReadOnlyList<ExpressionSyntax> arguments)
        {
            var allArgs = new List<ArgumentSyntax> { SyntaxFactory.Argument(formatExpression) };
            allArgs.AddRange(arguments.Select(SyntaxFactory.Argument));

            return SyntaxFactory.InvocationExpression(
                SyntaxFactory.MemberAccessExpression(
                    SyntaxKind.SimpleMemberAccessExpression,
                    SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.StringKeyword)),
                    SyntaxFactory.IdentifierName("Format")),
                SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList(allArgs)));
        }

        private static bool ShouldSuppressStatementScope(StatementSyntax statement)
        {
            return statement is IfStatementSyntax
                or ForStatementSyntax
                or ForEachStatementSyntax
                or ForEachVariableStatementSyntax
                or WhileStatementSyntax
                or DoStatementSyntax
                or SwitchStatementSyntax
                or TryStatementSyntax
                or LockStatementSyntax
                or UsingStatementSyntax
                or FixedStatementSyntax
                or CheckedStatementSyntax
                or UnsafeStatementSyntax
                // `goto` to the label would skip the scope declarations emitted
                // before the statement and reuse an already advanced key.
                or LabeledStatementSyntax
                or LocalFunctionStatementSyntax;
        }

        // True when the expression's static type is System.String. The compare/Equals
        // proxies forward this operand to a helper whose parameter is typed string, so a
        // non-string operand (e.g. bool.Equals("x") via object.Equals) would not convert
        // (CS1503); such comparisons also are not string-value comparisons to begin with.
        private bool IsStringTyped(ExpressionSyntax expression)
        {
            if (_model == null)
                return false;

            return _model.GetTypeInfo(expression).Type?.SpecialType == SpecialType.System_String;
        }

        private bool IsFormattableTarget(InterpolatedStringExpressionSyntax node)
        {
            if (_model == null)
                return false;

            var converted = _model.GetTypeInfo(node).ConvertedType;
            if (converted == null)
                return false;

            return (converted.Name == "FormattableString" || converted.Name == "IFormattable")
                && converted.ContainingNamespace?.ToDisplayString() == "System";
        }
    }
}
