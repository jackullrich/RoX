using Microsoft.CodeAnalysis;
using System;

namespace RoX
{
    internal static class ObfuscationAttributeFacts
    {
        internal const string MetadataName = "System.Reflection.ObfuscationAttribute";

        internal static bool IsBclObfuscationAttribute(INamedTypeSymbol? type)
        {
            if (type == null
                || type.Arity != 0
                || type.ContainingType != null
                || type.MetadataName != "ObfuscationAttribute"
                || type.ContainingNamespace?.ToDisplayString() != "System.Reflection")
            {
                return false;
            }

            // ObfuscationAttribute is defined by the core library on both modern .NET
            // and .NET Framework. Requiring that same assembly to define System.Object
            // prevents a source or third-party lookalike with the same namespace/name
            // from becoming a targeting directive.
            var objectType = type.ContainingAssembly?.GetTypeByMetadataName("System.Object");
            return objectType?.SpecialType == SpecialType.System_Object;
        }

        internal static bool IsBclObfuscationAttribute(AttributeData attribute)
            => IsBclObfuscationAttribute(attribute.AttributeClass);

        internal static Directive ReadDirective(AttributeData attribute)
        {
            var exclude = true;
            var applyToMembers = true;
            var stripAfterObfuscation = true;
            var feature = "all";

            foreach (var argument in attribute.NamedArguments)
            {
                switch (argument.Key)
                {
                    case "Exclude" when argument.Value.Value is bool value:
                        exclude = value;
                        break;
                    case "ApplyToMembers" when argument.Value.Value is bool value:
                        applyToMembers = value;
                        break;
                    case "StripAfterObfuscation" when argument.Value.Value is bool value:
                        stripAfterObfuscation = value;
                        break;
                    case "Feature" when argument.Value.Value is string value:
                        feature = value;
                        break;
                }
            }

            return new Directive(
                Exclude: exclude,
                ApplyToMembers: applyToMembers,
                StripAfterObfuscation: stripAfterObfuscation,
                Feature: NormalizeFeature(feature));
        }

        internal static int GetFeatureRank(
            string? directiveFeature,
            string featureCliName,
            bool enabledByDefault)
        {
            var feature = NormalizeFeature(directiveFeature);
            if (string.Equals(feature, featureCliName.Trim(), StringComparison.OrdinalIgnoreCase))
                return 3;
            if (enabledByDefault
                && string.Equals(feature, "default", StringComparison.OrdinalIgnoreCase))
            {
                return 2;
            }
            if (string.Equals(feature, "all", StringComparison.OrdinalIgnoreCase))
                return 1;
            return 0;
        }

        internal static string NormalizeFeature(string? feature)
            => feature?.Trim() ?? string.Empty;

        internal readonly record struct Directive(
            bool Exclude,
            bool ApplyToMembers,
            bool StripAfterObfuscation,
            string Feature);
    }
}
