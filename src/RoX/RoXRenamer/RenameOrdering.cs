using System;
using System.Collections.Generic;
using System.Linq;

namespace RoX.RoXRenamer
{
    /// <summary>
    /// Determines the order in which symbols should be renamed.
    ///
    /// Strategy: innermost/deepest symbols first, outermost last.
    /// Members are renamed before their containing types, and types
    /// before their containing namespaces. This prevents a container rename
    /// from invalidating member symbol lookups.
    /// </summary>
    public static class RenameOrdering
    {
        public static IReadOnlyList<RenameableSymbol> OrderForRename(
            IEnumerable<RenameableSymbol> symbols)
        {
            // Source location (file + span start) is a unique, deterministic key per
            // symbol, so the final order doesn't depend on the collector's HashSet
            // iteration order (which varies run-to-run). Without this, FullyQualifiedName
            // ties — overloads, same-named locals/params across scopes — were broken by
            // hash-set order, so a seeded run still produced different name assignments.
            return symbols
                .OrderByDescending(s => GetCategoryPriority(s.Category))
                .ThenByDescending(s => s.NestingDepth)
                .ThenBy(s => s.FullyQualifiedName, StringComparer.Ordinal)
                .ThenBy(s => s.FilePath ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(s => s.SourceSpan.Start)
                .ToList();
        }

        private static int GetCategoryPriority(SymbolCategory cat) => cat switch
        {
            SymbolCategory.LocalVariable => 110,
            SymbolCategory.Parameter => 105,
            SymbolCategory.EnumMember => 100,
            SymbolCategory.TypeParameter => 95,
            SymbolCategory.Event => 90,
            SymbolCategory.Field => 85,
            SymbolCategory.Property => 80,
            SymbolCategory.Method => 70,
            SymbolCategory.Delegate => 60,
            SymbolCategory.Enum => 50,
            SymbolCategory.Struct => 45,
            SymbolCategory.Interface => 40,
            SymbolCategory.Class => 30,
            SymbolCategory.Namespace => 10,
            _ => 0,
        };
    }
}
