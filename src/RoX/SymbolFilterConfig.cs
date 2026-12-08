using Microsoft.CodeAnalysis;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;

namespace RoX
{
    public sealed class SymbolFilterConfig
    {
        public List<string> IncludeNamespaces { get; init; } = new();
        public List<string> ExcludeNamespaces { get; init; } = new();
        public List<string> IncludeTypes { get; init; } = new();
        public List<string> ExcludeTypes { get; init; } = new();
        public List<string> IncludeMethods { get; init; } = new();
        public List<string> ExcludeMethods { get; init; } = new();
        public List<string> IncludeFields { get; init; } = new();
        public List<string> ExcludeFields { get; init; } = new();

        public bool HasRules =>
            IncludeNamespaces.Count > 0 || ExcludeNamespaces.Count > 0 ||
            IncludeTypes.Count > 0 || ExcludeTypes.Count > 0 ||
            IncludeMethods.Count > 0 || ExcludeMethods.Count > 0 ||
            IncludeFields.Count > 0 || ExcludeFields.Count > 0;

        public bool IsAllowed(ISymbol symbol)
        {
            if (!HasRules) return true;

            return symbol.Kind switch
            {
                SymbolKind.Namespace => CheckRules(GetFullName(symbol), IncludeNamespaces, ExcludeNamespaces),
                SymbolKind.NamedType => CheckRules(GetFullName(symbol), IncludeTypes, ExcludeTypes),
                SymbolKind.Method => CheckRules(GetFullName(symbol), IncludeMethods, ExcludeMethods),
                SymbolKind.Field => CheckRules(GetFullName(symbol), IncludeFields, ExcludeFields),
                SymbolKind.Property => CheckRules(GetFullName(symbol), IncludeFields, ExcludeFields),
                _ => true
            };
        }

        /// <summary>
        /// Applies namespace, containing-type, and owning-member filters as hierarchical
        /// AND gates. Includes must match at each applicable configured level; an exclude
        /// at any applicable level vetoes the symbol. Parent namespace/type/member scopes
        /// match their lexical descendants.
        /// </summary>
        public bool IsAllowedHierarchically(ISymbol? symbol)
        {
            if (!HasRules || symbol == null)
                return true;

            var namespaces = GetNamespaceScopes(symbol).Select(GetFullName).ToArray();
            if (!PassesGate(namespaces, IncludeNamespaces, ExcludeNamespaces))
                return false;

            var types = GetTypeScopes(symbol).Select(GetFullName).ToArray();
            if (!PassesGate(types, IncludeTypes, ExcludeTypes))
                return false;

            var member = GetOwningMember(symbol);
            if (member is IMethodSymbol method
                && method.AssociatedSymbol is IPropertySymbol or IEventSymbol)
            {
                member = method.AssociatedSymbol;
            }

            if (member is IMethodSymbol)
            {
                var methods = GetMethodScopes(member).Select(GetFullName).ToArray();
                if (!PassesGate(methods, IncludeMethods, ExcludeMethods))
                    return false;
            }
            else if (member is IFieldSymbol or IPropertySymbol or IEventSymbol)
            {
                if (!PassesGate(
                    new[] { GetFullName(member) },
                    IncludeFields,
                    ExcludeFields))
                {
                    return false;
                }
            }

            return true;
        }

        // Like FullyQualifiedFormat, but members (methods/fields/properties) are rendered
        // with their containing type so rules can target them by qualified name
        // (e.g. "Demo.Program.Run"). Without IncludeContainingType a method displays as
        // just "Run", so qualified exclude/include rules never match.
        private static readonly SymbolDisplayFormat FullNameFormat =
            SymbolDisplayFormat.FullyQualifiedFormat.WithMemberOptions(
                SymbolDisplayMemberOptions.IncludeContainingType);

        private static string GetFullName(ISymbol symbol)
        {
            var name = symbol.ToDisplayString(FullNameFormat);
            // Strip "global::" prefix
            if (name.StartsWith("global::"))
                name = name.Substring("global::".Length);
            return name;
        }

        private static bool CheckRules(string name, List<string> includes, List<string> excludes)
        {
            // If include list is non-empty, symbol must match at least one include pattern
            if (includes.Count > 0 && !includes.Any(p => MatchGlob(name, p)))
                return false;

            // If symbol matches any exclude pattern, disallow
            if (excludes.Any(p => MatchGlob(name, p)))
                return false;

            return true;
        }

        private static bool PassesGate(
            IReadOnlyCollection<string> names,
            List<string> includes,
            List<string> excludes)
        {
            if (names.Count == 0)
                return true;
            if (excludes.Any(pattern => names.Any(name => MatchGlob(name, pattern))))
                return false;
            return includes.Count == 0
                || includes.Any(pattern => names.Any(name => MatchGlob(name, pattern)));
        }

        private static IEnumerable<INamespaceSymbol> GetNamespaceScopes(ISymbol symbol)
        {
            var ns = symbol as INamespaceSymbol ?? symbol.ContainingNamespace;
            for (var current = ns; current != null; current = current.ContainingNamespace)
            {
                yield return current;
                if (current.IsGlobalNamespace)
                    yield break;
            }
        }

        private static IEnumerable<INamedTypeSymbol> GetTypeScopes(ISymbol symbol)
        {
            var type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
            for (var current = type; current != null; current = current.ContainingType)
                yield return current;
        }

        private static ISymbol? GetOwningMember(ISymbol symbol)
        {
            if (symbol is IMethodSymbol or IFieldSymbol or IPropertySymbol or IEventSymbol)
                return symbol;

            for (var current = symbol.ContainingSymbol; current != null; current = current.ContainingSymbol)
            {
                if (current is IMethodSymbol or IFieldSymbol or IPropertySymbol or IEventSymbol)
                    return current;
                if (current is INamedTypeSymbol or INamespaceSymbol or IAssemblySymbol)
                    return null;
            }
            return null;
        }

        private static IEnumerable<IMethodSymbol> GetMethodScopes(ISymbol symbol)
        {
            for (var current = symbol as IMethodSymbol;
                 current != null;
                 current = current.ContainingSymbol as IMethodSymbol)
            {
                yield return current;
            }
        }

        private static bool MatchGlob(string name, string pattern)
        {
            return FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true);
        }
    }
}
