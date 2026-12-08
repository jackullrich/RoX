using Microsoft.CodeAnalysis;
using System;

namespace RoX.VMObfuscation.IR
{
    internal enum VMValueKind
    {
        Unknown,
        Void,
        Null,
        Boolean,
        Int8,
        UInt8,
        Int16,
        UInt16,
        Char,
        Int32,
        UInt32,
        Int64,
        UInt64,
        NativeInt,
        NativeUInt,
        Float32,
        Float64,
        Decimal,
        String,
        Enum,
        Object,
        ValueType,
        ManagedReference,
        Pointer,
        FunctionPointer,
    }

    /// <summary>
    /// Carries both the exact Roslyn type and the VM's intended physical value kind.
    /// Keeping both prevents the bytecode emitter from treating equal-sized C# types
    /// (for example, int and uint) as semantically interchangeable.
    /// </summary>
    internal sealed class VMIRType : IEquatable<VMIRType>
    {
        internal static VMIRType Void { get; } = new(VMValueKind.Void, null);
        internal static VMIRType Null { get; } = new(VMValueKind.Null, null);

        internal VMIRType(VMValueKind kind, ITypeSymbol? symbol)
        {
            Kind = kind;
            Symbol = symbol;
        }

        internal VMValueKind Kind { get; }
        internal ITypeSymbol? Symbol { get; }

        internal bool IsVoid => Kind == VMValueKind.Void;

        internal static VMIRType FromSymbol(ITypeSymbol symbol)
        {
            ArgumentNullException.ThrowIfNull(symbol);

            if (symbol.TypeKind == TypeKind.Enum)
                return new VMIRType(VMValueKind.Enum, symbol);

            var kind = symbol.SpecialType switch
            {
                SpecialType.System_Void => VMValueKind.Void,
                SpecialType.System_Boolean => VMValueKind.Boolean,
                SpecialType.System_SByte => VMValueKind.Int8,
                SpecialType.System_Byte => VMValueKind.UInt8,
                SpecialType.System_Int16 => VMValueKind.Int16,
                SpecialType.System_UInt16 => VMValueKind.UInt16,
                SpecialType.System_Char => VMValueKind.Char,
                SpecialType.System_Int32 => VMValueKind.Int32,
                SpecialType.System_UInt32 => VMValueKind.UInt32,
                SpecialType.System_Int64 => VMValueKind.Int64,
                SpecialType.System_UInt64 => VMValueKind.UInt64,
                SpecialType.System_IntPtr => VMValueKind.NativeInt,
                SpecialType.System_UIntPtr => VMValueKind.NativeUInt,
                SpecialType.System_Single => VMValueKind.Float32,
                SpecialType.System_Double => VMValueKind.Float64,
                SpecialType.System_Decimal => VMValueKind.Decimal,
                SpecialType.System_String => VMValueKind.String,
                SpecialType.System_Object => VMValueKind.Object,
                _ => ClassifyNonSpecialType(symbol),
            };

            return new VMIRType(kind, symbol);
        }

        internal bool IsEquivalentTo(VMIRType? other)
        {
            if (other == null || Kind != other.Kind)
                return false;

            if (Symbol == null || other.Symbol == null)
                return true;

            return SymbolEqualityComparer.Default.Equals(Symbol, other.Symbol);
        }

        internal bool CanAccept(VMIRType source)
        {
            ArgumentNullException.ThrowIfNull(source);

            if (IsEquivalentTo(source))
                return true;

            if (source.Kind != VMValueKind.Null || Symbol == null)
                return false;

            return Symbol.IsReferenceType || IsNullableValueType(Symbol);
        }

        public bool Equals(VMIRType? other) => IsEquivalentTo(other);

        public override bool Equals(object? obj) => obj is VMIRType other && Equals(other);

        public override int GetHashCode()
        {
            // IsEquivalentTo deliberately permits a kind-only synthetic type to
            // match the same kind backed by a Roslyn symbol. Hash on the kind so
            // that equivalent instances always honor the equality contract.
            return (int)Kind;
        }

        public override string ToString()
        {
            return Symbol?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
                ?? Kind.ToString();
        }

        private static VMValueKind ClassifyNonSpecialType(ITypeSymbol symbol)
        {
            return symbol switch
            {
                IPointerTypeSymbol => VMValueKind.Pointer,
                IFunctionPointerTypeSymbol => VMValueKind.FunctionPointer,
                ITypeParameterSymbol typeParameter when typeParameter.HasValueTypeConstraint =>
                    VMValueKind.ValueType,
                ITypeParameterSymbol => VMValueKind.Object,
                _ when symbol.IsReferenceType => VMValueKind.Object,
                _ when symbol.IsValueType => VMValueKind.ValueType,
                _ => VMValueKind.Unknown,
            };
        }

        private static bool IsNullableValueType(ITypeSymbol symbol)
        {
            return symbol is INamedTypeSymbol
            {
                OriginalDefinition.SpecialType: SpecialType.System_Nullable_T
            };
        }
    }
}
