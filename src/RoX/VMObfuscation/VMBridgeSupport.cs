using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RoX.VMObfuscation
{
    internal sealed class VMBridgeMethod
    {
        public string Key { get; init; } = "";
        public string HostTypeKey { get; init; } = "";
        public string HostTypeName { get; init; } = "";
        public string MethodName { get; init; } = "";
        public string Source { get; init; } = "";

        public MemberDeclarationSyntax ParseMember()
        {
            return SyntaxFactory.ParseMemberDeclaration(Source)!;
        }
    }

    internal sealed class VMBridgeTarget
    {
        public required INamedTypeSymbol HostType { get; init; }
        public required INamedTypeSymbol AccessType { get; init; }
    }

    internal static class VMBridgeSupport
    {
        private static readonly SymbolDisplayFormat QualifiedFormat = new(
            globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
            miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

        public static string FormatType(ITypeSymbol type)
        {
            // The qualified format spells void as global::System.Void, which C#
            // rejects (CS0673): `typeof(void)` and `void*` need the keyword.
            return type switch
            {
                { SpecialType: SpecialType.System_Void } => "void",
                IPointerTypeSymbol pointer => FormatType(pointer.PointedAtType) + "*",
                _ => type.ToDisplayString(QualifiedFormat),
            };
        }

        /// <summary>
        /// Returns T for a <c>params Span&lt;T&gt;</c> or
        /// <c>params ReadOnlySpan&lt;T&gt;</c> parameter, otherwise null. A span
        /// cannot be boxed into the VM's object slots, so the compiler passes the
        /// expanded arguments as T[] and the bridge wraps that array in the span.
        /// </summary>
        public static ITypeSymbol? GetParamsSpanElementType(IParameterSymbol parameter)
        {
            if (!parameter.IsParams ||
                parameter.Type is not INamedTypeSymbol { IsRefLikeType: true, TypeArguments.Length: 1 } type)
            {
                return null;
            }

            var definition = type.OriginalDefinition;
            if (definition.ContainingType != null ||
                definition.ContainingNamespace is not { Name: "System", ContainingNamespace.IsGlobalNamespace: true })
            {
                return null;
            }

            return definition.MetadataName is "Span`1" or "ReadOnlySpan`1"
                ? type.TypeArguments[0]
                : null;
        }

        /// <summary>
        /// Formats the expression a bridge uses to read argument
        /// <paramref name="index"/> out of the VM's object[] for
        /// <paramref name="parameter"/>.
        /// </summary>
        public static string FormatArgument(IParameterSymbol parameter, int index)
        {
            var spanElementType = GetParamsSpanElementType(parameter);
            if (spanElementType != null)
            {
                // Constructing the span, rather than relying on the implicit
                // array conversion, keeps overload resolution on the span overload
                // when the method also has a params array overload (string.Join).
                return $"new {FormatType(parameter.Type)}(({FormatType(spanElementType)}[])_a[{index}])";
            }

            EnsureBoxable(parameter.Type, parameter);
            return $"({FormatType(parameter.Type)})_a[{index}]";
        }

        /// <summary>
        /// Rejects a value the VM cannot hold: its stack, locals and call
        /// arguments are all object, and a ref-like or pointer value cannot be
        /// converted to object.
        /// </summary>
        public static void EnsureBoxable(ITypeSymbol type, ISymbol member)
        {
            if (type.IsRefLikeType || type.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer)
            {
                throw new NotSupportedException(
                    $"VM cannot box '{type.ToDisplayString()}' used by '{member.ToDisplayString()}'.");
            }
        }

        /// <summary>
        /// True when <c>new T(...)</c> through <paramref name="constructor"/> is
        /// only valid together with an object initializer: the type or one of its
        /// bases declares required members and the constructor does not promise
        /// to set them.
        /// </summary>
        public static bool LeavesRequiredMembersUnset(IMethodSymbol constructor)
        {
            if (constructor.GetAttributes().Any(attribute =>
                    attribute.AttributeClass?.ToDisplayString()
                        == "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute"))
            {
                return false;
            }

            for (var type = constructor.ContainingType; type != null; type = type.BaseType)
            {
                foreach (var member in type.GetMembers())
                {
                    if (member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true })
                        return true;
                }
            }

            return false;
        }

        public static bool IsExternallyAccessible(Accessibility accessibility)
        {
            return accessibility == Accessibility.Public ||
                   accessibility == Accessibility.Internal ||
                   accessibility == Accessibility.ProtectedOrInternal;
        }

        private static bool CanReferenceNamedType(INamedTypeSymbol? type)
        {
            if (type == null)
                return false;

            for (var current = type; current != null; current = current.ContainingType)
            {
                if (!IsExternallyAccessible(current.DeclaredAccessibility))
                    return false;
            }

            return true;
        }

        public static bool CanReferenceType(ITypeSymbol? type)
        {
            if (type == null)
                return false;

            switch (type)
            {
                case ITypeParameterSymbol:
                case IDynamicTypeSymbol:
                case IFunctionPointerTypeSymbol:
                    return true;

                case IArrayTypeSymbol arrayType:
                    return CanReferenceType(arrayType.ElementType);

                case IPointerTypeSymbol pointerType:
                    return CanReferenceType(pointerType.PointedAtType);

                case INamedTypeSymbol namedType:
                    if (!CanReferenceNamedType(namedType))
                        return false;

                    foreach (var typeArg in namedType.TypeArguments)
                    {
                        if (!CanReferenceType(typeArg))
                            return false;
                    }

                    return true;

                default:
                    return true;
            }
        }

        public static bool CanReferenceType(ITypeSymbol? type, Compilation? compilation)
        {
            if (compilation == null)
                return CanReferenceType(type);

            if (type == null)
                return false;

            switch (type)
            {
                case ITypeParameterSymbol:
                case IDynamicTypeSymbol:
                case IFunctionPointerTypeSymbol:
                    return true;

                case IArrayTypeSymbol arrayType:
                    return CanReferenceType(arrayType.ElementType, compilation);

                case IPointerTypeSymbol pointerType:
                    return CanReferenceType(pointerType.PointedAtType, compilation);

                case INamedTypeSymbol namedType:
                    if (!CanAccessFromGeneratedCode(namedType, compilation))
                        return false;

                    return namedType.TypeArguments.All(
                        typeArgument => CanReferenceType(typeArgument, compilation));

                default:
                    return true;
            }
        }

        public static bool RequiresBridge(ISymbol symbol)
        {
            if (symbol is INamedTypeSymbol namedType)
                return !CanReferenceType(namedType);

            return symbol.ContainingType is INamedTypeSymbol containingType &&
                   (!CanReferenceType(containingType) || !IsExternallyAccessible(symbol.DeclaredAccessibility));
        }

        public static bool RequiresBridge(ISymbol symbol, Compilation? compilation)
        {
            if (compilation == null)
                return RequiresBridge(symbol);

            if (symbol is INamedTypeSymbol namedType)
                return !CanReferenceType(namedType, compilation);

            return !CanAccessFromGeneratedCode(symbol, compilation);
        }

        private static bool CanAccessFromGeneratedCode(
            ISymbol symbol,
            Compilation compilation)
        {
            // The VM data class is not derived from the accessed type. Roslyn's
            // assembly-level query does not reliably distinguish a protected accessor
            // from its public property, so reject protected-only forms explicitly.
            if (symbol.DeclaredAccessibility is Accessibility.Protected
                or Accessibility.ProtectedAndInternal)
            {
                return false;
            }

            return IsAccessibleWithin(compilation, symbol, compilation.Assembly);
        }

        private static bool IsAccessibleWithin(
            Compilation compilation,
            ISymbol symbol,
            ISymbol within,
            ITypeSymbol? throughType = null)
        {
            try
            {
                return compilation.IsSymbolAccessibleWithin(symbol, within, throughType);
            }
            catch (ArgumentException)
            {
                // A project-reference symbol can originate from the referenced
                // project's source compilation rather than this compilation's
                // metadata view. Roslyn rejects that symbol identity. Treat it as
                // inaccessible so VM eligibility fails closed for this method.
                return false;
            }
        }

        public static bool RequiresBridge(IMethodSymbol method)
        {
            if (RequiresBridge((ISymbol)method))
                return true;

            if (!CanReferenceType(method.ReturnType))
                return true;

            foreach (var parameter in method.Parameters)
            {
                if (!CanReferenceType(parameter.Type))
                    return true;
            }

            return false;
        }

        public static bool RequiresBridge(IMethodSymbol method, Compilation? compilation)
        {
            if (RequiresBridge((ISymbol)method, compilation))
                return true;

            if (!CanReferenceType(method.ReturnType, compilation))
                return true;

            // The thunk spells out the type arguments and, for a reduced extension
            // call, casts the receiver to the `this` parameter's type. Neither is
            // part of the reduced method's parameter list.
            if (method.TypeArguments.Any(typeArgument => !CanReferenceType(typeArgument, compilation)))
                return true;

            if (method.ReducedFrom != null
                && method.ReceiverType != null
                && !CanReferenceType(method.ReceiverType, compilation))
            {
                return true;
            }

            return method.Parameters.Any(
                parameter => !CanReferenceType(parameter.Type, compilation));
        }

        public static bool RequiresBridge(IPropertySymbol property, bool isSetter)
        {
            if (RequiresBridge((ISymbol)property))
                return true;

            var accessor = isSetter ? property.SetMethod : property.GetMethod;
            if (accessor == null || !IsExternallyAccessible(accessor.DeclaredAccessibility))
                return true;

            if (!CanReferenceType(property.Type))
                return true;

            foreach (var parameter in property.Parameters)
            {
                if (!CanReferenceType(parameter.Type))
                    return true;
            }

            return false;
        }

        public static bool RequiresBridge(
            IPropertySymbol property,
            bool isSetter,
            Compilation? compilation)
        {
            if (RequiresBridge((ISymbol)property, compilation))
                return true;

            var accessor = isSetter ? property.SetMethod : property.GetMethod;
            if (accessor == null
                || !IsExternallyAccessible(accessor.DeclaredAccessibility)
                || RequiresBridge((ISymbol)accessor, compilation))
            {
                return true;
            }

            if (!CanReferenceType(property.Type, compilation))
                return true;

            return property.Parameters.Any(
                parameter => !CanReferenceType(parameter.Type, compilation));
        }

        public static bool RequiresBridge(IFieldSymbol field)
        {
            return RequiresBridge((ISymbol)field) || !CanReferenceType(field.Type);
        }

        public static bool RequiresBridge(IFieldSymbol field, Compilation? compilation)
        {
            return RequiresBridge((ISymbol)field, compilation)
                || !CanReferenceType(field.Type, compilation);
        }

        public static INamedTypeSymbol? FindBridgeHost(INamedTypeSymbol? type)
        {
            // Bridge calls still require a host type the VM data class can reference.
            // The host must also be declared in this compilation: bridge injection only
            // visits project source and cannot add members to framework/metadata types.
            for (var current = type; current != null; current = current.ContainingType)
            {
                if (current.TypeKind != TypeKind.Interface
                    && current.DeclaringSyntaxReferences.Length > 0
                    && CanReferenceType(current))
                {
                    return current;
                }
            }

            return null;
        }

        public static VMBridgeTarget? FindBridgeTarget(
            ISymbol symbol,
            INamedTypeSymbol? accessContext,
            Compilation? compilation)
        {
            if (symbol is INamedTypeSymbol namedType)
            {
                var typeHost = FindBridgeHost(namedType);
                if (typeHost == null
                    || (compilation != null
                        && !SymbolEqualityComparer.Default.Equals(
                            typeHost.ContainingAssembly,
                            compilation.Assembly)))
                {
                    return null;
                }

                if (compilation != null
                    && !IsAccessibleWithin(compilation, namedType, typeHost))
                {
                    return null;
                }

                return new VMBridgeTarget
                {
                    HostType = typeHost,
                    AccessType = namedType,
                };
            }

            var declaringType = symbol.ContainingType;
            if (declaringType == null)
                return null;

            var declarationHost = FindBridgeHost(declaringType);
            if (declarationHost != null
                && (compilation == null
                    || SymbolEqualityComparer.Default.Equals(
                        declarationHost.ContainingAssembly,
                        compilation.Assembly))
                && (compilation == null
                    || IsAccessibleWithin(
                        compilation,
                        symbol,
                        declarationHost,
                        symbol.IsStatic ? null : declaringType)))
            {
                return new VMBridgeTarget
                {
                    HostType = declarationHost,
                    AccessType = declaringType,
                };
            }

            // A protected member may live in framework metadata, where no declaration
            // can be rewritten. In that case, host the bridge on the source-derived
            // caller type and access the member through that derived type. Roslyn's
            // accessibility check enforces the protected receiver rules for us.
            //
            // The caller type can also be the only place that can name the declaring
            // type at all, as with the public List<T>.Count of a List<PrivateNested>.
            // The caller is then unrelated to the declaring type and the receiver
            // keeps its own type.
            if (compilation == null
                || accessContext == null
                || !CanHostAccessContextBridge(accessContext)
                || !HasReferenceableBridgeSignature(symbol))
            {
                return null;
            }

            var accessType = DerivesFrom(accessContext, declaringType) ? accessContext : declaringType;
            if (!IsAccessibleWithin(compilation, accessType, accessContext)
                || !IsAccessibleWithin(
                    compilation,
                    symbol,
                    accessContext,
                    symbol.IsStatic ? null : accessType))
            {
                return null;
            }

            return new VMBridgeTarget
            {
                HostType = accessContext,
                AccessType = accessType,
            };
        }

        private static bool DerivesFrom(INamedTypeSymbol type, INamedTypeSymbol baseType)
        {
            for (var current = type.BaseType; current != null; current = current.BaseType)
            {
                if (SymbolEqualityComparer.Default.Equals(current, baseType)
                    || SymbolEqualityComparer.Default.Equals(
                        current.OriginalDefinition,
                        baseType.OriginalDefinition))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool CanHostAccessContextBridge(INamedTypeSymbol type)
        {
            return type.TypeKind != TypeKind.Interface
                && type.DeclaringSyntaxReferences.Length > 0
                && CanReferenceType(type);
        }

        private static bool HasReferenceableBridgeSignature(ISymbol symbol)
        {
            switch (symbol)
            {
                case IFieldSymbol field:
                    return CanReferenceType(field.Type);

                case IPropertySymbol property:
                    return CanReferenceType(property.Type)
                        && property.Parameters.All(parameter => CanReferenceType(parameter.Type));

                case IMethodSymbol method when method.MethodKind == MethodKind.Constructor:
                    return false;

                case IMethodSymbol method:
                    return CanReferenceType(method.ReturnType)
                        && method.Parameters.All(parameter => CanReferenceType(parameter.Type))
                        && method.TypeArguments.All(CanReferenceType);

                default:
                    return false;
            }
        }
    }

    internal sealed class VMBridgeRewriter : CSharpSyntaxRewriter
    {
        private readonly Dictionary<string, List<VMBridgeMethod>> _bridgesByHost;
        private readonly HashSet<string> _injectedHosts;
        private readonly SemanticModel _model;

        public int RewrittenCount { get; private set; }

        public VMBridgeRewriter(
            Dictionary<string, List<VMBridgeMethod>> bridgesByHost,
            HashSet<string> injectedHosts,
            SemanticModel model)
        {
            _bridgesByHost = bridgesByHost;
            _injectedHosts = injectedHosts;
            _model = model;
        }

        public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax node)
        {
            return RewriteType(node);
        }

        public override SyntaxNode? VisitStructDeclaration(StructDeclarationSyntax node)
        {
            return RewriteType(node);
        }

        public override SyntaxNode? VisitRecordDeclaration(RecordDeclarationSyntax node)
        {
            return RewriteType(node);
        }

        private SyntaxNode RewriteType(TypeDeclarationSyntax node)
        {
            var symbol = _model.GetDeclaredSymbol(node);

            var visitedMembers = new List<MemberDeclarationSyntax>(node.Members.Count);
            foreach (var member in node.Members)
            {
                var visited = Visit(member);
                if (visited is MemberDeclarationSyntax memberDecl)
                    visitedMembers.Add(memberDecl);
            }

            node = node.WithMembers(SyntaxFactory.List(visitedMembers));
            if (symbol == null)
                return node;

            var key = VMBridgeSupport.FormatType(symbol);
            if (_injectedHosts.Contains(key) || !_bridgesByHost.TryGetValue(key, out var bridges))
                return node;

            var members = new List<MemberDeclarationSyntax>();
            foreach (var bridge in bridges)
                members.Add(bridge.ParseMember());

            if (members.Count == 0)
                return node;

            _injectedHosts.Add(key);
            RewrittenCount += members.Count;
            return node.AddMembers(members.ToArray());
        }
    }
}
