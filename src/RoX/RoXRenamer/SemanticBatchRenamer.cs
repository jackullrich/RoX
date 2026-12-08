using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace RoX.RoXRenamer
{
    /// <summary>
    /// Renames declarations and references in a single document using the
    /// semantic model from the original solution. This keeps renaming Roslyn-
    /// aware without paying for one whole-solution rename per symbol.
    /// </summary>
    internal sealed class SemanticBatchRenamer : CSharpSyntaxRewriter
    {
        private readonly SemanticModel _model;
        private readonly IReadOnlyDictionary<ISymbol, string> _renameMap;
        private readonly IReadOnlyDictionary<string, string> _documentationRenameMap;
        private readonly Dictionary<ISymbol, string?> _resolvedNames =
            new(SymbolEqualityComparer.Default);
        private readonly HashSet<string> _aliasNames;
        private readonly Dictionary<SyntaxNode, ISymbol?> _qualifiedSymbols = new();

        // `global using X = ...;` in any file of a compilation is in scope in all of
        // them, so those names are collected once per compilation.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Compilation, HashSet<string>>
            GlobalAliasNames = new();

        public SemanticBatchRenamer(
            SemanticModel model,
            IReadOnlyDictionary<ISymbol, string> renameMap,
            IReadOnlyDictionary<string, string> documentationRenameMap)
        {
            _model = model;
            _renameMap = renameMap;
            _documentationRenameMap = documentationRenameMap;
            _aliasNames = CollectAliasNames(model);
        }

        /// <summary>
        /// The names an identifier in this document can bind to as an alias: `using`
        /// aliases and `extern alias` names declared in the document, `global using`
        /// aliases declared anywhere in the compilation, and `global` itself.
        /// </summary>
        private static HashSet<string> CollectAliasNames(SemanticModel model)
        {
            var names = new HashSet<string>(StringComparer.Ordinal) { "global" };

            foreach (var node in model.SyntaxTree.GetRoot().DescendantNodes(
                descend => descend is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax))
            {
                switch (node)
                {
                    case UsingDirectiveSyntax { Alias: { } alias }:
                        names.Add(alias.Name.Identifier.ValueText);
                        break;
                    case ExternAliasDirectiveSyntax externAlias:
                        names.Add(externAlias.Identifier.ValueText);
                        break;
                }
            }

            names.UnionWith(GlobalAliasNames.GetValue(model.Compilation, static compilation =>
            {
                var global = new HashSet<string>(StringComparer.Ordinal);
                foreach (var tree in compilation.SyntaxTrees)
                {
                    if (tree.GetRoot() is not CompilationUnitSyntax unit)
                        continue;

                    foreach (var directive in unit.Usings)
                    {
                        if (directive.Alias != null && !directive.GlobalKeyword.IsKind(SyntaxKind.None))
                            global.Add(directive.Alias.Name.Identifier.ValueText);
                    }
                }

                return global;
            }));

            return names;
        }

        public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax node)
        {
            var visited = (ClassDeclarationSyntax)base.VisitClassDeclaration(node)!;
            return RenameNode(visited, visited.Identifier, _model.GetDeclaredSymbol(node));
        }

        public override SyntaxNode? VisitStructDeclaration(StructDeclarationSyntax node)
        {
            var visited = (StructDeclarationSyntax)base.VisitStructDeclaration(node)!;
            return RenameNode(visited, visited.Identifier, _model.GetDeclaredSymbol(node));
        }

        public override SyntaxNode? VisitInterfaceDeclaration(InterfaceDeclarationSyntax node)
        {
            var visited = (InterfaceDeclarationSyntax)base.VisitInterfaceDeclaration(node)!;
            return RenameNode(visited, visited.Identifier, _model.GetDeclaredSymbol(node));
        }

        public override SyntaxNode? VisitEnumDeclaration(EnumDeclarationSyntax node)
        {
            var visited = (EnumDeclarationSyntax)base.VisitEnumDeclaration(node)!;
            return RenameNode(visited, visited.Identifier, _model.GetDeclaredSymbol(node));
        }

        public override SyntaxNode? VisitEnumMemberDeclaration(EnumMemberDeclarationSyntax node)
        {
            var visited = (EnumMemberDeclarationSyntax)base.VisitEnumMemberDeclaration(node)!;
            return RenameNode(visited, visited.Identifier, _model.GetDeclaredSymbol(node));
        }

        public override SyntaxNode? VisitDelegateDeclaration(DelegateDeclarationSyntax node)
        {
            var visited = (DelegateDeclarationSyntax)base.VisitDelegateDeclaration(node)!;
            return RenameNode(visited, visited.Identifier, _model.GetDeclaredSymbol(node));
        }

        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            var visited = (MethodDeclarationSyntax)base.VisitMethodDeclaration(node)!;
            return RenameNode(visited, visited.Identifier, _model.GetDeclaredSymbol(node));
        }

        public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax node)
        {
            var visited = (ConstructorDeclarationSyntax)base.VisitConstructorDeclaration(node)!;
            // A constructor's name token must match its (possibly renamed) type.
            var symbol = _model.GetDeclaredSymbol(node)?.ContainingType;
            return RenameNode(visited, visited.Identifier, symbol);
        }

        public override SyntaxNode? VisitDestructorDeclaration(DestructorDeclarationSyntax node)
        {
            var visited = (DestructorDeclarationSyntax)base.VisitDestructorDeclaration(node)!;
            // A destructor's name token must match its (possibly renamed) type.
            var symbol = _model.GetDeclaredSymbol(node)?.ContainingType;
            return RenameNode(visited, visited.Identifier, symbol);
        }

        public override SyntaxNode? VisitPropertyDeclaration(PropertyDeclarationSyntax node)
        {
            var visited = (PropertyDeclarationSyntax)base.VisitPropertyDeclaration(node)!;
            return RenameNode(visited, visited.Identifier, _model.GetDeclaredSymbol(node));
        }

        public override SyntaxNode? VisitEventDeclaration(EventDeclarationSyntax node)
        {
            var visited = (EventDeclarationSyntax)base.VisitEventDeclaration(node)!;
            return RenameNode(visited, visited.Identifier, _model.GetDeclaredSymbol(node));
        }

        public override SyntaxNode? VisitVariableDeclarator(VariableDeclaratorSyntax node)
        {
            var visited = (VariableDeclaratorSyntax)base.VisitVariableDeclarator(node)!;
            return RenameNode(visited, visited.Identifier, _model.GetDeclaredSymbol(node));
        }

        public override SyntaxNode? VisitTypeParameter(TypeParameterSyntax node)
        {
            var visited = (TypeParameterSyntax)base.VisitTypeParameter(node)!;
            return RenameNode(visited, visited.Identifier, _model.GetDeclaredSymbol(node));
        }

        public override SyntaxNode? VisitParameter(ParameterSyntax node)
        {
            var visited = (ParameterSyntax)base.VisitParameter(node)!;
            return RenameNode(visited, visited.Identifier, _model.GetDeclaredSymbol(node));
        }

        public override SyntaxNode? VisitArgument(ArgumentSyntax node)
        {
            var visited = (ArgumentSyntax)base.VisitArgument(node)!;
            if (visited.NameColon == null)
                return PreserveInferredTupleElementName(node, visited);

            // A named-argument label is not an ordinary symbol reference, so
            // VisitIdentifierName cannot bind it. Resolve the original argument
            // operation and keep its label synchronized with a renamed parameter.
            var parameter = (_model.GetOperation(node) as IArgumentOperation)?.Parameter;
            if (parameter == null)
                return visited;

            var name = visited.NameColon.Name;
            var renamedName = RenameNode(name, name.Identifier, parameter);
            return visited.WithNameColon(visited.NameColon.WithName(renamedName));
        }

        public override SyntaxNode? VisitAnonymousObjectMemberDeclarator(AnonymousObjectMemberDeclaratorSyntax node)
        {
            var visited = (AnonymousObjectMemberDeclaratorSyntax)base.VisitAnonymousObjectMemberDeclarator(node)!;
            if (visited.NameEquals != null)
                return visited;

            // `new { holder.Count }` names the member after the last identifier. If
            // that identifier was renamed, write the original name out so the member
            // (which `anon.Count`, reflection and serializers all see) is unchanged.
            var inferredName = SyntaxFacts.TryGetInferredMemberName(node.Expression);
            if (inferredName == null
                || inferredName == SyntaxFacts.TryGetInferredMemberName(visited.Expression))
            {
                return visited;
            }

            return visited
                .WithNameEquals(SyntaxFactory.NameEquals(
                        CreateIdentifierName(inferredName),
                        SyntaxFactory.Token(SyntaxKind.EqualsToken)
                            .WithLeadingTrivia(SyntaxFactory.Space)
                            .WithTrailingTrivia(SyntaxFactory.Space))
                    .WithLeadingTrivia(visited.Expression.GetLeadingTrivia()))
                .WithExpression(visited.Expression.WithoutLeadingTrivia());
        }

        /// <summary>
        /// `(id, index)` names its elements after the identifiers used. If one of them
        /// was renamed, write the original element name out (`(id: a, index: b)`) so
        /// uses such as `x.id` keep binding. Nothing is written where the element had
        /// no inferred name to begin with, or where the target type overrides it.
        /// </summary>
        private ArgumentSyntax PreserveInferredTupleElementName(ArgumentSyntax original, ArgumentSyntax visited)
        {
            if (original.Parent is not TupleExpressionSyntax tuple)
                return visited;

            var inferredName = SyntaxFacts.TryGetInferredMemberName(original.Expression);
            if (inferredName == null
                || inferredName == SyntaxFacts.TryGetInferredMemberName(visited.Expression))
            {
                return visited;
            }

            // Element names mean nothing on the receiving side of a deconstruction.
            if (IsDeconstructionTarget(tuple))
                return visited;

            var index = tuple.Arguments.IndexOf(original);
            var typeInfo = _model.GetTypeInfo(tuple);

            // The compiler drops inferred names that are duplicated or reserved, and
            // does not infer any before C# 7.1; only keep a name that was really used.
            if (!HasTupleElementName(typeInfo.Type, index, inferredName))
                return visited;

            // A tuple-typed target with other names already ignores the inferred one;
            // spelling it out there would only add warning CS8123.
            if (typeInfo.ConvertedType is INamedTypeSymbol { IsTupleType: true } converted
                && !HasTupleElementName(converted, index, inferredName))
            {
                return visited;
            }

            return visited
                .WithNameColon(SyntaxFactory.NameColon(
                        CreateIdentifierName(inferredName),
                        SyntaxFactory.Token(SyntaxKind.ColonToken).WithTrailingTrivia(SyntaxFactory.Space))
                    .WithLeadingTrivia(visited.Expression.GetLeadingTrivia()))
                .WithExpression(visited.Expression.WithoutLeadingTrivia());
        }

        private static bool HasTupleElementName(ITypeSymbol? type, int index, string name)
        {
            return type is INamedTypeSymbol { IsTupleType: true } tupleType
                && index >= 0
                && index < tupleType.TupleElements.Length
                && tupleType.TupleElements[index].Name == name;
        }

        private static bool IsDeconstructionTarget(TupleExpressionSyntax tuple)
        {
            SyntaxNode current = tuple;
            while (current.Parent is ArgumentSyntax { Parent: TupleExpressionSyntax outer })
                current = outer;

            return current.Parent switch
            {
                AssignmentExpressionSyntax assignment => assignment.Left == current,
                ForEachVariableStatementSyntax forEach => forEach.Variable == current,
                _ => false,
            };
        }

        private static IdentifierNameSyntax CreateIdentifierName(string valueText)
        {
            // The inferred name is a value text; a reserved word needs its '@' back.
            var text = SyntaxFacts.GetKeywordKind(valueText) != SyntaxKind.None
                ? "@" + valueText
                : valueText;
            return SyntaxFactory.IdentifierName(SyntaxFactory.Identifier(
                default,
                SyntaxKind.IdentifierToken,
                text,
                valueText,
                default));
        }

        public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax node)
        {
            var visited = (ForEachStatementSyntax)base.VisitForEachStatement(node)!;
            return RenameNode(visited, visited.Identifier, _model.GetDeclaredSymbol(node));
        }

        public override SyntaxNode? VisitCatchDeclaration(CatchDeclarationSyntax node)
        {
            var visited = (CatchDeclarationSyntax)base.VisitCatchDeclaration(node)!;
            if (visited.Identifier.IsKind(SyntaxKind.None))
                return visited;

            return RenameNode(visited, visited.Identifier, _model.GetDeclaredSymbol(node));
        }

        public override SyntaxNode? VisitSingleVariableDesignation(SingleVariableDesignationSyntax node)
        {
            var visited = (SingleVariableDesignationSyntax)base.VisitSingleVariableDesignation(node)!;
            return RenameNode(visited, visited.Identifier, _model.GetDeclaredSymbol(node));
        }

        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
        {
            if (node.Identifier.ValueText == "var")
                return base.VisitIdentifierName(node);

            var visited = (IdentifierNameSyntax)base.VisitIdentifierName(node)!;
            return RenameNode(visited, visited.Identifier, GetReferencedSymbol(node));
        }

        public override SyntaxNode? VisitGenericName(GenericNameSyntax node)
        {
            var visited = (GenericNameSyntax)base.VisitGenericName(node)!;
            return RenameNode(visited, visited.Identifier, GetReferencedSymbol(node));
        }

        private ISymbol? GetReferencedSymbol(SyntaxNode node)
        {
            // Identifiers that bind through a using-alias (e.g. `Bar` from
            // `using Bar = N.Foo;`) must keep the alias name. Renaming them to the
            // target's new name would break code that relied on the alias for scope —
            // the target type may not otherwise be in scope (CS0246). The alias target
            // in the directive itself is a normal type reference and is still renamed.
            //
            // The `global` of `global::X` is the global-namespace alias, and
            // GetAliasInfo is asked only for an identifier spelled like an alias in
            // scope. Both save a semantic query per identifier; see
            // TryGetInvokedMethodInfo for why those are worth saving.
            if (node is IdentifierNameSyntax aliasCandidate)
            {
                if (aliasCandidate.Identifier.IsKind(SyntaxKind.GlobalKeyword))
                    return null;

                if (_aliasNames.Contains(aliasCandidate.Identifier.ValueText)
                    && _model.GetAliasInfo(aliasCandidate) != null)
                {
                    return null;
                }
            }

            if (TryGetQualifyingNamespace(node) is { } qualifier)
                return qualifier;

            var symbolInfo = TryGetInvokedMethodInfo(node) ?? _model.GetSymbolInfo(node);
            var symbol = symbolInfo.Symbol
                ?? (symbolInfo.CandidateSymbols.Length == 1
                    ? symbolInfo.CandidateSymbols[0]
                    : null);

            // `nameof(Method)` on an overloaded method binds to the whole group, not
            // to one symbol. When every overload gets a new name the old one no
            // longer exists (CS0103), so the reference follows the first overload in
            // source order. If any overload keeps its name, the reference still binds.
            if (symbol == null
                && symbolInfo.CandidateReason == CandidateReason.MemberGroup
                && symbolInfo.CandidateSymbols.Length > 1
                && symbolInfo.CandidateSymbols.All(candidate => TryGetReplacementName(candidate, out _)))
            {
                symbol = symbolInfo.CandidateSymbols
                    .OrderBy(candidate => candidate.Locations.FirstOrDefault()?.SourceTree?.FilePath, StringComparer.Ordinal)
                    .ThenBy(candidate => candidate.Locations.FirstOrDefault()?.SourceSpan.Start ?? 0)
                    .First();
            }

            // An attribute usage name ([Foo] / [FooAttribute]) binds to the
            // attribute's constructor, which is not in the rename map. Resolve to
            // the attribute type so the usage tracks the renamed class; otherwise
            // the type is renamed but the usage is left dangling (CS0246).
            if (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor)
                return constructor.ContainingType;

            return symbol;
        }

        /// <summary>
        /// For the method name of a call (`M(...)`, `x.M(...)`, `x?.M(...)`), asks
        /// the semantic model about the call instead of the name.
        ///
        /// The two give the same method, but not at the same cost. The model keeps
        /// a bound node for the call and none for the method group or for an alias,
        /// and when it finds none it binds the whole enclosing statement or
        /// initializer again. In ordinary code that is one small statement. In a
        /// field initializer with thousands of calls, such as a VM bytecode array
        /// after const-encode or a call table, every method name cost a re-bind of
        /// the entire initializer: 127 of the 133 seconds the renamer spent on
        /// SharpHoundCommon, and most of half an hour on Markdig.
        ///
        /// Anything other than a plainly resolved method of that name (a delegate
        /// invocation, `nameof`, a failed or dynamic call) returns null, and the
        /// caller asks about the name as before.
        /// </summary>
        private SymbolInfo? TryGetInvokedMethodInfo(SyntaxNode name)
        {
            SyntaxNode callee = name.Parent switch
            {
                MemberAccessExpressionSyntax access when access.Name == name => access,
                MemberBindingExpressionSyntax binding when binding.Name == name => binding,
                _ => name,
            };

            if (callee.Parent is not InvocationExpressionSyntax invocation || invocation.Expression != callee)
                return null;

            var info = _model.GetSymbolInfo(invocation);
            return info.Symbol is IMethodSymbol { MethodKind: not MethodKind.DelegateInvoke } method
                && method.Name == ((SimpleNameSyntax)name).Identifier.ValueText
                    ? info
                    : null;
        }

        /// <summary>
        /// For a name that qualifies another (`Demo` in `Demo.Helper`), works out
        /// whether it is a namespace from the name it qualifies instead of asking
        /// the semantic model. A namespace has no bound node either, so asking has
        /// the cost described on <see cref="TryGetInvokedMethodInfo"/>; a type does
        /// have one and is cheap to ask about.
        ///
        /// The qualifier of a namespace is that namespace's parent, and the qualifier
        /// of a type declared directly in a namespace is that namespace. Anything
        /// else (a nested type, a member, a name that does not resolve, a qualifier
        /// spelled differently from the namespace) returns null and the caller asks
        /// as before. Aliases never get here: the caller has already handled them.
        /// </summary>
        private INamespaceSymbol? TryGetQualifyingNamespace(SyntaxNode name)
        {
            if (GetQualifiedParent(GetQualifiedSelf(name)) is not { } qualified)
                return null;

            var containing = ResolveQualified(qualified) switch
            {
                INamespaceSymbol child => child.ContainingNamespace,
                INamedTypeSymbol { ContainingType: null } type => type.ContainingNamespace,
                _ => null,
            };

            if (containing == null
                || containing.IsGlobalNamespace
                || containing.Name != ((SimpleNameSyntax)name).Identifier.ValueText)
            {
                return null;
            }

            // A type hands back the namespace of its own assembly. A name in source
            // binds to the compilation's namespace, which merges every assembly's.
            return _model.Compilation.GetCompilationNamespace(containing) ?? containing;
        }

        /// <summary>The symbol a qualified name (`A.B`, `A::B`) refers to.</summary>
        private ISymbol? ResolveQualified(SyntaxNode qualified)
        {
            if (_qualifiedSymbols.TryGetValue(qualified, out var known))
                return known;

            ISymbol? symbol = null;

            // The callee of a call is a method, which qualifies nothing useful here.
            if (qualified.Parent is not InvocationExpressionSyntax invocation || invocation.Expression != qualified)
            {
                var rightmost = qualified switch
                {
                    MemberAccessExpressionSyntax access => access.Name,
                    QualifiedNameSyntax qualifiedName => qualifiedName.Right,
                    _ => null,
                };

                symbol = rightmost is IdentifierNameSyntax or GenericNameSyntax
                    ? (ISymbol?)TryGetQualifyingNamespace(rightmost) ?? _model.GetSymbolInfo(qualified).Symbol
                    : null;
            }

            _qualifiedSymbols[qualified] = symbol;
            return symbol;
        }

        /// <summary>`X` itself, or the `A::X` or `A.X` it is the right-hand name of.</summary>
        private static SyntaxNode GetQualifiedSelf(SyntaxNode name)
        {
            return name.Parent switch
            {
                AliasQualifiedNameSyntax aliasQualified when aliasQualified.Name == name => aliasQualified,
                MemberAccessExpressionSyntax access
                    when access.IsKind(SyntaxKind.SimpleMemberAccessExpression) && access.Name == name => access,
                QualifiedNameSyntax qualifiedName when qualifiedName.Right == name => qualifiedName,
                _ => name,
            };
        }

        /// <summary>The `Q.Name` that <paramref name="qualifier"/> is the left side of.</summary>
        private static SyntaxNode? GetQualifiedParent(SyntaxNode qualifier)
        {
            return qualifier.Parent switch
            {
                MemberAccessExpressionSyntax access
                    when access.IsKind(SyntaxKind.SimpleMemberAccessExpression) && access.Expression == qualifier => access,
                QualifiedNameSyntax qualifiedName when qualifiedName.Left == qualifier => qualifiedName,
                _ => null,
            };
        }

        private TNode RenameNode<TNode>(TNode node, SyntaxToken identifier, ISymbol? symbol)
            where TNode : SyntaxNode
        {
            if (symbol == null)
                return node;

            if (!TryGetReplacementName(symbol, out var newName))
                return node;

            return node.ReplaceToken(identifier, SyntaxFactory.Identifier(
                identifier.LeadingTrivia,
                newName,
                identifier.TrailingTrivia));
        }

        private bool TryGetReplacementName(ISymbol symbol, out string newName)
        {
            symbol = GetRenameKey(symbol);

            if (_resolvedNames.TryGetValue(symbol, out var cachedName))
            {
                newName = cachedName ?? string.Empty;
                return cachedName != null;
            }

            if (_renameMap.TryGetValue(symbol, out var directName))
            {
                newName = directName;
                _resolvedNames[symbol] = directName;
                return true;
            }

            if (TryGetRelatedRenameName(symbol, out var relatedName))
            {
                newName = relatedName;
                _resolvedNames[symbol] = relatedName;
                return true;
            }

            var documentationId = CreateDocumentationKey(symbol);
            if (!string.IsNullOrEmpty(documentationId)
                && _documentationRenameMap.TryGetValue(documentationId, out var documentedName))
            {
                newName = documentedName;
                _resolvedNames[symbol] = documentedName;
                return true;
            }

            _resolvedNames[symbol] = null;
            newName = string.Empty;
            return false;
        }

        private bool TryGetRelatedRenameName(ISymbol symbol, out string newName)
        {
            switch (symbol)
            {
                case IMethodSymbol method:
                    if (method.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor)
                        return TryGetReplacementName(method.ContainingType, out newName);

                    if (method.OverriddenMethod != null
                        && TryGetReplacementName(method.OverriddenMethod, out newName))
                        return true;

                    foreach (var implemented in method.ExplicitInterfaceImplementations)
                    {
                        if (TryGetReplacementName(implemented, out newName))
                            return true;
                    }

                    if (TryGetImplicitInterfaceImplementationRename(method, out newName))
                        return true;

                    break;

                case IPropertySymbol property:
                    if (property.OverriddenProperty != null
                        && TryGetReplacementName(property.OverriddenProperty, out newName))
                        return true;

                    foreach (var implemented in property.ExplicitInterfaceImplementations)
                    {
                        if (TryGetReplacementName(implemented, out newName))
                            return true;
                    }

                    if (TryGetImplicitInterfaceImplementationRename(property, out newName))
                        return true;

                    break;

                case IEventSymbol @event:
                    if (@event.OverriddenEvent != null
                        && TryGetReplacementName(@event.OverriddenEvent, out newName))
                        return true;

                    foreach (var implemented in @event.ExplicitInterfaceImplementations)
                    {
                        if (TryGetReplacementName(implemented, out newName))
                            return true;
                    }

                    if (TryGetImplicitInterfaceImplementationRename(@event, out newName))
                        return true;

                    break;
            }

            newName = string.Empty;
            return false;
        }

        private bool TryGetImplicitInterfaceImplementationRename(ISymbol symbol, out string newName)
        {
            if (symbol.ContainingType == null)
            {
                newName = string.Empty;
                return false;
            }

            foreach (var iface in symbol.ContainingType.AllInterfaces)
            {
                foreach (var member in iface.GetMembers())
                {
                    if (!IsImplementationMatch(symbol.ContainingType.FindImplementationForInterfaceMember(member), symbol))
                        continue;

                    if (TryGetReplacementName(member, out newName))
                        return true;
                }
            }

            newName = string.Empty;
            return false;
        }

        private static bool IsImplementationMatch(ISymbol? implementation, ISymbol symbol)
        {
            if (implementation == null)
                return false;

            return SymbolEqualityComparer.Default.Equals(
                GetRenameKey(implementation),
                GetRenameKey(symbol));
        }

        /// <summary>
        /// Stable text key used to find a renamed symbol from another project, where
        /// the same declaration is a different symbol instance. Parameters have no
        /// documentation ID of their own, so they are keyed by their owner's ID and
        /// their position; without this a named argument in a referencing project
        /// could not follow the parameter it names (CS1739).
        /// </summary>
        internal static string? CreateDocumentationKey(ISymbol symbol)
        {
            if (symbol is not IParameterSymbol parameter)
                return DocumentationCommentId.CreateDeclarationId(symbol);

            // Lambda and local function parameters cannot be named from another project.
            if (parameter.ContainingSymbol is null
                or IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction })
            {
                return null;
            }

            var ownerId = DocumentationCommentId.CreateDeclarationId(parameter.ContainingSymbol);
            return string.IsNullOrEmpty(ownerId)
                ? null
                : ownerId + "#" + parameter.Ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private static ISymbol GetRenameKey(ISymbol symbol)
        {
            if (symbol is IParameterSymbol accessorParameter
                && accessorParameter.ContainingSymbol is IMethodSymbol
                {
                    MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet,
                    AssociatedSymbol: IPropertySymbol { IsIndexer: true } indexer
                }
                && accessorParameter.Ordinal < indexer.Parameters.Length)
            {
                // Inside an indexer accessor, `this[int offset]` is seen through the
                // accessor's own copy of the parameter. Map it back to the declared
                // indexer parameter so its uses follow the declaration.
                symbol = indexer.Parameters[accessorParameter.Ordinal];
            }

            if (symbol is IParameterSymbol parameter
                && parameter.ContainingSymbol is IMethodSymbol { ReducedFrom: { } reducedFrom })
            {
                // A reduced extension method omits its `this` parameter, so map a
                // call-site parameter back to the underlying declaration by ordinal.
                var sourceOrdinal = parameter.Ordinal + 1;
                if (sourceOrdinal < reducedFrom.Parameters.Length)
                    symbol = reducedFrom.Parameters[sourceOrdinal];
            }

            if (symbol is IMethodSymbol method)
            {
                // Reduced extension method -> its underlying definition.
                if (method.ReducedFrom is { } reduced)
                    method = reduced;

                // Partial implementation part -> its defining part, so both
                // declarations (and call sites) share one name (else CS0759).
                if (method.PartialDefinitionPart is { } definition)
                    method = definition;

                symbol = method;
            }

            return symbol.OriginalDefinition;
        }
    }
}
