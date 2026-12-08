using Microsoft.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace RoX
{
    internal static class InterpolationContracts
    {
        private const string DefaultHandlerName = "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler";
        private sealed record Trust(bool Value);
        private static readonly ConditionalWeakTable<Compilation, Trust> Cache = new();

        // A source or third-party well-known handler can capture source text through
        // implicit AppendFormatted calls, even when ConvertedType is System.String.
        internal static bool HasTrustedDefaultHandler(Compilation compilation)
            => Cache.GetValue(compilation, static c => new Trust(Compute(c))).Value;

        private static bool Compute(Compilation compilation)
        {
            if (compilation.Assembly.GetTypeByMetadataName(DefaultHandlerName) != null) return false;
            var core = compilation.GetSpecialType(SpecialType.System_String).ContainingAssembly;
            foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
            {
                var handler = assembly.GetTypeByMetadataName(DefaultHandlerName);
                if (handler != null && !SymbolEqualityComparer.Default.Equals(handler.ContainingAssembly, core)) return false;
            }
            // Targets without the well-known handler use legacy string formatting.
            return true;
        }
    }
}
