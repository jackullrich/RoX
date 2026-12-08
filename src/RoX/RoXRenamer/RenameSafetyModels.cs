using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace RoX.RoXRenamer
{
    public enum RenameSafetyReasonKind
    {
        EnumMember,
        EnumNameContract,
        ExternallyVisibleApi,
        ReflectionMemberName,
        ReflectionMemberEnumeration,
        ReflectionTypeName,
        DynamicReflectionCandidate,
        SerializationContract,
        ExceptionParameterName,
        NameOfValue
    }

    public enum RenameSafetyDiagnosticKind
    {
        DynamicReflectionName,
        UnresolvedReflectionTarget,
        UnresolvedReflectionName,
        DynamicSerializationType
    }

    /// <summary>
    /// Explains one reason a declaration name must remain stable.
    /// SymbolKey, rather than an ISymbol instance, makes the result usable after
    /// earlier obfuscation passes have produced a new Solution snapshot.
    /// </summary>
    public sealed record RenameSafetyReason(
        RenameSafetyReasonKind Kind,
        string SymbolKey,
        string Description,
        string? Api = null,
        string? FilePath = null,
        TextSpan? SourceSpan = null);

    /// <summary>
    /// Describes a name-based operation that static analysis could not completely
    /// resolve. Strict mode protects conservative candidates for these diagnostics;
    /// balanced mode protects only its normal public-contract candidates.
    /// </summary>
    public sealed record RenameSafetyDiagnostic(
        RenameSafetyDiagnosticKind Kind,
        string Id,
        string Message,
        string? Api = null,
        string? FilePath = null,
        TextSpan? SourceSpan = null);

    public sealed class RenameSafetyAnalysisResult
    {
        private readonly IReadOnlyDictionary<string, IReadOnlyList<RenameSafetyReason>> _reasons;

        internal RenameSafetyAnalysisResult(
            RenameSafetyMode mode,
            IEnumerable<string> preservedSymbolKeys,
            IDictionary<string, List<RenameSafetyReason>> reasons,
            IEnumerable<RenameSafetyDiagnostic> diagnostics)
        {
            Mode = mode;
            PreservedSymbolKeys = new HashSet<string>(preservedSymbolKeys, StringComparer.Ordinal);
            _reasons = new ReadOnlyDictionary<string, IReadOnlyList<RenameSafetyReason>>(
                reasons.ToDictionary(
                    pair => pair.Key,
                    pair => (IReadOnlyList<RenameSafetyReason>)pair.Value.ToArray(),
                    StringComparer.Ordinal));
            Diagnostics = diagnostics.ToArray();
        }

        public RenameSafetyMode Mode { get; }

        public IReadOnlySet<string> PreservedSymbolKeys { get; }

        public IReadOnlyDictionary<string, IReadOnlyList<RenameSafetyReason>> ReasonsBySymbolKey => _reasons;

        public IReadOnlyList<RenameSafetyDiagnostic> Diagnostics { get; }

        public bool ShouldPreserve(ISymbol symbol)
        {
            ArgumentNullException.ThrowIfNull(symbol);
            return PreservedSymbolKeys.Contains(RenameSafetySymbolKey.Create(symbol));
        }

        public IReadOnlyList<RenameSafetyReason> GetReasons(ISymbol symbol)
        {
            ArgumentNullException.ThrowIfNull(symbol);
            return GetReasons(RenameSafetySymbolKey.Create(symbol));
        }

        public IReadOnlyList<RenameSafetyReason> GetReasons(string symbolKey)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(symbolKey);
            return _reasons.TryGetValue(symbolKey, out var reasons)
                ? reasons
                : Array.Empty<RenameSafetyReason>();
        }
    }

    /// <summary>
    /// Creates a declaration identity that can be recreated from a later Roslyn
    /// compilation. Documentation IDs cover types and members; ordinal-based keys
    /// cover declarations such as parameters and type parameters that have no ID.
    /// </summary>
    public static class RenameSafetySymbolKey
    {
        // A key is a pure function of the symbol, and building one formats a
        // documentation ID. The analyzer asks for the same symbols' keys millions of
        // times on a reflection-heavy solution, so they are kept for as long as the
        // symbol lives.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ISymbol, string> KeyCache = new();

        public static string Create(ISymbol symbol)
        {
            ArgumentNullException.ThrowIfNull(symbol);
            return KeyCache.GetValue(Canonicalize(symbol), CreateCore);
        }

        private static string CreateCore(ISymbol symbol)
        {
            var assembly = symbol.ContainingAssembly?.Identity.Name ?? string.Empty;
            var assemblyPart = Encode(assembly);
            var documentationId = DocumentationCommentId.CreateDeclarationId(symbol);
            if (!string.IsNullOrEmpty(documentationId))
                return $"asm:{assemblyPart}|doc:{documentationId}";

            if (symbol is IParameterSymbol parameter)
            {
                return $"asm:{assemblyPart}|parameter:{Create(parameter.ContainingSymbol)}:{parameter.Ordinal}";
            }

            if (symbol is ITypeParameterSymbol typeParameter)
            {
                return $"asm:{assemblyPart}|type-parameter:{Create(typeParameter.ContainingSymbol)}:{typeParameter.Ordinal}";
            }

            // Most renameable declarations have a documentation ID. This fallback
            // intentionally avoids source spans, which drift when an earlier pass
            // inserts syntax before the declaration.
            var container = symbol.ContainingSymbol == null
                ? string.Empty
                : Create(symbol.ContainingSymbol);
            return $"asm:{assemblyPart}|symbol:{symbol.Kind}:{Encode(symbol.MetadataName)}:{container}";
        }

        internal static ISymbol Canonicalize(ISymbol symbol)
        {
            if (symbol is IMethodSymbol { ReducedFrom: not null } reduced)
                symbol = reduced.ReducedFrom;

            if (symbol is IMethodSymbol { AssociatedSymbol: not null } accessor)
                symbol = accessor.AssociatedSymbol;

            if (symbol is IMethodSymbol { PartialDefinitionPart: not null } implementation)
                symbol = implementation.PartialDefinitionPart;

            return symbol.OriginalDefinition;
        }

        private static string Encode(string value)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }
    }
}
