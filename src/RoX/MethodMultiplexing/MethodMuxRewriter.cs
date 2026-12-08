using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Text;
using System;
using System.Collections.Generic;
using System.Linq;

using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.MethodMultiplexing
{
    /// <summary>
    /// Applies one document's share of a <see cref="MuxProjectPlan"/>: rewrites the
    /// planned call sites, then folds each group's declarations into one method.
    /// Call sites are rewritten bottom-up first, so a body that calls another merged
    /// method (or itself) already carries the new call when it is moved.
    /// </summary>
    internal sealed class MethodMuxRewriter : CSharpSyntaxRewriter
    {
        internal const string GraphAnnotation = "RoX.MethodMux.Graph";
        private const string MemberAnnotationKind = "RoX.MethodMux.Member";

        private readonly Dictionary<TextSpan, (MuxGroupPlan Group, MuxMemberPlan Member)> _callSites;
        private readonly Dictionary<TextSpan, (MuxGroupPlan Group, int MemberIndex)> _declarations;
        private readonly Dictionary<TextSpan, List<MuxGroupPlan>> _groupsByTypeSpan;

        public int RewrittenCallSiteCount { get; private set; }
        public int MergedGroupCount { get; private set; }

        public MethodMuxRewriter(DocumentId documentId, IEnumerable<MuxGroupPlan> groups)
        {
            _callSites = new Dictionary<TextSpan, (MuxGroupPlan, MuxMemberPlan)>();
            _declarations = new Dictionary<TextSpan, (MuxGroupPlan, int)>();
            _groupsByTypeSpan = new Dictionary<TextSpan, List<MuxGroupPlan>>();

            foreach (var group in groups)
            {
                foreach (var member in group.Members)
                {
                    foreach (var site in member.CallSites)
                    {
                        if (site.DocumentId == documentId)
                            _callSites[site.InvocationSpan] = (group, member);
                    }
                }

                if (group.DocumentId != documentId)
                    continue;

                for (var i = 0; i < group.Members.Count; i++)
                    _declarations[group.Members[i].DeclarationSpan] = (group, i);

                if (!_groupsByTypeSpan.TryGetValue(group.TypeSpan, out var hosted))
                    _groupsByTypeSpan[group.TypeSpan] = hosted = new List<MuxGroupPlan>();
                hosted.Add(group);
            }
        }

        public int PlannedCallSiteCount => _callSites.Count;
        public int PlannedGroupCount => _groupsByTypeSpan.Values.Sum(groups => groups.Count);
        public bool HasWork => _callSites.Count > 0 || _declarations.Count > 0;

        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            var originalSpan = node.Span;
            var visited = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;

            if (!_callSites.TryGetValue(originalSpan, out var site))
                return visited;

            var mergedName = Identifier(site.Group.MergedName);
            ExpressionSyntax callee;
            switch (visited.Expression)
            {
                case IdentifierNameSyntax identifier:
                    callee = IdentifierName(mergedName).WithTriviaFrom(identifier);
                    break;
                case MemberAccessExpressionSyntax access:
                    callee = access.WithName(IdentifierName(mergedName).WithTriviaFrom(access.Name));
                    break;
                case MemberBindingExpressionSyntax binding:
                    callee = binding.WithName(IdentifierName(mergedName).WithTriviaFrom(binding.Name));
                    break;
                default:
                    // The planner only records these three shapes.
                    throw new InvalidOperationException(
                        "method-mux planned a call site with an unsupported callee shape.");
            }

            // The selector is always the first positional argument. Original
            // arguments keep their order (and so their evaluation order); named
            // arguments are pointed at the merged parameter names.
            var nodesAndTokens = new List<SyntaxNodeOrToken>
            {
                Argument(site.Group.Dispatch == MethodMuxDispatch.Plain
                    ? LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(site.Member.Selector))
                    : ParseExpression(site.Group.EncodeSelector(site.Member.Selector).ToString(System.Globalization.CultureInfo.InvariantCulture))),
            };

            foreach (var argument in visited.ArgumentList.Arguments)
            {
                nodesAndTokens.Add(Token(SyntaxKind.CommaToken).WithTrailingTrivia(ElasticSpace));
                nodesAndTokens.Add(RemapNamedArgument(argument, site.Group, site.Member));
            }

            RewrittenCallSiteCount++;
            return visited
                .WithExpression(callee)
                .WithArgumentList(visited.ArgumentList.WithArguments(
                    SeparatedList<ArgumentSyntax>(nodesAndTokens)));
        }

        private static ArgumentSyntax RemapNamedArgument(
            ArgumentSyntax argument,
            MuxGroupPlan group,
            MuxMemberPlan member)
        {
            if (argument.NameColon == null)
                return argument;

            var name = argument.NameColon.Name.Identifier.ValueText;
            for (var i = 0; i < member.ParameterNames.Count; i++)
            {
                if (member.ParameterNames[i] != name)
                    continue;

                var synthetic = group.SyntheticParameterNames[i];
                return synthetic == null
                    ? argument
                    : argument.WithNameColon(argument.NameColon.WithName(
                        IdentifierName(synthetic).WithTriviaFrom(argument.NameColon.Name)));
            }

            throw new InvalidOperationException(
                "method-mux planned a named argument that matches no parameter.");
        }

        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            var originalSpan = node.Span;
            var visited = base.VisitMethodDeclaration(node)!;

            return _declarations.TryGetValue(originalSpan, out var entry)
                ? visited.WithAdditionalAnnotations(new SyntaxAnnotation(
                    MemberAnnotationKind,
                    entry.Group.Id + ":" + entry.MemberIndex))
                : visited;
        }

        public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax node)
            => MergeMembers(node.Span, (TypeDeclarationSyntax)base.VisitClassDeclaration(node)!);

        public override SyntaxNode? VisitStructDeclaration(StructDeclarationSyntax node)
            => MergeMembers(node.Span, (TypeDeclarationSyntax)base.VisitStructDeclaration(node)!);

        private TypeDeclarationSyntax MergeMembers(TextSpan originalSpan, TypeDeclarationSyntax visited)
        {
            if (!_groupsByTypeSpan.TryGetValue(originalSpan, out var groups))
                return visited;

            var located = new Dictionary<(int GroupId, int MemberIndex), MethodDeclarationSyntax>();
            foreach (var member in visited.Members)
            {
                if (member is MethodDeclarationSyntax method && TryReadAnnotation(method, out var key))
                    located[key] = method;
            }

            var mergedByGroup = new Dictionary<int, MethodDeclarationSyntax>();
            foreach (var group in groups)
            {
                var members = new MethodDeclarationSyntax[group.Members.Count];
                for (var i = 0; i < members.Length; i++)
                {
                    if (!located.TryGetValue((group.Id, i), out var method))
                    {
                        throw new InvalidOperationException(
                            "method-mux could not locate a planned group member.");
                    }

                    members[i] = method;
                }

                mergedByGroup[group.Id] = BuildMergedMethod(group, members);
                MergedGroupCount++;
            }

            var newMembers = new List<MemberDeclarationSyntax>(visited.Members.Count);
            foreach (var member in visited.Members)
            {
                if (member is MethodDeclarationSyntax method && TryReadAnnotation(method, out var key))
                {
                    // The earliest member's slot holds the merged method; the others
                    // are dropped. None of them carries a directive (the planner
                    // refuses those), so removing them cannot unbalance one.
                    if (key.MemberIndex == 0)
                        newMembers.Add(mergedByGroup[key.GroupId]);
                    continue;
                }

                newMembers.Add(member);
            }

            return visited.WithMembers(List(newMembers));
        }

        private static bool TryReadAnnotation(
            MethodDeclarationSyntax method,
            out (int GroupId, int MemberIndex) key)
        {
            key = default;
            var annotation = method.GetAnnotations(MemberAnnotationKind).FirstOrDefault();
            if (annotation?.Data == null)
                return false;

            var parts = annotation.Data.Split(':');
            if (parts.Length != 2
                || !int.TryParse(parts[0], out var groupId)
                || !int.TryParse(parts[1], out var memberIndex))
            {
                return false;
            }

            key = (groupId, memberIndex);
            return true;
        }

        private static MethodDeclarationSyntax BuildMergedMethod(
            MuxGroupPlan group,
            IReadOnlyList<MethodDeclarationSyntax> members)
        {
            // Every member sits in the same type declaration and directive-free
            // segment, so the slot member's type syntax means the same thing for all
            // of them.
            var slot = members[0];

            var parameters = new List<ParameterSyntax>
            {
                Parameter(Identifier(group.SelectorName))
                    .WithType(PredefinedType(
                        Token(SyntaxKind.IntKeyword).WithTrailingTrivia(ElasticSpace))),
            };

            for (var i = 0; i < group.SyntheticParameterNames.Count; i++)
            {
                var slotParameter = slot.ParameterList.Parameters[i];
                var synthetic = group.SyntheticParameterNames[i];
                parameters.Add(Parameter(synthetic == null
                        ? slotParameter.Identifier.WithoutTrivia()
                        : Identifier(synthetic))
                    .WithType(slotParameter.Type!.WithoutTrivia().WithTrailingTrivia(ElasticSpace)));
            }

            var sections = new List<SwitchSectionSyntax>();
            foreach (var memberIndex in group.CaseOrder)
            {
                var block = BuildCaseBlock(group, group.Members[memberIndex], members[memberIndex]);
                sections.Add(SwitchSection(
                    SingletonList<SwitchLabelSyntax>(CaseSwitchLabel(LiteralExpression(
                            SyntaxKind.NumericLiteralExpression,
                            Literal(group.Members[memberIndex].Selector)))
                        .WithKeyword(Token(SyntaxKind.CaseKeyword).WithTrailingTrivia(ElasticSpace))),
                    SingletonList<StatementSyntax>(block)));
            }

            // An unknown selector is a defect, never a silent no-op.
            sections.Add(SwitchSection(
                SingletonList<SwitchLabelSyntax>(DefaultSwitchLabel()),
                SingletonList<StatementSyntax>(ThrowStatement(
                    ObjectCreationExpression(
                            ParseTypeName("global::System.InvalidOperationException"))
                        .WithNewKeyword(Token(SyntaxKind.NewKeyword).WithTrailingTrivia(ElasticSpace))
                        .WithArgumentList(ArgumentList()))
                    .WithThrowKeyword(Token(SyntaxKind.ThrowKeyword).WithTrailingTrivia(ElasticSpace)))));

            var modifiers = new List<SyntaxToken>
            {
                Token(SyntaxKind.PrivateKeyword).WithTrailingTrivia(ElasticSpace),
            };
            if (group.IsStatic)
                modifiers.Add(Token(SyntaxKind.StaticKeyword).WithTrailingTrivia(ElasticSpace));

            ExpressionSyntax selector = IdentifierName(group.SelectorName);
            if (group.Dispatch != MethodMuxDispatch.Plain)
                selector = ParseExpression("unchecked((" + group.SelectorName + " ^ "
                    + group.SelectorXor.ToString(System.Globalization.CultureInfo.InvariantCulture) + ") + "
                    + group.SelectorOffset.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
            StatementSyntax dispatch = SwitchStatement(selector, List(sections));
            if (group.Dispatch == MethodMuxDispatch.IfElse)
            {
                dispatch = sections[^1].Statements.Single();
                for (int i = sections.Count - 2; i >= 0; i--)
                {
                    var value = ((CaseSwitchLabelSyntax)sections[i].Labels.Single()).Value;
                    dispatch = IfStatement(BinaryExpression(SyntaxKind.EqualsExpression,
                        selector, value), sections[i].Statements.Single(), ElseClause(dispatch));
                }
            }
            var body = Block(dispatch);

            // Comments on the slot member described only one of the merged methods
            // (and XML docs would name the wrong parameters), so only its layout
            // trivia is kept.
            var leadingTrivia = TriviaList(slot.GetLeadingTrivia().Where(trivia =>
                trivia.IsKind(SyntaxKind.WhitespaceTrivia)
                || trivia.IsKind(SyntaxKind.EndOfLineTrivia)));

            var merged = MethodDeclaration(
                    slot.ReturnType.WithoutTrivia().WithTrailingTrivia(ElasticSpace),
                    Identifier(group.MergedName))
                .WithModifiers(TokenList(modifiers))
                .WithParameterList(ParameterList(SeparatedList(parameters)))
                .WithBody(body)
                .WithLeadingTrivia(leadingTrivia)
                .WithTrailingTrivia(slot.GetTrailingTrivia().Where(trivia =>
                    trivia.IsKind(SyntaxKind.WhitespaceTrivia)
                    || trivia.IsKind(SyntaxKind.EndOfLineTrivia)))
                .WithAdditionalAnnotations(Formatter.Annotation);
            return group.Dispatch == MethodMuxDispatch.Interleaved
                ? merged.WithAdditionalAnnotations(new SyntaxAnnotation(GraphAnnotation)) : merged;
        }

        private static BlockSyntax BuildCaseBlock(
            MuxGroupPlan group,
            MuxMemberPlan plan,
            MethodDeclarationSyntax member)
        {
            var statements = new List<StatementSyntax>();

            // Where the members disagree on a parameter name, the body keeps seeing
            // its own name through a local of the same type. The parameters are all
            // by-value, so a copy behaves exactly like the original parameter.
            for (var i = 0; i < group.SyntheticParameterNames.Count; i++)
            {
                var synthetic = group.SyntheticParameterNames[i];
                if (synthetic == null)
                    continue;

                var parameter = member.ParameterList.Parameters[i];
                statements.Add(LocalDeclarationStatement(VariableDeclaration(
                    parameter.Type!.WithoutTrivia().WithTrailingTrivia(ElasticSpace),
                    SingletonSeparatedList(VariableDeclarator(parameter.Identifier.WithoutTrivia())
                        .WithInitializer(EqualsValueClause(IdentifierName(synthetic)))))));
            }

            if (member.Body != null)
            {
                statements.AddRange(member.Body.Statements);
            }
            else
            {
                var expression = member.ExpressionBody!.Expression.WithoutTrivia();
                if (expression is ThrowExpressionSyntax throwExpression)
                {
                    statements.Add(ThrowStatement(throwExpression.Expression)
                        .WithThrowKeyword(Token(SyntaxKind.ThrowKeyword).WithTrailingTrivia(ElasticSpace)));
                }
                else if (group.ReturnsVoid)
                {
                    statements.Add(ExpressionStatement(expression));
                }
                else
                {
                    statements.Add(ReturnStatement(expression)
                        .WithReturnKeyword(Token(SyntaxKind.ReturnKeyword).WithTrailingTrivia(ElasticSpace)));
                }
            }

            if (plan.NeedsTrailingReturn)
                statements.Add(ReturnStatement());

            return Block(statements);
        }
    }
}
