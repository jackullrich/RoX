using System;
using Microsoft.CodeAnalysis;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace RoX.VMObfuscation
{
    public enum CallTableEntryKind
    {
        StaticMethod,
        InstanceMethod,
        VoidStaticMethod,
        VoidInstanceMethod,
        Constructor,
        PropertyGet,
        PropertySet,
        FieldGet,
        FieldSet,
        IndexerGet,
        IndexerSet,
        TypeOf,
        Cast,
        IsCheck,
        OperatorOverload,
        TypedArrayCreate,
        TypedArrayGet,
        TypedArraySet,
    }

    public sealed class CallTableEntry
    {
        public CallTableEntryKind Kind { get; init; }
        public string Key { get; init; } = "";
        public string LambdaCode { get; init; } = "";
        public int Index { get; set; }
    }

    public sealed partial class CallTableBuilder
    {
        private readonly Dictionary<string, CallTableEntry> _entries = new();
        private readonly Dictionary<string, VMBridgeMethod> _bridges = new();
        private readonly Compilation? _compilation;
        private readonly INamedTypeSymbol? _bridgeAccessContext;
        private int _nextIndex;

        public IReadOnlyDictionary<string, CallTableEntry> Entries => _entries;
        internal IReadOnlyCollection<VMBridgeMethod> Bridges => _bridges.Values;
        public int Count => _entries.Count;

        public CallTableBuilder()
        {
        }

        internal CallTableBuilder(Compilation compilation, INamedTypeSymbol bridgeAccessContext)
        {
            _compilation = compilation;
            _bridgeAccessContext = bridgeAccessContext;
        }

        public static string FormatType(ITypeSymbol type)
        {
            return VMBridgeSupport.FormatType(type);
        }

        private ushort AddEntry(CallTableEntryKind kind, string key, string lambda)
        {
            if (_entries.TryGetValue(key, out var existing))
                return (ushort)existing.Index;

            var entry = new CallTableEntry
            {
                Kind = kind,
                Key = key,
                LambdaCode = lambda,
                Index = _nextIndex++,
            };
            _entries[key] = entry;
            return (ushort)entry.Index;
        }

        private static string FormatMethodTypeArgs(IMethodSymbol method)
        {
            if (method.TypeArguments.Length == 0)
                return "";

            return "<" + string.Join(", ", method.TypeArguments.Select(FormatType)) + ">";
        }

        private VMBridgeMethod EnsureBridge(string key, INamedTypeSymbol hostType, string bodyCode)
        {
            var hostTypeName = FormatType(hostType);
            var bridgeKey = hostTypeName + "|" + key;
            if (_bridges.TryGetValue(bridgeKey, out var existing))
                return existing;

            var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(bridgeKey));
            var methodName = "__rox_vm_b_" + Convert.ToHexString(hashBytes, 0, 6);
            var source = $"internal static object {methodName}(object[] _a) {{ {bodyCode} }}";

            var bridge = new VMBridgeMethod
            {
                Key = bridgeKey,
                // The injector matches declarations, and a declaration is named by its
                // type parameters: a bridge reached as Base<Derived>.Bridge is declared
                // in Base<T>.
                HostTypeKey = FormatType(hostType.OriginalDefinition),
                HostTypeName = hostTypeName,
                MethodName = methodName,
                Source = source,
            };
            _bridges[bridgeKey] = bridge;
            return bridge;
        }

        private string? TryBuildBridgeLambda(
            string key,
            ISymbol symbol,
            string bodyCode,
            bool requiresBridge)
        {
            return TryBuildBridgeLambda(key, symbol, _ => bodyCode, requiresBridge);
        }

        private string? TryBuildBridgeLambda(
            string key,
            ISymbol symbol,
            Func<string, string> buildBody,
            bool requiresBridge)
        {
            if (!requiresBridge)
                return null;

            var target = VMBridgeSupport.FindBridgeTarget(
                symbol,
                _bridgeAccessContext,
                _compilation);
            if (target == null)
            {
                throw new NotSupportedException(
                    $"VM bridge host is not source-injectable for '{symbol.ToDisplayString()}'.");
            }

            var bodyCode = buildBody(FormatType(target.AccessType));
            var bridge = EnsureBridge(key, target.HostType, bodyCode);
            return $"(_a) => {bridge.HostTypeName}.{bridge.MethodName}(_a)";
        }

        /// <summary>
        /// Formats a type that a thunk spells out in place, in the generated data class
        /// rather than in a bridge. That class is top level, so it can name only types
        /// accessible from outside their declaring type: an array of a private nested
        /// type (`Entry[]`) cannot appear there. Named types reach a bridge through
        /// TryBuildBridgeLambda; anything else the data class cannot name fails closed,
        /// and the VM keeps the original method.
        /// </summary>
        private string FormatDirectType(ITypeSymbol type, string use)
        {
            if (!VMBridgeSupport.CanReferenceType(type, _compilation))
            {
                throw new NotSupportedException(
                    $"VM {use} thunk cannot name '{type.ToDisplayString()}' from generated code.");
            }

            return FormatType(type);
        }

        public ushort AddStaticMethod(IMethodSymbol method)
        {
            var containingType = FormatType(method.ContainingType);
            var paramTypes = new List<string>();
            foreach (var p in method.Parameters)
                paramTypes.Add(FormatType(p.Type));
            var returnType = FormatType(method.ReturnType);
            string typeArgs = FormatMethodTypeArgs(method);

            var key = $"SM:{containingType}.{method.Name}{typeArgs}({string.Join(",", paramTypes)})->{returnType}";

            var castArgs = new List<string>();
            for (int i = 0; i < method.Parameters.Length; i++)
                castArgs.Add(VMBridgeSupport.FormatArgument(method.Parameters[i], i));

            string directLambda;
            Func<string, string> buildBridgeBody;
            if (method.ReturnsVoid)
            {
                directLambda = $"(_a) => {{ {containingType}.{method.Name}{typeArgs}({string.Join(", ", castArgs)}); return null; }}";
                buildBridgeBody = accessType =>
                    $"{accessType}.{method.Name}{typeArgs}({string.Join(", ", castArgs)}); return null;";
            }
            else
            {
                directLambda = $"(_a) => (object){containingType}.{method.Name}{typeArgs}({string.Join(", ", castArgs)})";
                buildBridgeBody = accessType =>
                    $"return (object){accessType}.{method.Name}{typeArgs}({string.Join(", ", castArgs)});";
            }

            var lambda = TryBuildBridgeLambda(
                key,
                method,
                buildBridgeBody,
                VMBridgeSupport.RequiresBridge(method, _compilation)) ?? directLambda;
            return AddEntry(
                method.ReturnsVoid ? CallTableEntryKind.VoidStaticMethod : CallTableEntryKind.StaticMethod,
                key,
                lambda);
        }

        public ushort AddInstanceMethod(IMethodSymbol method)
        {
            var containingType = FormatType(method.ContainingType);
            var paramTypes = new List<string>();
            foreach (var p in method.Parameters)
                paramTypes.Add(FormatType(p.Type));
            var returnType = FormatType(method.ReturnType);
            string typeArgs = FormatMethodTypeArgs(method);

            var key = $"IM:{containingType}.{method.Name}{typeArgs}({string.Join(",", paramTypes)})->{returnType}";

            var castArgs = new List<string>();
            for (int i = 0; i < method.Parameters.Length; i++)
                castArgs.Add(VMBridgeSupport.FormatArgument(method.Parameters[i], i + 1));

            string directLambda;
            Func<string, string> buildBridgeBody;
            if (method.ReturnsVoid)
            {
                directLambda = $"(_a) => {{ (({containingType})_a[0]).{method.Name}{typeArgs}({string.Join(", ", castArgs)}); return null; }}";
                buildBridgeBody = accessType =>
                    $"(({accessType})_a[0]).{method.Name}{typeArgs}({string.Join(", ", castArgs)}); return null;";
            }
            else
            {
                directLambda = $"(_a) => (object)(({containingType})_a[0]).{method.Name}{typeArgs}({string.Join(", ", castArgs)})";
                buildBridgeBody = accessType =>
                    $"return (object)(({accessType})_a[0]).{method.Name}{typeArgs}({string.Join(", ", castArgs)});";
            }

            var lambda = TryBuildBridgeLambda(
                key,
                method,
                buildBridgeBody,
                VMBridgeSupport.RequiresBridge(method, _compilation)) ?? directLambda;
            return AddEntry(
                method.ReturnsVoid ? CallTableEntryKind.VoidInstanceMethod : CallTableEntryKind.InstanceMethod,
                key,
                lambda);
        }

        /// <summary>
        /// Invokes IEnumerator on the already-boxed enumerator object. Calling the
        /// concrete struct method through a cast would unbox a fresh copy on every
        /// iteration and lose MoveNext's mutation; interface dispatch mutates the
        /// single boxed enumerator stored in the VM local.
        /// </summary>
        public ushort AddBoxedEnumeratorMoveNext(ITypeSymbol enumeratorType)
        {
            var key = $"ENUM_MOVE:{FormatType(enumeratorType)}";
            const string lambda =
                "(_a) => (object)((global::System.Collections.IEnumerator)_a[0]).MoveNext()";
            return AddEntry(CallTableEntryKind.InstanceMethod, key, lambda);
        }

        public ushort AddBoxedEnumeratorCurrent(
            ITypeSymbol enumeratorType,
            ITypeSymbol currentType)
        {
            var currentTypeName = FormatType(currentType);
            var key = $"ENUM_CURRENT:{FormatType(enumeratorType)}->{currentTypeName}";
            var lambda =
                $"(_a) => (object)((global::System.Collections.Generic.IEnumerator<{currentTypeName}>)_a[0]).Current";
            return AddEntry(CallTableEntryKind.PropertyGet, key, lambda);
        }

        public ushort AddEnumeratorDispose(ITypeSymbol enumeratorType)
        {
            var key = $"ENUM_DISPOSE:{FormatType(enumeratorType)}";
            const string lambda =
                "(_a) => { if (_a[0] is global::System.IDisposable _d) _d.Dispose(); return null; }";
            return AddEntry(CallTableEntryKind.VoidInstanceMethod, key, lambda);
        }

        public ushort AddConstructor(IMethodSymbol ctor)
        {
            // The constructor thunk is a bare `new T(...)`. Required members can
            // only be set in an object initializer attached to that expression,
            // and the VM runs initializer assignments as separate setter calls.
            if (VMBridgeSupport.LeavesRequiredMembersUnset(ctor))
            {
                throw new NotSupportedException(
                    $"VM cannot construct '{ctor.ContainingType.ToDisplayString()}' because it has required members.");
            }

            var containingType = FormatType(ctor.ContainingType);
            var paramTypes = new List<string>();
            foreach (var p in ctor.Parameters)
                paramTypes.Add(FormatType(p.Type));

            var key = $"CTOR:{containingType}({string.Join(",", paramTypes)})";

            var castArgs = new List<string>();
            for (int i = 0; i < ctor.Parameters.Length; i++)
                castArgs.Add(VMBridgeSupport.FormatArgument(ctor.Parameters[i], i));

            var directLambda = $"(_a) => (object)new {containingType}({string.Join(", ", castArgs)})";
            var bridgeBody = $"return (object)new {containingType}({string.Join(", ", castArgs)});";
            var lambda = TryBuildBridgeLambda(
                key,
                ctor,
                bridgeBody,
                VMBridgeSupport.RequiresBridge(ctor, _compilation)) ?? directLambda;
            return AddEntry(CallTableEntryKind.Constructor, key, lambda);
        }

        public ushort AddPropertyGet(IPropertySymbol prop)
        {
            // Indexers have Name == "this[]" which is not valid in dotted access syntax.
            // Redirect to indexer-specific methods.
            if (prop.IsIndexer && prop.Parameters.Length > 0)
                return AddIndexerGet(prop);

            var containingType = FormatType(prop.ContainingType);
            var propType = FormatType(prop.Type);

            var key = $"PG:{containingType}.{prop.Name}->{propType}";

            string directLambda;
            Func<string, string> buildBridgeBody;
            if (prop.IsStatic)
            {
                directLambda = $"(_a) => (object){containingType}.{prop.Name}";
                buildBridgeBody = accessType => $"return (object){accessType}.{prop.Name};";
            }
            else
            {
                directLambda = $"(_a) => (object)(({containingType})_a[0]).{prop.Name}";
                buildBridgeBody = accessType =>
                    $"return (object)(({accessType})_a[0]).{prop.Name};";
            }

            var bridgeSymbol = (ISymbol?)prop.GetMethod ?? prop;
            var lambda = TryBuildBridgeLambda(
                key,
                bridgeSymbol,
                buildBridgeBody,
                VMBridgeSupport.RequiresBridge(prop, isSetter: false, _compilation)) ?? directLambda;
            return AddEntry(CallTableEntryKind.PropertyGet, key, lambda);
        }

        public ushort AddPropertySet(IPropertySymbol prop)
        {
            // Indexers have Name == "this[]" which is not valid in dotted access syntax.
            // Redirect to indexer-specific methods.
            if (prop.IsIndexer && prop.Parameters.Length > 0)
                return AddIndexerSet(prop);

            // An init accessor is only callable from an object initializer or the
            // type's own constructor, never from a setter thunk.
            if (prop.SetMethod is { IsInitOnly: true })
            {
                throw new NotSupportedException(
                    $"VM cannot assign init-only property '{prop.ToDisplayString()}'.");
            }

            var containingType = FormatType(prop.ContainingType);
            var propType = FormatType(prop.Type);

            var key = $"PS:{containingType}.{prop.Name}<-{propType}";

            string directLambda;
            Func<string, string> buildBridgeBody;
            if (prop.IsStatic)
            {
                directLambda = $"(_a) => {{ {containingType}.{prop.Name} = ({propType})_a[0]; return null; }}";
                buildBridgeBody = accessType =>
                    $"{accessType}.{prop.Name} = ({propType})_a[0]; return null;";
            }
            else
            {
                directLambda = $"(_a) => {{ (({containingType})_a[0]).{prop.Name} = ({propType})_a[1]; return null; }}";
                buildBridgeBody = accessType =>
                    $"(({accessType})_a[0]).{prop.Name} = ({propType})_a[1]; return null;";
            }

            var bridgeSymbol = (ISymbol?)prop.SetMethod ?? prop;
            var lambda = TryBuildBridgeLambda(
                key,
                bridgeSymbol,
                buildBridgeBody,
                VMBridgeSupport.RequiresBridge(prop, isSetter: true, _compilation)) ?? directLambda;
            return AddEntry(CallTableEntryKind.PropertySet, key, lambda);
        }

        public ushort AddFieldGet(IFieldSymbol field)
        {
            var containingType = FormatType(field.ContainingType);
            var fieldType = FormatType(field.Type);

            var key = $"FG:{containingType}.{field.Name}->{fieldType}";

            string directLambda;
            Func<string, string> buildBridgeBody;
            if (field.IsStatic)
            {
                directLambda = $"(_a) => (object){containingType}.{field.Name}";
                buildBridgeBody = accessType => $"return (object){accessType}.{field.Name};";
            }
            else
            {
                directLambda = $"(_a) => (object)(({containingType})_a[0]).{field.Name}";
                buildBridgeBody = accessType =>
                    $"return (object)(({accessType})_a[0]).{field.Name};";
            }

            var lambda = TryBuildBridgeLambda(
                key,
                field,
                buildBridgeBody,
                VMBridgeSupport.RequiresBridge(field, _compilation)) ?? directLambda;
            return AddEntry(CallTableEntryKind.FieldGet, key, lambda);
        }

        public ushort AddFieldSet(IFieldSymbol field)
        {
            var containingType = FormatType(field.ContainingType);
            var fieldType = FormatType(field.Type);

            var key = $"FS:{containingType}.{field.Name}<-{fieldType}";

            string directLambda;
            Func<string, string> buildBridgeBody;
            if (field.IsStatic)
            {
                directLambda = $"(_a) => {{ {containingType}.{field.Name} = ({fieldType})_a[0]; return null; }}";
                buildBridgeBody = accessType =>
                    $"{accessType}.{field.Name} = ({fieldType})_a[0]; return null;";
            }
            else
            {
                directLambda = $"(_a) => {{ (({containingType})_a[0]).{field.Name} = ({fieldType})_a[1]; return null; }}";
                buildBridgeBody = accessType =>
                    $"(({accessType})_a[0]).{field.Name} = ({fieldType})_a[1]; return null;";
            }

            var lambda = TryBuildBridgeLambda(
                key,
                field,
                buildBridgeBody,
                VMBridgeSupport.RequiresBridge(field, _compilation)) ?? directLambda;
            return AddEntry(CallTableEntryKind.FieldSet, key, lambda);
        }

        public ushort AddIndexerGet(IPropertySymbol prop)
        {
            return AddIndexerGet(prop.ContainingType, prop.Parameters[0].Type, prop.Type, prop);
        }

        public ushort AddIndexerGet(ITypeSymbol containerType, ITypeSymbol keyType, ITypeSymbol valueType)
        {
            return AddIndexerGet(containerType, keyType, valueType, null);
        }

        private ushort AddIndexerGet(ITypeSymbol containerType, ITypeSymbol keyType, ITypeSymbol valueType, IPropertySymbol? prop)
        {
            var ct = FormatType(containerType);
            var kt = FormatType(keyType);
            var vt = FormatType(valueType);

            var key = $"IG:{ct}[{kt}]->{vt}";
            var directLambda = $"(_a) => (object)(({ct})_a[0])[({kt})_a[1]]";
            Func<string, string> buildBridgeBody = accessType =>
                $"return (object)(({accessType})_a[0])[({kt})_a[1]];";
            ISymbol bridgeSymbol = prop == null
                ? containerType
                : (ISymbol?)prop.GetMethod ?? prop;
            var lambda = TryBuildBridgeLambda(
                key,
                bridgeSymbol,
                buildBridgeBody,
                prop != null
                    ? VMBridgeSupport.RequiresBridge(prop, isSetter: false, _compilation)
                    : !VMBridgeSupport.CanReferenceType(containerType, _compilation)
                      || !VMBridgeSupport.CanReferenceType(keyType, _compilation)
                      || !VMBridgeSupport.CanReferenceType(valueType, _compilation)) ?? directLambda;
            return AddEntry(CallTableEntryKind.IndexerGet, key, lambda);
        }

        public ushort AddIndexerSet(IPropertySymbol prop)
        {
            return AddIndexerSet(prop.ContainingType, prop.Parameters[0].Type, prop.Type, prop);
        }

        public ushort AddIndexerSet(ITypeSymbol containerType, ITypeSymbol keyType, ITypeSymbol valueType)
        {
            return AddIndexerSet(containerType, keyType, valueType, null);
        }

        private ushort AddIndexerSet(ITypeSymbol containerType, ITypeSymbol keyType, ITypeSymbol valueType, IPropertySymbol? prop)
        {
            var ct = FormatType(containerType);
            var kt = FormatType(keyType);
            var vt = FormatType(valueType);

            var key = $"IS:{ct}[{kt}]<-{vt}";
            var directLambda = $"(_a) => {{ (({ct})_a[0])[({kt})_a[1]] = ({vt})_a[2]; return null; }}";
            Func<string, string> buildBridgeBody = accessType =>
                $"(({accessType})_a[0])[({kt})_a[1]] = ({vt})_a[2]; return null;";
            ISymbol bridgeSymbol = prop == null
                ? containerType
                : (ISymbol?)prop.SetMethod ?? prop;
            var lambda = TryBuildBridgeLambda(
                key,
                bridgeSymbol,
                buildBridgeBody,
                prop != null
                    ? VMBridgeSupport.RequiresBridge(prop, isSetter: true, _compilation)
                    : !VMBridgeSupport.CanReferenceType(containerType, _compilation)
                      || !VMBridgeSupport.CanReferenceType(keyType, _compilation)
                      || !VMBridgeSupport.CanReferenceType(valueType, _compilation)) ?? directLambda;
            return AddEntry(CallTableEntryKind.IndexerSet, key, lambda);
        }

        public ushort AddTypeOf(ITypeSymbol type)
        {
            var typeName = type is INamedTypeSymbol
                ? FormatType(type)
                : FormatDirectType(type, "type operation");
            var key = $"TYPEOF:{typeName}";
            if (_entries.TryGetValue(key, out var existing))
                return (ushort)existing.Index;

            var directLambda = $"(_a) => (object)typeof({typeName})";
            var bridgeBody = $"return (object)typeof({typeName});";
            var lambda = type is INamedTypeSymbol namedType
                ? TryBuildBridgeLambda(
                    key,
                    namedType,
                    bridgeBody,
                    !VMBridgeSupport.CanReferenceType(type, _compilation)) ?? directLambda
                : directLambda;

            var entry = new CallTableEntry
            {
                Kind = CallTableEntryKind.TypeOf,
                Key = key,
                LambdaCode = lambda,
                Index = _nextIndex++,
            };
            _entries[key] = entry;
            return (ushort)entry.Index;
        }

        public ushort AddCast(ITypeSymbol targetType)
        {
            var typeName = targetType is INamedTypeSymbol
                ? FormatType(targetType)
                : FormatDirectType(targetType, "type operation");
            var key = $"CAST:{typeName}";
            if (_entries.TryGetValue(key, out var existing))
                return (ushort)existing.Index;

            var directLambda = $"(_a) => (object)({typeName})_a[0]";
            var bridgeBody = $"return (object)({typeName})_a[0];";
            var lambda = targetType is INamedTypeSymbol namedType
                ? TryBuildBridgeLambda(
                    key,
                    namedType,
                    bridgeBody,
                    !VMBridgeSupport.CanReferenceType(targetType, _compilation)) ?? directLambda
                : directLambda;

            var entry = new CallTableEntry
            {
                Kind = CallTableEntryKind.Cast,
                Key = key,
                LambdaCode = lambda,
                Index = _nextIndex++,
            };
            _entries[key] = entry;
            return (ushort)entry.Index;
        }

        public ushort AddUserDefinedConversion(IMethodSymbol conversionOperator)
        {
            var parameterType = conversionOperator.Parameters[0].Type;
            VMBridgeSupport.EnsureBoxable(parameterType, conversionOperator);
            VMBridgeSupport.EnsureBoxable(conversionOperator.ReturnType, conversionOperator);

            var sourceType = FormatType(parameterType);
            var targetType = FormatType(conversionOperator.ReturnType);
            var key = $"UDC:{FormatType(conversionOperator.ContainingType)}.{conversionOperator.Name}({sourceType})->{targetType}";

            // An operator cannot be called by name. Casting between exactly its
            // own parameter and return types makes it the most specific candidate,
            // so the thunk binds to the operator the original expression used.
            var conversion = $"(object)({targetType})({sourceType})_a[0]";
            var lambda = TryBuildBridgeLambda(
                key,
                conversionOperator,
                $"return {conversion};",
                VMBridgeSupport.RequiresBridge(conversionOperator, _compilation)) ?? $"(_a) => {conversion}";
            return AddEntry(CallTableEntryKind.StaticMethod, key, lambda);
        }

        public ushort AddAsCast(ITypeSymbol targetType)
        {
            var typeName = targetType is INamedTypeSymbol
                ? FormatType(targetType)
                : FormatDirectType(targetType, "type operation");
            var key = $"AS:{typeName}";
            if (_entries.TryGetValue(key, out var existing))
                return (ushort)existing.Index;

            var directLambda = $"(_a) => (_a[0] is {typeName}) ? (object)({typeName})_a[0] : null";
            var bridgeBody = $"return (_a[0] is {typeName}) ? (object)({typeName})_a[0] : null;";
            var lambda = targetType is INamedTypeSymbol namedType
                ? TryBuildBridgeLambda(
                    key,
                    namedType,
                    bridgeBody,
                    !VMBridgeSupport.CanReferenceType(targetType, _compilation)) ?? directLambda
                : directLambda;

            var entry = new CallTableEntry
            {
                Kind = CallTableEntryKind.Cast,
                Key = key,
                LambdaCode = lambda,
                Index = _nextIndex++,
            };
            _entries[key] = entry;
            return (ushort)entry.Index;
        }

        public ushort AddIsCheck(ITypeSymbol targetType)
        {
            var typeName = targetType is INamedTypeSymbol
                ? FormatType(targetType)
                : FormatDirectType(targetType, "type operation");
            var key = $"IS:{typeName}";
            if (_entries.TryGetValue(key, out var existing))
                return (ushort)existing.Index;

            var directLambda = $"(_a) => (object)(_a[0] is {typeName})";
            var bridgeBody = $"return (object)(_a[0] is {typeName});";
            var lambda = targetType is INamedTypeSymbol namedType
                ? TryBuildBridgeLambda(
                    key,
                    namedType,
                    bridgeBody,
                    !VMBridgeSupport.CanReferenceType(targetType, _compilation)) ?? directLambda
                : directLambda;

            var entry = new CallTableEntry
            {
                Kind = CallTableEntryKind.IsCheck,
                Key = key,
                LambdaCode = lambda,
                Index = _nextIndex++,
            };
            _entries[key] = entry;
            return (ushort)entry.Index;
        }

        public ushort AddTypedArrayCreate(ITypeSymbol elementType)
        {
            var typeName = FormatDirectType(elementType, "array creation");
            var key = $"ARR_NEW:{typeName}";
            if (_entries.TryGetValue(key, out var existing))
                return (ushort)existing.Index;

            var lambda = $"(_a) => (object)new {typeName}[(int)_a[0]]";

            var entry = new CallTableEntry
            {
                Kind = CallTableEntryKind.TypedArrayCreate,
                Key = key,
                LambdaCode = lambda,
                Index = _nextIndex++,
            };
            _entries[key] = entry;
            return (ushort)entry.Index;
        }

        public ushort AddTypedArrayGet(ITypeSymbol elementType)
        {
            var typeName = FormatDirectType(elementType, "array element");
            var key = $"ARR_GET:{typeName}";
            if (_entries.TryGetValue(key, out var existing))
                return (ushort)existing.Index;

            var lambda = $"(_a) => (object)(({typeName}[])_a[0])[(int)_a[1]]";

            var entry = new CallTableEntry
            {
                Kind = CallTableEntryKind.TypedArrayGet,
                Key = key,
                LambdaCode = lambda,
                Index = _nextIndex++,
            };
            _entries[key] = entry;
            return (ushort)entry.Index;
        }

        public ushort AddTypedArraySet(ITypeSymbol elementType)
        {
            var typeName = FormatDirectType(elementType, "array element");
            var key = $"ARR_SET:{typeName}";
            if (_entries.TryGetValue(key, out var existing))
                return (ushort)existing.Index;

            var lambda = $"(_a) => {{ (({typeName}[])_a[0])[(int)_a[1]] = ({typeName})_a[2]; return null; }}";

            var entry = new CallTableEntry
            {
                Kind = CallTableEntryKind.TypedArraySet,
                Key = key,
                LambdaCode = lambda,
                Index = _nextIndex++,
            };
            _entries[key] = entry;
            return (ushort)entry.Index;
        }

        public ushort AddStringConcat(int argCount)
        {
            var key = $"STR_CONCAT:{argCount}";
            if (_entries.TryGetValue(key, out var existing))
                return (ushort)existing.Index;

            var castArgs = new List<string>();
            for (int i = 0; i < argCount; i++)
                castArgs.Add($"(string)_a[{i}]");

            string lambda;
            if (argCount <= 4)
                lambda = $"(_a) => (object)string.Concat({string.Join(", ", castArgs)})";
            else
                lambda = $"(_a) => (object)string.Concat(new string[] {{ {string.Join(", ", castArgs)} }})";

            var entry = new CallTableEntry
            {
                Kind = CallTableEntryKind.StaticMethod,
                Key = key,
                LambdaCode = lambda,
                Index = _nextIndex++,
            };
            _entries[key] = entry;
            return (ushort)entry.Index;
        }

        public ushort AddObjectStringConcat(int argCount)
        {
            var key = $"OBJ_STR_CONCAT:{argCount}";
            if (_entries.TryGetValue(key, out var existing))
                return (ushort)existing.Index;

            var args = new List<string>();
            for (int i = 0; i < argCount; i++)
                args.Add($"_a[{i}]");

            string lambda;
            if (argCount <= 3)
                lambda = $"(_a) => (object)string.Concat({string.Join(", ", args)})";
            else
                lambda = $"(_a) => (object)string.Concat(new object[] {{ {string.Join(", ", args)} }})";

            var entry = new CallTableEntry
            {
                Kind = CallTableEntryKind.StaticMethod,
                Key = key,
                LambdaCode = lambda,
                Index = _nextIndex++,
            };
            _entries[key] = entry;
            return (ushort)entry.Index;
        }

        public ushort AddStringFormat(int valueCount)
        {
            var key = $"STR_FORMAT:{valueCount}";
            if (_entries.TryGetValue(key, out var existing))
                return (ushort)existing.Index;

            var values = Enumerable.Range(0, valueCount)
                .Select(index => $"_a[{index + 1}]");
            var lambda =
                $"(_a) => (object)string.Format((string)_a[0], new object[] {{ {string.Join(", ", values)} }})";

            var entry = new CallTableEntry
            {
                Kind = CallTableEntryKind.StaticMethod,
                Key = key,
                LambdaCode = lambda,
                Index = _nextIndex++,
            };
            _entries[key] = entry;
            return (ushort)entry.Index;
        }

        public ushort AddDefaultValue(ITypeSymbol type)
        {
            var typeName = FormatDirectType(type, "default value");
            var key = $"DEFAULT:{typeName}";
            if (_entries.TryGetValue(key, out var existing))
                return (ushort)existing.Index;

            var lambda = $"(_a) => (object)default({typeName})";

            var entry = new CallTableEntry
            {
                Kind = CallTableEntryKind.StaticMethod,
                Key = key,
                LambdaCode = lambda,
                Index = _nextIndex++,
            };
            _entries[key] = entry;
            return (ushort)entry.Index;
        }

        public ushort AddEnumConstant(ITypeSymbol enumType, object value)
        {
            var typeName = FormatType(enumType);
            var underlyingType = (enumType as INamedTypeSymbol)?.EnumUnderlyingType
                ?? throw new InvalidOperationException($"Type '{typeName}' is not an enum.");
            var underlyingTypeName = FormatType(underlyingType);
            var valueText = Convert.ToString(value, CultureInfo.InvariantCulture)
                ?? throw new InvalidOperationException($"Could not format enum value for '{typeName}'.");
            var escapedValue = valueText.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal);

            var key = $"ENUM:{typeName}:{underlyingTypeName}:{valueText}";
            if (_entries.TryGetValue(key, out var existing))
                return (ushort)existing.Index;

            var expression =
                $"System.Enum.ToObject(typeof({typeName}), System.Convert.ChangeType(\"{escapedValue}\", typeof({underlyingTypeName}), System.Globalization.CultureInfo.InvariantCulture))";
            var directLambda = $"(_a) => (object){expression}";
            var bridgeBody = $"return (object){expression};";
            var lambda = enumType is INamedTypeSymbol namedType
                ? TryBuildBridgeLambda(
                    key,
                    namedType,
                    bridgeBody,
                    !VMBridgeSupport.CanReferenceType(enumType, _compilation)) ?? directLambda
                : directLambda;

            return AddEntry(CallTableEntryKind.StaticMethod, key, lambda);
        }

        private static readonly Dictionary<string, string> BinaryOperatorTokens = new()
        {
            ["op_Addition"] = "+",
            ["op_Subtraction"] = "-",
            ["op_Multiply"] = "*",
            ["op_Division"] = "/",
            ["op_Modulus"] = "%",
            ["op_BitwiseAnd"] = "&",
            ["op_BitwiseOr"] = "|",
            ["op_ExclusiveOr"] = "^",
            ["op_LeftShift"] = "<<",
            ["op_RightShift"] = ">>",
            ["op_Equality"] = "==",
            ["op_Inequality"] = "!=",
            ["op_LessThan"] = "<",
            ["op_GreaterThan"] = ">",
            ["op_LessThanOrEqual"] = "<=",
            ["op_GreaterThanOrEqual"] = ">=",
        };

        private static readonly Dictionary<string, string> UnaryOperatorTokens = new()
        {
            ["op_UnaryNegation"] = "-",
            ["op_UnaryPlus"] = "+",
            ["op_LogicalNot"] = "!",
            ["op_OnesComplement"] = "~",
        };

        public ushort AddBinaryOperator(IMethodSymbol opMethod)
        {
            if (!BinaryOperatorTokens.TryGetValue(opMethod.Name, out var opToken))
                return AddStaticMethod(opMethod);

            // Operator thunks spell their operand types in the data class and have no
            // bridge form, so an operator the data class cannot reach fails closed.
            RequireDirectOperator(opMethod);
            var leftType = FormatDirectType(opMethod.Parameters[0].Type, "operator");
            var rightType = FormatDirectType(opMethod.Parameters[1].Type, "operator");
            var returnType = FormatDirectType(opMethod.ReturnType, "operator");

            var key = $"BINOP:{leftType}{opToken}{rightType}->{returnType}";
            if (_entries.TryGetValue(key, out var existing))
                return (ushort)existing.Index;

            var lambda = $"(_a) => (object)((({leftType})_a[0]) {opToken} (({rightType})_a[1]))";

            var entry = new CallTableEntry
            {
                Kind = CallTableEntryKind.OperatorOverload,
                Key = key,
                LambdaCode = lambda,
                Index = _nextIndex++,
            };
            _entries[key] = entry;
            return (ushort)entry.Index;
        }

        private void RequireDirectOperator(IMethodSymbol opMethod)
        {
            if (VMBridgeSupport.RequiresBridge(opMethod, _compilation))
            {
                throw new NotSupportedException(
                    $"VM operator thunk cannot call '{opMethod.ToDisplayString()}' from generated code.");
            }
        }

        public ushort AddUnaryOperator(IMethodSymbol opMethod)
        {
            RequireDirectOperator(opMethod);
            var operandType = FormatDirectType(opMethod.Parameters[0].Type, "operator");
            var returnType = FormatDirectType(opMethod.ReturnType, "operator");

            string lambda;
            string keyPrefix;

            if (opMethod.Name == "op_Increment")
            {
                keyPrefix = "UNOP:++";
                var key = $"{keyPrefix}{operandType}->{returnType}";
                if (_entries.TryGetValue(key, out var ex))
                    return (ushort)ex.Index;
                lambda = $"(_a) => {{ var _v = ({operandType})_a[0]; return (object)(++_v); }}";
                var entry = new CallTableEntry
                {
                    Kind = CallTableEntryKind.OperatorOverload,
                    Key = key,
                    LambdaCode = lambda,
                    Index = _nextIndex++,
                };
                _entries[key] = entry;
                return (ushort)entry.Index;
            }

            if (opMethod.Name == "op_Decrement")
            {
                keyPrefix = "UNOP:--";
                var key = $"{keyPrefix}{operandType}->{returnType}";
                if (_entries.TryGetValue(key, out var ex))
                    return (ushort)ex.Index;
                lambda = $"(_a) => {{ var _v = ({operandType})_a[0]; return (object)(--_v); }}";
                var entry = new CallTableEntry
                {
                    Kind = CallTableEntryKind.OperatorOverload,
                    Key = key,
                    LambdaCode = lambda,
                    Index = _nextIndex++,
                };
                _entries[key] = entry;
                return (ushort)entry.Index;
            }

            if (!UnaryOperatorTokens.TryGetValue(opMethod.Name, out var opToken))
                return AddStaticMethod(opMethod);

            {
                var key = $"UNOP:{opToken}{operandType}->{returnType}";
                if (_entries.TryGetValue(key, out var ex))
                    return (ushort)ex.Index;
                lambda = $"(_a) => (object)({opToken}(({operandType})_a[0]))";
                var entry = new CallTableEntry
                {
                    Kind = CallTableEntryKind.OperatorOverload,
                    Key = key,
                    LambdaCode = lambda,
                    Index = _nextIndex++,
                };
                _entries[key] = entry;
                return (ushort)entry.Index;
            }
        }

        public ushort AddExtensionMethod(IMethodSymbol reducedMethod, ITypeSymbol? receiverType)
        {
            var containingType = FormatType(reducedMethod.ContainingType);
            var methodName = reducedMethod.Name;

            // The receiver expression can have a type the data class cannot name (a
            // private nested class deriving from the extension's parameter type). Its
            // conversion to the parameter type is identity, reference or boxing, so the
            // parameter type is an equivalent cast.
            if (receiverType != null
                && !VMBridgeSupport.CanReferenceType(receiverType, _compilation)
                && reducedMethod.ReceiverType != null)
            {
                receiverType = reducedMethod.ReceiverType;
            }

            string receiverTypeName;
            if (receiverType != null)
                receiverTypeName = FormatDirectType(receiverType, "extension receiver");
            else if (reducedMethod.ReducedFrom != null && reducedMethod.ReducedFrom.Parameters.Length > 0)
                receiverTypeName = FormatType(reducedMethod.ReducedFrom.Parameters[0].Type);
            else
                receiverTypeName = "object";

            var paramTypes = new List<string> { receiverTypeName };
            foreach (var p in reducedMethod.Parameters)
                paramTypes.Add(FormatType(p.Type));
            var returnType = FormatType(reducedMethod.ReturnType);

            string typeArgs = "";
            if (reducedMethod.TypeArguments.Length > 0)
                typeArgs = "<" + string.Join(", ", reducedMethod.TypeArguments.Select(FormatType)) + ">";

            var key = $"EXT:{containingType}.{methodName}{typeArgs}({string.Join(",", paramTypes)})->{returnType}";

            var castArgs = new List<string>();
            castArgs.Add($"({receiverTypeName})_a[0]");
            for (int i = 0; i < reducedMethod.Parameters.Length; i++)
                castArgs.Add(VMBridgeSupport.FormatArgument(reducedMethod.Parameters[i], i + 1));

            string directLambda;
            string bridgeBody;
            if (reducedMethod.ReturnsVoid)
            {
                directLambda = $"(_a) => {{ {containingType}.{methodName}{typeArgs}({string.Join(", ", castArgs)}); return null; }}";
                bridgeBody = $"{containingType}.{methodName}{typeArgs}({string.Join(", ", castArgs)}); return null;";
            }
            else
            {
                directLambda = $"(_a) => (object){containingType}.{methodName}{typeArgs}({string.Join(", ", castArgs)})";
                bridgeBody = $"return (object){containingType}.{methodName}{typeArgs}({string.Join(", ", castArgs)});";
            }

            var lambda = TryBuildBridgeLambda(
                key,
                reducedMethod,
                bridgeBody,
                VMBridgeSupport.RequiresBridge(reducedMethod, _compilation)) ?? directLambda;
            return AddEntry(
                reducedMethod.ReturnsVoid ? CallTableEntryKind.VoidStaticMethod : CallTableEntryKind.StaticMethod,
                key,
                lambda);
        }

        public List<CallTableEntry> GetOrderedEntries()
        {
            var list = new List<CallTableEntry>(_entries.Values);
            list.Sort((a, b) => a.Index.CompareTo(b.Index));
            return list;
        }
    }
}
