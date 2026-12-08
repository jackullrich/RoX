using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RoX
{
    internal static class GeneratedMethodContracts
    {
        internal static async Task<bool> HasCoreNoInliningAsync(Document document, CancellationToken cancellationToken,
            IReadOnlyCollection<string>? requiredNames = null)
        {
            var root = await document.GetSyntaxRootAsync(cancellationToken);
            var model = await document.GetSemanticModelAsync(cancellationToken);
            if (root == null || model == null) return false;
            var core = model.Compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                string name = method.Identifier.ValueText;
                if (requiredNames != null && !requiredNames.Contains(name)) continue;
                seen.Add(name);
                if (model.GetDeclaredSymbol(method)?.GetAttributes().Any(a =>
                    a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.MethodImplAttribute"
                    && SymbolEqualityComparer.Default.Equals(a.AttributeClass.ContainingAssembly, core)
                    && a.ConstructorArguments is [{ Value: { } flags }]
                    && Convert.ToInt32(flags, CultureInfo.InvariantCulture)
                        == (int)System.Runtime.CompilerServices.MethodImplOptions.NoInlining) != true) return false;
            }
            return seen.Count > 0 && (requiredNames == null || requiredNames.All(seen.Contains));
        }
    }
}
