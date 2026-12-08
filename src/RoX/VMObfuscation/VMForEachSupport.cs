using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Linq;

namespace RoX.VMObfuscation
{
    /// <summary>
    /// A verified lowering plan for ordinary synchronous foreach. Mutable struct
    /// enumerators are supported only when their compiler-selected members are the
    /// exact implementations reached through IEnumerator/IEnumerator&lt;T&gt;; this lets
    /// the VM mutate one boxed enumerator without changing pattern-enumeration behavior.
    /// </summary>
    internal sealed class VMForEachPlan
    {
        internal required ForEachStatementInfo Info { get; init; }
        internal required ILocalSymbol IterationLocal { get; init; }
        internal required ITypeSymbol CollectionType { get; init; }
        internal required IMethodSymbol GetEnumeratorMethod { get; init; }
        internal required ITypeSymbol EnumeratorType { get; init; }
        internal ITypeSymbol? BoxedCurrentType { get; init; }
        internal bool UsesBoxedInterfaceDispatch => BoxedCurrentType != null;
    }

    internal static class VMForEachSupport
    {
        internal static bool TryCreate(
            ForEachStatementSyntax statement,
            SemanticModel model,
            out VMForEachPlan? plan)
        {
            plan = null;
            if (model.GetDeclaredSymbol(statement) is not ILocalSymbol iterationLocal
                || iterationLocal.RefKind != RefKind.None)
            {
                return false;
            }

            var collectionType = model.GetTypeInfo(statement.Expression).Type;
            if (collectionType == null || collectionType.IsValueType)
                return false;

            var info = model.GetForEachStatementInfo(statement);
            if (info.GetEnumeratorMethod == null
                || info.MoveNextMethod == null
                || info.CurrentProperty == null)
            {
                return false;
            }

            var getEnumeratorMethod = info.GetEnumeratorMethod;
            if (getEnumeratorMethod.IsExtensionMethod
                && getEnumeratorMethod.ReducedFrom == null)
            {
                getEnumeratorMethod = getEnumeratorMethod.ReduceExtensionMethod(collectionType);
            }

            // Foreach may bind an extension GetEnumerator with omitted optional
            // arguments. The VM call site currently supplies only the receiver, so
            // keep those shapes fail-closed rather than indexing missing thunk args.
            if (getEnumeratorMethod == null
                || getEnumeratorMethod.Parameters.Length != 0
                || info.MoveNextMethod.Parameters.Length != 0
                || info.CurrentProperty.Parameters.Length != 0)
            {
                return false;
            }

            var enumeratorType = getEnumeratorMethod.ReturnType;
            if (enumeratorType is INamedTypeSymbol { IsRefLikeType: true })
                return false;

            // Every VM value crosses object[] storage. Ref-like values, pointers, and
            // function pointers cannot be boxed. The generated global call table must
            // also be able to name Current and the iteration type; inaccessible types
            // stay on the original source path until the implicit foreach calls gain
            // the same context-aware bridge support as explicit member calls.
            if (!IsObjectArrayRepresentable(info.CurrentProperty.Type)
                || !IsObjectArrayRepresentable(iterationLocal.Type)
                || !VMBridgeSupport.CanReferenceType(
                    info.CurrentProperty.Type,
                    model.Compilation)
                || !VMBridgeSupport.CanReferenceType(
                    iterationLocal.Type,
                    model.Compilation))
            {
                return false;
            }

            ITypeSymbol? boxedCurrentType = null;
            if (enumeratorType.IsValueType)
            {
                if (enumeratorType is not INamedTypeSymbol namedEnumerator
                    || !TryValidateBoxedInterfaceDispatch(
                        namedEnumerator,
                        info,
                        out boxedCurrentType))
                {
                    return false;
                }
            }

            bool conversionsAreSafe;
            if (collectionType is IArrayTypeSymbol arrayType)
            {
                // Roslyn exposes hidden object/unboxing conversions for array foreach,
                // while the VM local already contains the boxed element itself.
                conversionsAreSafe = SymbolEqualityComparer.Default.Equals(
                    arrayType.ElementType,
                    iterationLocal.Type);
            }
            else
            {
                conversionsAreSafe = IsRepresentationPreserving(info.CurrentConversion)
                    && IsRepresentationPreserving(info.ElementConversion);
            }

            if (!conversionsAreSafe)
                return false;

            plan = new VMForEachPlan
            {
                Info = info,
                IterationLocal = iterationLocal,
                CollectionType = collectionType,
                GetEnumeratorMethod = getEnumeratorMethod,
                EnumeratorType = enumeratorType,
                BoxedCurrentType = boxedCurrentType,
            };
            return true;
        }

        private static bool TryValidateBoxedInterfaceDispatch(
            INamedTypeSymbol enumeratorType,
            ForEachStatementInfo info,
            out ITypeSymbol? currentType)
        {
            currentType = null;

            var nonGenericEnumerator = enumeratorType.AllInterfaces.FirstOrDefault(
                iface => iface.SpecialType == SpecialType.System_Collections_IEnumerator);
            var moveNext = nonGenericEnumerator?.GetMembers("MoveNext")
                .OfType<IMethodSymbol>()
                .FirstOrDefault(method => method.Parameters.Length == 0);
            if (moveNext == null
                || !MapsTo(enumeratorType, moveNext, info.MoveNextMethod!))
            {
                return false;
            }

            foreach (var genericEnumerator in enumeratorType.AllInterfaces.Where(
                iface => iface.OriginalDefinition.SpecialType
                    == SpecialType.System_Collections_Generic_IEnumerator_T))
            {
                var current = genericEnumerator.GetMembers("Current")
                    .OfType<IPropertySymbol>()
                    .FirstOrDefault(property => property.Parameters.Length == 0);
                if (current != null
                    && MapsTo(enumeratorType, current, info.CurrentProperty!))
                {
                    currentType = current.Type;
                    break;
                }
            }

            if (currentType == null)
                return false;

            if (info.DisposeMethod == null)
                return true;

            var disposable = enumeratorType.AllInterfaces.FirstOrDefault(
                iface => iface.SpecialType == SpecialType.System_IDisposable);
            var dispose = disposable?.GetMembers("Dispose")
                .OfType<IMethodSymbol>()
                .FirstOrDefault(method => method.Parameters.Length == 0);
            if (dispose == null)
                return false;

            var implementation = enumeratorType.FindImplementationForInterfaceMember(dispose);
            return SymbolEqualityComparer.Default.Equals(implementation, info.DisposeMethod)
                || SymbolEqualityComparer.Default.Equals(dispose, info.DisposeMethod);
        }

        private static bool MapsTo(
            INamedTypeSymbol enumeratorType,
            ISymbol interfaceMember,
            ISymbol selectedMember)
        {
            return SymbolEqualityComparer.Default.Equals(
                enumeratorType.FindImplementationForInterfaceMember(interfaceMember),
                selectedMember);
        }

        private static bool IsRepresentationPreserving(Conversion conversion)
        {
            return conversion.IsIdentity
                || (conversion.IsImplicit && (conversion.IsReference || conversion.IsBoxing));
        }

        private static bool IsObjectArrayRepresentable(ITypeSymbol type)
        {
            return type is not IPointerTypeSymbol
                && type is not IFunctionPointerTypeSymbol
                && type is not INamedTypeSymbol { IsRefLikeType: true }
                && type.SpecialType != SpecialType.System_Void;
        }
    }
}
