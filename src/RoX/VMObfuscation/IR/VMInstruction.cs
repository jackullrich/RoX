using Microsoft.CodeAnalysis;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace RoX.VMObfuscation.IR
{
    internal enum VMUnaryOperator
    {
        Identity,
        Negate,
        LogicalNot,
        BitwiseNot,
    }

    internal enum VMBinaryOperator
    {
        Add,
        Subtract,
        Multiply,
        Divide,
        Remainder,
        BitwiseAnd,
        BitwiseOr,
        ExclusiveOr,
        LeftShift,
        RightShift,
        UnsignedRightShift,
        Equal,
        NotEqual,
        ReferenceEqual,
        ReferenceNotEqual,
        GreaterThan,
        GreaterThanOrEqual,
        LessThan,
        LessThanOrEqual,
    }

    internal enum VMConversionKind
    {
        Identity,
        Numeric,
        Reference,
        Boxing,
        Unboxing,
        Nullable,
        UserDefined,
    }

    internal abstract record VMInstruction(SyntaxNode? Syntax)
    {
        internal virtual VMValue? Result => null;
        internal abstract IEnumerable<VMValueId> ReferencedValues { get; }
    }

    internal sealed record VMConstantInstruction(
        VMValue Value,
        object? Constant,
        SyntaxNode? Origin = null) : VMInstruction(Origin)
    {
        internal override VMValue Result => Value;
        internal override IEnumerable<VMValueId> ReferencedValues =>
            ImmutableArray<VMValueId>.Empty;
    }

    internal sealed record VMCopyInstruction(
        VMValue Value,
        VMValueId Source,
        SyntaxNode? Origin = null) : VMInstruction(Origin)
    {
        internal override VMValue Result => Value;
        internal override IEnumerable<VMValueId> ReferencedValues
        {
            get { yield return Source; }
        }
    }

    internal sealed record VMLoadInstruction(
        VMValue Value,
        VMLocation Location,
        SyntaxNode? Origin = null) : VMInstruction(Origin)
    {
        internal override VMValue Result => Value;
        internal override IEnumerable<VMValueId> ReferencedValues =>
            Location.ReferencedValues;
    }

    internal sealed record VMStoreInstruction(
        VMLocation Location,
        VMValueId Value,
        SyntaxNode? Origin = null) : VMInstruction(Origin)
    {
        internal override IEnumerable<VMValueId> ReferencedValues
        {
            get
            {
                foreach (var referencedValue in Location.ReferencedValues)
                    yield return referencedValue;
                yield return Value;
            }
        }
    }

    internal sealed record VMUnaryInstruction(
        VMValue Value,
        VMUnaryOperator Operator,
        VMValueId Operand,
        bool IsChecked,
        bool IsLifted,
        IMethodSymbol? OperatorMethod,
        SyntaxNode? Origin = null) : VMInstruction(Origin)
    {
        internal override VMValue Result => Value;
        internal override IEnumerable<VMValueId> ReferencedValues
        {
            get { yield return Operand; }
        }
    }

    internal sealed record VMBinaryInstruction(
        VMValue Value,
        VMBinaryOperator Operator,
        VMValueId Left,
        VMValueId Right,
        bool IsChecked,
        bool IsLifted,
        IMethodSymbol? OperatorMethod,
        SyntaxNode? Origin = null) : VMInstruction(Origin)
    {
        internal override VMValue Result => Value;
        internal override IEnumerable<VMValueId> ReferencedValues
        {
            get
            {
                yield return Left;
                yield return Right;
            }
        }
    }

    internal sealed record VMConvertInstruction(
        VMValue Value,
        VMValueId Operand,
        VMIRType TargetType,
        VMConversionKind Conversion,
        bool IsChecked,
        IMethodSymbol? OperatorMethod,
        SyntaxNode? Origin = null) : VMInstruction(Origin)
    {
        internal override VMValue Result => Value;
        internal override IEnumerable<VMValueId> ReferencedValues
        {
            get { yield return Operand; }
        }
    }

    internal sealed record VMCallInstruction : VMInstruction
    {
        internal VMCallInstruction(
            VMValue? value,
            IMethodSymbol method,
            VMValueId? receiver,
            ImmutableArray<VMValueId> arguments,
            SyntaxNode? origin = null)
            : base(origin)
        {
            Value = value;
            Method = method;
            Receiver = receiver;
            Arguments = arguments.IsDefault
                ? ImmutableArray<VMValueId>.Empty
                : arguments;
        }

        internal VMValue? Value { get; }
        internal IMethodSymbol Method { get; }
        internal VMValueId? Receiver { get; }
        internal ImmutableArray<VMValueId> Arguments { get; }

        internal override VMValue? Result => Value;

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
}
