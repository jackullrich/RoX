using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RoX.RoXRenamer
{
    /// <summary>
    /// Centralizes all "should we rename this symbol?" decisions.
    /// </summary>
    public sealed class SymbolFilter
    {
        private readonly Dictionary<ISymbol, bool> _shouldRenameCache = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol, bool> _interfaceImplementationCache = new(SymbolEqualityComparer.Default);

        public bool ShouldRename(ISymbol symbol)
        {
            if (_shouldRenameCache.TryGetValue(symbol, out var cached))
                return cached;

            var shouldRename = ShouldRenameCore(symbol);
            _shouldRenameCache[symbol] = shouldRename;
            return shouldRename;
        }

        private bool ShouldRenameCore(ISymbol symbol)
        {
            // Skip symbols not declared in source
            if (!symbol.Locations.Any(l => l.IsInSource))
                return false;

            // Skip compiler-generated symbols
            if (symbol.IsImplicitlyDeclared)
                return false;

            // Skip entry points
            if (symbol is IMethodSymbol { Name: "Main" })
                return false;

            // Skip DllImport methods
            if (IsDllImport(symbol))
                return false;

            // Skip override members (Roslyn renames the base, which cascades)
            if (IsOverride(symbol))
                return false;

            // A namespace that source shares with a referenced assembly is one merged
            // symbol: `namespace System.Diagnostics.CodeAnalysis` in a polyfill file is
            // the framework's namespace too, and renaming it moves every
            // `using System.Diagnostics.CodeAnalysis;` away from the framework types.
            if (symbol is INamespaceSymbol && symbol.Locations.Any(l => l.IsInMetadata))
                return false;

            // A source type in a namespace the compiler and runtime read by full name
            // is a polyfill: a renamed CallerArgumentExpressionAttribute or
            // ModuleInitializerAttribute still compiles but no longer does anything.
            // Keep such types and their members.
            if (IsInFrameworkPolyfillType(symbol))
                return false;

            // foreach, await, deconstruction, using on a ref struct, interpolated
            // string handlers, collection initializers and index/range access find
            // these members by name, with no identifier to rewrite at the use.
            if (IsCompilerPatternMember(symbol))
                return false;

            // Skip explicit interface implementations
            if (IsInterfaceImplementation(symbol))
                return false;

            // An explicit implementation is named by its interface member. When the
            // interface does not resolve, Roslyn reports no implementation link and the
            // check above misses it, so also go by the declaration's syntax.
            if (IsExplicitImplementationSyntax(symbol))
                return false;

            // Skip extern methods
            if (symbol is IMethodSymbol { IsExtern: true })
                return false;

            // Skip fields in structs with StructLayout (interop)
            if (IsInteropField(symbol))
                return false;

            // Skip constructors, destructors, operators (not renameable)
            if (symbol is IMethodSymbol ms)
            {
                if (ms.Name.StartsWith("__rox_vm_b_", StringComparison.Ordinal))
                    return false;

                if (ms.MethodKind is MethodKind.Constructor
                    or MethodKind.StaticConstructor
                    or MethodKind.Destructor
                    or MethodKind.UserDefinedOperator
                    or MethodKind.Conversion
                    or MethodKind.PropertyGet
                    or MethodKind.PropertySet
                    or MethodKind.EventAdd
                    or MethodKind.EventRemove
                    or MethodKind.EventRaise)
                {
                    return false;
                }
            }

            // A positional record parameter and the member it initializes are one name:
            // `record R(int X)` declares parameter X and property X at the same
            // identifier, and an explicitly declared member X replaces the synthesized
            // one only while the names match. Property uses, `with` initializers,
            // property patterns and named arguments bind to different symbols, so
            // the parameter and the member cannot be renamed independently. Keep both.
            if (IsRecordPositionalName(symbol))
                return false;

            // Parameters: skip if containing method is override/interface impl/extern/DllImport
            if (symbol is IParameterSymbol param)
            {
                if (param.IsThis) return false;

                // [CallerArgumentExpression("value")] or
                // [InterpolatedStringHandlerArgument("value")] on another parameter, or
                // [return: NotNullIfNotNull("value")], names this one by string; renamed,
                // the caller passes the default instead or the build fails.
                if (IsNamedByParameterAttribute(param)) return false;

                var containingMethod = param.ContainingSymbol as IMethodSymbol;
                if (containingMethod != null)
                {
                    if (containingMethod.IsOverride) return false;
                    if (containingMethod.IsExtern) return false;
                    if (IsDllImport(containingMethod)) return false;
                    if (IsInterfaceImplementation(containingMethod)) return false;

                    if (containingMethod.MethodKind is MethodKind.PropertySet
                        or MethodKind.EventAdd or MethodKind.EventRemove)
                        return false;
                }
            }

            return true;
        }

        private static bool IsRecordPositionalName(ISymbol symbol)
        {
            if (symbol is IParameterSymbol parameter)
                return IsRecordPositionalParameter(parameter);

            if (symbol is not (IPropertySymbol or IFieldSymbol)
                || symbol.ContainingType is not { IsRecord: true } record)
            {
                return false;
            }

            return record.InstanceConstructors.Any(constructor =>
                constructor.Parameters.Any(candidate =>
                    candidate.Name == symbol.Name && IsRecordPositionalParameter(candidate)));
        }

        private static bool IsRecordPositionalParameter(IParameterSymbol parameter)
        {
            if (parameter.ContainingSymbol is not IMethodSymbol { MethodKind: MethodKind.Constructor } constructor
                || !constructor.ContainingType.IsRecord)
            {
                return false;
            }

            // Only the primary constructor's parameter list hangs off the record
            // declaration itself; parameters of ordinary record constructors are free.
            return parameter.DeclaringSyntaxReferences.Any(reference =>
                reference.GetSyntax() is ParameterSyntax
                {
                    Parent: ParameterListSyntax { Parent: RecordDeclarationSyntax }
                });
        }

        private static bool IsDllImport(ISymbol symbol)
        {
            if (symbol is not IMethodSymbol ms)
                return false;

            return ms.GetAttributes().Any(a =>
                a.AttributeClass?.ToDisplayString() ==
                "System.Runtime.InteropServices.DllImportAttribute");
        }

        private static readonly HashSet<string> PatternMemberNames = new(StringComparer.Ordinal)
        {
            "GetEnumerator", "MoveNext", "Current",
            "GetAsyncEnumerator", "MoveNextAsync",
            "GetAwaiter", "IsCompleted", "GetResult", "OnCompleted", "UnsafeOnCompleted",
            "Deconstruct", "Dispose", "DisposeAsync", "GetPinnableReference",
            "AppendLiteral", "AppendFormatted",
            // Collection initializers and implicit Index/Range support. Kept by name
            // wherever they are declared: an override or implementation takes its
            // name from the root of its rename family, which may be an interface or
            // base class where the pattern is not visible.
            "Add", "Length", "Count", "Slice",
        };

        private static bool IsCompilerPatternMember(ISymbol symbol)
        {
            if (symbol is not (IMethodSymbol or IPropertySymbol))
                return false;

            return PatternMemberNames.Contains(symbol.Name);
        }

        private static readonly HashSet<string> ParameterNamingAttributes = new(StringComparer.Ordinal)
        {
            "CallerArgumentExpressionAttribute",
            "InterpolatedStringHandlerArgumentAttribute",
            "NotNullIfNotNullAttribute",
        };

        private static bool IsNamedByParameterAttribute(IParameterSymbol parameter)
        {
            var (siblings, returnAttributes) = parameter.ContainingSymbol switch
            {
                IMethodSymbol method => (method.Parameters, method.GetReturnTypeAttributes()),
                IPropertySymbol indexer => (indexer.Parameters, indexer.GetAttributes()),
                _ => (default, default),
            };
            if (siblings.IsDefaultOrEmpty)
                return false;

            var attributes = siblings.SelectMany(sibling => sibling.GetAttributes());
            if (!returnAttributes.IsDefaultOrEmpty)
                attributes = attributes.Concat(returnAttributes);

            return attributes.Any(attribute =>
                attribute.AttributeClass is { } attributeClass
                && ParameterNamingAttributes.Contains(attributeClass.Name)
                && attribute.ConstructorArguments.Any(argument => NamesParameter(argument, parameter.Name)));
        }

        private static bool NamesParameter(TypedConstant argument, string name)
            => argument.Kind == TypedConstantKind.Array
                ? !argument.Values.IsDefault && argument.Values.Any(value => value.Value as string == name)
                : argument.Value as string == name;

        // Namespaces whose types the compiler or runtime recognize by full name
        // (nullable and trimming attributes, IsExternalInit, ModuleInitializer,
        // Index/Range, platform and interop attributes). A library such as
        // System.Reactive is not in this list and is renamed as usual.
        private static readonly HashSet<string> PolyfillNamespaces = new(StringComparer.Ordinal)
        {
            "System",
            "System.Diagnostics",
            "System.Diagnostics.CodeAnalysis",
            "System.Runtime.CompilerServices",
            "System.Runtime.InteropServices",
            "System.Runtime.Versioning",
        };

        private static bool IsInFrameworkPolyfillType(ISymbol symbol)
        {
            // Only names the compiler or runtime can look up: the types and their
            // members. Parameters, locals and type parameters inside them stay free.
            if (symbol is not (INamedTypeSymbol or IMethodSymbol or IPropertySymbol
                    or IFieldSymbol or IEventSymbol))
            {
                return false;
            }

            var type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
            while (type?.ContainingType != null)
                type = type.ContainingType;

            // A source symbol's namespace is its module's, not the merged one, so this
            // goes by name rather than by a shared metadata location.
            var ns = type?.ContainingNamespace;
            return ns is { IsGlobalNamespace: false }
                && PolyfillNamespaces.Contains(ns.ToDisplayString());
        }

        private static bool IsExplicitImplementationSyntax(ISymbol symbol)
        {
            if (symbol is not (IMethodSymbol or IPropertySymbol or IEventSymbol))
                return false;

            if (symbol is IMethodSymbol { MethodKind: MethodKind.ExplicitInterfaceImplementation })
                return true;

            return symbol.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax() switch
            {
                MethodDeclarationSyntax method => method.ExplicitInterfaceSpecifier != null,
                BasePropertyDeclarationSyntax property => property.ExplicitInterfaceSpecifier != null,
                _ => false,
            });
        }

        private static bool IsOverride(ISymbol symbol)
        {
            return symbol is IMethodSymbol { IsOverride: true }
                or IPropertySymbol { IsOverride: true }
                or IEventSymbol { IsOverride: true };
        }

        private bool IsInterfaceImplementation(ISymbol symbol)
        {
            if (_interfaceImplementationCache.TryGetValue(symbol, out var cached))
                return cached;

            if (symbol.ContainingType == null)
                return _interfaceImplementationCache[symbol] = false;

            var containingType = symbol.ContainingType;

            foreach (var iface in containingType.AllInterfaces)
            {
                foreach (var member in iface.GetMembers())
                {
                    var impl = containingType.FindImplementationForInterfaceMember(member);
                    if (impl != null && SymbolEqualityComparer.Default.Equals(symbol, impl))
                        return _interfaceImplementationCache[symbol] = true;
                }
            }

            return _interfaceImplementationCache[symbol] = false;
        }

        private static bool IsInteropField(ISymbol symbol)
        {
            if (symbol is not IFieldSymbol field)
                return false;

            var containingType = field.ContainingType;
            if (containingType == null)
                return false;

            return containingType.GetAttributes().Any(a =>
                a.AttributeClass?.ToDisplayString() ==
                "System.Runtime.InteropServices.StructLayoutAttribute");
        }
    }
}
