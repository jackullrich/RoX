using System;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace RoX.RoXRenamer
{
    public enum SymbolCategory
    {
        Namespace,
        Class,
        Struct,
        Interface,
        Enum,
        EnumMember,
        Delegate,
        Method,
        Field,
        Property,
        Event,
        TypeParameter,
        Parameter,
        LocalVariable
    }

    /// <summary>
    /// Represents a single symbol identified as renameable.
    /// Uses SymbolEqualityComparer for correct deduplication in HashSets.
    /// </summary>
    public sealed class RenameableSymbol : IEquatable<RenameableSymbol>
    {
        public ISymbol Symbol { get; }
        public SymbolCategory Category { get; }
        public string OriginalName { get; }
        public string FullyQualifiedName { get; }
        public int NestingDepth { get; }

        /// <summary>
        /// The file path where this symbol is declared. Used for re-resolution
        /// after the solution is mutated by a rename.
        /// </summary>
        public string? FilePath { get; }
        public DocumentId? DocumentId { get; }

        /// <summary>
        /// The span within the source file where this symbol is declared.
        /// Used for re-resolution after the solution is mutated.
        /// </summary>
        public Microsoft.CodeAnalysis.Text.TextSpan SourceSpan { get; }

        public RenameableSymbol(
            ISymbol symbol,
            SymbolCategory category,
            int nestingDepth,
            DocumentId? documentId = null)
        {
            Symbol = symbol;
            Category = category;
            OriginalName = symbol.Name;
            FullyQualifiedName = symbol.ToDisplayString();
            NestingDepth = nestingDepth;
            DocumentId = documentId;

            var location = symbol.Locations.FirstOrDefault(l => l.IsInSource);
            if (location != null)
            {
                FilePath = location.SourceTree?.FilePath;
                SourceSpan = location.SourceSpan;
            }
        }

        public bool Equals(RenameableSymbol? other)
        {
            if (other is null) return false;
            return SymbolEqualityComparer.Default.Equals(Symbol, other.Symbol);
        }

        public override bool Equals(object? obj) => Equals(obj as RenameableSymbol);
        public override int GetHashCode() => SymbolEqualityComparer.Default.GetHashCode(Symbol);
        public override string ToString() => $"[{Category}] {FullyQualifiedName}";
    }
}
