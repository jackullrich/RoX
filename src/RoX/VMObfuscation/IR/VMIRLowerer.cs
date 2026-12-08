using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;

namespace RoX.VMObfuscation.IR
{
    internal sealed class VMIRLoweringResult
    {
        internal VMIRLoweringResult(VMIRFunction? function, IEnumerable<string>? diagnostics = null, bool compilerFailure = false)
        {
            Function = function;
            CompilerFailure = compilerFailure;
            Diagnostics = diagnostics == null
                ? ImmutableArray<string>.Empty
                : ImmutableArray.CreateRange(diagnostics);
        }

        internal bool CompilerFailure { get; }
        internal VMIRFunction? Function { get; }
        internal ImmutableArray<string> Diagnostics { get; }
        internal bool IsSuccess => Function != null && Diagnostics.IsEmpty;
    }

    /// <summary>
    /// Lowers Roslyn's semantic control-flow graph into the typed VM IR. Unsupported
    /// constructs fail closed and leave the source method available to the legacy path.
    /// </summary>
    internal static class VMIRLowerer
    {
        internal static VMIRLoweringResult Lower(
            MethodDeclarationSyntax method,
            SemanticModel model,
            CancellationToken cancellationToken = default)
        {
            if (method == null)
                return Failure("Method syntax is required.");
            if (model == null)
                return Failure("A semantic model is required.");
            if (method.Body == null)
                return Failure("Only block-bodied methods can be lowered to VM IR.");

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                // A method's IBlockOperation has a non-null IMethodBodyOperation parent,
                // so the CFG must be created from the method root rather than method.Body.
                var graph = ControlFlowGraph.Create(method, model, cancellationToken);
                if (graph == null)
                    return Failure("Roslyn did not produce a control-flow graph for the method.");

                var methodSymbol = model.GetDeclaredSymbol(method, cancellationToken);
                if (methodSymbol == null)
                    return Failure("Roslyn did not resolve the method symbol.");

                return new LoweringContext(graph, methodSymbol, model, cancellationToken).Run();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (UnsupportedLoweringException ex)
            {
                return Failure(ex.Message);
            }
            catch (Exception ex)
            {
                return new VMIRLoweringResult(null, new[] { $"VM IR lowering failed safely: {ex.GetType().Name}: {ex.Message}" }, compilerFailure: true);
            }
        }

        private static VMIRLoweringResult Failure(string message) =>
            new(null, new[] { message });

        private sealed class LoweringContext
        {
            private readonly ControlFlowGraph _graph;
            private readonly IMethodSymbol _method;
            private readonly CSharpCompilation _compilation;
            private readonly CancellationToken _cancellationToken;

            private readonly List<VMBlock> _blocks = new();
            private readonly List<VMValue> _values = new();
            private readonly List<VMIRLocal> _locals = new();
            private readonly List<VMIRArgument> _arguments = new();
            private readonly Dictionary<ILocalSymbol, VMLocalId> _localIds =
                new(SymbolEqualityComparer.Default);
            private readonly Dictionary<IParameterSymbol, VMArgumentId> _argumentIds =
                new(SymbolEqualityComparer.Default);
            private readonly Dictionary<CaptureId, VMLocalId> _captureIds = new();
            private readonly Dictionary<CaptureId, ITypeSymbol> _captureTypes = new();
            private readonly List<CaptureId> _captureOrder = new();

            private List<VMInstruction>? _currentInstructions;
            private VMArgumentId? _instanceArgument;

            internal LoweringContext(
                ControlFlowGraph graph,
                IMethodSymbol method,
                SemanticModel model,
                CancellationToken cancellationToken)
            {
                _graph = graph;
                _method = method;
                _compilation = model.Compilation as CSharpCompilation
                    ?? throw Unsupported("VM IR lowering requires a C# compilation.");
                _cancellationToken = cancellationToken;
            }

            internal VMIRLoweringResult Run()
            {
                ValidateMethod();
                CollectRegion(_graph.Root);
                CollectCaptureTypes();
                AllocateArguments();
                AllocateCaptures();

                foreach (var block in _graph.Blocks)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    if (!block.IsReachable)
                        continue;

                    if (block.Kind == BasicBlockKind.Exit && !_method.ReturnsVoid)
                        continue;

                    LowerBlock(block);
                }

                var function = new VMIRFunction(
                    _method,
                    TypeOf(_method.ReturnType),
                    new VMBlockId(_graph.Blocks[0].Ordinal),
                    _blocks,
                    _values,
                    _locals,
                    _arguments);

                var verification = VMIRVerifier.Verify(function);
                if (!verification.IsValid)
                {
                    return new VMIRLoweringResult(
                        null,
                        verification.Diagnostics
                            .Where(d => d.Severity == VMVerificationSeverity.Error)
                            .Select(d => $"{d.Code}: {d.Message}"));
                }

                return new VMIRLoweringResult(function);
            }

            private void ValidateMethod()
            {
                if (_method.ReturnsByRef || _method.ReturnsByRefReadonly)
                    throw Unsupported("Methods with ref returns are not supported by VM IR lowering.");
                if (_method.IsVararg)
                    throw Unsupported("Variable-argument methods are not supported by VM IR lowering.");
                if (_method.Parameters.Any(p => p.RefKind != RefKind.None))
                    throw Unsupported("Methods with ref, in, or out parameters are not supported by VM IR lowering.");
                if (!_method.IsStatic && _method.ContainingType.IsValueType)
                    throw Unsupported("Struct instance methods require managed-reference semantics.");

                _ = TypeOf(_method.ReturnType);
                foreach (var parameter in _method.Parameters)
                    _ = TypeOf(parameter.Type);
            }

            private void CollectRegion(ControlFlowRegion region)
            {
                if (region.Kind is not ControlFlowRegionKind.Root
                    and not ControlFlowRegionKind.LocalLifetime)
                {
                    throw Unsupported(
                        $"Control-flow region '{region.Kind}' is not supported by the initial VM IR lowerer.");
                }

                foreach (var local in region.Locals)
                    EnsureLocal(local);
                foreach (var nested in region.NestedRegions)
                    CollectRegion(nested);
            }

            private void CollectCaptureTypes()
            {
                foreach (var block in _graph.Blocks)
                {
                    foreach (var operation in block.Operations)
                        Visit(operation, RecordCaptureType);
                    if (block.BranchValue != null)
                        Visit(block.BranchValue, RecordCaptureType);
                }
            }

            private void RecordCaptureType(IOperation operation)
            {
                CaptureId? id = null;
                ITypeSymbol? type = null;

                if (operation is IFlowCaptureOperation capture)
                {
                    id = capture.Id;
                    type = capture.Value.Type;
                }
                else if (operation is IFlowCaptureReferenceOperation reference)
                {
                    id = reference.Id;
                    type = reference.Type;
                }

                if (id == null)
                    return;

                if (!_captureOrder.Contains(id.Value))
                    _captureOrder.Add(id.Value);
                if (type == null)
                    return;

                if (_captureTypes.TryGetValue(id.Value, out var existing)
                    && !SymbolEqualityComparer.Default.Equals(existing, type))
                {
                    throw Unsupported($"Flow capture {id.Value} has inconsistent types.");
                }

                _captureTypes[id.Value] = type;
            }

            private void AllocateArguments()
            {
                if (!_method.IsStatic)
                {
                    var id = new VMArgumentId(_arguments.Count);
                    _instanceArgument = id;
                    _arguments.Add(new VMIRArgument(
                        id,
                        TypeOf(_method.ContainingType),
                        Symbol: null,
                        IsInstanceReceiver: true));
                }

                foreach (var parameter in _method.Parameters)
                {
                    var id = new VMArgumentId(_arguments.Count);
                    _argumentIds.Add(parameter, id);
                    _arguments.Add(new VMIRArgument(
                        id,
                        TypeOf(parameter.Type),
                        parameter,
                        IsInstanceReceiver: false));
                }
            }

            private void AllocateCaptures()
            {
                foreach (var capture in _captureOrder)
                {
                    if (!_captureTypes.TryGetValue(capture, out var symbol))
                        throw Unsupported($"Roslyn flow capture {capture} has no value type.");

                    var id = new VMLocalId(_locals.Count);
                    _captureIds.Add(capture, id);
                    _locals.Add(new VMIRLocal(id, TypeOf(symbol), Symbol: null, IsTemporary: true));
                }
            }

            private void LowerBlock(BasicBlock block)
            {
                _currentInstructions = new List<VMInstruction>();

                if (block.Kind == BasicBlockKind.Exit)
                {
                    _blocks.Add(new VMBlock(
                        new VMBlockId(block.Ordinal),
                        _currentInstructions,
                        new VMReturnTerminator(null)));
                    return;
                }

                foreach (var operation in block.Operations)
                    _ = LowerOperation(operation);

                var terminator = LowerTerminator(block);
                _blocks.Add(new VMBlock(
                    new VMBlockId(block.Ordinal),
                    _currentInstructions,
                    terminator));
            }

            private VMTerminator LowerTerminator(BasicBlock block)
            {
                if (block.ConditionKind != ControlFlowConditionKind.None)
                {
                    var conditionOperation = block.BranchValue
                        ?? throw Unsupported($"Conditional block B{block.Ordinal} has no branch value.");
                    var condition = LowerValue(conditionOperation);
                    var conditional = RequireRegularDestination(block.ConditionalSuccessor, block.Ordinal);
                    var fallThrough = RequireRegularDestination(block.FallThroughSuccessor, block.Ordinal);

                    var whenTrue = block.ConditionKind == ControlFlowConditionKind.WhenTrue
                        ? conditional
                        : fallThrough;
                    var whenFalse = block.ConditionKind == ControlFlowConditionKind.WhenFalse
                        ? conditional
                        : fallThrough;
                    return new VMBranchTerminator(
                        condition,
                        whenTrue,
                        whenFalse,
                        conditionOperation.Syntax);
                }

                var successor = block.FallThroughSuccessor;
                if (successor == null)
                    throw Unsupported($"Non-exit block B{block.Ordinal} has no successor.");

                return successor.Semantics switch
                {
                    ControlFlowBranchSemantics.Regular => LowerRegularTerminator(block, successor),
                    ControlFlowBranchSemantics.Return => new VMReturnTerminator(
                        block.BranchValue == null ? null : LowerValue(block.BranchValue),
                        block.BranchValue?.Syntax),
                    ControlFlowBranchSemantics.Throw when block.BranchValue != null =>
                        new VMThrowTerminator(LowerValue(block.BranchValue), block.BranchValue.Syntax),
                    _ => throw Unsupported(
                        $"Control-flow branch semantics '{successor.Semantics}' are not supported."),
                };
            }

            private VMTerminator LowerRegularTerminator(
                BasicBlock block,
                ControlFlowBranch successor)
            {
                var destination = successor.Destination
                    ?? throw Unsupported($"Regular branch from B{block.Ordinal} has no destination.");
                if (destination.Kind == BasicBlockKind.Exit && !_method.ReturnsVoid)
                {
                    throw Unsupported(
                        "A non-void CFG path reaches the exit block without a return value.");
                }

                return new VMGotoTerminator(new VMBlockId(destination.Ordinal));
            }

            private VMBlockId RequireRegularDestination(
                ControlFlowBranch? branch,
                int sourceOrdinal)
            {
                if (branch == null
                    || branch.Semantics != ControlFlowBranchSemantics.Regular
                    || branch.Destination == null)
                {
                    throw Unsupported($"Conditional branch from B{sourceOrdinal} is not a regular CFG edge.");
                }

                if (branch.Destination.Kind == BasicBlockKind.Exit && !_method.ReturnsVoid)
                    throw Unsupported("A non-void conditional path reaches the exit block directly.");
                return new VMBlockId(branch.Destination.Ordinal);
            }

            private VMValueId? LowerOperation(IOperation operation)
            {
                _cancellationToken.ThrowIfCancellationRequested();

                return operation switch
                {
                    IExpressionStatementOperation statement => LowerOperation(statement.Operation),
                    IFlowCaptureOperation capture => LowerCapture(capture),
                    IFlowCaptureReferenceOperation reference => LoadCapture(reference),
                    IVariableDeclarationGroupOperation declarations => LowerDeclarations(declarations),
                    ISimpleAssignmentOperation assignment => LowerSimpleAssignment(assignment),
                    ICompoundAssignmentOperation assignment => LowerCompoundAssignment(assignment),
                    IIncrementOrDecrementOperation increment => LowerIncrement(increment),
                    ILiteralOperation literal => LowerLiteral(literal),
                    IDefaultValueOperation defaultValue => LowerDefault(defaultValue),
                    ILocalReferenceOperation local => EmitLoad(LowerLocation(local, LocationAccess.Read), local.Syntax),
                    IParameterReferenceOperation parameter => EmitLoad(
                        LowerLocation(parameter, LocationAccess.Read),
                        parameter.Syntax),
                    IInstanceReferenceOperation instance => LowerInstanceReference(instance),
                    IFieldReferenceOperation field => EmitLoad(
                        LowerLocation(field, LocationAccess.Read),
                        field.Syntax),
                    IPropertyReferenceOperation property => EmitLoad(
                        LowerLocation(property, LocationAccess.Read),
                        property.Syntax),
                    IArrayElementReferenceOperation element => EmitLoad(
                        LowerLocation(element, LocationAccess.Read),
                        element.Syntax),
                    IParenthesizedOperation parenthesized => LowerOperation(parenthesized.Operand),
                    IConversionOperation conversion => LowerConversion(conversion),
                    IBinaryOperation binary => LowerBinary(binary),
                    IUnaryOperation unary => LowerUnary(unary),
                    IInvocationOperation invocation => LowerInvocation(invocation),
                    IObjectCreationOperation creation => LowerObjectCreation(creation),
                    IIsNullOperation isNull => LowerIsNull(isNull),
                    IArgumentOperation argument => LowerOperation(argument.Value),
                    IEmptyOperation => null,
                    _ => throw Unsupported(
                        $"Operation '{operation.Kind}' ({operation.GetType().Name}) is not supported by VM IR lowering."),
                };
            }

            private VMValueId LowerValue(IOperation operation)
            {
                return LowerOperation(operation)
                    ?? throw Unsupported($"Operation '{operation.Kind}' does not produce a value.");
            }

            private VMValueId? LowerCapture(IFlowCaptureOperation capture)
            {
                var value = LowerValue(capture.Value);
                var location = CaptureLocation(capture.Id);
                Emit(new VMStoreInstruction(location, value, capture.Syntax));
                return value;
            }

            private VMValueId LoadCapture(IFlowCaptureReferenceOperation reference) =>
                EmitLoad(CaptureLocation(reference.Id), reference.Syntax);

            private VMValueId? LowerDeclarations(IVariableDeclarationGroupOperation group)
            {
                foreach (var declaration in group.Declarations)
                {
                    foreach (var declarator in declaration.Declarators)
                    {
                        var location = LocalLocation(declarator.Symbol);
                        if (declarator.Initializer != null)
                        {
                            var value = LowerValue(declarator.Initializer.Value);
                            Emit(new VMStoreInstruction(location, value, declarator.Syntax));
                        }
                    }
                }

                return null;
            }

            private VMValueId LowerSimpleAssignment(ISimpleAssignmentOperation assignment)
            {
                if (assignment.IsRef)
                    throw Unsupported("Ref assignments require managed-reference semantics.");

                var target = LowerLocation(assignment.Target, LocationAccess.Write);
                var value = LowerValue(assignment.Value);
                Emit(new VMStoreInstruction(target, value, assignment.Syntax));
                return value;
            }

            private VMValueId LowerCompoundAssignment(ICompoundAssignmentOperation assignment)
            {
                RejectOperatorFeatures(
                    assignment.IsChecked,
                    assignment.IsLifted,
                    assignment.OperatorMethod,
                    assignment.ConstrainedToType,
                    "compound assignment");
                if (!assignment.InConversion.IsIdentity || !assignment.OutConversion.IsIdentity)
                {
                    throw Unsupported(
                        "Compound assignments with implicit input/output conversions are not supported yet.");
                }

                var target = LowerLocation(assignment.Target, LocationAccess.ReadWrite);
                var left = EmitLoad(target, assignment.Target.Syntax);
                var right = LowerValue(assignment.Value);
                var type = TypeOf(assignment.Type);
                var result = NewValue(type);
                Emit(new VMBinaryInstruction(
                    result,
                    MapBinaryOperator(assignment.OperatorKind, assignment.Target.Type, assignment.Value.Type),
                    left,
                    right,
                    IsChecked: false,
                    IsLifted: false,
                    OperatorMethod: null,
                    assignment.Syntax));
                Emit(new VMStoreInstruction(target, result.Id, assignment.Syntax));
                return result.Id;
            }

            private VMValueId LowerIncrement(IIncrementOrDecrementOperation operation)
            {
                RejectOperatorFeatures(
                    operation.IsChecked,
                    operation.IsLifted,
                    operation.OperatorMethod,
                    operation.ConstrainedToType,
                    "increment/decrement");

                var target = LowerLocation(operation.Target, LocationAccess.ReadWrite);
                var oldValue = EmitLoad(target, operation.Target.Syntax);
                var one = EmitConstant(target.Type, OneFor(target.Type), operation.Syntax);
                var result = NewValue(target.Type);
                var binaryOperator = operation.Kind == OperationKind.Decrement
                    ? VMBinaryOperator.Subtract
                    : VMBinaryOperator.Add;
                Emit(new VMBinaryInstruction(
                    result,
                    binaryOperator,
                    oldValue,
                    one,
                    IsChecked: false,
                    IsLifted: false,
                    OperatorMethod: null,
                    operation.Syntax));
                Emit(new VMStoreInstruction(target, result.Id, operation.Syntax));
                return operation.IsPostfix ? oldValue : result.Id;
            }

            private VMValueId LowerLiteral(ILiteralOperation literal)
            {
                if (!literal.ConstantValue.HasValue)
                    throw Unsupported("A literal without a compile-time value cannot be lowered.");

                var type = literal.Type == null
                    ? VMIRType.Null
                    : TypeOf(literal.Type);
                return EmitConstant(type, literal.ConstantValue.Value, literal.Syntax);
            }

            private VMValueId LowerDefault(IDefaultValueOperation operation)
            {
                var type = TypeOf(operation.Type);
                object? value;
                if (operation.ConstantValue.HasValue)
                    value = operation.ConstantValue.Value;
                else
                    value = DefaultFor(type);
                return EmitConstant(type, value, operation.Syntax);
            }

            private VMValueId LowerInstanceReference(IInstanceReferenceOperation instance)
            {
                if (instance.ReferenceKind is not InstanceReferenceKind.ContainingTypeInstance
                    and not InstanceReferenceKind.ImplicitReceiver)
                {
                    throw Unsupported($"Instance reference kind '{instance.ReferenceKind}' is not supported.");
                }

                if (_instanceArgument is not { } argument)
                    throw Unsupported("A static method cannot load an instance receiver.");
                var type = TypeOf(instance.Type ?? _method.ContainingType);
                return EmitLoad(new VMArgumentLocation(argument, type), instance.Syntax);
            }

            private VMValueId LowerConversion(IConversionOperation operation)
            {
                if (operation.IsChecked || operation.IsTryCast || operation.OperatorMethod != null)
                    throw Unsupported("Checked, try-cast, and user-defined conversions are not supported yet.");
                if (operation.Type == null)
                    throw Unsupported("A conversion without a target type cannot be lowered.");

                var targetType = TypeOf(operation.Type);
                if (operation.Operand.Type == null
                    && operation.Operand.ConstantValue is { HasValue: true, Value: null })
                {
                    return EmitConstant(targetType, null, operation.Syntax);
                }
                if (operation.Operand.Type == null)
                    throw Unsupported("A conversion operand without a type cannot be lowered.");

                var conversion = _compilation.ClassifyConversion(operation.Operand.Type, operation.Type);
                var kind = conversion switch
                {
                    { IsIdentity: true } => VMConversionKind.Identity,
                    { IsNumeric: true } => VMConversionKind.Numeric,
                    { IsConstantExpression: true } => VMConversionKind.Numeric,
                    { IsReference: true } => VMConversionKind.Reference,
                    { IsBoxing: true } => VMConversionKind.Boxing,
                    _ => throw Unsupported(
                        $"Conversion from '{operation.Operand.Type}' to '{operation.Type}' is not supported."),
                };

                var operand = LowerValue(operation.Operand);
                var result = NewValue(targetType);
                Emit(new VMConvertInstruction(
                    result,
                    operand,
                    targetType,
                    kind,
                    IsChecked: false,
                    OperatorMethod: null,
                    operation.Syntax));
                return result.Id;
            }

            private VMValueId LowerBinary(IBinaryOperation operation)
            {
                RejectOperatorFeatures(
                    operation.IsChecked,
                    operation.IsLifted,
                    operation.OperatorMethod,
                    operation.ConstrainedToType,
                    "binary operation");

                var left = LowerValue(operation.LeftOperand);
                var right = LowerValue(operation.RightOperand);
                var result = NewValue(TypeOf(operation.Type));
                Emit(new VMBinaryInstruction(
                    result,
                    MapBinaryOperator(
                        operation.OperatorKind,
                        operation.LeftOperand.Type,
                        operation.RightOperand.Type),
                    left,
                    right,
                    IsChecked: false,
                    IsLifted: false,
                    OperatorMethod: null,
                    operation.Syntax));
                return result.Id;
            }

            private VMValueId LowerUnary(IUnaryOperation operation)
            {
                RejectOperatorFeatures(
                    operation.IsChecked,
                    operation.IsLifted,
                    operation.OperatorMethod,
                    operation.ConstrainedToType,
                    "unary operation");

                var operand = LowerValue(operation.Operand);
                var result = NewValue(TypeOf(operation.Type));
                var vmOperator = operation.OperatorKind switch
                {
                    UnaryOperatorKind.Plus => VMUnaryOperator.Identity,
                    UnaryOperatorKind.Minus => VMUnaryOperator.Negate,
                    UnaryOperatorKind.BitwiseNegation => VMUnaryOperator.BitwiseNot,
                    UnaryOperatorKind.Not when operation.Operand.Type?.SpecialType == SpecialType.System_Boolean =>
                        VMUnaryOperator.LogicalNot,
                    UnaryOperatorKind.Not => VMUnaryOperator.BitwiseNot,
                    _ => throw Unsupported($"Unary operator '{operation.OperatorKind}' is not supported."),
                };
                Emit(new VMUnaryInstruction(
                    result,
                    vmOperator,
                    operand,
                    IsChecked: false,
                    IsLifted: false,
                    OperatorMethod: null,
                    operation.Syntax));
                return result.Id;
            }

            private VMValueId? LowerInvocation(IInvocationOperation invocation)
            {
                var method = invocation.TargetMethod;
                ValidateCallable(method, invocation.Arguments, invocation.Syntax);
                if (method.MethodKind is MethodKind.LocalFunction or MethodKind.DelegateInvoke)
                    throw Unsupported($"Call kind '{method.MethodKind}' is not supported yet.");
                if (method.ReducedFrom is { Parameters.Length: > 0 } reducedFrom
                    && reducedFrom.Parameters[0].RefKind != RefKind.None)
                {
                    throw Unsupported("By-reference extension receivers are not supported yet.");
                }
                if (method.ReducedFrom == null
                    && !method.IsStatic
                    && method.ContainingType.IsValueType)
                {
                    throw Unsupported("Instance calls on value types require address-aware call semantics.");
                }

                VMValueId? receiver = null;
                if (method.ReducedFrom != null)
                {
                    if (invocation.Instance == null)
                        throw Unsupported("A reduced extension call is missing its receiver.");
                    receiver = LowerValue(invocation.Instance);
                }
                else if (method.IsStatic)
                {
                    if (invocation.Instance != null)
                        throw Unsupported("A static call unexpectedly has an instance receiver.");
                }
                else
                {
                    if (invocation.Instance == null)
                        throw Unsupported("An instance call is missing its receiver.");
                    receiver = LowerValue(invocation.Instance);
                }

                var arguments = LowerArguments(invocation.Arguments, method.Parameters);
                VMValue? result = method.ReturnsVoid
                    ? null
                    : NewValue(TypeOf(invocation.Type ?? method.ReturnType));
                Emit(new VMCallInstruction(result, method, receiver, arguments, invocation.Syntax));
                return result?.Id;
            }

            private VMValueId LowerObjectCreation(IObjectCreationOperation creation)
            {
                var constructor = creation.Constructor
                    ?? throw Unsupported("Object creation without a constructor symbol is not supported.");
                if (creation.Initializer is { Initializers.Length: > 0 })
                    throw Unsupported("Object and collection initializers are not supported by this lowerer yet.");
                ValidateCallable(constructor, creation.Arguments, creation.Syntax);

                var arguments = LowerArguments(creation.Arguments, constructor.Parameters);
                var result = NewValue(TypeOf(creation.Type));
                Emit(new VMCallInstruction(
                    result,
                    constructor,
                    receiver: null,
                    arguments,
                    creation.Syntax));
                return result.Id;
            }

            private VMValueId LowerIsNull(IIsNullOperation operation)
            {
                var operandType = operation.Operand.Type;
                if (operandType != null
                    && !operandType.IsReferenceType
                    && operandType.TypeKind != TypeKind.TypeParameter)
                {
                    throw Unsupported("Nullable value-type null tests are not supported yet.");
                }

                var operand = LowerValue(operation.Operand);
                var nullValue = EmitConstant(VMIRType.Null, null, operation.Syntax);
                var boolType = TypeOf(
                    operation.Type
                    ?? _compilation.GetSpecialType(SpecialType.System_Boolean));
                var result = NewValue(boolType);
                Emit(new VMBinaryInstruction(
                    result,
                    VMBinaryOperator.ReferenceEqual,
                    operand,
                    nullValue,
                    IsChecked: false,
                    IsLifted: false,
                    OperatorMethod: null,
                    operation.Syntax));
                return result.Id;
            }

            private VMLocation LowerLocation(IOperation operation, LocationAccess access)
            {
                return operation switch
                {
                    ILocalReferenceOperation local => LocalLocation(local.Local),
                    IParameterReferenceOperation parameter => ArgumentLocation(parameter.Parameter),
                    IFieldReferenceOperation field => FieldLocation(field),
                    IPropertyReferenceOperation property => PropertyLocation(property, access),
                    IArrayElementReferenceOperation element => ArrayLocation(element),
                    IParenthesizedOperation parenthesized => LowerLocation(parenthesized.Operand, access),
                    IFlowCaptureReferenceOperation => throw Unsupported(
                        "A flow capture used as an assignment location is not supported safely yet."),
                    _ => throw Unsupported(
                        $"Operation '{operation.Kind}' cannot be represented as a VM storage location."),
                };
            }

            private VMLocalLocation LocalLocation(ILocalSymbol local)
            {
                if (local.RefKind != RefKind.None)
                    throw Unsupported("Ref locals require managed-reference semantics.");
                var id = EnsureLocal(local);
                return new VMLocalLocation(id, TypeOf(local.Type));
            }

            private VMArgumentLocation ArgumentLocation(IParameterSymbol parameter)
            {
                if (parameter.RefKind != RefKind.None)
                    throw Unsupported("Ref, in, and out arguments require managed-reference semantics.");
                if (!_argumentIds.TryGetValue(parameter, out var id))
                    throw Unsupported($"Parameter '{parameter.Name}' is not registered as a VM argument.");
                return new VMArgumentLocation(id, TypeOf(parameter.Type));
            }

            private VMFieldLocation FieldLocation(IFieldReferenceOperation field)
            {
                if (field.Field.RefKind != RefKind.None)
                    throw Unsupported("Ref fields require managed-reference semantics.");
                var receiver = LowerMemberReceiver(field.Field.IsStatic, field.Instance, field.Field);
                return new VMFieldLocation(field.Field, receiver, TypeOf(field.Field.Type));
            }

            private VMPropertyLocation PropertyLocation(
                IPropertyReferenceOperation property,
                LocationAccess access)
            {
                if (property.Property.RefKind != RefKind.None)
                    throw Unsupported("Ref-returning properties require managed-reference semantics.");
                if (access is LocationAccess.Read or LocationAccess.ReadWrite
                    && property.Property.GetMethod == null)
                    throw Unsupported($"Property '{property.Property}' has no getter.");
                if (access is LocationAccess.Write or LocationAccess.ReadWrite
                    && property.Property.SetMethod == null)
                    throw Unsupported($"Property '{property.Property}' has no setter.");

                var receiver = LowerMemberReceiver(
                    property.Property.IsStatic,
                    property.Instance,
                    property.Property);
                var arguments = LowerArguments(property.Arguments, property.Property.Parameters);
                return new VMPropertyLocation(
                    property.Property,
                    receiver,
                    arguments,
                    TypeOf(property.Property.Type));
            }

            private VMArrayElementLocation ArrayLocation(IArrayElementReferenceOperation element)
            {
                if (element.ArrayReference.Type is not IArrayTypeSymbol arrayType)
                    throw Unsupported("Array element receiver did not resolve to an array type.");

                var array = LowerValue(element.ArrayReference);
                var indices = ImmutableArray.CreateBuilder<VMValueId>(element.Indices.Length);
                foreach (var index in element.Indices)
                    indices.Add(LowerValue(index));
                if (indices.Count != arrayType.Rank)
                    throw Unsupported("Array rank and index count do not match.");
                return new VMArrayElementLocation(
                    array,
                    indices.MoveToImmutable(),
                    TypeOf(arrayType.ElementType));
            }

            private VMValueId? LowerMemberReceiver(
                bool isStatic,
                IOperation? instance,
                ISymbol member)
            {
                if (isStatic)
                {
                    if (instance != null)
                        throw Unsupported($"Static member '{member}' unexpectedly has a receiver.");
                    return null;
                }

                if (instance == null)
                    throw Unsupported($"Instance member '{member}' is missing its receiver.");
                return LowerValue(instance);
            }

            private ImmutableArray<VMValueId> LowerArguments(
                ImmutableArray<IArgumentOperation> arguments,
                ImmutableArray<IParameterSymbol> parameters)
            {
                if (arguments.Length != parameters.Length)
                    throw Unsupported("Optional and omitted arguments are not supported yet.");

                var result = ImmutableArray.CreateBuilder<VMValueId>(arguments.Length);
                for (int i = 0; i < arguments.Length; i++)
                {
                    var argument = arguments[i];
                    var parameter = parameters[i];
                    if (argument.ArgumentKind != ArgumentKind.Explicit
                        || argument.Parameter == null
                        || !SymbolEqualityComparer.Default.Equals(argument.Parameter, parameter)
                        || argument.Parameter.Ordinal != i)
                    {
                        throw Unsupported("Only positional explicit arguments are supported yet.");
                    }
                    if (argument.Syntax is ArgumentSyntax { NameColon: not null })
                        throw Unsupported("Named arguments are not supported yet.");
                    if (parameter.RefKind != RefKind.None)
                        throw Unsupported("Ref, in, and out call arguments are not supported yet.");
                    if (parameter.IsOptional || parameter.IsParams)
                        throw Unsupported("Optional and params parameters are not supported yet.");
                    if (!argument.OutConversion.IsIdentity)
                        throw Unsupported("Arguments requiring copy-back conversions are not supported.");

                    result.Add(LowerValue(argument.Value));
                }

                return result.MoveToImmutable();
            }

            private void ValidateCallable(
                IMethodSymbol method,
                ImmutableArray<IArgumentOperation> arguments,
                SyntaxNode syntax)
            {
                if (method.ReturnsByRef || method.ReturnsByRefReadonly)
                    throw Unsupported($"Call '{method}' returns by reference.");
                if (method.IsVararg)
                    throw Unsupported($"Call '{method}' uses variable arguments.");
                if (method.Parameters.Any(p => p.RefKind != RefKind.None))
                    throw Unsupported($"Call '{method}' has ref, in, or out parameters.");
                if (method.Parameters.Any(p => p.IsOptional || p.IsParams))
                    throw Unsupported($"Call '{method}' uses optional or params parameters.");
                if (arguments.Length != method.Parameters.Length)
                    throw Unsupported($"Call '{method}' omits or expands arguments at '{syntax}'.");
            }

            private VMLocalLocation CaptureLocation(CaptureId capture)
            {
                if (!_captureIds.TryGetValue(capture, out var id))
                    throw Unsupported($"Flow capture {capture} was not registered.");
                var local = _locals[id.Value];
                return new VMLocalLocation(id, local.Type);
            }

            private VMLocalId EnsureLocal(ILocalSymbol local)
            {
                if (_localIds.TryGetValue(local, out var existing))
                    return existing;
                if (local.RefKind != RefKind.None)
                    throw Unsupported($"Local '{local.Name}' is a ref local.");

                var id = new VMLocalId(_locals.Count);
                _localIds.Add(local, id);
                _locals.Add(new VMIRLocal(id, TypeOf(local.Type), local, IsTemporary: false));
                return id;
            }

            private VMValueId EmitLoad(VMLocation location, SyntaxNode? syntax)
            {
                var result = NewValue(location.Type);
                Emit(new VMLoadInstruction(result, location, syntax));
                return result.Id;
            }

            private VMValueId EmitConstant(VMIRType type, object? constant, SyntaxNode? syntax)
            {
                var result = NewValue(type);
                Emit(new VMConstantInstruction(result, constant, syntax));
                return result.Id;
            }

            private VMValue NewValue(VMIRType type)
            {
                var value = new VMValue(new VMValueId(_values.Count), type);
                _values.Add(value);
                return value;
            }

            private void Emit(VMInstruction instruction)
            {
                (_currentInstructions
                    ?? throw new InvalidOperationException("No VM IR block is being lowered."))
                    .Add(instruction);
            }

            private VMIRType TypeOf(ITypeSymbol? symbol)
            {
                if (symbol == null)
                    throw Unsupported("A required Roslyn type symbol is missing.");
                if (symbol.TypeKind is TypeKind.Error or TypeKind.Dynamic)
                    throw Unsupported($"Type '{symbol}' is not statically representable in VM IR.");
                if (symbol is IPointerTypeSymbol or IFunctionPointerTypeSymbol)
                    throw Unsupported($"Unsafe type '{symbol}' is not supported by VM IR lowering.");
                if (symbol is INamedTypeSymbol { IsRefLikeType: true })
                    throw Unsupported($"Ref-like type '{symbol}' requires managed-reference lifetime tracking.");
                return VMIRType.FromSymbol(symbol);
            }

            private static VMBinaryOperator MapBinaryOperator(
                BinaryOperatorKind operation,
                ITypeSymbol? leftType,
                ITypeSymbol? rightType)
            {
                var referenceComparison = (IsReferenceLike(leftType) || IsReferenceLike(rightType))
                    && !UsesValueEquality(leftType)
                    && !UsesValueEquality(rightType);
                return operation switch
                {
                    BinaryOperatorKind.Add or BinaryOperatorKind.Concatenate => VMBinaryOperator.Add,
                    BinaryOperatorKind.Subtract => VMBinaryOperator.Subtract,
                    BinaryOperatorKind.Multiply => VMBinaryOperator.Multiply,
                    BinaryOperatorKind.Divide or BinaryOperatorKind.IntegerDivide => VMBinaryOperator.Divide,
                    BinaryOperatorKind.Remainder => VMBinaryOperator.Remainder,
                    BinaryOperatorKind.And => VMBinaryOperator.BitwiseAnd,
                    BinaryOperatorKind.Or => VMBinaryOperator.BitwiseOr,
                    BinaryOperatorKind.ExclusiveOr => VMBinaryOperator.ExclusiveOr,
                    BinaryOperatorKind.LeftShift => VMBinaryOperator.LeftShift,
                    BinaryOperatorKind.RightShift => VMBinaryOperator.RightShift,
                    BinaryOperatorKind.UnsignedRightShift => VMBinaryOperator.UnsignedRightShift,
                    BinaryOperatorKind.Equals when referenceComparison => VMBinaryOperator.ReferenceEqual,
                    BinaryOperatorKind.NotEquals when referenceComparison => VMBinaryOperator.ReferenceNotEqual,
                    BinaryOperatorKind.Equals => VMBinaryOperator.Equal,
                    BinaryOperatorKind.NotEquals => VMBinaryOperator.NotEqual,
                    BinaryOperatorKind.GreaterThan => VMBinaryOperator.GreaterThan,
                    BinaryOperatorKind.GreaterThanOrEqual => VMBinaryOperator.GreaterThanOrEqual,
                    BinaryOperatorKind.LessThan => VMBinaryOperator.LessThan,
                    BinaryOperatorKind.LessThanOrEqual => VMBinaryOperator.LessThanOrEqual,
                    _ => throw Unsupported($"Binary operator '{operation}' is not supported."),
                };
            }

            private static bool IsReferenceLike(ITypeSymbol? type) =>
                type == null || type.IsReferenceType || type.TypeKind == TypeKind.TypeParameter;

            private static bool UsesValueEquality(ITypeSymbol? type) =>
                type?.SpecialType == SpecialType.System_String
                || type?.TypeKind == TypeKind.Delegate;

            private static void RejectOperatorFeatures(
                bool isChecked,
                bool isLifted,
                IMethodSymbol? operatorMethod,
                ITypeSymbol? constrainedToType,
                string description)
            {
                if (isChecked || isLifted || operatorMethod != null || constrainedToType != null)
                {
                    throw Unsupported(
                        $"Checked, lifted, constrained, or user-defined {description} is not supported yet.");
                }
            }

            private static object OneFor(VMIRType type)
            {
                return type.Kind switch
                {
                    VMValueKind.Int32 => 1,
                    VMValueKind.UInt32 => 1U,
                    VMValueKind.Int64 => 1L,
                    VMValueKind.UInt64 => 1UL,
                    VMValueKind.NativeInt => (nint)1,
                    VMValueKind.NativeUInt => (nuint)1,
                    VMValueKind.Float32 => 1F,
                    VMValueKind.Float64 => 1D,
                    _ => throw Unsupported($"Increment/decrement is not supported for '{type}'."),
                };
            }

            private static object? DefaultFor(VMIRType type)
            {
                return type.Kind switch
                {
                    VMValueKind.Null or VMValueKind.String or VMValueKind.Object => null,
                    VMValueKind.Boolean => false,
                    VMValueKind.Int8 => (sbyte)0,
                    VMValueKind.UInt8 => (byte)0,
                    VMValueKind.Int16 => (short)0,
                    VMValueKind.UInt16 => (ushort)0,
                    VMValueKind.Char => '\0',
                    VMValueKind.Int32 => 0,
                    VMValueKind.UInt32 => 0U,
                    VMValueKind.Int64 => 0L,
                    VMValueKind.UInt64 => 0UL,
                    VMValueKind.NativeInt => (nint)0,
                    VMValueKind.NativeUInt => (nuint)0,
                    VMValueKind.Float32 => 0F,
                    VMValueKind.Float64 => 0D,
                    VMValueKind.Decimal => 0M,
                    VMValueKind.Enum => 0,
                    _ => throw Unsupported($"default({type}) is not supported by the initial VM IR lowerer."),
                };
            }

            private static void Visit(IOperation operation, Action<IOperation> visitor)
            {
                visitor(operation);
                foreach (var child in operation.ChildOperations)
                    Visit(child, visitor);
            }
        }

        private enum LocationAccess
        {
            Read,
            Write,
            ReadWrite,
        }

        private sealed class UnsupportedLoweringException : Exception
        {
            internal UnsupportedLoweringException(string message)
                : base(message)
            {
            }
        }

        private static UnsupportedLoweringException Unsupported(string message) => new(message);
    }
}
