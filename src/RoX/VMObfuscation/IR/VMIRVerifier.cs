using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace RoX.VMObfuscation.IR
{
    internal enum VMVerificationSeverity
    {
        Warning,
        Error,
    }

    internal sealed record VMVerificationDiagnostic(
        string Code,
        string Message,
        VMVerificationSeverity Severity = VMVerificationSeverity.Error,
        VMBlockId? Block = null,
        VMValueId? Value = null);

    internal sealed class VMVerificationResult
    {
        internal VMVerificationResult(IEnumerable<VMVerificationDiagnostic> diagnostics)
        {
            ArgumentNullException.ThrowIfNull(diagnostics);
            Diagnostics = ImmutableArray.CreateRange(diagnostics);
        }

        internal ImmutableArray<VMVerificationDiagnostic> Diagnostics { get; }
        internal bool IsValid => Diagnostics.All(d => d.Severity != VMVerificationSeverity.Error);
    }

    internal static class VMIRVerifier
    {
        internal static VMVerificationResult Verify(VMIRFunction function)
        {
            ArgumentNullException.ThrowIfNull(function);

            var diagnostics = new List<VMVerificationDiagnostic>();
            var blocks = BuildBlockMap(function, diagnostics);
            var values = BuildValueMap(function, diagnostics);
            var locals = BuildLocalMap(function, diagnostics);
            var arguments = BuildArgumentMap(function, diagnostics);
            var definitions = new Dictionary<VMValueId, VMBlockId>();
            var referencedValues = new HashSet<VMValueId>();

            ValidateFunctionType(function, diagnostics);

            if (!blocks.ContainsKey(function.EntryBlock))
            {
                diagnostics.Add(new VMVerificationDiagnostic(
                    "VMIR003",
                    $"Entry block {function.EntryBlock} does not exist.",
                    Block: function.EntryBlock));
            }

            foreach (var block in function.Blocks)
            {
                foreach (var instruction in block.Instructions)
                {
                    ValidateInstruction(
                        instruction,
                        block.Id,
                        values,
                        locals,
                        arguments,
                        definitions,
                        referencedValues,
                        diagnostics);
                }

                ValidateTerminator(
                    block,
                    function,
                    blocks,
                    values,
                    referencedValues,
                    diagnostics);
            }

            foreach (var value in referencedValues)
            {
                if (values.ContainsKey(value) && !definitions.ContainsKey(value))
                {
                    diagnostics.Add(new VMVerificationDiagnostic(
                        "VMIR014",
                        $"Referenced value {value} has no defining instruction.",
                        Value: value));
                }
            }

            ValidateValueDominance(function, blocks, diagnostics);

            return new VMVerificationResult(diagnostics);
        }

        private static Dictionary<VMBlockId, VMBlock> BuildBlockMap(
            VMIRFunction function,
            List<VMVerificationDiagnostic> diagnostics)
        {
            var blocks = new Dictionary<VMBlockId, VMBlock>();
            foreach (var block in function.Blocks)
            {
                if (block.Id.Value < 0)
                {
                    diagnostics.Add(new VMVerificationDiagnostic(
                        "VMIR001",
                        $"Block ID {block.Id} is negative.",
                        Block: block.Id));
                }

                if (!blocks.TryAdd(block.Id, block))
                {
                    diagnostics.Add(new VMVerificationDiagnostic(
                        "VMIR002",
                        $"Block ID {block.Id} is duplicated.",
                        Block: block.Id));
                }
            }

            return blocks;
        }

        private static Dictionary<VMValueId, VMValue> BuildValueMap(
            VMIRFunction function,
            List<VMVerificationDiagnostic> diagnostics)
        {
            var values = new Dictionary<VMValueId, VMValue>();
            foreach (var value in function.Values)
            {
                if (value.Id.Value < 0)
                {
                    diagnostics.Add(new VMVerificationDiagnostic(
                        "VMIR004",
                        $"Value ID {value.Id} is negative.",
                        Value: value.Id));
                }

                if (!values.TryAdd(value.Id, value))
                {
                    diagnostics.Add(new VMVerificationDiagnostic(
                        "VMIR005",
                        $"Value ID {value.Id} is duplicated.",
                        Value: value.Id));
                }
            }

            return values;
        }

        private static Dictionary<VMLocalId, VMIRLocal> BuildLocalMap(
            VMIRFunction function,
            List<VMVerificationDiagnostic> diagnostics)
        {
            var locals = new Dictionary<VMLocalId, VMIRLocal>();
            foreach (var local in function.Locals)
            {
                if (local.Id.Value < 0 || !locals.TryAdd(local.Id, local))
                {
                    diagnostics.Add(new VMVerificationDiagnostic(
                        "VMIR006",
                        $"Local ID {local.Id} is invalid or duplicated."));
                }
            }

            return locals;
        }

        private static Dictionary<VMArgumentId, VMIRArgument> BuildArgumentMap(
            VMIRFunction function,
            List<VMVerificationDiagnostic> diagnostics)
        {
            var arguments = new Dictionary<VMArgumentId, VMIRArgument>();
            foreach (var argument in function.Arguments)
            {
                if (argument.Id.Value < 0 || !arguments.TryAdd(argument.Id, argument))
                {
                    diagnostics.Add(new VMVerificationDiagnostic(
                        "VMIR007",
                        $"Argument ID {argument.Id} is invalid or duplicated."));
                }
            }

            return arguments;
        }

        private static void ValidateFunctionType(
            VMIRFunction function,
            List<VMVerificationDiagnostic> diagnostics)
        {
            var methodType = VMIRType.FromSymbol(function.Method.ReturnType);
            if (!function.ReturnType.IsEquivalentTo(methodType))
            {
                diagnostics.Add(new VMVerificationDiagnostic(
                    "VMIR008",
                    $"IR return type '{function.ReturnType}' does not match method return type '{methodType}'."));
            }
        }

        private static void ValidateInstruction(
            VMInstruction instruction,
            VMBlockId block,
            IReadOnlyDictionary<VMValueId, VMValue> values,
            IReadOnlyDictionary<VMLocalId, VMIRLocal> locals,
            IReadOnlyDictionary<VMArgumentId, VMIRArgument> arguments,
            Dictionary<VMValueId, VMBlockId> definitions,
            HashSet<VMValueId> referencedValues,
            List<VMVerificationDiagnostic> diagnostics)
        {
            if (instruction.Result is { } result)
            {
                if (!values.TryGetValue(result.Id, out var registered))
                {
                    diagnostics.Add(new VMVerificationDiagnostic(
                        "VMIR009",
                        $"Instruction result {result.Id} is not registered by the function.",
                        Block: block,
                        Value: result.Id));
                }
                else if (!registered.Type.IsEquivalentTo(result.Type))
                {
                    diagnostics.Add(new VMVerificationDiagnostic(
                        "VMIR010",
                        $"Instruction result {result.Id} has type '{result.Type}', but its registered type is '{registered.Type}'.",
                        Block: block,
                        Value: result.Id));
                }

                if (!definitions.TryAdd(result.Id, block))
                {
                    diagnostics.Add(new VMVerificationDiagnostic(
                        "VMIR011",
                        $"Value {result.Id} has more than one defining instruction.",
                        Block: block,
                        Value: result.Id));
                }
            }

            foreach (var referencedValue in instruction.ReferencedValues)
            {
                referencedValues.Add(referencedValue);
                ValidateValueReference(referencedValue, block, values, diagnostics);
            }

            switch (instruction)
            {
                case VMCopyInstruction copy:
                    ValidateAssignmentType(copy.Source, copy.Value.Type, block, values, diagnostics, "copy");
                    break;

                case VMLoadInstruction load:
                    ValidateLocation(load.Location, block, values, locals, arguments, diagnostics);
                    if (!load.Value.Type.IsEquivalentTo(load.Location.Type))
                    {
                        diagnostics.Add(new VMVerificationDiagnostic(
                            "VMIR015",
                            $"Load result type '{load.Value.Type}' does not match location type '{load.Location.Type}'.",
                            Block: block,
                            Value: load.Value.Id));
                    }
                    break;

                case VMStoreInstruction store:
                    ValidateLocation(store.Location, block, values, locals, arguments, diagnostics);
                    ValidateAssignmentType(store.Value, store.Location.Type, block, values, diagnostics, "store");
                    break;

                case VMConvertInstruction conversion
                    when !conversion.Value.Type.IsEquivalentTo(conversion.TargetType):
                    diagnostics.Add(new VMVerificationDiagnostic(
                        "VMIR016",
                        $"Conversion result type '{conversion.Value.Type}' does not match target type '{conversion.TargetType}'.",
                        Block: block,
                        Value: conversion.Value.Id));
                    break;
            }
        }

        private static void ValidateTerminator(
            VMBlock block,
            VMIRFunction function,
            IReadOnlyDictionary<VMBlockId, VMBlock> blocks,
            IReadOnlyDictionary<VMValueId, VMValue> values,
            HashSet<VMValueId> referencedValues,
            List<VMVerificationDiagnostic> diagnostics)
        {
            if (block.Terminator == null)
            {
                diagnostics.Add(new VMVerificationDiagnostic(
                    "VMIR017",
                    $"Block {block.Id} has no terminator.",
                    Block: block.Id));
                return;
            }

            foreach (var referencedBlock in block.Terminator.ReferencedBlocks)
            {
                if (!blocks.ContainsKey(referencedBlock))
                {
                    diagnostics.Add(new VMVerificationDiagnostic(
                        "VMIR018",
                        $"Terminator in {block.Id} references missing block {referencedBlock}.",
                        Block: block.Id));
                }
            }

            foreach (var referencedValue in block.Terminator.ReferencedValues)
            {
                referencedValues.Add(referencedValue);
                ValidateValueReference(referencedValue, block.Id, values, diagnostics);
            }

            switch (block.Terminator)
            {
                case VMBranchTerminator branch
                    when values.TryGetValue(branch.Condition, out var condition)
                         && condition.Type.Kind != VMValueKind.Boolean:
                    diagnostics.Add(new VMVerificationDiagnostic(
                        "VMIR019",
                        $"Branch condition {branch.Condition} has type '{condition.Type}', not bool.",
                        Block: block.Id,
                        Value: branch.Condition));
                    break;

                case VMReturnTerminator { Value: null } when !function.ReturnType.IsVoid:
                    diagnostics.Add(new VMVerificationDiagnostic(
                        "VMIR020",
                        $"Non-void method '{function.Method.Name}' returns without a value.",
                        Block: block.Id));
                    break;

                case VMReturnTerminator { Value: not null } when function.ReturnType.IsVoid:
                    diagnostics.Add(new VMVerificationDiagnostic(
                        "VMIR021",
                        $"Void method '{function.Method.Name}' returns a value.",
                        Block: block.Id));
                    break;

                case VMReturnTerminator { Value: { } returnValue }
                    when values.TryGetValue(returnValue, out var value)
                         && !function.ReturnType.CanAccept(value.Type):
                    diagnostics.Add(new VMVerificationDiagnostic(
                        "VMIR022",
                        $"Return value {returnValue} has type '{value.Type}', which does not match '{function.ReturnType}'.",
                        Block: block.Id,
                        Value: returnValue));
                    break;
            }
        }

        private static void ValidateValueReference(
            VMValueId value,
            VMBlockId block,
            IReadOnlyDictionary<VMValueId, VMValue> values,
            List<VMVerificationDiagnostic> diagnostics)
        {
            if (!values.ContainsKey(value))
            {
                diagnostics.Add(new VMVerificationDiagnostic(
                    "VMIR012",
                    $"Block {block} references unknown value {value}.",
                    Block: block,
                    Value: value));
            }
        }

        private static void ValidateValueDominance(
            VMIRFunction function,
            IReadOnlyDictionary<VMBlockId, VMBlock> blocks,
            List<VMVerificationDiagnostic> diagnostics)
        {
            if (!blocks.ContainsKey(function.EntryBlock))
                return;

            var definitions = new Dictionary<VMValueId, DefinitionSite>();
            foreach (var block in blocks.Values)
            {
                for (int index = 0; index < block.Instructions.Length; index++)
                {
                    if (block.Instructions[index].Result is { } result)
                        definitions.TryAdd(result.Id, new DefinitionSite(block.Id, index));
                }
            }

            var predecessors = blocks.Keys.ToDictionary(
                block => block,
                _ => new HashSet<VMBlockId>());
            foreach (var block in blocks.Values)
            {
                if (block.Terminator == null)
                    continue;

                foreach (var target in block.Terminator.ReferencedBlocks)
                {
                    if (predecessors.TryGetValue(target, out var targetPredecessors))
                        targetPredecessors.Add(block.Id);
                }
            }

            var reachable = new HashSet<VMBlockId>();
            var pending = new Stack<VMBlockId>();
            pending.Push(function.EntryBlock);
            while (pending.Count > 0)
            {
                var blockId = pending.Pop();
                if (!reachable.Add(blockId) || !blocks.TryGetValue(blockId, out var block))
                    continue;

                if (block.Terminator == null)
                    continue;
                foreach (var target in block.Terminator.ReferencedBlocks)
                {
                    if (blocks.ContainsKey(target))
                        pending.Push(target);
                }
            }

            var dominators = new Dictionary<VMBlockId, HashSet<VMBlockId>>();
            foreach (var block in reachable)
            {
                dominators[block] = block == function.EntryBlock
                    ? new HashSet<VMBlockId> { block }
                    : new HashSet<VMBlockId>(reachable);
            }

            bool changed;
            do
            {
                changed = false;
                foreach (var block in reachable)
                {
                    if (block == function.EntryBlock)
                        continue;

                    var reachablePredecessors = predecessors[block]
                        .Where(reachable.Contains)
                        .ToArray();
                    var updated = reachablePredecessors.Length == 0
                        ? new HashSet<VMBlockId>()
                        : new HashSet<VMBlockId>(dominators[reachablePredecessors[0]]);
                    for (int index = 1; index < reachablePredecessors.Length; index++)
                        updated.IntersectWith(dominators[reachablePredecessors[index]]);
                    updated.Add(block);

                    if (!dominators[block].SetEquals(updated))
                    {
                        dominators[block] = updated;
                        changed = true;
                    }
                }
            }
            while (changed);

            foreach (var block in blocks.Values.Where(block => reachable.Contains(block.Id)))
            {
                for (int index = 0; index < block.Instructions.Length; index++)
                {
                    ValidateDominanceReferences(
                        block.Instructions[index].ReferencedValues,
                        block.Id,
                        index,
                        definitions,
                        dominators,
                        diagnostics);
                }

                if (block.Terminator != null)
                {
                    ValidateDominanceReferences(
                        block.Terminator.ReferencedValues,
                        block.Id,
                        block.Instructions.Length,
                        definitions,
                        dominators,
                        diagnostics);
                }
            }
        }

        private static void ValidateDominanceReferences(
            IEnumerable<VMValueId> references,
            VMBlockId useBlock,
            int useIndex,
            IReadOnlyDictionary<VMValueId, DefinitionSite> definitions,
            IReadOnlyDictionary<VMBlockId, HashSet<VMBlockId>> dominators,
            List<VMVerificationDiagnostic> diagnostics)
        {
            foreach (var value in references)
            {
                if (!definitions.TryGetValue(value, out var definition))
                    continue;

                if (definition.Block == useBlock)
                {
                    if (definition.InstructionIndex >= useIndex)
                    {
                        diagnostics.Add(new VMVerificationDiagnostic(
                            "VMIR033",
                            $"Value {value} is used before its definition in {useBlock}.",
                            Block: useBlock,
                            Value: value));
                    }
                }
                else if (!dominators[useBlock].Contains(definition.Block))
                {
                    diagnostics.Add(new VMVerificationDiagnostic(
                        "VMIR032",
                        $"Definition of {value} in {definition.Block} does not dominate its use in {useBlock}.",
                        Block: useBlock,
                        Value: value));
                }
            }
        }

        private static void ValidateAssignmentType(
            VMValueId source,
            VMIRType targetType,
            VMBlockId block,
            IReadOnlyDictionary<VMValueId, VMValue> values,
            List<VMVerificationDiagnostic> diagnostics,
            string operation)
        {
            if (values.TryGetValue(source, out var sourceValue)
                && !targetType.CanAccept(sourceValue.Type))
            {
                diagnostics.Add(new VMVerificationDiagnostic(
                    "VMIR013",
                    $"Cannot {operation} value {source} of type '{sourceValue.Type}' into '{targetType}'.",
                    Block: block,
                    Value: source));
            }
        }

        private static void ValidateLocation(
            VMLocation location,
            VMBlockId block,
            IReadOnlyDictionary<VMValueId, VMValue> values,
            IReadOnlyDictionary<VMLocalId, VMIRLocal> locals,
            IReadOnlyDictionary<VMArgumentId, VMIRArgument> arguments,
            List<VMVerificationDiagnostic> diagnostics)
        {
            switch (location)
            {
                case VMLocalLocation localLocation:
                    if (!locals.TryGetValue(localLocation.Local, out var local))
                    {
                        diagnostics.Add(new VMVerificationDiagnostic(
                            "VMIR023",
                            $"Location references unknown local {localLocation.Local}.",
                            Block: block));
                    }
                    else if (!local.Type.IsEquivalentTo(localLocation.Type))
                    {
                        diagnostics.Add(new VMVerificationDiagnostic(
                            "VMIR024",
                            $"Local {localLocation.Local} location type '{localLocation.Type}' does not match '{local.Type}'.",
                            Block: block));
                    }
                    break;

                case VMArgumentLocation argumentLocation:
                    if (!arguments.TryGetValue(argumentLocation.Argument, out var argument))
                    {
                        diagnostics.Add(new VMVerificationDiagnostic(
                            "VMIR025",
                            $"Location references unknown argument {argumentLocation.Argument}.",
                            Block: block));
                    }
                    else if (!argument.Type.IsEquivalentTo(argumentLocation.Type))
                    {
                        diagnostics.Add(new VMVerificationDiagnostic(
                            "VMIR026",
                            $"Argument {argumentLocation.Argument} location type '{argumentLocation.Type}' does not match '{argument.Type}'.",
                            Block: block));
                    }
                    break;

                case VMFieldLocation fieldLocation:
                    ValidateStaticReceiver(
                        fieldLocation.Field.IsStatic,
                        fieldLocation.Receiver,
                        fieldLocation.Field.ToDisplayString(),
                        block,
                        diagnostics);
                    ValidateSymbolType(fieldLocation.Type, fieldLocation.Field.Type, "field", block, diagnostics);
                    break;

                case VMPropertyLocation propertyLocation:
                    ValidateStaticReceiver(
                        propertyLocation.Property.IsStatic,
                        propertyLocation.Receiver,
                        propertyLocation.Property.ToDisplayString(),
                        block,
                        diagnostics);
                    ValidateSymbolType(propertyLocation.Type, propertyLocation.Property.Type, "property", block, diagnostics);
                    if (propertyLocation.Arguments.Length != propertyLocation.Property.Parameters.Length)
                    {
                        diagnostics.Add(new VMVerificationDiagnostic(
                            "VMIR027",
                            $"Property location '{propertyLocation.Property}' has {propertyLocation.Arguments.Length} arguments; expected {propertyLocation.Property.Parameters.Length}.",
                            Block: block));
                    }
                    break;

                case VMArrayElementLocation arrayLocation:
                    if (arrayLocation.Indices.IsEmpty)
                    {
                        diagnostics.Add(new VMVerificationDiagnostic(
                            "VMIR028",
                            "Array element location has no indices.",
                            Block: block));
                    }

                    if (values.TryGetValue(arrayLocation.Array, out var arrayValue)
                        && arrayValue.Type.Symbol is Microsoft.CodeAnalysis.IArrayTypeSymbol arrayType)
                    {
                        ValidateSymbolType(arrayLocation.Type, arrayType.ElementType, "array element", block, diagnostics);
                        if (arrayLocation.Indices.Length != arrayType.Rank)
                        {
                            diagnostics.Add(new VMVerificationDiagnostic(
                                "VMIR029",
                                $"Array location has {arrayLocation.Indices.Length} indices; expected rank {arrayType.Rank}.",
                                Block: block));
                        }
                    }
                    break;
            }
        }

        private static void ValidateStaticReceiver(
            bool isStatic,
            VMValueId? receiver,
            string symbol,
            VMBlockId block,
            List<VMVerificationDiagnostic> diagnostics)
        {
            if (isStatic == (receiver != null))
            {
                diagnostics.Add(new VMVerificationDiagnostic(
                    "VMIR030",
                    isStatic
                        ? $"Static member '{symbol}' unexpectedly has a receiver."
                        : $"Instance member '{symbol}' is missing its receiver.",
                    Block: block));
            }
        }

        private static void ValidateSymbolType(
            VMIRType locationType,
            Microsoft.CodeAnalysis.ITypeSymbol symbolType,
            string locationKind,
            VMBlockId block,
            List<VMVerificationDiagnostic> diagnostics)
        {
            var expected = VMIRType.FromSymbol(symbolType);
            if (!locationType.IsEquivalentTo(expected))
            {
                diagnostics.Add(new VMVerificationDiagnostic(
                    "VMIR031",
                    $"{locationKind} location type '{locationType}' does not match symbol type '{expected}'.",
                    Block: block));
            }
        }

        private readonly record struct DefinitionSite(
            VMBlockId Block,
            int InstructionIndex);
    }
}
