using Microsoft.CodeAnalysis;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace RoX.VMObfuscation.IR
{
    /// <summary>
    /// A captured, reusable storage location. Receiver and index values are value IDs,
    /// so lowering can evaluate them exactly once before an assignment's right side.
    /// </summary>
    internal abstract record VMLocation(VMIRType Type)
    {
        internal abstract IEnumerable<VMValueId> ReferencedValues { get; }
    }

    internal sealed record VMLocalLocation(
        VMLocalId Local,
        VMIRType ValueType) : VMLocation(ValueType)
    {
        internal override IEnumerable<VMValueId> ReferencedValues =>
            ImmutableArray<VMValueId>.Empty;
    }

    internal sealed record VMArgumentLocation(
        VMArgumentId Argument,
        VMIRType ValueType) : VMLocation(ValueType)
    {
        internal override IEnumerable<VMValueId> ReferencedValues =>
            ImmutableArray<VMValueId>.Empty;
    }

    internal sealed record VMFieldLocation(
        IFieldSymbol Field,
        VMValueId? Receiver,
        VMIRType ValueType) : VMLocation(ValueType)
    {
        internal override IEnumerable<VMValueId> ReferencedValues
        {
            get
            {
                if (Receiver is { } receiver)
                    yield return receiver;
            }
        }
    }

    internal sealed record VMPropertyLocation : VMLocation
    {
        internal VMPropertyLocation(
            IPropertySymbol property,
            VMValueId? receiver,
            ImmutableArray<VMValueId> arguments,
            VMIRType valueType)
            : base(valueType)
        {
            Property = property;
            Receiver = receiver;
            Arguments = arguments.IsDefault
                ? ImmutableArray<VMValueId>.Empty
                : arguments;
        }

        internal IPropertySymbol Property { get; }
        internal VMValueId? Receiver { get; }
        internal ImmutableArray<VMValueId> Arguments { get; }

        internal override IEnumerable<VMValueId> ReferencedValues
        {
            get
            {
                if (Receiver is { } receiver)
                    yield return receiver;

                foreach (var argument in Arguments)
                    yield return argument;
            }
        }
    }

    internal sealed record VMArrayElementLocation : VMLocation
    {
        internal VMArrayElementLocation(
            VMValueId array,
            ImmutableArray<VMValueId> indices,
            VMIRType elementType)
            : base(elementType)
        {
            Array = array;
            Indices = indices.IsDefault
                ? ImmutableArray<VMValueId>.Empty
                : indices;
        }

        internal VMValueId Array { get; }
        internal ImmutableArray<VMValueId> Indices { get; }

        internal override IEnumerable<VMValueId> ReferencedValues
        {
            get
            {
                yield return Array;
                foreach (var index in Indices)
                    yield return index;
            }
        }
    }
}
