using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace RoX.VMObfuscation.IR
{
    /// <summary>
    /// Emits verified, register-style IR through the existing stack interpreter.
    /// Every IR value owns a synthesized VM local, so the operand stack is empty at
    /// instruction and basic-block boundaries.
    /// </summary>
    internal sealed class VMIRBytecodeEmitter
    {
        private readonly VMOpcodeMapping _mapping;
        private readonly BytecodeBuilder _builder;
        private readonly CallTableBuilder _callTable;
        private readonly List<string> _strings = new();
        private readonly Dictionary<string, int> _stringIndices = new(StringComparer.Ordinal);
        private readonly Dictionary<VMValueId, int> _valueSlots = new();
        private readonly Dictionary<VMValueId, VMIRType> _valueTypes = new();
        private readonly Dictionary<VMLocalId, int> _localSlots = new();
        private readonly Dictionary<VMArgumentId, int> _argumentSlots = new();
        private readonly Dictionary<VMBlockId, int> _labels = new();
        private int _nextLocal;
        private int _stackDepth;
        private int _maxStack;

        private VMIRBytecodeEmitter(
            VMOpcodeMapping mapping,
            Compilation compilation,
            INamedTypeSymbol bridgeAccessContext)
        {
            _mapping = mapping;
            _builder = new BytecodeBuilder(mapping);
            _callTable = new CallTableBuilder(compilation, bridgeAccessContext);
        }

        internal static VMCompilationResult Emit(
            VMIRFunction function,
            VMOpcodeMapping mapping,
            Compilation compilation)
        {
            ArgumentNullException.ThrowIfNull(function);
            ArgumentNullException.ThrowIfNull(mapping);
            ArgumentNullException.ThrowIfNull(compilation);

            var verification = VMIRVerifier.Verify(function);
            if (!verification.IsValid)
            {
                throw new NotSupportedException(
                    "VM IR verification failed: "
                    + string.Join("; ", verification.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
            }

            return new VMIRBytecodeEmitter(
                mapping,
                compilation,
                function.Method.ContainingType).EmitFunction(function);
        }

        private VMCompilationResult EmitFunction(VMIRFunction function)
        {
            AllocateStorage(function);
            foreach (var block in function.Blocks)
                _labels[block.Id] = _builder.AllocLabel();

            // Bytecode execution always begins at offset zero; keep IR block order
            // independent by explicitly entering the declared entry block.
            _builder.EmitBranch(VMOpcode.BR, Label(function.EntryBlock));

            foreach (var block in function.Blocks)
            {
                RequireEmptyStack($"before block {block.Id}");
                _builder.MarkLabel(_labels[block.Id]);
                foreach (var instruction in block.Instructions)
                {
                    EmitInstruction(instruction);
                    RequireEmptyStack($"after {instruction.GetType().Name} in {block.Id}");
                }

                EmitTerminator(block.Terminator
                    ?? throw new NotSupportedException($"VM IR block {block.Id} has no terminator."));
                RequireEmptyStack($"after terminator in {block.Id}");
            }

            var bytecode = _builder.Finish();
            var key = new byte[bytecode.Length];
            RNG.NextBytes(key);
            var encrypted = new byte[bytecode.Length];
            for (int i = 0; i < bytecode.Length; i++)
                encrypted[i] = (byte)(bytecode[i] ^ key[i]);

            return new VMCompilationResult
            {
                Bytecode = encrypted,
                Key = key,
                StringTable = new List<string>(_strings),
                CallTable = _callTable,
                TypeTable = new List<ITypeSymbol>(),
                ExceptionTable = new List<int>(),
                NumLocals = _nextLocal,
                MaxStack = Math.Max(_maxStack, 16),
            };
        }

        private void AllocateStorage(VMIRFunction function)
        {
            foreach (var local in function.Locals.OrderBy(local => local.Id.Value))
                _localSlots[local.Id] = AllocateLocal();

            foreach (var value in function.Values.OrderBy(value => value.Id.Value))
            {
                _valueSlots[value.Id] = AllocateLocal();
                _valueTypes[value.Id] = value.Type;
            }

            foreach (var argument in function.Arguments)
            {
                int argumentIndex = argument.IsInstanceReceiver
                    ? 0
                    : argument.Symbol?.Ordinal + (function.Method.IsStatic ? 0 : 1)
                      ?? argument.Id.Value;
                _argumentSlots[argument.Id] = CheckedByte(argumentIndex, "argument");
            }
        }

        private int AllocateLocal()
        {
            int slot = _nextLocal++;
            CheckedByte(slot, "local");
            return slot;
        }

        private void EmitInstruction(VMInstruction instruction)
        {
            switch (instruction)
            {
                case VMConstantInstruction constant:
                    EmitConstant(constant.Constant, constant.Value.Type);
                    StoreValue(constant.Value.Id);
                    break;

                case VMCopyInstruction copy:
                    LoadValue(copy.Source);
                    StoreValue(copy.Value.Id);
                    break;

                case VMLoadInstruction load:
                    EmitLocationLoad(load.Location);
                    StoreValue(load.Value.Id);
                    break;

                case VMStoreInstruction store:
                    EmitLocationStore(store.Location, store.Value);
                    break;

                case VMUnaryInstruction unary:
                    LoadValue(unary.Operand);
                    EmitUnary(unary);
                    StoreValue(unary.Value.Id);
                    break;

                case VMBinaryInstruction binary:
                    LoadValue(binary.Left);
                    LoadValue(binary.Right);
                    EmitBinary(binary);
                    StoreValue(binary.Value.Id);
                    break;

                case VMConvertInstruction conversion:
                    LoadValue(conversion.Operand);
                    EmitConversion(conversion);
                    StoreValue(conversion.Value.Id);
                    break;

                case VMCallInstruction call:
                    EmitCall(call);
                    break;

                default:
                    throw new NotSupportedException(
                        $"VM IR emitter does not support {instruction.GetType().Name}.");
            }
        }

        private void EmitTerminator(VMTerminator terminator)
        {
            switch (terminator)
            {
                case VMGotoTerminator goTo:
                    _builder.EmitBranch(VMOpcode.BR, Label(goTo.Target));
                    break;

                case VMBranchTerminator branch:
                    LoadValue(branch.Condition);
                    _builder.EmitBranch(VMOpcode.BRTRUE, Label(branch.WhenTrue));
                    Pop();
                    _builder.EmitBranch(VMOpcode.BR, Label(branch.WhenFalse));
                    break;

                case VMReturnTerminator { Value: { } value }:
                    LoadValue(value);
                    _builder.Emit(VMOpcode.RET);
                    Pop();
                    break;

                case VMReturnTerminator:
                    _builder.Emit(VMOpcode.RET_VOID);
                    break;

                case VMThrowTerminator thrown:
                    LoadValue(thrown.Exception);
                    _builder.Emit(VMOpcode.THROW);
                    Pop();
                    break;

                default:
                    throw new NotSupportedException(
                        $"VM IR emitter does not support {terminator.GetType().Name}.");
            }
        }

        private void EmitUnary(VMUnaryInstruction unary)
        {
            if (unary.IsChecked || unary.IsLifted)
                throw new NotSupportedException("Checked and lifted VM IR unary operations are not supported.");

            if (unary.OperatorMethod != null)
            {
                var index = _callTable.AddUnaryOperator(unary.OperatorMethod);
                _builder.EmitCall(VMOpcode.CALL, index, 1);
                return;
            }

            var operandType = ValueType(unary.Operand).Symbol;
            if (VMNumericSupport.NeedsExactBox(operandType))
            {
                var token = unary.Operator switch
                {
                    VMUnaryOperator.Identity => "+", VMUnaryOperator.Negate => "-",
                    VMUnaryOperator.BitwiseNot => "~",
                    _ => throw new NotSupportedException("Unsupported exact numeric IR unary operator."),
                };
                var numericIndex = _callTable.AddNumericOperation(operandType!, null, token);
                _builder.EmitCall(VMOpcode.CALL, numericIndex, 1);
                return;
            }
            _builder.Emit(unary.Operator switch
            {
                VMUnaryOperator.Identity => VMOpcode.NOP,
                VMUnaryOperator.Negate => VMOpcode.NEG,
                VMUnaryOperator.LogicalNot => VMOpcode.NOT,
                VMUnaryOperator.BitwiseNot => VMOpcode.NOT,
                _ => throw new NotSupportedException(
                    $"VM IR unary operator {unary.Operator} is unsupported."),
            });
        }

        private void EmitBinary(VMBinaryInstruction binary)
        {
            if (binary.IsChecked || binary.IsLifted)
                throw new NotSupportedException("Checked and lifted VM IR binary operations are not supported.");

            if (binary.OperatorMethod != null)
            {
                var index = _callTable.AddBinaryOperator(binary.OperatorMethod);
                _builder.EmitCall(VMOpcode.CALL, index, 2);
                Pop();
                return;
            }

            var leftType = ValueType(binary.Left).Symbol;
            var rightType = ValueType(binary.Right).Symbol;
            if (VMNumericSupport.IsSupported(leftType) && VMNumericSupport.IsSupported(rightType)
                && (VMNumericSupport.NeedsExactBox(leftType) || VMNumericSupport.NeedsExactBox(rightType)))
            {
                string token = binary.Operator switch
                {
                    VMBinaryOperator.Add => "+", VMBinaryOperator.Subtract => "-",
                    VMBinaryOperator.Multiply => "*", VMBinaryOperator.Divide => "/",
                    VMBinaryOperator.Remainder => "%", VMBinaryOperator.BitwiseAnd => "&",
                    VMBinaryOperator.BitwiseOr => "|", VMBinaryOperator.ExclusiveOr => "^",
                    VMBinaryOperator.LeftShift => "<<", VMBinaryOperator.RightShift => ">>",
                    VMBinaryOperator.Equal => "==", VMBinaryOperator.NotEqual => "!=",
                    VMBinaryOperator.GreaterThan => ">", VMBinaryOperator.GreaterThanOrEqual => ">=",
                    VMBinaryOperator.LessThan => "<", VMBinaryOperator.LessThanOrEqual => "<=",
                    _ => throw new NotSupportedException("Unsupported exact numeric IR operator."),
                };
                var numericIndex = _callTable.AddNumericOperation(leftType!, rightType!, token);
                _builder.EmitCall(VMOpcode.CALL, numericIndex, 2);
                Pop();
                return;
            }
            EnsureSupportedBinaryTypes(binary);

            if (binary.Operator == VMBinaryOperator.Add
                && binary.Value.Type.Kind == VMValueKind.String)
            {
                var index = _callTable.AddObjectStringConcat(2);
                _builder.EmitCall(VMOpcode.CALL, index, 2);
                Pop();
                return;
            }

            _builder.Emit(binary.Operator switch
            {
                VMBinaryOperator.Add => VMOpcode.ADD,
                VMBinaryOperator.Subtract => VMOpcode.SUB,
                VMBinaryOperator.Multiply => VMOpcode.MUL,
                VMBinaryOperator.Divide => VMOpcode.DIV,
                VMBinaryOperator.Remainder => VMOpcode.MOD,
                VMBinaryOperator.BitwiseAnd => VMOpcode.AND,
                VMBinaryOperator.BitwiseOr => VMOpcode.OR,
                VMBinaryOperator.ExclusiveOr => VMOpcode.XOR,
                VMBinaryOperator.LeftShift => VMOpcode.SHL,
                VMBinaryOperator.RightShift => VMOpcode.SHR,
                VMBinaryOperator.Equal => VMOpcode.CEQ,
                VMBinaryOperator.NotEqual => VMOpcode.CNE,
                VMBinaryOperator.ReferenceEqual => VMOpcode.CEQ_REF,
                VMBinaryOperator.ReferenceNotEqual => VMOpcode.CNE_REF,
                VMBinaryOperator.GreaterThan => VMOpcode.CGT,
                VMBinaryOperator.GreaterThanOrEqual => VMOpcode.CGE,
                VMBinaryOperator.LessThan => VMOpcode.CLT,
                VMBinaryOperator.LessThanOrEqual => VMOpcode.CLE,
                VMBinaryOperator.UnsignedRightShift => throw new NotSupportedException(
                    "Unsigned right shift is not supported by the VM runtime."),
                _ => throw new NotSupportedException(
                    $"VM IR binary operator {binary.Operator} is unsupported."),
            });
            Pop();
        }

        private void EmitConversion(VMConvertInstruction conversion)
        {
            if (conversion.IsChecked || conversion.OperatorMethod != null)
                throw new NotSupportedException("Checked and user-defined VM IR conversions are not supported.");

            if (conversion.Conversion is VMConversionKind.Identity or VMConversionKind.Boxing)
                return;

            if (conversion.Conversion == VMConversionKind.Numeric)
            {
                var source = ValueType(conversion.Operand).Symbol;
                var target = conversion.TargetType.Symbol;
                if (source == null || target == null) throw new NotSupportedException("Missing numeric conversion types.");
                var numericIndex = _callTable.AddNumericConversion(source, target);
                _builder.EmitCall(VMOpcode.CALL, numericIndex, 1);
                return;
            }

            var targetType = conversion.TargetType.Symbol
                ?? throw new NotSupportedException("VM IR reference conversion has no target symbol.");
            var index = _callTable.AddCast(targetType);
            _builder.EmitCall(VMOpcode.CALL, index, 1);
        }

        private void EmitCall(VMCallInstruction call)
        {
            int argumentCount = 0;
            if (call.Receiver is { } receiver)
            {
                LoadValue(receiver);
                argumentCount++;
            }

            foreach (var argument in call.Arguments)
            {
                LoadValue(argument);
                argumentCount++;
            }

            bool isConstructor = call.Method.MethodKind == MethodKind.Constructor;
            ushort callIndex;
            if (isConstructor)
                callIndex = _callTable.AddConstructor(call.Method);
            else if (call.Method.ReducedFrom != null)
            {
                var receiverType = call.Receiver is { } extensionReceiver
                    ? ValueType(extensionReceiver).Symbol
                    : null;
                callIndex = _callTable.AddExtensionMethod(call.Method, receiverType);
            }
            else if (call.Method.IsStatic)
                callIndex = _callTable.AddStaticMethod(call.Method);
            else
                callIndex = _callTable.AddInstanceMethod(call.Method);

            if (call.Method.ReturnsVoid && !isConstructor)
            {
                _builder.EmitCall(
                    VMOpcode.CALLVOID,
                    callIndex,
                    CheckedByte(argumentCount, "call argument"));
                Pop(argumentCount);
                if (call.Value != null)
                    throw new NotSupportedException("Void VM IR call unexpectedly has a result value.");
            }
            else
            {
                _builder.EmitCall(
                    VMOpcode.CALL,
                    callIndex,
                    CheckedByte(argumentCount, "call argument"));
                ApplyResultCallStackEffect(argumentCount);
                StoreValue(call.Value?.Id
                    ?? throw new NotSupportedException("Non-void VM IR call has no result value."));
            }
        }

        private void EmitLocationLoad(VMLocation location)
        {
            switch (location)
            {
                case VMLocalLocation local:
                    LoadLocal(LocalSlot(local.Local));
                    break;

                case VMArgumentLocation argument:
                    _builder.EmitByte(VMOpcode.LDARG, CheckedByte(ArgumentSlot(argument.Argument), "argument"));
                    Push();
                    break;

                case VMFieldLocation field:
                    if (field.Receiver is { } receiver)
                        LoadValue(receiver);
                    var fieldIndex = _callTable.AddFieldGet(field.Field);
                    int fieldArguments = field.Receiver.HasValue ? 1 : 0;
                    _builder.EmitCall(VMOpcode.CALL, fieldIndex, (byte)fieldArguments);
                    ApplyResultCallStackEffect(fieldArguments);
                    break;

                case VMPropertyLocation property:
                    int propertyArguments = LoadLocationArguments(property.Receiver, property.Arguments);
                    var propertyIndex = _callTable.AddPropertyGet(property.Property);
                    _builder.EmitCall(
                        VMOpcode.CALL,
                        propertyIndex,
                        CheckedByte(propertyArguments, "call argument"));
                    ApplyResultCallStackEffect(propertyArguments);
                    break;

                case VMArrayElementLocation array:
                    EnsureSingleIndex(array.Indices.Length, "array");
                    LoadValue(array.Array);
                    foreach (var index in array.Indices)
                        LoadValue(index);
                    var arrayType = ValueType(array.Array).Symbol as IArrayTypeSymbol
                        ?? throw new NotSupportedException("VM IR array location has a non-array receiver.");
                    var getIndex = _callTable.AddTypedArrayGet(arrayType.ElementType);
                    _builder.EmitCall(
                        VMOpcode.CALL,
                        getIndex,
                        CheckedByte(array.Indices.Length + 1, "call argument"));
                    ApplyResultCallStackEffect(array.Indices.Length + 1);
                    break;

                default:
                    throw new NotSupportedException(
                        $"VM IR emitter cannot load {location.GetType().Name}.");
            }
        }

        private void EmitLocationStore(VMLocation location, VMValueId value)
        {
            switch (location)
            {
                case VMLocalLocation local:
                    LoadValue(value);
                    _builder.EmitByte(VMOpcode.STLOC, CheckedByte(LocalSlot(local.Local), "local"));
                    Pop();
                    break;

                case VMArgumentLocation argument:
                    LoadValue(value);
                    _builder.EmitByte(VMOpcode.STARG, CheckedByte(ArgumentSlot(argument.Argument), "argument"));
                    Pop();
                    break;

                case VMFieldLocation field:
                    int fieldArguments = 0;
                    if (field.Receiver is { } receiver)
                    {
                        LoadValue(receiver);
                        fieldArguments++;
                    }
                    LoadValue(value);
                    fieldArguments++;
                    var fieldIndex = _callTable.AddFieldSet(field.Field);
                    _builder.EmitCall(
                        VMOpcode.CALLVOID,
                        fieldIndex,
                        CheckedByte(fieldArguments, "call argument"));
                    Pop(fieldArguments);
                    break;

                case VMPropertyLocation property:
                    int propertyArguments = LoadLocationArguments(property.Receiver, property.Arguments);
                    LoadValue(value);
                    propertyArguments++;
                    var propertyIndex = _callTable.AddPropertySet(property.Property);
                    _builder.EmitCall(
                        VMOpcode.CALLVOID,
                        propertyIndex,
                        CheckedByte(propertyArguments, "call argument"));
                    Pop(propertyArguments);
                    break;

                case VMArrayElementLocation array:
                    EnsureSingleIndex(array.Indices.Length, "array");
                    LoadValue(array.Array);
                    foreach (var index in array.Indices)
                        LoadValue(index);
                    LoadValue(value);
                    var arrayType = ValueType(array.Array).Symbol as IArrayTypeSymbol
                        ?? throw new NotSupportedException("VM IR array location has a non-array receiver.");
                    var setIndex = _callTable.AddTypedArraySet(arrayType.ElementType);
                    int arrayArguments = array.Indices.Length + 2;
                    _builder.EmitCall(
                        VMOpcode.CALLVOID,
                        setIndex,
                        CheckedByte(arrayArguments, "call argument"));
                    Pop(arrayArguments);
                    break;

                default:
                    throw new NotSupportedException(
                        $"VM IR emitter cannot store {location.GetType().Name}.");
            }
        }

        private int LoadLocationArguments(VMValueId? receiver, IEnumerable<VMValueId> arguments)
        {
            int count = 0;
            if (receiver is { } receiverValue)
            {
                LoadValue(receiverValue);
                count++;
            }
            foreach (var argument in arguments)
            {
                LoadValue(argument);
                count++;
            }
            if (count > 2)
                throw new NotSupportedException("VM IR currently supports one-argument indexers only.");
            return count;
        }

        private void EmitConstant(object? value, VMIRType type)
        {
            if (value != null && VMNumericSupport.NeedsExactBox(type.Symbol))
            {
                var numericIndex = _callTable.AddNumericConstant(type.Symbol!, value);
                _builder.EmitCall(VMOpcode.CALL, numericIndex, 0);
                Push();
                return;
            }
            if (value != null && type.Symbol?.TypeKind == TypeKind.Enum)
            {
                var index = _callTable.AddEnumConstant(type.Symbol, value);
                _builder.EmitCall(VMOpcode.CALL, index, 0);
                Push();
                return;
            }

            switch (value)
            {
                case null:
                    _builder.Emit(VMOpcode.LDC_NULL);
                    break;
                case bool boolean:
                    _builder.Emit(boolean ? VMOpcode.LDC_TRUE : VMOpcode.LDC_FALSE);
                    break;
                case int integer:
                    _builder.EmitI4(VMOpcode.LDC_I4, integer);
                    break;
                case long integer:
                    _builder.EmitI8(VMOpcode.LDC_I8, integer);
                    break;
                case float number:
                    _builder.EmitR4(VMOpcode.LDC_R4, number);
                    break;
                case double number:
                    _builder.EmitR8(VMOpcode.LDC_R8, number);
                    break;
                case string text:
                    _builder.EmitU16(VMOpcode.LDC_STR, GetStringIndex(text));
                    break;
                default:
                    throw new NotSupportedException(
                        $"VM IR constant '{Convert.ToString(value, CultureInfo.InvariantCulture)}' of type {type} is unsupported.");
            }
            Push();
        }

        private ushort GetStringIndex(string value)
        {
            if (_stringIndices.TryGetValue(value, out int existing))
                return CheckedUShort(existing, "string table");

            int index = _strings.Count;
            _strings.Add(value);
            _stringIndices[value] = index;
            return CheckedUShort(index, "string table");
        }

        private void LoadValue(VMValueId value) => LoadLocal(ValueSlot(value));

        private void LoadLocal(int slot)
        {
            _builder.EmitByte(VMOpcode.LDLOC, CheckedByte(slot, "local"));
            Push();
        }

        private void StoreValue(VMValueId value)
        {
            _builder.EmitByte(VMOpcode.STLOC, CheckedByte(ValueSlot(value), "local"));
            Pop();
        }

        private int ValueSlot(VMValueId value) => _valueSlots.TryGetValue(value, out int slot)
            ? slot
            : throw new NotSupportedException($"VM IR value {value} has no storage slot.");

        private int LocalSlot(VMLocalId local) => _localSlots.TryGetValue(local, out int slot)
            ? slot
            : throw new NotSupportedException($"VM IR local {local} has no storage slot.");

        private int ArgumentSlot(VMArgumentId argument) =>
            _argumentSlots.TryGetValue(argument, out int slot)
                ? slot
                : throw new NotSupportedException($"VM IR argument {argument} has no argument slot.");

        private VMIRType ValueType(VMValueId value) =>
            _valueTypes.TryGetValue(value, out var type)
                ? type
                : throw new NotSupportedException($"VM IR value {value} has no registered type.");

        private void ApplyResultCallStackEffect(int argumentCount)
        {
            if (argumentCount == 0)
                Push();
            else
                Pop(argumentCount - 1);
        }

        private void EnsureSupportedBinaryTypes(VMBinaryInstruction binary)
        {
            var left = ValueType(binary.Left).Kind;
            var right = ValueType(binary.Right).Kind;
            var result = binary.Value.Type.Kind;

            if (binary.Operator == VMBinaryOperator.Add && result == VMValueKind.String)
                return;

            bool sameType = left == right;
            bool supportedNumber = left is VMValueKind.Int32
                or VMValueKind.Int64
                or VMValueKind.Float32
                or VMValueKind.Float64;

            switch (binary.Operator)
            {
                case VMBinaryOperator.Add:
                case VMBinaryOperator.Subtract:
                case VMBinaryOperator.Multiply:
                case VMBinaryOperator.Divide:
                case VMBinaryOperator.Remainder:
                    if (sameType && supportedNumber && result == left)
                        return;
                    break;

                case VMBinaryOperator.BitwiseAnd:
                case VMBinaryOperator.BitwiseOr:
                case VMBinaryOperator.ExclusiveOr:
                    if (sameType
                        && left is VMValueKind.Boolean or VMValueKind.Int32 or VMValueKind.Int64
                        && result == left)
                    {
                        return;
                    }
                    break;

                case VMBinaryOperator.LeftShift:
                case VMBinaryOperator.RightShift:
                    if (left is VMValueKind.Int32 or VMValueKind.Int64
                        && right == VMValueKind.Int32
                        && result == left)
                    {
                        return;
                    }
                    break;

                case VMBinaryOperator.Equal:
                case VMBinaryOperator.NotEqual:
                    if ((sameType || left == VMValueKind.Null || right == VMValueKind.Null)
                        && result == VMValueKind.Boolean)
                        return;
                    break;

                case VMBinaryOperator.ReferenceEqual:
                case VMBinaryOperator.ReferenceNotEqual:
                    if (result == VMValueKind.Boolean)
                        return;
                    break;

                case VMBinaryOperator.GreaterThan:
                case VMBinaryOperator.GreaterThanOrEqual:
                case VMBinaryOperator.LessThan:
                case VMBinaryOperator.LessThanOrEqual:
                    if (sameType && supportedNumber && result == VMValueKind.Boolean)
                        return;
                    break;
            }

            throw new NotSupportedException(
                $"VM IR does not support {binary.Operator} for {left}, {right} -> {result}.");
        }

        private static void EnsureSupportedNumericConversion(VMIRType source, VMIRType target)
        {
            bool supported = source.Kind switch
            {
                VMValueKind.Int32 => target.Kind is VMValueKind.Int64
                    or VMValueKind.Float32
                    or VMValueKind.Float64,
                VMValueKind.Int64 => target.Kind is VMValueKind.Float32
                    or VMValueKind.Float64,
                VMValueKind.Float32 => target.Kind == VMValueKind.Float64,
                _ => false,
            };

            if (!supported)
            {
                throw new NotSupportedException(
                    $"VM IR numeric conversion {source} -> {target} is not exact in the current runtime.");
            }
        }

        private int Label(VMBlockId block) => _labels.TryGetValue(block, out int label)
            ? label
            : throw new NotSupportedException($"VM IR block {block} has no bytecode label.");

        private void Push(int count = 1)
        {
            _stackDepth += count;
            _maxStack = Math.Max(_maxStack, _stackDepth);
        }

        private void Pop(int count = 1)
        {
            _stackDepth -= count;
            if (_stackDepth < 0)
                throw new NotSupportedException("VM IR emission caused an operand-stack underflow.");
        }

        private void RequireEmptyStack(string position)
        {
            if (_stackDepth != 0)
                throw new NotSupportedException(
                    $"VM IR emitter stack depth is {_stackDepth} {position}; expected zero.");
        }

        private static void EnsureSingleIndex(int count, string kind)
        {
            if (count != 1)
                throw new NotSupportedException(
                    $"VM IR currently supports exactly one index for an {kind} location.");
        }

        private static byte CheckedByte(int value, string resource)
        {
            if ((uint)value > byte.MaxValue)
                throw new NotSupportedException(
                    $"VM {resource} index {value} exceeds {byte.MaxValue}.");
            return (byte)value;
        }

        private static ushort CheckedUShort(int value, string resource)
        {
            if ((uint)value > ushort.MaxValue)
                throw new NotSupportedException(
                    $"VM {resource} index {value} exceeds {ushort.MaxValue}.");
            return (ushort)value;
        }
    }
}
