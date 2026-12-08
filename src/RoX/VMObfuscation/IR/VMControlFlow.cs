using Microsoft.CodeAnalysis;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace RoX.VMObfuscation.IR
{
    internal abstract record VMTerminator(SyntaxNode? Syntax)
    {
        internal abstract IEnumerable<VMValueId> ReferencedValues { get; }
        internal abstract IEnumerable<VMBlockId> ReferencedBlocks { get; }
    }

    internal sealed record VMGotoTerminator(
        VMBlockId Target,
        SyntaxNode? Origin = null) : VMTerminator(Origin)
    {
        internal override IEnumerable<VMValueId> ReferencedValues =>
            ImmutableArray<VMValueId>.Empty;

        internal override IEnumerable<VMBlockId> ReferencedBlocks
        {
            get { yield return Target; }
        }
    }

    internal sealed record VMBranchTerminator(
        VMValueId Condition,
        VMBlockId WhenTrue,
        VMBlockId WhenFalse,
        SyntaxNode? Origin = null) : VMTerminator(Origin)
    {
        internal override IEnumerable<VMValueId> ReferencedValues
        {
            get { yield return Condition; }
        }

        internal override IEnumerable<VMBlockId> ReferencedBlocks
        {
            get
            {
                yield return WhenTrue;
                yield return WhenFalse;
            }
        }
    }

    internal sealed record VMReturnTerminator(
        VMValueId? Value,
        SyntaxNode? Origin = null) : VMTerminator(Origin)
    {
        internal override IEnumerable<VMValueId> ReferencedValues
        {
            get
            {
                if (Value is { } value)
                    yield return value;
            }
        }

        internal override IEnumerable<VMBlockId> ReferencedBlocks =>
            ImmutableArray<VMBlockId>.Empty;
    }

    internal sealed record VMThrowTerminator(
        VMValueId Exception,
        SyntaxNode? Origin = null) : VMTerminator(Origin)
    {
        internal override IEnumerable<VMValueId> ReferencedValues
        {
            get { yield return Exception; }
        }

        internal override IEnumerable<VMBlockId> ReferencedBlocks =>
            ImmutableArray<VMBlockId>.Empty;
    }

    internal sealed class VMBlock
    {
        internal VMBlock(
            VMBlockId id,
            IEnumerable<VMInstruction> instructions,
            VMTerminator? terminator)
        {
            ArgumentNullException.ThrowIfNull(instructions);
            Id = id;
            Instructions = ImmutableArray.CreateRange(instructions);
            Terminator = terminator;
        }

        internal VMBlockId Id { get; }
        internal ImmutableArray<VMInstruction> Instructions { get; }
        internal VMTerminator? Terminator { get; }
    }

    internal sealed class VMIRFunction
    {
        internal VMIRFunction(
            IMethodSymbol method,
            VMIRType returnType,
            VMBlockId entryBlock,
            IEnumerable<VMBlock> blocks,
            IEnumerable<VMValue> values,
            IEnumerable<VMIRLocal>? locals = null,
            IEnumerable<VMIRArgument>? arguments = null)
        {
            ArgumentNullException.ThrowIfNull(method);
            ArgumentNullException.ThrowIfNull(returnType);
            ArgumentNullException.ThrowIfNull(blocks);
            ArgumentNullException.ThrowIfNull(values);

            Method = method;
            ReturnType = returnType;
            EntryBlock = entryBlock;
            Blocks = ImmutableArray.CreateRange(blocks);
            Values = ImmutableArray.CreateRange(values);
            Locals = locals == null
                ? ImmutableArray<VMIRLocal>.Empty
                : ImmutableArray.CreateRange(locals);
            Arguments = arguments == null
                ? ImmutableArray<VMIRArgument>.Empty
                : ImmutableArray.CreateRange(arguments);
        }

        internal IMethodSymbol Method { get; }
        internal VMIRType ReturnType { get; }
        internal VMBlockId EntryBlock { get; }
        internal ImmutableArray<VMBlock> Blocks { get; }
        internal ImmutableArray<VMValue> Values { get; }
        internal ImmutableArray<VMIRLocal> Locals { get; }
        internal ImmutableArray<VMIRArgument> Arguments { get; }
    }
}
