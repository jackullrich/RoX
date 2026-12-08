using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RoX.VMObfuscation
{
    public sealed class VMCompilationResult
    {
        public byte[] Bytecode { get; init; } = Array.Empty<byte>();
        public byte[] Key { get; init; } = Array.Empty<byte>();
        public List<string> StringTable { get; init; } = new();
        public CallTableBuilder CallTable { get; init; } = new();
        public List<ITypeSymbol> TypeTable { get; init; } = new();
        public List<int> ExceptionTable { get; init; } = new();
        public int NumLocals { get; init; }
        public int MaxStack { get; init; }
    }

    public sealed class VMCompiler
    {
        private readonly SemanticModel _model;
        private readonly VMOpcodeMapping _mapping;
        private BytecodeBuilder _builder = null!;
        private CallTableBuilder _callTable = null!;
        private readonly List<string> _stringTable = new();
        private readonly Dictionary<string, int> _stringIndex = new();
        private readonly List<ITypeSymbol> _typeTable = new();
        private readonly Dictionary<string, int> _typeIndex = new();
        private readonly List<int> _exceptionTable = new();

        private readonly Dictionary<ISymbol, int> _localSlots = new(SymbolEqualityComparer.Default);
        private int _nextLocal;
        private int _paramOffset; // 0 for static, 1 for instance (args[0] = this)

        private readonly Stack<BreakableContext> _breakStack = new();
        private readonly List<CleanupContext> _cleanupStack = new();
        private int _stackDepth;
        private int _maxStack;

        private abstract class BreakableContext
        {
            public int BreakLabel { get; init; }
            public int BreakCleanupDepth { get; init; }
        }

        private sealed class LoopContext : BreakableContext
        {
            public int ContinueLabel { get; init; }
            public int ContinueCleanupDepth { get; init; }
        }

        private sealed class SwitchContext : BreakableContext { }

        private sealed class CleanupContext
        {
            public required Action Emit { get; init; }
            public ProtectedRegionContext? SiblingCatchRegion { get; set; }
            public int? ProtectedStart { get; private set; }
            public List<(int Start, int End)> ProtectedRanges { get; } = new();

            public void Resume(int position)
            {
                if (ProtectedStart != null)
                    throw new InvalidOperationException("VM cleanup region is already active.");
                ProtectedStart = position;
            }

            public void Pause(int position)
            {
                if (ProtectedStart is not { } start)
                    throw new InvalidOperationException("VM cleanup region is not active.");
                if (position > start)
                    ProtectedRanges.Add((start, position));
                ProtectedStart = null;
            }
        }

        private sealed class ProtectedRegionContext
        {
            public int? ProtectedStart { get; private set; }
            public bool IsActive => ProtectedStart != null;
            public List<(int Start, int End)> ProtectedRanges { get; } = new();

            public void Resume(int position)
            {
                if (ProtectedStart != null)
                    throw new InvalidOperationException("VM exception region is already active.");
                ProtectedStart = position;
            }

            public void Pause(int position)
            {
                if (ProtectedStart is not { } start)
                    throw new InvalidOperationException("VM exception region is not active.");
                if (position > start)
                    ProtectedRanges.Add((start, position));
                ProtectedStart = null;
            }
        }

        private sealed class PreparedLValue
        {
            public required VMOperationLValue Location { get; init; }
            public int? ReceiverSlot { get; init; }
            public IReadOnlyList<int> IndexSlots { get; init; } = Array.Empty<int>();
        }

        public VMCompiler(SemanticModel model, VMOpcodeMapping mapping)
        {
            _model = model;
            _mapping = mapping;
        }

        public VMCompilationResult Compile(MethodDeclarationSyntax method)
        {
            var methodSymbol = _model.GetDeclaredSymbol(method)
                ?? throw new InvalidOperationException("VM method symbol could not be resolved.");

            _builder = new BytecodeBuilder(_mapping);
            _callTable = new CallTableBuilder(_model.Compilation, methodSymbol.ContainingType);
            _stringTable.Clear();
            _stringIndex.Clear();
            _typeTable.Clear();
            _typeIndex.Clear();
            _exceptionTable.Clear();
            _localSlots.Clear();
            _breakStack.Clear();
            _cleanupStack.Clear();
            _nextLocal = 0;
            _stackDepth = 0;
            _maxStack = 0;

            _paramOffset = !methodSymbol.IsStatic ? 1 : 0;

            // Pre-allocate local slots for all local declarations in the method
            PreAllocateLocals(method.Body!);

            // Compile the body
            CompileBlock(method.Body!);

            // Ensure we end with a return
            var lastStatement = method.Body!.Statements.LastOrDefault();
            bool endsWithReturn = lastStatement is ReturnStatementSyntax;
            if (!endsWithReturn)
            {
                _builder.Emit(VMOpcode.RET_VOID);
            }

            var bytecode = _builder.Finish();

            // XOR encrypt bytecode
            var key = new byte[bytecode.Length];
            RNG.NextBytes(key);
            var encrypted = new byte[bytecode.Length];
            for (int i = 0; i < bytecode.Length; i++)
                encrypted[i] = (byte)(bytecode[i] ^ key[i]);

            return new VMCompilationResult
            {
                Bytecode = encrypted,
                Key = key,
                StringTable = new List<string>(_stringTable),
                CallTable = _callTable,
                TypeTable = new List<ITypeSymbol>(_typeTable),
                ExceptionTable = new List<int>(_exceptionTable),
                NumLocals = _nextLocal,
                MaxStack = Math.Max(_maxStack, 16),
            };
        }

        private void PreAllocateLocals(BlockSyntax block)
        {
            foreach (var node in block.DescendantNodes())
            {
                if (node is VariableDeclaratorSyntax decl)
                {
                    var symbol = _model.GetDeclaredSymbol(decl);
                    if (symbol is ILocalSymbol local && !_localSlots.ContainsKey(local))
                    {
                        _localSlots[local] = _nextLocal++;
                    }
                }
                else if (node is ForEachStatementSyntax forEach)
                {
                    var symbol = _model.GetDeclaredSymbol(forEach);
                    if (symbol is ILocalSymbol local && !_localSlots.ContainsKey(local))
                    {
                        _localSlots[local] = _nextLocal++;
                    }
                }
                else if (node is CatchDeclarationSyntax catchDecl)
                {
                    var symbol = _model.GetDeclaredSymbol(catchDecl);
                    if (symbol is ILocalSymbol local && !_localSlots.ContainsKey(local))
                    {
                        _localSlots[local] = _nextLocal++;
                    }
                }
                else if (node is SingleVariableDesignationSyntax designation)
                {
                    var symbol = _model.GetDeclaredSymbol(designation);
                    if (symbol is ILocalSymbol local && !_localSlots.ContainsKey(local))
                    {
                        _localSlots[local] = _nextLocal++;
                    }
                }
            }

            // Also allocate slots for synthesized locals (foreach enumerators, switch temps)
            // These use negative keys - we just need the count to be right
        }

        private int AllocSynthLocal()
        {
            return _nextLocal++;
        }

        private void Push(int count = 1)
        {
            _stackDepth += count;
            if (_stackDepth > _maxStack)
                _maxStack = _stackDepth;
        }

        private void Pop(int count = 1)
        {
            _stackDepth -= count;
        }

        private ushort GetStringIndex(string value)
        {
            if (_stringIndex.TryGetValue(value, out int idx))
                return (ushort)idx;
            idx = _stringTable.Count;
            _stringTable.Add(value);
            _stringIndex[value] = idx;
            return (ushort)idx;
        }

        private ushort GetTypeIndex(ITypeSymbol type)
        {
            var key = CallTableBuilder.FormatType(type);
            if (_typeIndex.TryGetValue(key, out int idx))
                return (ushort)idx;
            idx = _typeTable.Count;
            _typeTable.Add(type);
            _typeIndex[key] = idx;
            return (ushort)idx;
        }

        #region Statement Compilation

        private void CompileBlock(BlockSyntax block) => CompileStatements(block.Statements);

        private void CompileStatements(SyntaxList<StatementSyntax> statements, int start = 0)
        {
            for (int i = start; i < statements.Count; i++)
            {
                if (statements[i] is LocalDeclarationStatementSyntax local && local.UsingKeyword != default)
                {
                    if (local.AwaitKeyword != default) throw new NotSupportedException("Await using is unsupported.");
                    int next = i + 1;
                    CompileUsingVariables(local.Declaration, 0, () => CompileStatements(statements, next));
                    return;
                }
                CompileStatement(statements[i]);
            }
        }

        private void CompileUsing(UsingStatementSyntax statement)
        {
            if (statement.AwaitKeyword != default) throw new NotSupportedException("Await using is unsupported.");
            if (statement.Declaration != null)
            {
                CompileUsingVariables(statement.Declaration, 0, () => CompileStatement(statement.Statement));
                return;
            }
            var expression = statement.Expression ?? throw new NotSupportedException("Using resource is missing.");
            var type = _model.GetTypeInfo(expression).Type;
            if (!VMUsingSupport.IsResource(type, _model)) throw new NotSupportedException("Unsupported using resource type.");
            CompileExpression(expression);
            int slot = AllocSynthLocal();
            _builder.EmitByte(VMOpcode.STLOC, CheckedByte(slot, "using resource"));
            Pop();
            CompileUsingLifetime(slot, type!, () => CompileStatement(statement.Statement));
        }

        private void CompileUsingVariables(VariableDeclarationSyntax declaration, int index, Action body)
        {
            if (index == declaration.Variables.Count) { body(); return; }
            var variable = declaration.Variables[index];
            var local = _model.GetDeclaredSymbol(variable) as ILocalSymbol;
            if (local == null || variable.Initializer == null || !VMUsingSupport.IsResource(local.Type, _model))
                throw new NotSupportedException("Using requires an initialized reference-type IDisposable resource.");
            // Acquire each resource before its own cleanup region starts. A later
            // initializer throwing still crosses all previously acquired resources.
            CompileExpression(variable.Initializer.Value);
            if (!_localSlots.TryGetValue(local, out int slot))
                _localSlots[local] = slot = AllocSynthLocal();
            _builder.EmitByte(VMOpcode.STLOC, CheckedByte(slot, "using resource"));
            Pop();
            CompileUsingLifetime(slot, local.Type, () => CompileUsingVariables(declaration, index + 1, body));
        }

        private void CompileUsingLifetime(int slot, ITypeSymbol type, Action body)
        {
            var cleanup = BeginCleanup(() => EmitEnumeratorDispose(slot, type));
            body();
            EndCleanup(cleanup);
            int continuation = _builder.AllocLabel();
            EmitCleanupEpilogue(cleanup, continuation);
            _builder.MarkLabel(continuation);
        }

        private CleanupContext BeginCleanup(Action emit)
        {
            var context = new CleanupContext { Emit = emit };
            context.Resume(_builder.Position);
            _cleanupStack.Add(context);
            return context;
        }

        private void EndCleanup(CleanupContext context)
        {
            if (_cleanupStack.Count == 0 || !ReferenceEquals(_cleanupStack[^1], context))
                throw new InvalidOperationException("VM cleanup regions must end in nesting order.");

            context.Pause(_builder.Position);
            _cleanupStack.RemoveAt(_cleanupStack.Count - 1);
        }

        /// <summary>
        /// Emits every cleanup crossed by a source-level transfer. Each emitted copy is
        /// excluded from its own protected ranges, while remaining inside any enclosing
        /// cleanup until that enclosing cleanup is emitted. This preserves the CLR rule
        /// that an exception thrown by a finally replaces the pending transfer without
        /// executing that same finally a second time.
        /// </summary>
        private void EmitCleanupsToDepth(int targetDepth)
        {
            if (targetDepth < 0 || targetDepth > _cleanupStack.Count)
                throw new InvalidOperationException("Invalid VM cleanup target depth.");

            var removed = new List<CleanupContext>();
            var pausedCatchRegions = new List<ProtectedRegionContext>();
            try
            {
                for (int i = _cleanupStack.Count - 1; i >= targetDepth; i--)
                {
                    var context = _cleanupStack[i];
                    context.Pause(_builder.Position);
                    _cleanupStack.RemoveAt(i);
                    removed.Add(context);

                    // A finally executes outside its own sibling catch clauses. Keep
                    // enclosing catch regions active so an outer catch can still
                    // observe an exception thrown by this cleanup.
                    if (context.SiblingCatchRegion is { IsActive: true } catchRegion)
                    {
                        catchRegion.Pause(_builder.Position);
                        pausedCatchRegions.Add(catchRegion);
                    }

                    context.Emit();
                }
            }
            finally
            {
                for (int i = removed.Count - 1; i >= 0; i--)
                {
                    var context = removed[i];
                    _cleanupStack.Add(context);
                    context.Resume(_builder.Position);
                }

                for (int i = pausedCatchRegions.Count - 1; i >= 0; i--)
                    pausedCatchRegions[i].Resume(_builder.Position);
            }
        }

        private void CompileReturn(ReturnStatementSyntax statement)
        {
            if (_cleanupStack.Count == 0)
            {
                if (statement.Expression != null)
                {
                    CompileExpression(statement.Expression);
                    _builder.Emit(VMOpcode.RET);
                    Pop();
                }
                else
                {
                    _builder.Emit(VMOpcode.RET_VOID);
                }
                return;
            }

            if (statement.Expression != null)
            {
                // C# evaluates and captures a return value before running finally blocks.
                CompileExpression(statement.Expression);
                int resultSlot = AllocSynthLocal();
                _builder.EmitByte(VMOpcode.STLOC, CheckedByte(resultSlot, "local"));
                Pop();

                EmitCleanupsToDepth(0);

                _builder.EmitByte(VMOpcode.LDLOC, CheckedByte(resultSlot, "local"));
                Push();
                _builder.Emit(VMOpcode.RET);
                Pop();
            }
            else
            {
                EmitCleanupsToDepth(0);
                _builder.Emit(VMOpcode.RET_VOID);
            }
        }

        private void CompileStatement(StatementSyntax stmt)
        {
            switch (stmt)
            {
                case BlockSyntax block:
                    CompileBlock(block);
                    break;

                case ExpressionStatementSyntax exprStmt:
                    CompileExpression(exprStmt.Expression);
                    // If expression left a value, pop it
                    if (ExpressionLeavesValue(exprStmt.Expression))
                    {
                        _builder.Emit(VMOpcode.POP);
                        Pop();
                    }
                    break;

                case UsingStatementSyntax usingStatement:
                    CompileUsing(usingStatement);
                    break;

                case LocalDeclarationStatementSyntax localDecl:
                    if (localDecl.UsingKeyword != default) throw new NotSupportedException("Using declaration requires a lexical statement scope.");
                    CompileLocalDeclaration(localDecl);
                    break;

                case ReturnStatementSyntax ret:
                    CompileReturn(ret);
                    break;

                case IfStatementSyntax ifStmt:
                    CompileIf(ifStmt);
                    break;

                case WhileStatementSyntax whileStmt:
                    CompileWhile(whileStmt);
                    break;

                case DoStatementSyntax doStmt:
                    CompileDo(doStmt);
                    break;

                case ForStatementSyntax forStmt:
                    CompileFor(forStmt);
                    break;

                case ForEachStatementSyntax forEachStmt:
                    CompileForEach(forEachStmt);
                    break;

                case SwitchStatementSyntax switchStmt:
                    CompileSwitch(switchStmt);
                    break;

                case BreakStatementSyntax:
                    var breakCtx = _breakStack.Peek();
                    EmitCleanupsToDepth(breakCtx.BreakCleanupDepth);
                    _builder.EmitBranch(VMOpcode.BR, breakCtx.BreakLabel);
                    break;

                case ContinueStatementSyntax:
                    var loopCtx = _breakStack.OfType<LoopContext>().First();
                    EmitCleanupsToDepth(loopCtx.ContinueCleanupDepth);
                    _builder.EmitBranch(VMOpcode.BR, loopCtx.ContinueLabel);
                    break;

                case ThrowStatementSyntax throwStmt:
                    if (throwStmt.Expression != null)
                    {
                        CompileExpression(throwStmt.Expression);
                        _builder.Emit(VMOpcode.THROW);
                        Pop();
                    }
                    else
                    {
                        throw new NotSupportedException("VM rethrow requires preserved exception dispatch state.");
                    }
                    break;

                case TryStatementSyntax tryStmt:
                    CompileTry(tryStmt);
                    break;

                case EmptyStatementSyntax:
                    break;

                default:
                    throw new NotSupportedException(
                        $"VM does not support statement kind {stmt.Kind()}.");
            }
        }

        private void CompileLocalDeclaration(LocalDeclarationStatementSyntax localDecl)
        {
            foreach (var declarator in localDecl.Declaration.Variables)
            {
                var symbol = _model.GetDeclaredSymbol(declarator);
                if (symbol is not ILocalSymbol local)
                    continue;

                if (!_localSlots.TryGetValue(local, out int slot))
                {
                    slot = AllocSynthLocal();
                    _localSlots[local] = slot;
                }

                if (declarator.Initializer != null)
                {
                    CompileExpression(declarator.Initializer.Value);
                    _builder.EmitByte(VMOpcode.STLOC, (byte)slot);
                    Pop();
                }
            }
        }

        private void CompileIf(IfStatementSyntax ifStmt)
        {
            CompileExpression(ifStmt.Condition);
            Pop();

            if (ifStmt.Else != null)
            {
                int elseLabel = _builder.AllocLabel();
                int endLabel = _builder.AllocLabel();

                _builder.EmitBranch(VMOpcode.BRFALSE, elseLabel);
                CompileStatement(ifStmt.Statement);
                _builder.EmitBranch(VMOpcode.BR, endLabel);
                _builder.MarkLabel(elseLabel);
                CompileStatement(ifStmt.Else.Statement);
                _builder.MarkLabel(endLabel);
            }
            else
            {
                int endLabel = _builder.AllocLabel();
                _builder.EmitBranch(VMOpcode.BRFALSE, endLabel);
                CompileStatement(ifStmt.Statement);
                _builder.MarkLabel(endLabel);
            }
        }

        private void CompileWhile(WhileStatementSyntax whileStmt)
        {
            int continueLabel = _builder.AllocLabel();
            int breakLabel = _builder.AllocLabel();

            _breakStack.Push(new LoopContext
            {
                BreakLabel = breakLabel,
                ContinueLabel = continueLabel,
                BreakCleanupDepth = _cleanupStack.Count,
                ContinueCleanupDepth = _cleanupStack.Count,
            });

            _builder.MarkLabel(continueLabel);
            CompileExpression(whileStmt.Condition);
            Pop();
            _builder.EmitBranch(VMOpcode.BRFALSE, breakLabel);
            CompileStatement(whileStmt.Statement);
            _builder.EmitBranch(VMOpcode.BR, continueLabel);
            _builder.MarkLabel(breakLabel);

            _breakStack.Pop();
        }

        private void CompileDo(DoStatementSyntax doStmt)
        {
            int bodyLabel = _builder.AllocLabel();
            int continueLabel = _builder.AllocLabel();
            int breakLabel = _builder.AllocLabel();

            _breakStack.Push(new LoopContext
            {
                BreakLabel = breakLabel,
                ContinueLabel = continueLabel,
                BreakCleanupDepth = _cleanupStack.Count,
                ContinueCleanupDepth = _cleanupStack.Count,
            });

            _builder.MarkLabel(bodyLabel);
            CompileStatement(doStmt.Statement);
            _builder.MarkLabel(continueLabel);
            CompileExpression(doStmt.Condition);
            Pop();
            _builder.EmitBranch(VMOpcode.BRTRUE, bodyLabel);
            _builder.MarkLabel(breakLabel);

            _breakStack.Pop();
        }

        private void CompileFor(ForStatementSyntax forStmt)
        {
            // Init
            if (forStmt.Declaration != null)
            {
                foreach (var declarator in forStmt.Declaration.Variables)
                {
                    var symbol = _model.GetDeclaredSymbol(declarator);
                    if (symbol is ILocalSymbol local)
                    {
                        if (!_localSlots.TryGetValue(local, out int slot))
                        {
                            slot = AllocSynthLocal();
                            _localSlots[local] = slot;
                        }
                        if (declarator.Initializer != null)
                        {
                            CompileExpression(declarator.Initializer.Value);
                            _builder.EmitByte(VMOpcode.STLOC, (byte)slot);
                            Pop();
                        }
                    }
                }
            }
            foreach (var init in forStmt.Initializers)
            {
                CompileExpression(init);
                if (ExpressionLeavesValue(init))
                {
                    _builder.Emit(VMOpcode.POP);
                    Pop();
                }
            }

            int condLabel = _builder.AllocLabel();
            int breakLabel = _builder.AllocLabel();
            int continueLabel = _builder.AllocLabel();

            _breakStack.Push(new LoopContext
            {
                BreakLabel = breakLabel,
                ContinueLabel = continueLabel,
                BreakCleanupDepth = _cleanupStack.Count,
                ContinueCleanupDepth = _cleanupStack.Count,
            });

            _builder.MarkLabel(condLabel);
            if (forStmt.Condition != null)
            {
                CompileExpression(forStmt.Condition);
                Pop();
                _builder.EmitBranch(VMOpcode.BRFALSE, breakLabel);
            }

            CompileStatement(forStmt.Statement);

            _builder.MarkLabel(continueLabel);
            foreach (var inc in forStmt.Incrementors)
            {
                CompileExpression(inc);
                if (ExpressionLeavesValue(inc))
                {
                    _builder.Emit(VMOpcode.POP);
                    Pop();
                }
            }

            _builder.EmitBranch(VMOpcode.BR, condLabel);
            _builder.MarkLabel(breakLabel);

            _breakStack.Pop();
        }

        private void CompileForEach(ForEachStatementSyntax forEachStmt)
        {
            // Desugar: var enumerator = collection.GetEnumerator();
            //          try { while (enumerator.MoveNext()) { var item = enumerator.Current; body; } }
            //          finally { (enumerator as IDisposable)?.Dispose(); }

            if (!VMForEachSupport.TryCreate(forEachStmt, _model, out var plan)
                || plan == null)
            {
                throw new NotSupportedException(
                    "VM could not safely lower the foreach enumeration pattern.");
            }
            var collectionInfo = plan.Info;
            var getEnumeratorMethod = plan.GetEnumeratorMethod;
            var moveNextMethod = collectionInfo.MoveNextMethod!;
            var currentProperty = collectionInfo.CurrentProperty!;

            // Compile collection expression and call GetEnumerator
            CompileExpression(forEachStmt.Expression);

            var getEnumIdx = getEnumeratorMethod.IsExtensionMethod
                && getEnumeratorMethod.ReducedFrom != null
                    ? _callTable.AddExtensionMethod(
                        getEnumeratorMethod,
                        plan.CollectionType)
                    : getEnumeratorMethod.IsStatic
                        ? _callTable.AddStaticMethod(getEnumeratorMethod)
                        : _callTable.AddInstanceMethod(getEnumeratorMethod);
            _builder.EmitCall(VMOpcode.CALL, getEnumIdx, 1);
            // stack: [enumerator]

            int enumSlot = AllocSynthLocal();
            _builder.EmitByte(VMOpcode.STLOC, (byte)enumSlot);
            Pop();

            var enumeratorType = plan.EnumeratorType;
            bool needsDispose = collectionInfo.DisposeMethod != null;
            int enclosingCleanupDepth = _cleanupStack.Count;
            CleanupContext? cleanup = needsDispose
                ? BeginCleanup(() => EmitEnumeratorDispose(enumSlot, enumeratorType))
                : null;

            int loopLabel = _builder.AllocLabel();
            int breakLabel = _builder.AllocLabel();
            int normalExitLabel = needsDispose ? _builder.AllocLabel() : breakLabel;
            int continueLabel = _builder.AllocLabel();

            _breakStack.Push(new LoopContext
            {
                BreakLabel = breakLabel,
                ContinueLabel = continueLabel,
                // A foreach break exits its implicit disposal region; continue does not.
                BreakCleanupDepth = enclosingCleanupDepth,
                ContinueCleanupDepth = _cleanupStack.Count,
            });

            _builder.MarkLabel(loopLabel);
            _builder.MarkLabel(continueLabel);

            // MoveNext
            _builder.EmitByte(VMOpcode.LDLOC, (byte)enumSlot);
            Push();
            var moveNextIdx = plan.UsesBoxedInterfaceDispatch
                ? _callTable.AddBoxedEnumeratorMoveNext(enumeratorType)
                : moveNextMethod.IsStatic
                    ? _callTable.AddStaticMethod(moveNextMethod)
                    : _callTable.AddInstanceMethod(moveNextMethod);
            _builder.EmitCall(VMOpcode.CALL, moveNextIdx, 1);
            // stack: [bool]
            _builder.EmitBranch(VMOpcode.BRFALSE, normalExitLabel);
            Pop();

            // Current
            _builder.EmitByte(VMOpcode.LDLOC, (byte)enumSlot);
            Push();
            var currentIdx = plan.UsesBoxedInterfaceDispatch
                ? _callTable.AddBoxedEnumeratorCurrent(
                    enumeratorType,
                    plan.BoxedCurrentType!)
                : _callTable.AddPropertyGet(currentProperty);
            _builder.EmitCall(VMOpcode.CALL, currentIdx, 1);
            // stack: [currentValue]

            // Store into iteration variable
            var iterLocal = plan.IterationLocal;
            if (!_localSlots.TryGetValue(iterLocal, out int iterSlot))
            {
                iterSlot = AllocSynthLocal();
                _localSlots[iterLocal] = iterSlot;
            }
            _builder.EmitByte(VMOpcode.STLOC, (byte)iterSlot);
            Pop();

            CompileStatement(forEachStmt.Statement);
            _builder.EmitBranch(VMOpcode.BR, loopLabel);
            _breakStack.Pop();

            if (cleanup != null)
            {
                EndCleanup(cleanup);
                _builder.MarkLabel(normalExitLabel);
                EmitCleanupEpilogue(cleanup, breakLabel);
            }

            _builder.MarkLabel(breakLabel);
        }

        private void EmitEnumeratorDispose(int enumeratorSlot, ITypeSymbol enumeratorType)
        {
            _builder.EmitByte(VMOpcode.LDLOC, CheckedByte(enumeratorSlot, "local"));
            Push();
            var disposeIndex = _callTable.AddEnumeratorDispose(enumeratorType);
            _builder.EmitCall(VMOpcode.CALLVOID, disposeIndex, 1);
            Pop();
        }

        private void CompileSwitch(SwitchStatementSyntax switchStmt)
        {
            // Convert to if-else chain
            CompileExpression(switchStmt.Expression);
            int tempSlot = AllocSynthLocal();
            _builder.EmitByte(VMOpcode.STLOC, (byte)tempSlot);
            Pop();

            int breakLabel = _builder.AllocLabel();
            _breakStack.Push(new SwitchContext
            {
                BreakLabel = breakLabel,
                BreakCleanupDepth = _cleanupStack.Count,
            });

            var caseLabels = new List<(int label, SwitchSectionSyntax section)>();
            int defaultLabel = -1;
            SwitchSectionSyntax? defaultSection = null;

            foreach (var section in switchStmt.Sections)
            {
                int sectionLabel = _builder.AllocLabel();
                bool hasDefault = false;

                foreach (var label in section.Labels)
                {
                    if (label is CaseSwitchLabelSyntax caseLabel)
                    {
                        _builder.EmitByte(VMOpcode.LDLOC, (byte)tempSlot);
                        Push();
                        CompileExpression(caseLabel.Value);
                        _builder.Emit(VMOpcode.CEQ);
                        Pop(); // two values consumed, one produced
                        _builder.EmitBranch(VMOpcode.BRTRUE, sectionLabel);
                        Pop();
                    }
                    else if (label is DefaultSwitchLabelSyntax)
                    {
                        hasDefault = true;
                    }
                }

                if (hasDefault)
                {
                    defaultLabel = sectionLabel;
                    defaultSection = section;
                }

                caseLabels.Add((sectionLabel, section));
            }

            // Jump to default or break
            if (defaultLabel >= 0)
                _builder.EmitBranch(VMOpcode.BR, defaultLabel);
            else
                _builder.EmitBranch(VMOpcode.BR, breakLabel);

            // Emit section bodies
            foreach (var (label, section) in caseLabels)
            {
                _builder.MarkLabel(label);
                CompileStatements(section.Statements);
            }

            _builder.MarkLabel(breakLabel);
            _breakStack.Pop();
        }

        private void CompileTry(TryStatementSyntax tryStmt)
        {
            if (tryStmt.Finally == null)
            {
                CompileTryCatchCore(tryStmt.Block, tryStmt.Catches);
                return;
            }

            var cleanup = BeginCleanup(() => CompileBlock(tryStmt.Finally.Block));
            CompileTryCatchCore(tryStmt.Block, tryStmt.Catches, cleanup);
            EndCleanup(cleanup);

            int afterFinally = _builder.AllocLabel();
            EmitCleanupEpilogue(cleanup, afterFinally);
            _builder.MarkLabel(afterFinally);
        }

        private void CompileTryCatchCore(
            BlockSyntax tryBlock,
            SyntaxList<CatchClauseSyntax> catches,
            CleanupContext? associatedCleanup = null)
        {
            int afterHandlers = _builder.AllocLabel();

            ProtectedRegionContext? catchRegion = catches.Count > 0
                ? new ProtectedRegionContext()
                : null;
            if (associatedCleanup != null)
                associatedCleanup.SiblingCatchRegion = catchRegion;

            catchRegion?.Resume(_builder.Position);
            CompileBlock(tryBlock);
            catchRegion?.Pause(_builder.Position);
            _builder.EmitBranch(VMOpcode.BR, afterHandlers);

            foreach (var catchClause in catches)
            {
                int handlerStart = _builder.Position;
                int catchTypeIdx = -1;

                if (catchClause.Declaration != null)
                {
                    var typeInfo = _model.GetTypeInfo(catchClause.Declaration.Type);
                    if (typeInfo.Type != null)
                    {
                        catchTypeIdx = GetTypeIndex(typeInfo.Type);
                    }

                    // Store exception in local if named
                    if (catchClause.Declaration.Identifier != default)
                    {
                        var catchSymbol = _model.GetDeclaredSymbol(catchClause.Declaration);
                        if (catchSymbol is ILocalSymbol catchLocal)
                        {
                            if (!_localSlots.TryGetValue(catchLocal, out int slot))
                            {
                                slot = AllocSynthLocal();
                                _localSlots[catchLocal] = slot;
                            }
                            // The interpreter pushes the exception onto the stack
                            Push();
                            _builder.EmitByte(VMOpcode.STLOC, (byte)slot);
                            Pop();
                        }
                        else
                        {
                            // Pop the exception that was pushed
                            Push();
                            _builder.Emit(VMOpcode.POP);
                            Pop();
                        }
                    }
                    else
                    {
                        // No identifier, pop exception
                        Push();
                        _builder.Emit(VMOpcode.POP);
                        Pop();
                    }
                }
                else
                {
                    // Bare catch { } — catches all
                    Push();
                    _builder.Emit(VMOpcode.POP);
                    Pop();
                }

                CompileBlock(catchClause.Block);
                _builder.EmitBranch(VMOpcode.BR, afterHandlers);

                int handlerEnd = _builder.Position;

                foreach (var (start, end) in catchRegion!.ProtectedRanges)
                {
                    _exceptionTable.Add(start);
                    _exceptionTable.Add(end);
                    _exceptionTable.Add(handlerStart);
                    _exceptionTable.Add(handlerEnd);
                    _exceptionTable.Add(catchTypeIdx);
                }
            }

            _builder.MarkLabel(afterHandlers);
        }

        private void EmitCleanupEpilogue(CleanupContext cleanup, int continuationLabel)
        {
            // Normal completion runs the cleanup and skips the synthetic handler.
            cleanup.Emit();
            _builder.EmitBranch(VMOpcode.BR, continuationLabel);

            // Exceptional completion receives the pending exception on the VM stack,
            // runs the same cleanup, and propagates that exception object. Legacy
            // targets do not expose ExceptionDispatchInfo, so the generated throw site
            // becomes the top of the observable stack trace.
            int handlerStart = _builder.Position;
            int exceptionSlot = AllocSynthLocal();
            Push();
            _builder.EmitByte(VMOpcode.STLOC, CheckedByte(exceptionSlot, "local"));
            Pop();

            cleanup.Emit();

            _builder.EmitByte(VMOpcode.LDLOC, CheckedByte(exceptionSlot, "local"));
            Push();
            _builder.Emit(VMOpcode.THROW);
            Pop();
            int handlerEnd = _builder.Position;

            foreach (var (start, end) in cleanup.ProtectedRanges)
            {
                _exceptionTable.Add(start);
                _exceptionTable.Add(end);
                _exceptionTable.Add(handlerStart);
                _exceptionTable.Add(handlerEnd);
                _exceptionTable.Add(-1);
            }
        }

        #endregion

        #region Expression Compilation

        private void CompileExpression(ExpressionSyntax expr)
        {
            // nameof(...) is represented as invocation syntax but has no callable
            // method symbol. Preserve it as the compile-time string constant Roslyn
            // already computed before entering the normal expression lowering path.
            if (expr is InvocationExpressionSyntax)
            {
                var constant = _model.GetConstantValue(expr);
                if (constant.HasValue)
                {
                    var typeInfo = _model.GetTypeInfo(expr);
                    EmitConstantValue(
                        constant.Value,
                        typeInfo.ConvertedType ?? typeInfo.Type
                            ?? throw new NotSupportedException(
                                "VM could not determine the type of a compile-time constant."));
                    return;
                }
            }

            switch (expr)
            {
                case LiteralExpressionSyntax literal:
                    CompileLiteral(literal);
                    break;

                case IdentifierNameSyntax id:
                    CompileIdentifier(id);
                    break;

                case BinaryExpressionSyntax binary:
                    CompileBinary(binary);
                    break;

                case PrefixUnaryExpressionSyntax prefix:
                    CompilePrefixUnary(prefix);
                    break;

                case PostfixUnaryExpressionSyntax postfix:
                    CompilePostfixUnary(postfix);
                    break;

                case AssignmentExpressionSyntax assignment:
                    CompileAssignment(assignment);
                    break;

                case InvocationExpressionSyntax invocation:
                    CompileInvocation(invocation);
                    break;

                case MemberAccessExpressionSyntax memberAccess:
                    CompileMemberAccess(memberAccess);
                    break;

                case ObjectCreationExpressionSyntax objCreation:
                    CompileObjectCreation(objCreation);
                    break;

                case ArrayCreationExpressionSyntax arrCreation:
                    CompileArrayCreation(arrCreation);
                    break;

                case ImplicitArrayCreationExpressionSyntax implicitArr:
                    CompileImplicitArrayCreation(implicitArr);
                    break;

                case ElementAccessExpressionSyntax elementAccess:
                    CompileElementAccess(elementAccess);
                    break;

                case CastExpressionSyntax cast:
                    CompileCast(cast);
                    break;

                case ParenthesizedExpressionSyntax paren:
                    CompileExpression(paren.Expression);
                    break;

                case ConditionalExpressionSyntax ternary:
                    CompileTernary(ternary);
                    break;

                case SwitchExpressionSyntax switchExpression:
                    CompileSwitchExpression(switchExpression);
                    break;

                case ThisExpressionSyntax:
                    _builder.EmitByte(VMOpcode.LDARG, 0);
                    Push();
                    break;

                case TypeOfExpressionSyntax typeOfExpr:
                    CompileTypeOf(typeOfExpr);
                    break;

                case DefaultExpressionSyntax defaultExpr:
                    CompileDefault(defaultExpr);
                    break;

                case IsPatternExpressionSyntax isPattern:
                    CompileIsPattern(isPattern);
                    break;

                case InterpolatedStringExpressionSyntax interpolated:
                    CompileInterpolatedString(interpolated);
                    break;

                case ConditionalAccessExpressionSyntax condAccess:
                    CompileConditionalAccess(condAccess);
                    break;

                case InitializerExpressionSyntax initializer:
                    CompileInitializer(initializer);
                    break;

                case ImplicitObjectCreationExpressionSyntax implicitNew:
                    CompileImplicitObjectCreation(implicitNew);
                    break;

                default:
                    throw new NotSupportedException(
                        $"VM does not support expression kind {expr.Kind()}.");
            }

            ApplyImplicitNumericConversion(expr);
        }

        private void ApplyImplicitNumericConversion(ExpressionSyntax expression)
        {
            if (!ExpressionLeavesValue(expression))
                return;

            // Roslyn reports a parenthesized expression's conversion on both the
            // parentheses and the expression inside them. The inner expression
            // has just applied it.
            if (expression is ParenthesizedExpressionSyntax)
                return;

            var typeInfo = _model.GetTypeInfo(expression);
            var sourceType = typeInfo.Type;
            var targetType = typeInfo.ConvertedType;
            if (sourceType == null
                || targetType == null
                || SymbolEqualityComparer.Default.Equals(sourceType, targetType))
            {
                return;
            }

            // A target-typed switch or conditional expression still reports its
            // natural type here, but each arm has already been converted to the
            // target on its own. Converting the merged value again would unbox it
            // as the natural type, which it no longer is.
            if (expression is SwitchExpressionSyntax or ConditionalExpressionSyntax)
            {
                var conversion = _model.GetConversion(expression);
                if (conversion.IsSwitchExpression || conversion.IsConditionalExpression)
                    return;
            }

            var implicitConversion = _model.GetConversion(expression);
            if (implicitConversion.IsUserDefined)
            {
                EmitUserDefinedConversion(implicitConversion.MethodSymbol, sourceType, targetType);
                return;
            }

            if (VMNumericSupport.IsSupported(sourceType) && VMNumericSupport.IsSupported(targetType))
            {
                var conversion = _callTable.AddNumericConversion(sourceType, targetType);
                _builder.EmitCall(VMOpcode.CALL, conversion, 1);
                return;
            }

            // `long? v = 1;` A boxed int does not unbox as long?, so the value has to
            // become the underlying type first; a boxed long does. A lifted conversion
            // between two nullable types would have to keep null, which the numeric
            // thunk does not, so it is refused rather than emitted unconverted.
            if (targetType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableTarget
                && !SymbolEqualityComparer.Default.Equals(sourceType, nullableTarget.TypeArguments[0]))
            {
                var underlying = nullableTarget.TypeArguments[0];
                if (VMNumericSupport.IsSupported(sourceType) && VMNumericSupport.IsSupported(underlying))
                {
                    var conversion = _callTable.AddNumericConversion(sourceType, underlying);
                    _builder.EmitCall(VMOpcode.CALL, conversion, 1);
                    return;
                }

                throw new NotSupportedException(
                    $"Implicit conversion from {sourceType.ToDisplayString()} to {targetType.ToDisplayString()} is unsupported.");
            }

            switch (targetType.SpecialType)
            {
                case SpecialType.System_Int64:
                    _builder.Emit(VMOpcode.CONV_I8);
                    break;
                case SpecialType.System_Single:
                    _builder.Emit(VMOpcode.CONV_R4);
                    break;
                case SpecialType.System_Double:
                    _builder.Emit(VMOpcode.CONV_R8);
                    break;
            }
        }

        /// <summary>
        /// Runs a user-defined conversion operator on the value on top of the
        /// stack. Without it the value would reach its consumer still as the
        /// source type. Only the operator call itself is emitted, so the standard
        /// conversions C# may place before and after it have to be ones that do
        /// not change the boxed value.
        /// </summary>
        private void EmitUserDefinedConversion(
            IMethodSymbol? conversionOperator,
            ITypeSymbol sourceType,
            ITypeSymbol targetType)
        {
            if (conversionOperator is not { Parameters.Length: 1 }
                || !KeepsBoxedValue(sourceType, conversionOperator.Parameters[0].Type)
                || !KeepsBoxedValue(conversionOperator.ReturnType, targetType))
            {
                throw new NotSupportedException(
                    $"VM does not support the user-defined conversion from '{sourceType}' to '{targetType}'.");
            }

            var index = _callTable.AddUserDefinedConversion(conversionOperator);
            _builder.EmitCall(VMOpcode.CALL, index, 1);
        }

        private bool KeepsBoxedValue(ITypeSymbol from, ITypeSymbol to)
        {
            var conversion = _model.Compilation.ClassifyConversion(from, to);
            return conversion.IsIdentity
                || (conversion.IsImplicit && (conversion.IsReference || conversion.IsBoxing));
        }

        private void CompileLiteral(LiteralExpressionSyntax literal)
        {
            var literalType = _model.GetTypeInfo(literal).Type;
            if (VMNumericSupport.NeedsExactBox(literalType))
            {
                var constant = _model.GetConstantValue(literal);
                if (!constant.HasValue || constant.Value == null) throw new NotSupportedException("Missing numeric literal value.");
                var index = _callTable.AddNumericConstant(literalType!, constant.Value);
                _builder.EmitCall(VMOpcode.CALL, index, 0);
                Push();
                return;
            }
            switch (literal.Kind())
            {
                case SyntaxKind.NumericLiteralExpression:
                    var constVal = _model.GetConstantValue(literal);
                    if (constVal.HasValue)
                    {
                        switch (constVal.Value)
                        {
                            case int i:
                                _builder.EmitI4(VMOpcode.LDC_I4, i);
                                break;
                            case long l:
                                _builder.EmitI8(VMOpcode.LDC_I8, l);
                                break;
                            case double d:
                                _builder.EmitR8(VMOpcode.LDC_R8, d);
                                break;
                            case float f:
                                _builder.EmitR4(VMOpcode.LDC_R4, f);
                                break;
                            case uint u:
                                _builder.EmitI4(VMOpcode.LDC_I4, (int)u);
                                break;
                            case byte b:
                                _builder.EmitI4(VMOpcode.LDC_I4, b);
                                break;
                            case sbyte sb:
                                _builder.EmitI4(VMOpcode.LDC_I4, sb);
                                break;
                            case short s:
                                _builder.EmitI4(VMOpcode.LDC_I4, s);
                                break;
                            case ushort us:
                                _builder.EmitI4(VMOpcode.LDC_I4, us);
                                break;
                            case ulong ul:
                                _builder.EmitI8(VMOpcode.LDC_I8, (long)ul);
                                break;
                            default:
                                throw new NotSupportedException($"Unsupported VM numeric literal: {constVal.Value?.GetType().Name}.");
                        }
                    }
                    else
                    {
                        throw new NotSupportedException("VM numeric literal has no constant value.");
                    }
                    Push();
                    break;

                case SyntaxKind.StringLiteralExpression:
                    var str = literal.Token.ValueText;
                    var idx = GetStringIndex(str);
                    _builder.EmitU16(VMOpcode.LDC_STR, idx);
                    Push();
                    break;

                case SyntaxKind.CharacterLiteralExpression:
                    _builder.EmitI4(VMOpcode.LDC_I4, (int)(char)literal.Token.Value!);
                    Push();
                    break;

                case SyntaxKind.TrueLiteralExpression:
                    _builder.Emit(VMOpcode.LDC_TRUE);
                    Push();
                    break;

                case SyntaxKind.FalseLiteralExpression:
                    _builder.Emit(VMOpcode.LDC_FALSE);
                    Push();
                    break;

                case SyntaxKind.NullLiteralExpression:
                    _builder.Emit(VMOpcode.LDC_NULL);
                    Push();
                    break;

                case SyntaxKind.DefaultLiteralExpression:
                    var defaultTypeInfo = _model.GetTypeInfo(literal);
                    EmitDefaultValue(defaultTypeInfo.ConvertedType ?? defaultTypeInfo.Type);
                    break;

                default:
                    throw new NotSupportedException("Unsupported VM literal or constant representation.");
            }
        }

        private void CompileIdentifier(IdentifierNameSyntax id)
        {
            var symbol = _model.GetSymbolInfo(id).Symbol;
            if (symbol == null)
            {
                throw new NotSupportedException(
                    $"VM could not resolve identifier '{id.Identifier.ValueText}'.");
            }

            switch (symbol)
            {
                case ILocalSymbol local:
                    if (_localSlots.TryGetValue(local, out int slot))
                    {
                        _builder.EmitByte(VMOpcode.LDLOC, (byte)slot);
                        Push();
                    }
                    else
                    {
                        _builder.Emit(VMOpcode.LDC_NULL);
                        Push();
                    }
                    break;

                case IParameterSymbol param:
                    int argIdx = param.Ordinal + _paramOffset;
                    _builder.EmitByte(VMOpcode.LDARG, (byte)argIdx);
                    Push();
                    break;

                case IFieldSymbol field:
                    if (field.IsConst)
                    {
                        EmitConstantValue(field.ConstantValue, field.Type);
                    }
                    else
                    {
                        if (!field.IsStatic)
                        {
                            _builder.EmitByte(VMOpcode.LDARG, 0); // this
                            Push();
                        }
                        var fIdx = _callTable.AddFieldGet(field);
                        _builder.EmitCall(VMOpcode.CALL, fIdx, (byte)(field.IsStatic ? 0 : 1));
                        if (field.IsStatic) Push();
                    }
                    break;

                case IPropertySymbol prop:
                    if (!prop.IsStatic)
                    {
                        _builder.EmitByte(VMOpcode.LDARG, 0); // this
                        Push();
                    }
                    var pIdx = _callTable.AddPropertyGet(prop);
                    _builder.EmitCall(VMOpcode.CALL, pIdx, (byte)(prop.IsStatic ? 0 : 1));
                    if (prop.IsStatic) Push();
                    break;

                case IMethodSymbol:
                    throw new NotSupportedException(
                        "VM does not support method-group values.");

                default:
                    throw new NotSupportedException(
                        $"VM does not support identifier symbol kind {symbol.Kind}.");
            }
        }

        private void EmitConstantValue(object? value, ITypeSymbol type)
        {
            if (value != null && VMNumericSupport.NeedsExactBox(type))
            {
                var index = _callTable.AddNumericConstant(type, value);
                _builder.EmitCall(VMOpcode.CALL, index, 0);
                Push();
                return;
            }
            if (value != null && type.TypeKind == TypeKind.Enum)
            {
                var enumIndex = _callTable.AddEnumConstant(type, value);
                _builder.EmitCall(VMOpcode.CALL, enumIndex, 0);
                Push();
                return;
            }

            switch (value)
            {
                case null:
                    _builder.Emit(VMOpcode.LDC_NULL);
                    Push();
                    break;
                case int i:
                    _builder.EmitI4(VMOpcode.LDC_I4, i);
                    Push();
                    break;
                case long l:
                    _builder.EmitI8(VMOpcode.LDC_I8, l);
                    Push();
                    break;
                case double d:
                    _builder.EmitR8(VMOpcode.LDC_R8, d);
                    Push();
                    break;
                case float f:
                    _builder.EmitR4(VMOpcode.LDC_R4, f);
                    Push();
                    break;
                case bool b:
                    _builder.Emit(b ? VMOpcode.LDC_TRUE : VMOpcode.LDC_FALSE);
                    Push();
                    break;
                case string s:
                    var idx = GetStringIndex(s);
                    _builder.EmitU16(VMOpcode.LDC_STR, idx);
                    Push();
                    break;
                case char c:
                    _builder.EmitI4(VMOpcode.LDC_I4, (int)c);
                    Push();
                    break;
                case byte b:
                    _builder.EmitI4(VMOpcode.LDC_I4, b);
                    Push();
                    break;
                case sbyte sb:
                    _builder.EmitI4(VMOpcode.LDC_I4, sb);
                    Push();
                    break;
                case short s:
                    _builder.EmitI4(VMOpcode.LDC_I4, s);
                    Push();
                    break;
                case ushort us:
                    _builder.EmitI4(VMOpcode.LDC_I4, us);
                    Push();
                    break;
                case uint u:
                    _builder.EmitI4(VMOpcode.LDC_I4, (int)u);
                    Push();
                    break;
                case ulong ul:
                    _builder.EmitI8(VMOpcode.LDC_I8, (long)ul);
                    Push();
                    break;
                default:
                    throw new NotSupportedException("Unsupported VM literal or constant representation.");
            }
        }

        private void CompileBinary(BinaryExpressionSyntax binary)
        {
            // Short-circuit operators
            if (binary.IsKind(SyntaxKind.LogicalAndExpression))
            {
                CompileExpression(binary.Left);
                _builder.Emit(VMOpcode.DUP);
                Push();
                int endLabel = _builder.AllocLabel();
                _builder.EmitBranch(VMOpcode.BRFALSE, endLabel);
                Pop();
                _builder.Emit(VMOpcode.POP);
                Pop();
                CompileExpression(binary.Right);
                _builder.MarkLabel(endLabel);
                return;
            }

            if (binary.IsKind(SyntaxKind.LogicalOrExpression))
            {
                CompileExpression(binary.Left);
                _builder.Emit(VMOpcode.DUP);
                Push();
                int endLabel = _builder.AllocLabel();
                _builder.EmitBranch(VMOpcode.BRTRUE, endLabel);
                Pop();
                _builder.Emit(VMOpcode.POP);
                Pop();
                CompileExpression(binary.Right);
                _builder.MarkLabel(endLabel);
                return;
            }

            if (binary.IsKind(SyntaxKind.CoalesceExpression))
            {
                CompileExpression(binary.Left);
                _builder.Emit(VMOpcode.DUP);
                Push();
                int endLabel = _builder.AllocLabel();
                _builder.EmitBranch(VMOpcode.BRTRUE, endLabel);
                Pop();
                _builder.Emit(VMOpcode.POP);
                Pop();
                CompileExpression(binary.Right);
                _builder.MarkLabel(endLabel);
                return;
            }

            // Check for operator overloads
            var symbolInfo = _model.GetSymbolInfo(binary);
            if (symbolInfo.Symbol is IMethodSymbol opMethod &&
                opMethod.MethodKind == MethodKind.UserDefinedOperator)
            {
                CompileExpression(binary.Left);
                CompileExpression(binary.Right);
                var idx = _callTable.AddBinaryOperator(opMethod);
                _builder.EmitCall(VMOpcode.CALL, idx, 2);
                Pop(); // 2 consumed, 1 produced
                return;
            }

            // String concatenation
            if (binary.IsKind(SyntaxKind.AddExpression))
            {
                var typeInfo = _model.GetTypeInfo(binary);
                if (typeInfo.Type?.SpecialType == SpecialType.System_String)
                {
                    CompileStringConcat(binary);
                    return;
                }
            }

            // 'as' cast: expr as Type (safe cast, returns null on failure)
            if (binary.IsKind(SyntaxKind.AsExpression))
            {
                CompileExpression(binary.Left);
                var asTypeInfo = _model.GetTypeInfo(binary.Right);
                if (asTypeInfo.Type != null)
                {
                    var asCastIdx = _callTable.AddAsCast(asTypeInfo.Type);
                    _builder.EmitCall(VMOpcode.CALL, asCastIdx, 1);
                }
                return;
            }

            // 'is' type check (non-pattern binary form): expr is Type
            if (binary.IsKind(SyntaxKind.IsExpression))
            {
                CompileExpression(binary.Left);
                var isTypeInfo = _model.GetTypeInfo(binary.Right);
                if (isTypeInfo.Type != null)
                {
                    var isIdx = _callTable.AddIsCheck(isTypeInfo.Type);
                    _builder.EmitCall(VMOpcode.CALL, isIdx, 1);
                }
                return;
            }

            if (_model.GetOperation(binary) is IBinaryOperation numeric
                && !numeric.IsLifted && numeric.OperatorMethod == null
                && VMNumericSupport.IsSupported(numeric.LeftOperand.Type)
                && VMNumericSupport.IsSupported(numeric.RightOperand.Type)
                && (VMNumericSupport.NeedsExactBox(numeric.LeftOperand.Type)
                    || VMNumericSupport.NeedsExactBox(numeric.RightOperand.Type) || numeric.IsChecked))
            {
                CompileExpression(binary.Left);
                CompileExpression(binary.Right);
                var index = _callTable.AddNumericOperation(numeric.LeftOperand.Type!, numeric.RightOperand.Type!,
                    binary.OperatorToken.Text, numeric.IsChecked);
                _builder.EmitCall(VMOpcode.CALL, index, 2);
                Pop();
                return;
            }

            // Normal binary ops
            CompileExpression(binary.Left);
            CompileExpression(binary.Right);
            Pop(); // two consumed, one produced

            switch (binary.Kind())
            {
                case SyntaxKind.AddExpression: _builder.Emit(VMOpcode.ADD); break;
                case SyntaxKind.SubtractExpression: _builder.Emit(VMOpcode.SUB); break;
                case SyntaxKind.MultiplyExpression: _builder.Emit(VMOpcode.MUL); break;
                case SyntaxKind.DivideExpression: _builder.Emit(VMOpcode.DIV); break;
                case SyntaxKind.ModuloExpression: _builder.Emit(VMOpcode.MOD); break;
                case SyntaxKind.BitwiseAndExpression: _builder.Emit(VMOpcode.AND); break;
                case SyntaxKind.BitwiseOrExpression: _builder.Emit(VMOpcode.OR); break;
                case SyntaxKind.ExclusiveOrExpression: _builder.Emit(VMOpcode.XOR); break;
                case SyntaxKind.LeftShiftExpression: _builder.Emit(VMOpcode.SHL); break;
                case SyntaxKind.RightShiftExpression: _builder.Emit(VMOpcode.SHR); break;
                case SyntaxKind.EqualsExpression:
                    _builder.Emit(UsesBuiltInReferenceEquality(binary) ? VMOpcode.CEQ_REF : VMOpcode.CEQ);
                    break;
                case SyntaxKind.NotEqualsExpression:
                    _builder.Emit(UsesBuiltInReferenceEquality(binary) ? VMOpcode.CNE_REF : VMOpcode.CNE);
                    break;
                case SyntaxKind.GreaterThanExpression: _builder.Emit(VMOpcode.CGT); break;
                case SyntaxKind.GreaterThanOrEqualExpression: _builder.Emit(VMOpcode.CGE); break;
                case SyntaxKind.LessThanExpression: _builder.Emit(VMOpcode.CLT); break;
                case SyntaxKind.LessThanOrEqualExpression: _builder.Emit(VMOpcode.CLE); break;
                default:
                    throw new NotSupportedException(
                        $"VM does not support binary expression kind {binary.Kind()}.");
            }
        }

        private bool UsesBuiltInReferenceEquality(BinaryExpressionSyntax binary)
        {
            // User-defined operators are emitted through the call table above. String
            // and delegate equality also have value semantics, which object.Equals
            // preserves. All other built-in reference equality must use identity;
            // calling object.Equals would incorrectly dispatch virtual Equals methods.
            if (_model.GetSymbolInfo(binary).Symbol is IMethodSymbol
                {
                    MethodKind: MethodKind.UserDefinedOperator
                })
            {
                return false;
            }

            var leftType = _model.GetTypeInfo(binary.Left).ConvertedType;
            var rightType = _model.GetTypeInfo(binary.Right).ConvertedType;
            if (leftType?.IsReferenceType != true || rightType?.IsReferenceType != true)
                return false;

            if (leftType.SpecialType == SpecialType.System_String
                && rightType.SpecialType == SpecialType.System_String)
            {
                return false;
            }

            return leftType.TypeKind != TypeKind.Delegate
                && rightType.TypeKind != TypeKind.Delegate;
        }

        private void CompileStringConcat(BinaryExpressionSyntax binary)
        {
            // Flatten nested string concats into a single Concat call
            var parts = new List<ExpressionSyntax>();
            FlattenStringConcat(binary, parts);

            bool allStrings = parts.All(p =>
            {
                var ti = _model.GetTypeInfo(p);
                return ti.Type?.SpecialType == SpecialType.System_String;
            });

            foreach (var part in parts)
                CompileExpression(part);

            ushort idx;
            if (allStrings)
                idx = _callTable.AddStringConcat(parts.Count);
            else
                idx = _callTable.AddObjectStringConcat(parts.Count);

            _builder.EmitCall(VMOpcode.CALL, idx, (byte)parts.Count);
            Pop(parts.Count - 1); // N consumed, 1 produced
        }

        private void FlattenStringConcat(ExpressionSyntax expr, List<ExpressionSyntax> parts)
        {
            if (expr is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.AddExpression))
            {
                var typeInfo = _model.GetTypeInfo(binary);
                if (typeInfo.Type?.SpecialType == SpecialType.System_String)
                {
                    FlattenStringConcat(binary.Left, parts);
                    FlattenStringConcat(binary.Right, parts);
                    return;
                }
            }
            parts.Add(expr);
        }

        private void CompilePrefixUnary(PrefixUnaryExpressionSyntax prefix)
        {
            // Check for operator overloads
            var symbolInfo = _model.GetSymbolInfo(prefix);
            if (symbolInfo.Symbol is IMethodSymbol opMethod &&
                opMethod.MethodKind == MethodKind.UserDefinedOperator)
            {
                if (prefix.IsKind(SyntaxKind.PreIncrementExpression)
                    || prefix.IsKind(SyntaxKind.PreDecrementExpression))
                {
                    CompileIncrementDecrement(
                        prefix.Operand,
                        prefix.IsKind(SyntaxKind.PreIncrementExpression)
                            ? VMOpcode.ADD
                            : VMOpcode.SUB,
                        isPrefix: true,
                        opMethod);
                    return;
                }

                CompileExpression(prefix.Operand);
                var idx = _callTable.AddUnaryOperator(opMethod);
                _builder.EmitCall(VMOpcode.CALL, idx, 1);
                return;
            }

            if (_model.GetOperation(prefix) is IUnaryOperation numeric && !numeric.IsLifted
                && numeric.OperatorMethod == null && VMNumericSupport.IsSupported(numeric.Operand.Type))
            {
                CompileExpression(prefix.Operand);
                var index = _callTable.AddNumericOperation(numeric.Operand.Type!, null, prefix.OperatorToken.Text, numeric.IsChecked);
                _builder.EmitCall(VMOpcode.CALL, index, 1);
                return;
            }
            switch (prefix.Kind())
            {
                case SyntaxKind.UnaryMinusExpression:
                    CompileExpression(prefix.Operand);
                    _builder.Emit(VMOpcode.NEG);
                    break;

                case SyntaxKind.BitwiseNotExpression:
                    CompileExpression(prefix.Operand);
                    _builder.Emit(VMOpcode.NOT);
                    break;

                case SyntaxKind.LogicalNotExpression:
                    CompileExpression(prefix.Operand);
                    _builder.Emit(VMOpcode.NOT);
                    break;

                case SyntaxKind.PreIncrementExpression:
                    CompileIncrementDecrement(prefix.Operand, VMOpcode.ADD, isPrefix: true);
                    break;

                case SyntaxKind.PreDecrementExpression:
                    CompileIncrementDecrement(prefix.Operand, VMOpcode.SUB, isPrefix: true);
                    break;

                case SyntaxKind.UnaryPlusExpression:
                    CompileExpression(prefix.Operand);
                    break;

                default:
                    CompileExpression(prefix.Operand);
                    break;
            }
        }

        private void CompilePostfixUnary(PostfixUnaryExpressionSyntax postfix)
        {
            var symbolInfo = _model.GetSymbolInfo(postfix);
            var opMethod = symbolInfo.Symbol as IMethodSymbol;

            switch (postfix.Kind())
            {
                case SyntaxKind.PostIncrementExpression:
                    CompileIncrementDecrement(
                        postfix.Operand,
                        VMOpcode.ADD,
                        isPrefix: false,
                        opMethod?.MethodKind == MethodKind.UserDefinedOperator ? opMethod : null);
                    break;

                case SyntaxKind.PostDecrementExpression:
                    CompileIncrementDecrement(
                        postfix.Operand,
                        VMOpcode.SUB,
                        isPrefix: false,
                        opMethod?.MethodKind == MethodKind.UserDefinedOperator ? opMethod : null);
                    break;

                default:
                    CompileExpression(postfix.Operand);
                    break;
            }
        }

        private void CompileIncrementDecrement(
            ExpressionSyntax operand,
            VMOpcode arithOp,
            bool isPrefix,
            IMethodSymbol? operatorMethod = null)
        {
            var target = PrepareLValue(operand);
            EmitLoad(target);

            int? originalValueSlot = null;
            if (!isPrefix)
            {
                originalValueSlot = AllocSynthLocal();
                _builder.Emit(VMOpcode.DUP);
                Push();
                _builder.EmitByte(VMOpcode.STLOC, CheckedByte(originalValueSlot.Value, "local"));
                Pop();
            }

            if (operatorMethod != null)
            {
                var operatorIndex = _callTable.AddUnaryOperator(operatorMethod);
                _builder.EmitCall(VMOpcode.CALL, operatorIndex, 1);
            }
            else if (VMNumericSupport.IsSupported(target.Location.Type))
            {
                bool isChecked = (_model.GetOperation(operand.Parent!) as IIncrementOrDecrementOperation)?.IsChecked == true;
                var index = _callTable.AddNumericOperation(target.Location.Type, null,
                    arithOp == VMOpcode.ADD ? "++" : "--", isChecked, increment: true);
                _builder.EmitCall(VMOpcode.CALL, index, 1);
            }
            else
            {
                EmitNumericOne(target.Location.Type);
                _builder.Emit(arithOp);
                Pop();
            }

            EmitStore(target, leaveValue: isPrefix);

            if (originalValueSlot.HasValue)
            {
                _builder.EmitByte(VMOpcode.LDLOC, CheckedByte(originalValueSlot.Value, "local"));
                Push();
            }
        }

        private void CompileAssignment(AssignmentExpressionSyntax assignment)
        {
            var target = PrepareLValue(assignment.Left);

            if (assignment.IsKind(SyntaxKind.SimpleAssignmentExpression))
            {
                CompileExpression(assignment.Right);
                EmitStore(target, leaveValue: true);
                return;
            }

            if (assignment.IsKind(SyntaxKind.CoalesceAssignmentExpression))
            {
                if (target.Location.Type.IsReferenceType != true)
                    throw new NotSupportedException(
                        "VM coalescing assignment currently requires a reference-type target.");

                EmitLoad(target);
                _builder.Emit(VMOpcode.DUP);
                Push();
                int endLabel = _builder.AllocLabel();
                _builder.EmitBranch(VMOpcode.BRTRUE, endLabel);
                Pop();
                _builder.Emit(VMOpcode.POP);
                Pop();
                CompileExpression(assignment.Right);
                EmitStore(target, leaveValue: true);
                _builder.MarkLabel(endLabel);
                return;
            }

            // Compound assignment (+=, -=, etc.)
            EmitLoad(target);
            CompileExpression(assignment.Right);

            if (assignment.IsKind(SyntaxKind.AddAssignmentExpression)
                && _model.GetTypeInfo(assignment).Type?.SpecialType
                    == SpecialType.System_String)
            {
                var concatIndex = _callTable.AddObjectStringConcat(2);
                _builder.EmitCall(VMOpcode.CALL, concatIndex, 2);
            }
            else if (_model.GetOperation(assignment) is ICompoundAssignmentOperation numeric
                && numeric.OperatorMethod == null && !numeric.IsLifted
                && VMNumericSupport.IsSupported(target.Location.Type)
                && VMNumericSupport.IsSupported(_model.GetTypeInfo(assignment.Right).ConvertedType))
            {
                var index = _callTable.AddNumericOperation(target.Location.Type,
                    _model.GetTypeInfo(assignment.Right).ConvertedType!, assignment.OperatorToken.Text,
                    numeric.IsChecked, compound: true);
                _builder.EmitCall(VMOpcode.CALL, index, 2);
            }
            else
            {
                switch (assignment.Kind())
                {
                    case SyntaxKind.AddAssignmentExpression: _builder.Emit(VMOpcode.ADD); break;
                    case SyntaxKind.SubtractAssignmentExpression: _builder.Emit(VMOpcode.SUB); break;
                    case SyntaxKind.MultiplyAssignmentExpression: _builder.Emit(VMOpcode.MUL); break;
                    case SyntaxKind.DivideAssignmentExpression: _builder.Emit(VMOpcode.DIV); break;
                    case SyntaxKind.ModuloAssignmentExpression: _builder.Emit(VMOpcode.MOD); break;
                    case SyntaxKind.AndAssignmentExpression: _builder.Emit(VMOpcode.AND); break;
                    case SyntaxKind.OrAssignmentExpression: _builder.Emit(VMOpcode.OR); break;
                    case SyntaxKind.ExclusiveOrAssignmentExpression: _builder.Emit(VMOpcode.XOR); break;
                    case SyntaxKind.LeftShiftAssignmentExpression: _builder.Emit(VMOpcode.SHL); break;
                    case SyntaxKind.RightShiftAssignmentExpression: _builder.Emit(VMOpcode.SHR); break;
                    default:
                        throw new NotSupportedException(
                            $"VM does not support compound assignment kind {assignment.Kind()}.");
                }
            }
            Pop(); // two consumed, one produced

            EmitStore(target, leaveValue: true);
        }

        private PreparedLValue PrepareLValue(ExpressionSyntax target)
        {
            var location = VMOperationLValue.Create(target, _model);
            int? receiverSlot = null;

            bool requiresReceiver = location.ArrayType != null
                || location.Field is { IsStatic: false }
                || location.Property is { IsStatic: false };
            if (requiresReceiver)
            {
                if (location.Receiver != null)
                {
                    CompileExpression(location.Receiver);
                }
                else
                {
                    _builder.EmitByte(VMOpcode.LDARG, 0);
                    Push();
                }

                receiverSlot = AllocSynthLocal();
                _builder.EmitByte(VMOpcode.STLOC, CheckedByte(receiverSlot.Value, "local"));
                Pop();
            }

            var indexSlots = new List<int>(location.Indices.Length);
            foreach (var index in location.Indices)
            {
                CompileExpression(index);
                int indexSlot = AllocSynthLocal();
                _builder.EmitByte(VMOpcode.STLOC, CheckedByte(indexSlot, "local"));
                Pop();
                indexSlots.Add(indexSlot);
            }

            return new PreparedLValue
            {
                Location = location,
                ReceiverSlot = receiverSlot,
                IndexSlots = indexSlots,
            };
        }

        private void EmitLoad(PreparedLValue target)
        {
            var location = target.Location;
            if (location.Local != null)
            {
                if (!_localSlots.TryGetValue(location.Local, out int slot))
                    throw new NotSupportedException(
                        $"VM local '{location.Local.Name}' has no allocated slot.");

                _builder.EmitByte(VMOpcode.LDLOC, CheckedByte(slot, "local"));
                Push();
                return;
            }

            if (location.Parameter != null)
            {
                int argument = location.Parameter.Ordinal + _paramOffset;
                _builder.EmitByte(VMOpcode.LDARG, CheckedByte(argument, "argument"));
                Push();
                return;
            }

            if (location.Field != null)
            {
                if (!location.Field.IsStatic)
                    EmitReceiver(target);

                var fieldIndex = _callTable.AddFieldGet(location.Field);
                _builder.EmitCall(
                    VMOpcode.CALL,
                    fieldIndex,
                    (byte)(location.Field.IsStatic ? 0 : 1));
                if (location.Field.IsStatic)
                    Push();
                return;
            }

            if (location.Property != null)
            {
                if (location.Property.IsIndexer)
                {
                    EnsureSingleIndex(target, "indexer");
                    EmitReceiver(target);
                    EmitIndices(target);
                    var indexerIndex = _callTable.AddIndexerGet(location.Property);
                    _builder.EmitCall(
                        VMOpcode.CALL,
                        indexerIndex,
                        CheckedByte(target.IndexSlots.Count + 1, "call argument"));
                    Pop(target.IndexSlots.Count);
                }
                else
                {
                    if (!location.Property.IsStatic)
                        EmitReceiver(target);

                    var propertyIndex = _callTable.AddPropertyGet(location.Property);
                    _builder.EmitCall(
                        VMOpcode.CALL,
                        propertyIndex,
                        (byte)(location.Property.IsStatic ? 0 : 1));
                    if (location.Property.IsStatic)
                        Push();
                }
                return;
            }

            if (location.ArrayType != null)
            {
                EnsureSingleIndex(target, "array");
                EmitReceiver(target);
                EmitIndices(target);
                var arrayIndex = _callTable.AddTypedArrayGet(location.ArrayType.ElementType);
                _builder.EmitCall(
                    VMOpcode.CALL,
                    arrayIndex,
                    CheckedByte(target.IndexSlots.Count + 1, "call argument"));
                Pop(target.IndexSlots.Count);
                return;
            }

            throw new NotSupportedException("VM encountered an unknown lvalue kind.");
        }

        private void EmitStore(PreparedLValue target, bool leaveValue)
        {
            int valueSlot = AllocSynthLocal();
            _builder.EmitByte(VMOpcode.STLOC, CheckedByte(valueSlot, "local"));
            Pop();

            var location = target.Location;
            if (location.Local != null)
            {
                if (!_localSlots.TryGetValue(location.Local, out int slot))
                    throw new NotSupportedException(
                        $"VM local '{location.Local.Name}' has no allocated slot.");

                EmitLocal(valueSlot);
                _builder.EmitByte(VMOpcode.STLOC, CheckedByte(slot, "local"));
                Pop();
            }
            else if (location.Parameter != null)
            {
                EmitLocal(valueSlot);
                int argument = location.Parameter.Ordinal + _paramOffset;
                _builder.EmitByte(VMOpcode.STARG, CheckedByte(argument, "argument"));
                Pop();
            }
            else if (location.Field != null)
            {
                if (!location.Field.IsStatic)
                    EmitReceiver(target);
                EmitLocal(valueSlot);
                var fieldIndex = _callTable.AddFieldSet(location.Field);
                int argumentCount = location.Field.IsStatic ? 1 : 2;
                _builder.EmitCall(
                    VMOpcode.CALLVOID,
                    fieldIndex,
                    CheckedByte(argumentCount, "call argument"));
                Pop(argumentCount);
            }
            else if (location.Property != null)
            {
                if (location.Property.IsIndexer)
                {
                    EnsureSingleIndex(target, "indexer");
                    EmitReceiver(target);
                    EmitIndices(target);
                }
                else if (!location.Property.IsStatic)
                {
                    EmitReceiver(target);
                }

                EmitLocal(valueSlot);
                var propertyIndex = _callTable.AddPropertySet(location.Property);
                int argumentCount = location.Property.IsStatic
                    ? 1
                    : target.IndexSlots.Count + 2;
                _builder.EmitCall(
                    VMOpcode.CALLVOID,
                    propertyIndex,
                    CheckedByte(argumentCount, "call argument"));
                Pop(argumentCount);
            }
            else if (location.ArrayType != null)
            {
                EnsureSingleIndex(target, "array");
                EmitReceiver(target);
                EmitIndices(target);
                EmitLocal(valueSlot);
                var arrayIndex = _callTable.AddTypedArraySet(location.ArrayType.ElementType);
                int argumentCount = target.IndexSlots.Count + 2;
                _builder.EmitCall(
                    VMOpcode.CALLVOID,
                    arrayIndex,
                    CheckedByte(argumentCount, "call argument"));
                Pop(argumentCount);
            }
            else
            {
                throw new NotSupportedException("VM encountered an unknown lvalue kind.");
            }

            if (leaveValue)
                EmitLocal(valueSlot);
        }

        private void EmitReceiver(PreparedLValue target)
        {
            if (!target.ReceiverSlot.HasValue)
                throw new NotSupportedException("VM lvalue has no captured receiver.");

            EmitLocal(target.ReceiverSlot.Value);
        }

        private void EmitIndices(PreparedLValue target)
        {
            foreach (int slot in target.IndexSlots)
                EmitLocal(slot);
        }

        private void EmitLocal(int slot)
        {
            _builder.EmitByte(VMOpcode.LDLOC, CheckedByte(slot, "local"));
            Push();
        }

        private static void EnsureSingleIndex(PreparedLValue target, string kind)
        {
            if (target.IndexSlots.Count != 1)
                throw new NotSupportedException(
                    $"VM currently supports exactly one index for an {kind} lvalue.");
        }

        private void EmitNumericOne(ITypeSymbol type)
        {
            switch (type.SpecialType)
            {
                case SpecialType.System_Int32:
                    _builder.EmitI4(VMOpcode.LDC_I4, 1);
                    break;
                case SpecialType.System_Int64:
                    _builder.EmitI8(VMOpcode.LDC_I8, 1);
                    break;
                case SpecialType.System_Single:
                    _builder.EmitR4(VMOpcode.LDC_R4, 1f);
                    break;
                case SpecialType.System_Double:
                    _builder.EmitR8(VMOpcode.LDC_R8, 1d);
                    break;
                default:
                    throw new NotSupportedException(
                        $"VM does not support increment/decrement for '{type}'.");
            }
            Push();
        }

        private static byte CheckedByte(int value, string resource)
        {
            if ((uint)value > byte.MaxValue)
                throw new NotSupportedException(
                    $"VM {resource} index {value} exceeds the bytecode limit of {byte.MaxValue}.");
            return (byte)value;
        }

        private int EmitOperationArguments(
            IEnumerable<IParameterSymbol> parameters,
            IEnumerable<IArgumentOperation> arguments)
        {
            var argsByParameter = new Dictionary<IParameterSymbol, List<IArgumentOperation>>(SymbolEqualityComparer.Default);
            foreach (var arg in arguments)
            {
                if (arg.Parameter == null)
                    continue;

                if (!argsByParameter.TryGetValue(arg.Parameter, out var list))
                {
                    list = new List<IArgumentOperation>();
                    argsByParameter[arg.Parameter] = list;
                }

                list.Add(arg);
            }

            // An argument bound to a parameter that is not in the list would be
            // dropped below and replaced by the parameter's default value.
            var known = new HashSet<IParameterSymbol>(parameters, SymbolEqualityComparer.Default);
            foreach (var bound in argsByParameter.Keys)
            {
                if (!known.Contains(bound))
                {
                    throw new NotSupportedException(
                        $"VM could not match the argument for '{bound.Name}' to a parameter of the call.");
                }
            }

            int argCount = 0;
            foreach (var param in parameters)
            {
                if (param.IsParams)
                {
                    EmitParamsArgument(param, argsByParameter.TryGetValue(param, out var values) ? values : null);
                    argCount++;
                    continue;
                }

                if (argsByParameter.TryGetValue(param, out var ops) && ops.Count > 0)
                    EmitOperationArgumentValue(ops[0], param);
                else
                    EmitMissingArgumentValue(param);

                argCount++;
            }

            return argCount;
        }

        private void EmitOperationArgumentValue(IArgumentOperation argument, IParameterSymbol parameter)
        {
            // Every value crosses the call table as object, which a ref-like value
            // (a span, a ref struct) cannot do. The one exception is an expanded
            // params span, which EmitParamsArgument passes as its backing array.
            if (parameter.Type.IsRefLikeType)
            {
                throw new NotSupportedException(
                    $"VM cannot pass a value of ref-like type '{parameter.Type}' for '{parameter.Name}'.");
            }

            if (argument.ArgumentKind == ArgumentKind.DefaultValue || argument.IsImplicit)
            {
                // Roslyn has already bound an omitted argument to its value, which
                // for caller-info parameters is not the declared default.
                var bound = argument.Value.ConstantValue;
                if (argument.ArgumentKind == ArgumentKind.DefaultValue &&
                    bound.HasValue && bound.Value != null)
                {
                    EmitConstantValue(bound.Value, parameter.Type);
                    return;
                }

                if (parameter.HasExplicitDefaultValue)
                {
                    EmitDeclaredDefaultValue(parameter);
                    return;
                }
            }

            if (TryEmitArgumentOperationValue(argument, parameter.Type))
                return;

            throw new NotSupportedException($"VM could not compile argument for '{parameter.Name}'.");
        }

        private void EmitDeclaredDefaultValue(IParameterSymbol parameter)
        {
            // `Guid id = default` reports a null default value, but the bridge
            // unboxes the argument, so it needs a boxed default(Guid), not null.
            if (parameter.ExplicitDefaultValue == null &&
                parameter.Type.IsValueType &&
                parameter.Type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T)
            {
                EmitDefaultValue(parameter.Type);
                return;
            }

            EmitConstantValue(parameter.ExplicitDefaultValue, parameter.Type);
        }

        private void EmitParamsArgument(IParameterSymbol parameter, List<IArgumentOperation>? arguments)
        {
            // An expanded `params Span<T>` / `params ReadOnlySpan<T>` argument is
            // built as T[] here; the bridge wraps that array in the span.
            var spanElemType = VMBridgeSupport.GetParamsSpanElementType(parameter);
            var elemType = (parameter.Type as IArrayTypeSymbol)?.ElementType ?? spanElemType;
            if (arguments == null || arguments.Count == 0)
            {
                EmitEmptyParamsArray(elemType);
                return;
            }

            if (arguments.Count == 1 &&
                arguments[0].ArgumentKind == ArgumentKind.ParamCollection)
            {
                EmitParamsCollectionOperation(parameter, arguments[0], spanElemType);
                return;
            }

            if (arguments.Count == 1 &&
                arguments[0].ArgumentKind == ArgumentKind.ParamArray &&
                TryEmitParamsArrayOperation(arguments[0], elemType))
            {
                return;
            }

            bool isExpanded = arguments.Count > 1 ||
                              arguments[0].ArgumentKind == ArgumentKind.ParamArray;
            if (!isExpanded)
            {
                EmitOperationArgumentValue(arguments[0], parameter);
                return;
            }

            if (elemType == null)
                throw new NotSupportedException("VM params arguments require an array element type.");

            var tempSlots = new List<int>();
            foreach (var arg in arguments)
            {
                if (!TryEmitArgumentOperationValue(arg, elemType))
                    throw new NotSupportedException("VM could not compile a params array element.");

                int temp = AllocSynthLocal();
                _builder.EmitByte(VMOpcode.STLOC, (byte)temp);
                Pop();
                tempSlots.Add(temp);
            }

            EmitParamsArrayFromTemps(elemType, tempSlots);
        }

        private bool TryEmitParamsArrayOperation(IArgumentOperation argument, ITypeSymbol? elemType)
        {
            if (elemType == null)
                throw new NotSupportedException("VM params arguments require an array element type.");

            if (argument.Value is not IArrayCreationOperation arrayCreation ||
                arrayCreation.Initializer == null)
            {
                return false;
            }

            EmitParamsArrayFromElements(
                elemType,
                arrayCreation.Initializer.ElementValues,
                argument.Parent?.Syntax);
            return true;
        }

        /// <summary>
        /// Lowers the collection the compiler synthesizes for an expanded params
        /// parameter that is not an array. Only spans are modeled: the callee sees
        /// a span over a fresh array either way. The other params collection kinds
        /// (interfaces, List&lt;T&gt;, builder-created types) construct types this
        /// compiler does not reproduce, so their callers are left unvirtualized.
        /// </summary>
        private void EmitParamsCollectionOperation(
            IParameterSymbol parameter,
            IArgumentOperation argument,
            ITypeSymbol? spanElemType)
        {
            if (spanElemType == null)
            {
                throw new NotSupportedException(
                    $"VM does not support params collections of type '{parameter.Type}'.");
            }

            var value = argument.Value;
            while (value is IConversionOperation { IsImplicit: true } conversion)
                value = conversion.Operand;

            if (value is not ICollectionExpressionOperation collection ||
                collection.Elements.Any(element => element is ISpreadOperation))
            {
                throw new NotSupportedException(
                    $"VM could not read the params collection for '{parameter.Name}'.");
            }

            EmitParamsArrayFromElements(spanElemType, collection.Elements, argument.Parent?.Syntax);
        }

        private void EmitParamsArrayFromElements(
            ITypeSymbol elemType,
            IEnumerable<IOperation> elements,
            SyntaxNode? enclosingCall)
        {
            var tempSlots = new List<int>();
            foreach (var element in elements)
            {
                if (!TryEmitOperationSyntax(element, elemType, enclosingCall))
                    throw new NotSupportedException("VM could not compile a params array element.");

                int temp = AllocSynthLocal();
                _builder.EmitByte(VMOpcode.STLOC, CheckedByte(temp, "local"));
                Pop();
                tempSlots.Add(temp);
            }

            EmitParamsArrayFromTemps(elemType, tempSlots);
        }

        private bool TryEmitArgumentOperationValue(IArgumentOperation argument, ITypeSymbol fallbackType)
        {
            if (argument.Syntax is ArgumentSyntax argSyntax)
            {
                CompileExpression(argSyntax.Expression);
                return true;
            }

            return TryEmitOperationSyntax(argument.Value, fallbackType, argument.Parent?.Syntax);
        }

        /// <summary>
        /// Compiles an operation through its syntax. <paramref name="enclosingCall"/>
        /// is the call whose argument is being emitted: an argument the compiler
        /// synthesized (an omitted optional argument, a params collection) has no
        /// syntax of its own and reports that call instead, so compiling it by
        /// syntax would compile the same call again without end.
        /// </summary>
        private bool TryEmitOperationSyntax(
            IOperation operation,
            ITypeSymbol fallbackType,
            SyntaxNode? enclosingCall)
        {
            if (operation.Syntax is ArgumentSyntax argSyntax)
            {
                CompileExpression(argSyntax.Expression);
                return true;
            }

            if (operation.Syntax is ExpressionSyntax expr && !expr.Equals(enclosingCall))
            {
                if (operation is IArrayCreationOperation && expr is InvocationExpressionSyntax)
                    return false;

                CompileExpression(expr);
                return true;
            }

            if (operation.ConstantValue.HasValue)
            {
                EmitConstantValue(operation.ConstantValue.Value, fallbackType);
                return true;
            }

            if (operation is IDefaultValueOperation)
            {
                EmitDefaultValue(operation.Type ?? fallbackType);
                return true;
            }

            return false;
        }

        private void EmitParamsArrayFromTemps(ITypeSymbol elemType, List<int> tempSlots)
        {
            _builder.EmitI4(VMOpcode.LDC_I4, tempSlots.Count);
            Push();
            var createIdx = _callTable.AddTypedArrayCreate(elemType);
            _builder.EmitCall(VMOpcode.CALL, createIdx, 1);
            for (int i = 0; i < tempSlots.Count; i++)
            {
                _builder.Emit(VMOpcode.DUP);
                Push();
                _builder.EmitI4(VMOpcode.LDC_I4, i);
                Push();
                _builder.EmitByte(VMOpcode.LDLOC, (byte)tempSlots[i]);
                Push();
                var setIdx = _callTable.AddTypedArraySet(elemType);
                _builder.EmitCall(VMOpcode.CALLVOID, setIdx, 3);
                Pop(3);
            }
        }

        private void EmitEmptyParamsArray(ITypeSymbol? elemType)
        {
            if (elemType != null)
            {
                _builder.EmitI4(VMOpcode.LDC_I4, 0);
                Push();
                var createIdx = _callTable.AddTypedArrayCreate(elemType);
                _builder.EmitCall(VMOpcode.CALL, createIdx, 1);
            }
            else
            {
                throw new NotSupportedException("VM params argument has no array element type.");
            }
        }

        private void EmitMissingArgumentValue(IParameterSymbol parameter)
        {
            if (parameter.IsParams)
            {
                EmitEmptyParamsArray((parameter.Type as IArrayTypeSymbol)?.ElementType);
            }
            else if (parameter.HasExplicitDefaultValue)
            {
                EmitDeclaredDefaultValue(parameter);
            }
            else
            {
                throw new NotSupportedException("VM required argument has no value.");
            }
        }

        private int EmitSyntaxArguments(SeparatedSyntaxList<ArgumentSyntax> arguments)
        {
            foreach (var arg in arguments)
                CompileExpression(arg.Expression);

            return arguments.Count;
        }

        private void CompileInvocation(InvocationExpressionSyntax invocation)
        {
            var symbolInfo = _model.GetSymbolInfo(invocation);
            if (symbolInfo.Symbol is not IMethodSymbol method)
            {
                throw new NotSupportedException(
                    $"VM could not resolve invocation '{invocation.Expression}'.");
            }

            var invocationOp = _model.GetOperation(invocation) as IInvocationOperation;

            // Extension methods (reduced form) - compile as static call with receiver as first arg
            if (method.IsExtensionMethod && method.ReducedFrom != null)
            {
                ITypeSymbol? receiverType = null;
                if (invocation.Expression is MemberAccessExpressionSyntax mae)
                {
                    CompileExpression(mae.Expression);
                    receiverType = _model.GetTypeInfo(mae.Expression).Type;
                }
                else
                {
                    _builder.EmitByte(VMOpcode.LDARG, 0);
                    Push();
                }

                int extTotalArgs = 1;
                if (invocationOp != null)
                {
                    // The operation binds arguments to the parameters of the static
                    // method the call reduces from, with the receiver as its first
                    // argument. The reduced method's parameters are different symbols,
                    // so looking arguments up by them finds nothing: an optional
                    // parameter then silently got its default instead of the written
                    // argument.
                    var target = invocationOp.TargetMethod;
                    bool receiverIsArgument = target.Parameters.Length == method.Parameters.Length + 1;
                    extTotalArgs += EmitOperationArguments(
                        receiverIsArgument ? target.Parameters.Skip(1) : target.Parameters,
                        receiverIsArgument
                            ? invocationOp.Arguments.Where(argument => argument.Parameter?.Ordinal != 0)
                            : invocationOp.Arguments);
                }
                else
                    extTotalArgs += EmitSyntaxArguments(invocation.ArgumentList.Arguments);

                var ctIdx = _callTable.AddExtensionMethod(method, receiverType);

                if (method.ReturnsVoid)
                {
                    _builder.EmitCall(VMOpcode.CALLVOID, ctIdx, (byte)extTotalArgs);
                    Pop(extTotalArgs);
                }
                else
                {
                    _builder.EmitCall(VMOpcode.CALL, ctIdx, (byte)extTotalArgs);
                    Pop(extTotalArgs - 1);
                }
                return;
            }

            // Determine argument count for the call table entry
            int totalArgs = 0;
            bool isInstance = !method.IsStatic;

            // Push receiver for instance methods
            if (isInstance)
            {
                // `callback(x)` binds to the delegate's Invoke method, and its
                // receiver is the whole callee expression, not `this` and not the
                // object a field-like callee was read from. `callback.Invoke(x)`
                // names the method itself and takes the member-access path.
                bool invokesDelegateValue = method.MethodKind == MethodKind.DelegateInvoke
                    && !SymbolEqualityComparer.Default.Equals(
                        _model.GetSymbolInfo(invocation.Expression).Symbol, method);

                if (invokesDelegateValue)
                    CompileExpression(invocation.Expression);
                else if (invocation.Expression is MemberAccessExpressionSyntax ma)
                    CompileExpression(ma.Expression);
                else
                {
                    _builder.EmitByte(VMOpcode.LDARG, 0); // this
                    Push();
                }
                totalArgs = 1;
            }

            if (invocationOp != null)
                totalArgs += EmitOperationArguments(method.Parameters, invocationOp.Arguments);
            else
                totalArgs += EmitSyntaxArguments(invocation.ArgumentList.Arguments);

            // Emit call
            ushort ctIdx2;
            if (method.MethodKind == MethodKind.Constructor)
                ctIdx2 = _callTable.AddConstructor(method);
            else if (isInstance)
                ctIdx2 = _callTable.AddInstanceMethod(method);
            else
                ctIdx2 = _callTable.AddStaticMethod(method);

            if (method.ReturnsVoid)
            {
                _builder.EmitCall(VMOpcode.CALLVOID, ctIdx2, (byte)totalArgs);
                Pop(totalArgs);
            }
            else
            {
                _builder.EmitCall(VMOpcode.CALL, ctIdx2, (byte)totalArgs);
                Pop(totalArgs - 1); // N consumed, 1 produced
            }
        }

        private void CompileMemberAccess(MemberAccessExpressionSyntax memberAccess)
        {
            var symbol = _model.GetSymbolInfo(memberAccess).Symbol;

            switch (symbol)
            {
                case IFieldSymbol field:
                    if (field.IsConst)
                    {
                        EmitConstantValue(field.ConstantValue, field.Type);
                        return;
                    }
                    if (!field.IsStatic)
                        CompileExpression(memberAccess.Expression);
                    var fIdx = _callTable.AddFieldGet(field);
                    _builder.EmitCall(VMOpcode.CALL, fIdx, (byte)(field.IsStatic ? 0 : 1));
                    if (field.IsStatic) Push();
                    break;

                case IPropertySymbol prop:
                    if (!prop.IsStatic)
                        CompileExpression(memberAccess.Expression);
                    var pIdx = _callTable.AddPropertyGet(prop);
                    _builder.EmitCall(VMOpcode.CALL, pIdx, (byte)(prop.IsStatic ? 0 : 1));
                    if (prop.IsStatic) Push();
                    break;

                case IEventSymbol:
                    throw new NotSupportedException(
                        "VM does not support event values.");

                case IMethodSymbol:
                    throw new NotSupportedException(
                        "VM does not support method-group values.");

                default:
                    // Enum member or other constant
                    var constValue = _model.GetConstantValue(memberAccess);
                    if (constValue.HasValue)
                    {
                        var typeInfo = _model.GetTypeInfo(memberAccess);
                        EmitConstantValue(constValue.Value, typeInfo.Type!);
                    }
                    else
                    {
                        throw new NotSupportedException(
                            $"VM could not resolve member access '{memberAccess}'.");
                    }
                    break;
            }
        }

        private void CompileObjectCreation(ObjectCreationExpressionSyntax objCreation)
        {
            var symbolInfo = _model.GetSymbolInfo(objCreation);
            if (symbolInfo.Symbol is not IMethodSymbol ctor)
            {
                throw new NotSupportedException(
                    $"VM could not resolve constructor '{objCreation.Type}'.");
            }

            int argCount = 0;
            var creationOp = _model.GetOperation(objCreation) as IObjectCreationOperation;
            if (creationOp != null)
                argCount = EmitOperationArguments(ctor.Parameters, creationOp.Arguments);
            else if (objCreation.ArgumentList != null)
                argCount = EmitSyntaxArguments(objCreation.ArgumentList.Arguments);

            var ctIdx = _callTable.AddConstructor(ctor);
            _builder.EmitCall(VMOpcode.CALL, ctIdx, (byte)argCount);
            if (argCount > 0) Pop(argCount - 1);
            else Push();

            // Handle initializer
            if (objCreation.Initializer != null)
            {
                CompileObjectInitializer(objCreation.Initializer);
            }
        }

        private void CompileImplicitObjectCreation(ImplicitObjectCreationExpressionSyntax implicitNew)
        {
            var symbolInfo = _model.GetSymbolInfo(implicitNew);
            if (symbolInfo.Symbol is not IMethodSymbol ctor)
                throw new NotSupportedException("VM could not resolve an object constructor.");

            int argCount = 0;
            var implicitCreationOp = _model.GetOperation(implicitNew) as IObjectCreationOperation;
            if (implicitCreationOp != null)
                argCount = EmitOperationArguments(ctor.Parameters, implicitCreationOp.Arguments);
            else
                argCount = EmitSyntaxArguments(implicitNew.ArgumentList.Arguments);

            var ctIdx = _callTable.AddConstructor(ctor);
            _builder.EmitCall(VMOpcode.CALL, ctIdx, (byte)argCount);
            if (argCount > 0) Pop(argCount - 1);
            else Push();

            if (implicitNew.Initializer != null)
                CompileObjectInitializer(implicitNew.Initializer);
        }

        private void CompileObjectInitializer(InitializerExpressionSyntax initializer)
        {
            if (initializer.IsKind(SyntaxKind.ObjectInitializerExpression))
            {
                foreach (var expr in initializer.Expressions)
                {
                    // Only `Name = value` for a field or property is compiled. Index
                    // initializers and nested member initializers are refused rather
                    // than skipped, so the method is kept as written.
                    if (expr is not AssignmentExpressionSyntax
                        {
                            RawKind: (int)SyntaxKind.SimpleAssignmentExpression,
                            Left: IdentifierNameSyntax propName,
                            Right: not InitializerExpressionSyntax,
                        } assign)
                    {
                        throw new NotSupportedException("Unsupported object initializer element.");
                    }

                    var symbol = _model.GetSymbolInfo(propName).Symbol;
                    if (symbol is not (IPropertySymbol { IsIndexer: false } or IFieldSymbol))
                        throw new NotSupportedException("Object initializer target is not a field or property.");

                    _builder.Emit(VMOpcode.DUP);
                    Push();

                    CompileExpression(assign.Right);

                    var setIdx = symbol is IPropertySymbol prop
                        ? _callTable.AddPropertySet(prop)
                        : _callTable.AddFieldSet((IFieldSymbol)symbol);
                    _builder.EmitCall(VMOpcode.CALLVOID, setIdx, 2);
                    Pop(2);
                }
            }
            else if (initializer.IsKind(SyntaxKind.CollectionInitializerExpression))
            {
                // Collection initializer: DUP + CALLVOID Add for each element
                // VMMethodFilter admits only an Add that is the single Add declared on
                // the created type, called with exactly the written arguments. Anything
                // else is refused here too rather than compiled with a wrong arity.
                var typeInfo = _model.GetTypeInfo(initializer.Parent!);
                var declaredAdds = typeInfo.Type?.GetMembers("Add").OfType<IMethodSymbol>().ToList();
                if (declaredAdds is not [{ IsGenericMethod: false } addMethod])
                    throw new NotSupportedException("Collection initializer Add is not a single declared method.");

                foreach (var expr in initializer.Expressions)
                {
                    var elements = expr is InitializerExpressionSyntax complexInit
                        ? complexInit.Expressions.ToList()
                        : new List<ExpressionSyntax> { expr };
                    if (elements.Count != addMethod.Parameters.Length)
                        throw new NotSupportedException("Collection initializer element does not match Add's parameters.");

                    _builder.Emit(VMOpcode.DUP);
                    Push();

                    foreach (var e in elements)
                        CompileExpression(e);

                    var idx = _callTable.AddInstanceMethod(addMethod);
                    _builder.EmitCall(VMOpcode.CALLVOID, idx, (byte)(elements.Count + 1));
                    Pop(elements.Count + 1);
                }
            }
        }

        private void CompileInitializer(InitializerExpressionSyntax initializer)
        {
            // An initializer that is an expression on its own is the array
            // shorthand `int[] values = { 1, 2 };`. Initializers attached to a
            // creation expression are compiled by that expression.
            var typeInfo = _model.GetTypeInfo(initializer);
            if (!initializer.IsKind(SyntaxKind.ArrayInitializerExpression) ||
                (typeInfo.ConvertedType ?? typeInfo.Type) is not IArrayTypeSymbol { Rank: 1 } arrayType)
            {
                throw new NotSupportedException(
                    $"VM does not support a standalone {initializer.Kind()}.");
            }

            _builder.EmitI4(VMOpcode.LDC_I4, initializer.Expressions.Count);
            Push();
            var createIdx = _callTable.AddTypedArrayCreate(arrayType.ElementType);
            _builder.EmitCall(VMOpcode.CALL, createIdx, 1);

            for (int i = 0; i < initializer.Expressions.Count; i++)
            {
                _builder.Emit(VMOpcode.DUP);
                Push();
                _builder.EmitI4(VMOpcode.LDC_I4, i);
                Push();
                CompileExpression(initializer.Expressions[i]);

                var setIdx = _callTable.AddTypedArraySet(arrayType.ElementType);
                _builder.EmitCall(VMOpcode.CALLVOID, setIdx, 3);
                Pop(3);
            }
        }

        private void CompileArrayCreation(ArrayCreationExpressionSyntax arrCreation)
        {
            var typeInfo = _model.GetTypeInfo(arrCreation);

            if (arrCreation.Initializer != null)
            {
                // Array with initializer: new int[] { 1, 2, 3 }
                var elementType = (typeInfo.Type as IArrayTypeSymbol)?.ElementType;
                int count = arrCreation.Initializer.Expressions.Count;

                // Create array
                _builder.EmitI4(VMOpcode.LDC_I4, count);
                Push();
                if (elementType != null)
                {
                    var createIdx = _callTable.AddTypedArrayCreate(elementType);
                    _builder.EmitCall(VMOpcode.CALL, createIdx, 1);
                    // stack: [array]
                }
                else
                {
                    var typeIdx = GetTypeIndex(typeInfo.Type!);
                    _builder.EmitU16(VMOpcode.NEWARR, typeIdx);
                }

                // Store each element
                for (int i = 0; i < count; i++)
                {
                    _builder.Emit(VMOpcode.DUP);
                    Push();
                    _builder.EmitI4(VMOpcode.LDC_I4, i);
                    Push();
                    CompileExpression(arrCreation.Initializer.Expressions[i]);

                    if (elementType != null)
                    {
                        var setIdx = _callTable.AddTypedArraySet(elementType);
                        _builder.EmitCall(VMOpcode.CALLVOID, setIdx, 3);
                        Pop(3);
                    }
                    else
                    {
                        _builder.Emit(VMOpcode.STELEM);
                        Pop(3);
                    }
                }
            }
            else if (arrCreation.Type.RankSpecifiers.Count > 0 &&
                     arrCreation.Type.RankSpecifiers[0].Sizes.Count > 0 &&
                     arrCreation.Type.RankSpecifiers[0].Sizes[0] is not OmittedArraySizeExpressionSyntax)
            {
                // new int[n]
                CompileExpression(arrCreation.Type.RankSpecifiers[0].Sizes[0]);
                var elementType = (typeInfo.Type as IArrayTypeSymbol)?.ElementType;
                if (elementType != null)
                {
                    var createIdx = _callTable.AddTypedArrayCreate(elementType);
                    _builder.EmitCall(VMOpcode.CALL, createIdx, 1);
                }
                else
                {
                    var typeIdx = GetTypeIndex(typeInfo.Type!);
                    _builder.EmitU16(VMOpcode.NEWARR, typeIdx);
                }
            }
            else
            {
                _builder.Emit(VMOpcode.LDC_NULL);
                Push();
            }
        }

        private void CompileImplicitArrayCreation(ImplicitArrayCreationExpressionSyntax implicitArr)
        {
            var typeInfo = _model.GetTypeInfo(implicitArr);
            var elementType = (typeInfo.Type as IArrayTypeSymbol)?.ElementType;
            int count = implicitArr.Initializer.Expressions.Count;

            _builder.EmitI4(VMOpcode.LDC_I4, count);
            Push();
            if (elementType != null)
            {
                var createIdx = _callTable.AddTypedArrayCreate(elementType);
                _builder.EmitCall(VMOpcode.CALL, createIdx, 1);
            }
            else
            {
                throw new NotSupportedException("VM could not resolve an array element type.");
            }

            for (int i = 0; i < count; i++)
            {
                _builder.Emit(VMOpcode.DUP);
                Push();
                _builder.EmitI4(VMOpcode.LDC_I4, i);
                Push();
                CompileExpression(implicitArr.Initializer.Expressions[i]);

                if (elementType != null)
                {
                    var setIdx = _callTable.AddTypedArraySet(elementType);
                    _builder.EmitCall(VMOpcode.CALLVOID, setIdx, 3);
                    Pop(3);
                }
                else
                {
                    _builder.Emit(VMOpcode.STELEM);
                    Pop(3);
                }
            }
        }

        private void CompileElementAccess(ElementAccessExpressionSyntax elementAccess)
        {
            CompileExpression(elementAccess.Expression);

            if (elementAccess.ArgumentList.Arguments.Count > 0)
                CompileExpression(elementAccess.ArgumentList.Arguments[0].Expression);
            else
            {
                _builder.EmitI4(VMOpcode.LDC_I4, 0);
                Push();
            }

            var typeInfo = _model.GetTypeInfo(elementAccess.Expression);
            if (typeInfo.Type is IArrayTypeSymbol arrType)
            {
                var getIdx = _callTable.AddTypedArrayGet(arrType.ElementType);
                _builder.EmitCall(VMOpcode.CALL, getIdx, 2);
                Pop(); // 2 consumed, 1 produced
            }
            else if (typeInfo.Type != null)
            {
                var indexer = _model.GetSymbolInfo(elementAccess).Symbol as IPropertySymbol ??
                    typeInfo.Type.GetMembers()
                        .OfType<IPropertySymbol>()
                        .FirstOrDefault(p => p.IsIndexer);
                if (indexer != null)
                {
                    var getIdx = _callTable.AddIndexerGet(indexer);
                    _builder.EmitCall(VMOpcode.CALL, getIdx, 2);
                    Pop();
                }
                else
                {
                    _builder.Emit(VMOpcode.LDELEM);
                    Pop();
                }
            }
            else
            {
                _builder.Emit(VMOpcode.LDELEM);
                Pop();
            }
        }

        private void CompileCast(CastExpressionSyntax cast)
        {
            CompileExpression(cast.Expression);

            var typeInfo = _model.GetTypeInfo(cast);
            var targetType = typeInfo.Type;

            if (targetType == null)
                throw new NotSupportedException("VM could not resolve a cast target type.");

            if (_model.GetOperation(cast) is IConversionOperation { OperatorMethod: not null } userDefined)
            {
                EmitUserDefinedConversion(
                    userDefined.OperatorMethod,
                    userDefined.Operand.Type
                        ?? throw new NotSupportedException("VM could not resolve a cast operand type."),
                    targetType);
                return;
            }

            if (_model.GetOperation(cast) is IConversionOperation numeric
                && numeric.OperatorMethod == null
                && VMNumericSupport.IsSupported(numeric.Operand.Type) && VMNumericSupport.IsSupported(targetType))
            {
                var index = _callTable.AddNumericConversion(numeric.Operand.Type!, targetType, numeric.IsChecked);
                _builder.EmitCall(VMOpcode.CALL, index, 1);
                return;
            }
            // Numeric conversions
            switch (targetType.SpecialType)
            {
                case SpecialType.System_Int32:
                case SpecialType.System_Byte:
                case SpecialType.System_SByte:
                case SpecialType.System_Int16:
                case SpecialType.System_UInt16:
                case SpecialType.System_UInt32:
                case SpecialType.System_Char:
                    _builder.Emit(VMOpcode.CONV_I4);
                    return;
                case SpecialType.System_Int64:
                case SpecialType.System_UInt64:
                    _builder.Emit(VMOpcode.CONV_I8);
                    return;
                case SpecialType.System_Single:
                    _builder.Emit(VMOpcode.CONV_R4);
                    return;
                case SpecialType.System_Double:
                    _builder.Emit(VMOpcode.CONV_R8);
                    return;
                case SpecialType.System_Boolean:
                    _builder.Emit(VMOpcode.CONV_BOOL);
                    return;
            }

            // Reference cast
            var castIdx = _callTable.AddCast(targetType);
            _builder.EmitCall(VMOpcode.CALL, castIdx, 1);
        }

        private void CompileTernary(ConditionalExpressionSyntax ternary)
        {
            CompileExpression(ternary.Condition);
            Pop();

            int falseLabel = _builder.AllocLabel();
            int endLabel = _builder.AllocLabel();

            _builder.EmitBranch(VMOpcode.BRFALSE, falseLabel);
            CompileExpression(ternary.WhenTrue);
            _builder.EmitBranch(VMOpcode.BR, endLabel);
            Pop(); // balance for the false branch

            _builder.MarkLabel(falseLabel);
            CompileExpression(ternary.WhenFalse);
            _builder.MarkLabel(endLabel);
        }

        private void CompileSwitchExpression(SwitchExpressionSyntax switchExpression)
        {
            CompileExpression(switchExpression.GoverningExpression);
            int valueSlot = AllocSynthLocal();
            _builder.EmitByte(VMOpcode.STLOC, (byte)valueSlot);
            Pop();

            int endLabel = _builder.AllocLabel();
            var armLabels = switchExpression.Arms
                .Select(_ => _builder.AllocLabel())
                .ToArray();
            int fallbackLabel = -1;

            for (int i = 0; i < switchExpression.Arms.Count; i++)
            {
                var arm = switchExpression.Arms[i];
                if (arm.Pattern is DiscardPatternSyntax)
                {
                    fallbackLabel = armLabels[i];
                    continue;
                }

                if (arm.Pattern is not ConstantPatternSyntax constantPattern)
                {
                    throw new NotSupportedException(
                        $"VM does not support switch-expression pattern {arm.Pattern.Kind()}.");
                }

                _builder.EmitByte(VMOpcode.LDLOC, (byte)valueSlot);
                Push();
                CompileExpression(constantPattern.Expression);
                _builder.Emit(VMOpcode.CEQ);
                Pop();
                _builder.EmitBranch(VMOpcode.BRTRUE, armLabels[i]);
                Pop();
            }

            if (fallbackLabel < 0)
                throw new NotSupportedException(
                    "VM switch expressions require a discard fallback arm.");

            _builder.EmitBranch(VMOpcode.BR, fallbackLabel);

            for (int i = 0; i < switchExpression.Arms.Count; i++)
            {
                _builder.MarkLabel(armLabels[i]);
                CompileExpression(switchExpression.Arms[i].Expression);
                _builder.EmitBranch(VMOpcode.BR, endLabel);
                if (i < switchExpression.Arms.Count - 1)
                    Pop(); // balance mutually exclusive arm values for stack analysis
            }

            _builder.MarkLabel(endLabel);
        }

        private void CompileTypeOf(TypeOfExpressionSyntax typeOfExpr)
        {
            var typeInfo = _model.GetTypeInfo(typeOfExpr.Type);
            if (typeInfo.Type != null)
            {
                var idx = _callTable.AddTypeOf(typeInfo.Type);
                _builder.EmitCall(VMOpcode.CALL, idx, 0);
                Push();
            }
            else
            {
                throw new NotSupportedException("VM typeof operand has no type.");
            }
        }

        private void CompileDefault(DefaultExpressionSyntax defaultExpr)
        {
            var typeInfo = _model.GetTypeInfo(defaultExpr);
            EmitDefaultValue(typeInfo.Type);
        }

        private void EmitDefaultValue(ITypeSymbol? type)
        {
            if (VMNumericSupport.NeedsExactBox(type))
            {
                var index = _callTable.AddDefaultValue(type!);
                _builder.EmitCall(VMOpcode.CALL, index, 0);
                Push();
                return;
            }
            if (type == null || type.IsReferenceType)
            {
                _builder.Emit(VMOpcode.LDC_NULL);
                Push();
            }
            else
            {
                switch (type.SpecialType)
                {
                    case SpecialType.System_Int32:
                    case SpecialType.System_Byte:
                    case SpecialType.System_SByte:
                    case SpecialType.System_Int16:
                    case SpecialType.System_UInt16:
                    case SpecialType.System_UInt32:
                    case SpecialType.System_Char:
                        _builder.EmitI4(VMOpcode.LDC_I4, 0);
                        Push();
                        break;
                    case SpecialType.System_Int64:
                    case SpecialType.System_UInt64:
                        _builder.EmitI8(VMOpcode.LDC_I8, 0);
                        Push();
                        break;
                    case SpecialType.System_Single:
                        _builder.EmitR4(VMOpcode.LDC_R4, 0.0f);
                        Push();
                        break;
                    case SpecialType.System_Double:
                        _builder.EmitR8(VMOpcode.LDC_R8, 0.0);
                        Push();
                        break;
                    case SpecialType.System_Boolean:
                        _builder.Emit(VMOpcode.LDC_FALSE);
                        Push();
                        break;
                    default:
                        var idx = _callTable.AddDefaultValue(type);
                        _builder.EmitCall(VMOpcode.CALL, idx, 0);
                        Push();
                        break;
                }
            }
        }

        private void CompileIsPattern(IsPatternExpressionSyntax isPattern)
        {
            CompileExpression(isPattern.Expression);

            if (isPattern.Pattern is TypePatternSyntax typePat)
            {
                var typeInfo = _model.GetTypeInfo(typePat.Type);
                if (typeInfo.Type != null)
                {
                    var idx = _callTable.AddIsCheck(typeInfo.Type);
                    _builder.EmitCall(VMOpcode.CALL, idx, 1);
                }
            }
            else if (isPattern.Pattern is ConstantPatternSyntax constPat)
            {
                CompileExpression(constPat.Expression);
                _builder.Emit(VMOpcode.CEQ);
                Pop();
            }
            else if (isPattern.Pattern is DeclarationPatternSyntax declPat)
            {
                var typeInfo = _model.GetTypeInfo(declPat.Type);
                if (typeInfo.Type != null)
                {
                    // DUP, is check. If true, cast and store to declared variable
                    _builder.Emit(VMOpcode.DUP);
                    Push();
                    var isIdx = _callTable.AddIsCheck(typeInfo.Type);
                    _builder.EmitCall(VMOpcode.CALL, isIdx, 1);
                    // Stack: [value, isResult(bool)]

                    if (declPat.Designation is SingleVariableDesignationSyntax varDesig)
                    {
                        var sym = _model.GetDeclaredSymbol(varDesig);
                        if (sym is ILocalSymbol local)
                        {
                            if (!_localSlots.TryGetValue(local, out int slot))
                            {
                                slot = AllocSynthLocal();
                                _localSlots[local] = slot;
                            }
                            // Stack: [value, isResult]
                            // Store isResult to temp
                            int tempSlot = AllocSynthLocal();
                            _builder.EmitByte(VMOpcode.STLOC, (byte)tempSlot);
                            Pop();
                            // Stack: [value]

                            // Only cast+store when is-check was true
                            int skipCast = _builder.AllocLabel();
                            int endLabel = _builder.AllocLabel();
                            _builder.EmitByte(VMOpcode.LDLOC, (byte)tempSlot);
                            Push();
                            _builder.EmitBranch(VMOpcode.BRFALSE, skipCast);
                            Pop();

                            // Is-check was true: cast and store
                            var castIdx = _callTable.AddCast(typeInfo.Type);
                            _builder.EmitCall(VMOpcode.CALL, castIdx, 1);
                            _builder.EmitByte(VMOpcode.STLOC, (byte)slot);
                            Pop();
                            _builder.EmitBranch(VMOpcode.BR, endLabel);

                            // Is-check was false: just pop the value
                            _builder.MarkLabel(skipCast);
                            _builder.Emit(VMOpcode.POP);
                            Pop();

                            _builder.MarkLabel(endLabel);
                            // Load the is-check result
                            _builder.EmitByte(VMOpcode.LDLOC, (byte)tempSlot);
                            Push();
                        }
                    }
                    else
                    {
                        // Discard pattern - pop the duplicated value
                        // Stack: [value, isResult] - need [isResult]
                        int tempSlot = AllocSynthLocal();
                        _builder.EmitByte(VMOpcode.STLOC, (byte)tempSlot);
                        Pop();
                        _builder.Emit(VMOpcode.POP);
                        Pop();
                        _builder.EmitByte(VMOpcode.LDLOC, (byte)tempSlot);
                        Push();
                    }
                }
            }
            else
            {
                throw new NotSupportedException(
                    $"VM does not support pattern kind {isPattern.Pattern.Kind()}.");
            }
        }

        private void CompileInterpolatedString(InterpolatedStringExpressionSyntax interpolated)
        {
            var format = new System.Text.StringBuilder();
            var valueCount = 0;
            foreach (var content in interpolated.Contents)
            {
                if (content is InterpolatedStringTextSyntax text)
                {
                    // Standard interpolated-string tokens retain doubled source braces,
                    // which are already the escaping required by string.Format.
                    format.Append(text.TextToken.ValueText);
                }
                else if (content is InterpolationSyntax interp)
                {
                    format.Append('{').Append(valueCount);
                    if (interp.AlignmentClause != null)
                    {
                        var alignment = _model.GetConstantValue(interp.AlignmentClause.Value);
                        if (!alignment.HasValue)
                            throw new NotSupportedException(
                                "VM interpolation alignment must be a compile-time constant.");

                        format.Append(',').Append(
                            Convert.ToInt32(
                                alignment.Value,
                                System.Globalization.CultureInfo.InvariantCulture)
                            .ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                    if (interp.FormatClause != null)
                        format.Append(':').Append(interp.FormatClause.FormatStringToken.ValueText);
                    format.Append('}');
                    valueCount++;
                }
            }

            var formatIndex = GetStringIndex(format.ToString());
            _builder.EmitU16(VMOpcode.LDC_STR, formatIndex);
            Push();

            foreach (var interpolation in interpolated.Contents.OfType<InterpolationSyntax>())
                CompileExpression(interpolation.Expression);

            var formatCallIndex = _callTable.AddStringFormat(valueCount);
            _builder.EmitCall(VMOpcode.CALL, formatCallIndex, (byte)(valueCount + 1));
            Pop(valueCount);
        }

        private void CompileConditionalAccess(ConditionalAccessExpressionSyntax condAccess)
        {
            int baseDepth = _stackDepth;
            CompileExpression(condAccess.Expression);

            int nullBranch = _builder.AllocLabel();
            int endLabel = _builder.AllocLabel();

            EmitConditionalNullGuard(nullBranch);
            CompileConditionalTail(condAccess.WhenNotNull, nullBranch);
            _builder.EmitBranch(VMOpcode.BR, endLabel);

            // Every null edge arrives with exactly the receiver that failed its test.
            _stackDepth = baseDepth + 1;
            _builder.MarkLabel(nullBranch);
            _builder.Emit(VMOpcode.POP);
            Pop();
            _builder.Emit(VMOpcode.LDC_NULL);
            Push();

            _builder.MarkLabel(endLabel);
            _stackDepth = baseDepth + 1;
        }

        private void EmitConditionalNullGuard(int nullBranch)
        {
            _builder.Emit(VMOpcode.DUP);
            Push();
            _builder.EmitBranch(VMOpcode.BRFALSE, nullBranch);
            Pop();
        }

        private void CompileConditionalTail(ExpressionSyntax expression, int nullBranch)
        {
            if (expression is ConditionalAccessExpressionSyntax nested)
            {
                CompileConditionalSegment(nested.Expression);
                EmitConditionalNullGuard(nullBranch);
                CompileConditionalTail(nested.WhenNotNull, nullBranch);
                return;
            }

            CompileConditionalSegment(expression);
        }

        /// <summary>
        /// Compiles a member/method binding with its receiver already on the VM stack.
        /// This is also used for each intermediate segment in a chained ?. expression.
        /// </summary>
        private void CompileConditionalSegment(ExpressionSyntax expression)
        {
            if (expression is MemberBindingExpressionSyntax memberBinding)
            {
                var symbol = _model.GetSymbolInfo(memberBinding).Symbol;
                if (symbol is IPropertySymbol prop)
                {
                    var propertyIndex = _callTable.AddPropertyGet(prop);
                    _builder.EmitCall(VMOpcode.CALL, propertyIndex, 1);
                    return;
                }
                if (symbol is IFieldSymbol field)
                {
                    var fieldIndex = _callTable.AddFieldGet(field);
                    _builder.EmitCall(VMOpcode.CALL, fieldIndex, 1);
                    return;
                }

                throw new NotSupportedException(
                    $"VM could not resolve conditional member binding '{memberBinding}'.");
            }

            if (expression is InvocationExpressionSyntax inv)
            {
                var method = _model.GetSymbolInfo(inv).Symbol as IMethodSymbol;
                if (method == null)
                    throw new NotSupportedException(
                        $"VM could not resolve conditional invocation '{inv}'.");

                var invocationOperation = _model.GetOperation(inv) as IInvocationOperation;
                int argumentCount = invocationOperation != null
                    ? EmitOperationArguments(method.Parameters, invocationOperation.Arguments)
                    : EmitSyntaxArguments(inv.ArgumentList.Arguments);

                int totalArgs = argumentCount + 1;
                var ctIdx = _callTable.AddInstanceMethod(method);
                if (method.ReturnsVoid)
                {
                    _builder.EmitCall(VMOpcode.CALLVOID, ctIdx, (byte)totalArgs);
                    Pop(totalArgs);
                    _builder.Emit(VMOpcode.LDC_NULL);
                    Push();
                }
                else
                {
                    _builder.EmitCall(VMOpcode.CALL, ctIdx, (byte)totalArgs);
                    Pop(totalArgs - 1);
                }
                return;
            }

            throw new NotSupportedException(
                $"VM does not support conditional access segment {expression.Kind()}.");
        }

        #endregion

        #region Helpers

        private bool ExpressionLeavesValue(ExpressionSyntax expr)
        {
            // Void method calls don't leave a value
            if (expr is InvocationExpressionSyntax inv)
            {
                var symbol = _model.GetSymbolInfo(inv).Symbol;
                if (symbol is IMethodSymbol method && method.ReturnsVoid)
                    return false;
                return true;
            }

            // Increment/decrement leave values
            if (expr is PrefixUnaryExpressionSyntax prefix)
            {
                return prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression
                    or SyntaxKind.UnaryMinusExpression or SyntaxKind.BitwiseNotExpression
                    or SyntaxKind.LogicalNotExpression or SyntaxKind.UnaryPlusExpression;
            }

            if (expr is PostfixUnaryExpressionSyntax postfix)
            {
                return postfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression;
            }

            // Most expressions leave values
            return true;
        }

        #endregion
    }
}
