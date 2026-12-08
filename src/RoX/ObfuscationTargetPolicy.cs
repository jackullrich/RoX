using Microsoft.CodeAnalysis;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RoX
{
    /// <summary>
    /// Resolves CLI symbol filters and <see cref="System.Reflection.ObfuscationAttribute"/>
    /// into one pass-independent targeting decision.
    /// </summary>
    public sealed class ObfuscationTargetPolicy
    {
        private readonly SymbolFilterConfig _symbolFilter;
        private readonly ObfuscationAttributeMode _attributeMode;
        private readonly HashSet<DocumentId> _inputDocumentIds = new();
        private readonly HashSet<DocumentId> _generatedDocumentIds = new();
        private readonly TargetSelectorSet _targets;
        private readonly string _targetRoot;
        private readonly Dictionary<DocumentId, string> _documentPaths = new();
        private readonly Dictionary<ProjectId, string> _projectNames = new();
        private readonly Dictionary<string, List<string>> _assemblyProjectNames = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IReadOnlyList<TargetSelector>> _selectorsByFeature = new(StringComparer.OrdinalIgnoreCase);
        private bool _initialized;

        public ObfuscationTargetPolicy(
            SymbolFilterConfig symbolFilter,
            ObfuscationAttributeMode attributeMode,
            TargetSelectorSet? targets = null,
            string? targetRoot = null)
        {
            _symbolFilter = symbolFilter ?? throw new ArgumentNullException(nameof(symbolFilter));
            if (!Enum.IsDefined(attributeMode))
                throw new ArgumentOutOfRangeException(nameof(attributeMode));
            _attributeMode = attributeMode;
            _targets = targets ?? TargetSelectorSet.Empty;
            _targetRoot = targetRoot ?? "";
        }

        public ObfuscationAttributeMode AttributeMode => _attributeMode;

        /// <summary>
        /// Returns whether the symbol is selected for a pass. A registered/generated
        /// document is always selected so support code emitted by an earlier pass remains
        /// available to later passes.
        /// </summary>
        public bool IsSelected(
            DocumentId? documentId,
            ISymbol? symbol,
            string featureCliName,
            bool enabledByDefault)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(featureCliName);

            if (IsGeneratedDocument(documentId))
                return true;

            if (!_targets.IsEmpty && !MatchesTargets(documentId, symbol, featureCliName))
                return false;

            if (!_symbolFilter.IsAllowedHierarchically(symbol))
                return false;

            var baseline = _attributeMode != ObfuscationAttributeMode.Require;
            if (_attributeMode == ObfuscationAttributeMode.Ignore || symbol == null)
                return baseline;

            var winner = FindWinningDirective(symbol, featureCliName, enabledByDefault);
            return winner.HasValue ? !winner.Value.Exclude : baseline;
        }

        /// <summary>
        /// Resolves a declaration to its declared symbol and all other syntax to its
        /// lexical enclosing symbol before applying <see cref="IsSelected(DocumentId?, ISymbol?, string, bool)"/>.
        /// Referenced symbols are deliberately not used: an invocation is owned by its
        /// caller for targeting purposes, not by the method it calls.
        /// </summary>
        public bool IsSelected(
            DocumentId? documentId,
            SyntaxNode? node,
            SemanticModel? semanticModel,
            string featureCliName,
            bool enabledByDefault)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(featureCliName);

            if (IsGeneratedDocument(documentId))
                return true;

            if (node == null || semanticModel == null)
                return IsSelected(documentId, symbol: null, featureCliName, enabledByDefault);

            var symbol = semanticModel.GetDeclaredSymbol(node)
                ?? semanticModel.GetEnclosingSymbol(node.SpanStart);
            return IsSelected(documentId, symbol, featureCliName, enabledByDefault);
        }

        internal void Reset(Solution solution)
        {
            ArgumentNullException.ThrowIfNull(solution);

            _inputDocumentIds.Clear();
            _generatedDocumentIds.Clear();
            _documentPaths.Clear();
            _projectNames.Clear();
            _assemblyProjectNames.Clear();
            foreach (var project in solution.Projects)
            {
                _projectNames[project.Id] = project.Name;
                if (!_assemblyProjectNames.TryGetValue(project.AssemblyName, out var names))
                    _assemblyProjectNames[project.AssemblyName] = names = new List<string>();
                names.Add(project.Name);

                foreach (var document in project.Documents)
                {
                    _inputDocumentIds.Add(document.Id);
                    if (document.FilePath != null)
                        _documentPaths[document.Id] = TargetSelectorSet.GetRelativePath(_targetRoot, document.FilePath);
                }
            }
            _initialized = true;
        }

        /// <summary>
        /// Strict <c>--target</c> scoping: the code must lie inside a selector that
        /// applies to the pass. Symbol selectors match the symbol or any declaration
        /// that lexically contains it, so a method target covers its body but not its
        /// containing type, sibling members or field initializers.
        /// </summary>
        private bool MatchesTargets(DocumentId? documentId, ISymbol? symbol, string featureCliName)
        {
            if (!_selectorsByFeature.TryGetValue(featureCliName, out var selectors))
                _selectorsByFeature[featureCliName] = selectors = _targets.For(featureCliName);

            foreach (var selector in selectors)
            {
                var matched = selector.Kind switch
                {
                    TargetSelectorKind.All => true,
                    TargetSelectorKind.Symbol => symbol != null && GetScopeIds(symbol).Any(selector.MatchesId),
                    TargetSelectorKind.File => GetFilePaths(documentId, symbol).Any(selector.MatchesFile),
                    TargetSelectorKind.Project => GetProjectNames(documentId, symbol).Any(selector.MatchesProject),
                    _ => false,
                };
                if (matched)
                    return true;
            }

            return false;
        }

        // Deliberately uncached: a symbol-keyed cache would keep every pass's
        // compilation alive.
        private static List<string> GetScopeIds(ISymbol symbol)
        {
            var ids = new List<string>();
            for (var current = symbol;
                 current != null && current is not IAssemblySymbol and not IModuleSymbol;
                 current = current.ContainingSymbol)
            {
                if (TargetSelectorSet.GetDeclarationId(current) is { } id)
                    ids.Add(id);

                // An accessor is inside its property or event.
                if (current is IMethodSymbol { AssociatedSymbol: { } associated }
                    && TargetSelectorSet.GetDeclarationId(associated) is { } associatedId)
                {
                    ids.Add(associatedId);
                }
            }

            return ids;
        }

        private IEnumerable<string> GetFilePaths(DocumentId? documentId, ISymbol? symbol)
        {
            if (documentId != null && _documentPaths.TryGetValue(documentId, out var path))
                return new[] { path };

            return symbol?.DeclaringSyntaxReferences
                .Select(reference => reference.SyntaxTree.FilePath)
                .Where(filePath => !string.IsNullOrEmpty(filePath))
                .Select(filePath => TargetSelectorSet.GetRelativePath(_targetRoot, filePath))
                ?? Enumerable.Empty<string>();
        }

        private IEnumerable<string> GetProjectNames(DocumentId? documentId, ISymbol? symbol)
        {
            if (documentId != null && _projectNames.TryGetValue(documentId.ProjectId, out var name))
                return new[] { name };

            return symbol?.ContainingAssembly?.Name is { } assemblyName
                && _assemblyProjectNames.TryGetValue(assemblyName, out var names)
                ? names
                : Enumerable.Empty<string>();
        }

        internal void RegisterGeneratedDocument(DocumentId documentId)
        {
            ArgumentNullException.ThrowIfNull(documentId);
            _generatedDocumentIds.Add(documentId);
        }

        internal void RegisterGeneratedDocuments(Solution solution)
        {
            ArgumentNullException.ThrowIfNull(solution);

            foreach (var project in solution.Projects)
            {
                foreach (var documentId in project.DocumentIds)
                {
                    if (!_inputDocumentIds.Contains(documentId))
                        _generatedDocumentIds.Add(documentId);
                }
            }
        }

        internal void RegisterGeneratedDocuments(IEnumerable<DocumentId> documentIds)
        {
            ArgumentNullException.ThrowIfNull(documentIds);
            foreach (var documentId in documentIds)
                RegisterGeneratedDocument(documentId);
        }

        internal bool IsGeneratedDocument(DocumentId? documentId)
        {
            if (documentId == null)
                return false;
            if (_generatedDocumentIds.Contains(documentId))
                return true;

            // Once the input snapshot exists, an unknown ID can only have been added
            // during the pipeline. Explicit registration remains available so callers
            // can record additions immediately after each pass.
            return _initialized && !_inputDocumentIds.Contains(documentId);
        }

        private static WinningDirective? FindWinningDirective(
            ISymbol symbol,
            string featureCliName,
            bool enabledByDefault)
        {
            WinningDirective? winner = null;
            foreach (var scope in EnumerateScopes(symbol))
            {
                foreach (var attribute in scope.Symbol.GetAttributes())
                {
                    if (!ObfuscationAttributeFacts.IsBclObfuscationAttribute(attribute))
                        continue;

                    var directive = ObfuscationAttributeFacts.ReadDirective(attribute);
                    if (scope.RequiresApplyToMembers && !directive.ApplyToMembers)
                        continue;

                    var featureRank = ObfuscationAttributeFacts.GetFeatureRank(
                        directive.Feature,
                        featureCliName,
                        enabledByDefault);
                    if (featureRank == 0)
                        continue;

                    var candidate = new WinningDirective(
                        scope.Rank,
                        featureRank,
                        directive.Exclude);
                    if (!winner.HasValue || candidate.Beats(winner.Value))
                        winner = candidate;
                }
            }

            return winner;
        }

        private static IEnumerable<DirectiveScope> EnumerateScopes(ISymbol symbol)
        {
            var emitted = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var rank = 10_000;

            // Locals, parameters and anonymous-function symbols inherit the nearest
            // source member directive before type-level directives are considered.
            for (var current = GetDirectScope(symbol);
                 current != null && current is not INamedTypeSymbol and not IAssemblySymbol;
                 current = GetContainingMemberScope(current))
            {
                var emittedAtThisRank = false;
                foreach (var equivalent in EnumerateEquivalentDirectSymbols(current))
                {
                    if (emitted.Add(equivalent))
                    {
                        emittedAtThisRank = true;
                        yield return new DirectiveScope(
                            equivalent,
                            rank,
                            RequiresApplyToMembers: false);
                    }
                }
                if (emittedAtThisRank)
                    rank--;

                if (current is IMethodSymbol { AssociatedSymbol: IPropertySymbol or IEventSymbol } method
                    && emitted.Add(method.AssociatedSymbol))
                {
                    yield return new DirectiveScope(
                        method.AssociatedSymbol,
                        rank--,
                        RequiresApplyToMembers: false);
                }
            }

            INamedTypeSymbol? containingType;
            if (symbol is INamedTypeSymbol namedType)
            {
                if (emitted.Add(namedType))
                    yield return new DirectiveScope(namedType, rank--, RequiresApplyToMembers: false);
                containingType = namedType.ContainingType;
            }
            else
            {
                containingType = symbol.ContainingType;
            }

            for (var type = containingType; type != null; type = type.ContainingType)
            {
                if (emitted.Add(type))
                    yield return new DirectiveScope(type, rank--, RequiresApplyToMembers: true);
            }

            var assembly = symbol as IAssemblySymbol ?? symbol.ContainingAssembly;
            if (assembly != null && emitted.Add(assembly))
            {
                yield return new DirectiveScope(
                    assembly,
                    Rank: 0,
                    RequiresApplyToMembers: symbol is not INamedTypeSymbol and not IAssemblySymbol);
            }
        }

        private static IEnumerable<ISymbol> EnumerateEquivalentDirectSymbols(ISymbol symbol)
        {
            yield return symbol;

            switch (symbol)
            {
                case IMethodSymbol method:
                    if (method.PartialDefinitionPart != null)
                        yield return method.PartialDefinitionPart;
                    if (method.PartialImplementationPart != null)
                        yield return method.PartialImplementationPart;
                    break;

                case IPropertySymbol property:
                    if (property.PartialDefinitionPart != null)
                        yield return property.PartialDefinitionPart;
                    if (property.PartialImplementationPart != null)
                        yield return property.PartialImplementationPart;
                    break;

                case IEventSymbol @event:
                    if (@event.PartialDefinitionPart != null)
                        yield return @event.PartialDefinitionPart;
                    if (@event.PartialImplementationPart != null)
                        yield return @event.PartialImplementationPart;
                    break;
            }
        }

        private static ISymbol? GetDirectScope(ISymbol symbol)
        {
            if (symbol is INamedTypeSymbol or IAssemblySymbol)
                return symbol;

            if (symbol is IMethodSymbol or IPropertySymbol or IEventSymbol or IFieldSymbol)
                return symbol;

            for (var current = symbol.ContainingSymbol; current != null; current = current.ContainingSymbol)
            {
                if (current is IMethodSymbol or IPropertySymbol or IEventSymbol or IFieldSymbol
                    or INamedTypeSymbol or IAssemblySymbol)
                {
                    return current;
                }
            }

            return symbol;
        }

        private static ISymbol? GetContainingMemberScope(ISymbol symbol)
        {
            for (var current = symbol.ContainingSymbol; current != null; current = current.ContainingSymbol)
            {
                if (current is IMethodSymbol or IPropertySymbol or IEventSymbol or IFieldSymbol)
                    return current;
                if (current is INamedTypeSymbol or IAssemblySymbol)
                    return null;
            }
            return null;
        }

        private readonly record struct DirectiveScope(
            ISymbol Symbol,
            int Rank,
            bool RequiresApplyToMembers);

        private readonly record struct WinningDirective(
            int ScopeRank,
            int FeatureRank,
            bool Exclude)
        {
            internal bool Beats(WinningDirective other)
            {
                if (ScopeRank != other.ScopeRank)
                    return ScopeRank > other.ScopeRank;
                if (FeatureRank != other.FeatureRank)
                    return FeatureRank > other.FeatureRank;

                // Equal-rank exclusions win regardless of source attribute order.
                return Exclude && !other.Exclude;
            }
        }
    }
}
