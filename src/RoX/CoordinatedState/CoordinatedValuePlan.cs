using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using RoX.ConstantEncoding;
using RoX.ControlFlow;
using RoX.StringEncryption;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.CoordinatedState
{
    internal sealed class CoordinatedValuePlan : IBlockValuePlan
    {
        private const string Annotation = "RoX.CoordinatedState.Value";
        private readonly Dictionary<TextSpan, int> _positions;
        private readonly object[] _values;
        private readonly CoordinatedHelpers _helpers;
        internal int Strings { get; }
        internal int Integers => _values.Length - Strings;
        internal int Words { get; }

        private CoordinatedValuePlan(List<(TextSpan Span, object Value)> sites, CoordinatedHelpers helpers)
        {
            _positions = sites.Select((site, index) => (site.Span, index)).ToDictionary(p => p.Span, p => p.index);
            _values = sites.Select(s => s.Value).ToArray();
            Strings = _values.OfType<string>().Count();
            Words = _values.OfType<string>().Sum(s => s.Length);
            _helpers = helpers;
        }

        internal static CoordinatedValuePlan? TryCreate(MethodDeclarationSyntax method, SemanticModel model,
            CoordinatedStateOptions options, CoordinatedHelpers helpers)
        {
            if (method.Body?.Statements.Count is not int count || count < 2 || count > options.MaxStatements
                || method.Body.Statements.Any(s => s is not (LocalDeclarationStatementSyntax or ExpressionStatementSyntax
                    or ReturnStatementSyntax or ThrowStatementSyntax or EmptyStatementSyntax))) return null;
            // The first version only lifts primitive storage. Other types retain
            // their independent helper path rather than broadening lifetime rules.
            foreach (var variable in method.Body.DescendantNodes().OfType<VariableDeclaratorSyntax>())
                if (model.GetDeclaredSymbol(variable) is not ILocalSymbol local || !Primitive(local.Type)
                    || local.Type.IsReferenceType && local.NullableAnnotation == NullableAnnotation.Annotated) return null;
            var sites = new List<(TextSpan, object)>();
            foreach (var literal in method.Body.DescendantNodes().OfType<LiteralExpressionSyntax>())
            {
                var info = model.GetTypeInfo(literal);
                bool text = info.Type?.SpecialType == SpecialType.System_String && !StringEncryptionFilter.ShouldSkip(literal);
                bool integer = info.Type?.SpecialType == SpecialType.System_Int32 && literal.Token.Value is int
                    && !ConstantEncodingFilter.ShouldSkip(literal, model, 0);
                if ((!text && !integer) || !SymbolEqualityComparer.Default.Equals(info.Type, info.ConvertedType)
                    || !WholeValueBoundary(literal, model) || !EvaluationOrder.RunsOncePerStatement(literal, model)) continue;
                object value = text ? literal.Token.ValueText : (int)literal.Token.Value!;
                if (value is string { Length: > 4096 }) return null;
                sites.Add((literal.Span, value));
                if (sites.Count > options.MaxSites) return null;
            }
            var plan = new CoordinatedValuePlan(sites, helpers);
            return plan.Strings > 0 && plan.Integers > 0 && helpers.CanReserve(sites.Count, plan.Words) ? plan : null;
        }

        private static bool Primitive(ITypeSymbol type) => type.SpecialType is SpecialType.System_String
            or SpecialType.System_Boolean or SpecialType.System_Char or SpecialType.System_Byte or SpecialType.System_SByte
            or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32
            or SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Single or SpecialType.System_Double
            or SpecialType.System_Decimal;

        private static bool WholeValueBoundary(LiteralExpressionSyntax literal, SemanticModel model)
        {
            // A leaf inside a folded expression can affect overload resolution or
            // string identity even when the leaf's own ConvertedType is unchanged.
            return literal.Parent switch
            {
                EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax } => true,
                ReturnStatementSyntax => true,
                ArgumentSyntax argument => model.GetOperation(argument) is IArgumentOperation { Parameter.RefKind: RefKind.None },
                AssignmentExpressionSyntax assignment when assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                    && assignment.Right == literal => model.GetOperation(assignment) is ISimpleAssignmentOperation operation
                        && SymbolEqualityComparer.Default.Equals(operation.Target.Type, model.GetTypeInfo(literal).Type),
                _ => false
            };
        }

        public LiteralExpressionSyntax Mark(LiteralExpressionSyntax original) => _positions.TryGetValue(original.Span, out int id)
            ? original.WithAdditionalAnnotations(new SyntaxAnnotation(Annotation, id.ToString(CultureInfo.InvariantCulture))) : original;

        public BlockSyntax Bind(BlockSyntax payload, BlockStateBinding state) => (BlockSyntax)new Binder(this, state).Visit(payload)!;

        private sealed class Binder : CSharpSyntaxRewriter
        {
            private readonly CoordinatedValuePlan _plan;
            private readonly BlockStateBinding _state;
            internal Binder(CoordinatedValuePlan plan, BlockStateBinding state) { _plan = plan; _state = state; }
            public override SyntaxNode? VisitLiteralExpression(LiteralExpressionSyntax node)
            {
                var annotation = node.GetAnnotations(Annotation).SingleOrDefault();
                if (annotation?.Data == null) return node;
                object value = _plan._values[int.Parse(annotation.Data, CultureInfo.InvariantCulture)];
                ExpressionSyntax data;
                string method;
                if (value is string text)
                {
                    method = "S";
                    data = ParseExpression("global::" + _plan._helpers.Name + "." + _plan._helpers.Add(text, _state.ExpectedState));
                }
                else
                {
                    method = "I";
                    data = ParseExpression(((int)value ^ _state.ExpectedState).ToString(CultureInfo.InvariantCulture));
                }
                return InvocationExpression(ParseExpression("global::" + _plan._helpers.Name + "." + method),
                    ArgumentList(SeparatedList(new[] { Argument(_state.RuntimeState.WithoutTrivia()), Argument(data) }))).WithTriviaFrom(node);
            }
        }
    }
}
