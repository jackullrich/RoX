using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace RoX.DelegateProxy
{
    internal readonly struct ProxyTableRoute
    {
        public string AccessorName { get; }
        public int Seed { get; }

        public ProxyTableRoute(string accessorName, int seed)
        {
            AccessorName = accessorName;
            Seed = seed;
        }
    }

    /// <summary>
    /// Plans the computed call tables of one project: which call sites go through a
    /// table, how callees are grouped and laid out, and the seed constant each call
    /// site passes.
    ///
    /// Typing is exact. Callees are grouped by their complete thunk signature and
    /// every group gets its own generated delegate type and its own array of that
    /// type, so no slot is ever cast, boxed or invoked dynamically. A slot holds the
    /// thunk of a callee (each callee has one slot plus possibly aliases) or a decoy
    /// thunk that only throws and that no seed resolves to.
    ///
    /// Tables are filled lazily by their accessor, never by a type initializer, so a
    /// call from another type's static constructor or field initializer finds the
    /// table ready.
    /// </summary>
    internal sealed class ProxyTablePlan
    {
        private const int MixedTableProbability = 50;
        private const int MinAliasSlots = 1;
        private const int MaxAliasSlots = 3;
        private const int MinDecoySlots = 1;
        private const int MaxDecoySlots = 3;

        private const string NoInliningAttribute =
            "[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]";

        private sealed class Slot
        {
            // Null for a decoy.
            public string? MethodKey { get; }
            public string ThunkName { get; }

            public Slot(string? methodKey, string thunkName)
            {
                MethodKey = methodKey;
                ThunkName = thunkName;
            }
        }

        private sealed class Group
        {
            public string Name { get; }
            public string ReturnType { get; }
            public List<string> ParameterTypes { get; }
            public List<string> Callees { get; } = new();
            public List<Slot> Slots { get; } = new();
            public Dictionary<string, List<int>> CalleeSlots { get; } = new();
            public List<string> DecoyThunkNames { get; } = new();
            public List<int> FillOrder { get; set; } = new();
            public int Salt { get; set; }

            public Group(string name, string returnType, List<string> parameterTypes)
            {
                Name = name;
                ReturnType = returnType;
                ParameterTypes = parameterTypes;
            }

            public string DelegateName => Name + "_D";
            public string FieldName => Name + "_F";
            public string InitializerName => Name + "_I";
        }

        private readonly List<Group> _groups;
        private readonly Dictionary<(DocumentId Document, int SpanStart), ProxyTableRoute> _routes;
        private readonly HashSet<string> _directKeys;
        private readonly HashSet<string> _tabledKeys;
        private readonly IReadOnlyDictionary<string, CollectedInvocation> _uniqueMethods;
        private readonly IReadOnlyDictionary<string, string> _proxyNames;
        private readonly ProxyIndexResolver _resolver;
        private readonly string _resolverName;

        public int FallbackCount { get; }
        public int GroupCount => _groups.Count;
        public int SlotCount => _groups.Sum(group => group.Slots.Count);

        private ProxyTablePlan(
            List<Group> groups,
            Dictionary<(DocumentId, int), ProxyTableRoute> routes,
            HashSet<string> directKeys,
            HashSet<string> tabledKeys,
            IReadOnlyDictionary<string, CollectedInvocation> uniqueMethods,
            IReadOnlyDictionary<string, string> proxyNames,
            ProxyIndexResolver resolver,
            string resolverName,
            int fallbackCount)
        {
            _groups = groups;
            _routes = routes;
            _directKeys = directKeys;
            _tabledKeys = tabledKeys;
            _uniqueMethods = uniqueMethods;
            _proxyNames = proxyNames;
            _resolver = resolver;
            _resolverName = resolverName;
            FallbackCount = fallbackCount;
        }

        /// <summary>
        /// Returns null when no call site ends up routed through a table; the caller
        /// then emits the direct shape for everything.
        /// </summary>
        public static ProxyTablePlan? Create(
            DelegateProxyProfile profile,
            Dictionary<DocumentId, Dictionary<int, CollectedInvocation>> perDoc,
            IReadOnlyDictionary<string, CollectedInvocation> uniqueMethods,
            IReadOnlyDictionary<string, string> proxyNames,
            Func<ProxyIndexResolver>? resolverFactory = null)
        {
            if (profile == DelegateProxyProfile.Direct)
                return null;

            // Phase 1: choose a shape per call site. Compatibility is decided once per
            // callee from its representative, so all sites of a callee agree on it.
            var directKeys = new HashSet<string>(StringComparer.Ordinal);
            var tableSites = new List<(DocumentId Document, int SpanStart, string MethodKey)>();

            foreach (var (docId, collected) in perDoc)
            {
                foreach (var (spanStart, inv) in collected)
                {
                    bool viaTable = uniqueMethods[inv.MethodKey].TableCompatible
                        && (profile == DelegateProxyProfile.Table || RNG.Roll(MixedTableProbability));

                    if (viaTable)
                        tableSites.Add((docId, spanStart, inv.MethodKey));
                    else
                        directKeys.Add(inv.MethodKey);
                }
            }

            if (tableSites.Count == 0)
                return null;

            var usedNames = new HashSet<string>(proxyNames.Values, StringComparer.Ordinal);

            // Phase 2: group callees by exact thunk signature and lay out each table.
            var groups = new List<Group>();
            var groupsBySignature = new Dictionary<string, Group>(StringComparer.Ordinal);
            var groupByCallee = new Dictionary<string, Group>(StringComparer.Ordinal);

            foreach (var (_, _, methodKey) in tableSites)
            {
                if (groupByCallee.ContainsKey(methodKey))
                    continue;

                var inv = uniqueMethods[methodKey];
                var returnType = DelegateProxyPass.GetThunkReturnType(inv);
                var parameterTypes = DelegateProxyPass.GetThunkParameterTypes(inv);
                var signatureKey = BuildSignatureKey(returnType, parameterTypes);

                if (!groupsBySignature.TryGetValue(signatureKey, out var group))
                {
                    group = new Group(NewName(usedNames), returnType, parameterTypes);
                    groupsBySignature[signatureKey] = group;
                    groups.Add(group);
                }

                group.Callees.Add(methodKey);
                groupByCallee[methodKey] = group;
            }

            var resolver = resolverFactory?.Invoke() ?? ProxyIndexResolver.Create();
            var resolverName = NewName(usedNames);

            foreach (var group in groups)
                LayOut(group, proxyNames, usedNames);

            // Phase 3: give every table call site a verified seed for a slot of its
            // callee, or send the site back to the direct shape.
            var routes = new Dictionary<(DocumentId, int), ProxyTableRoute>();
            int fallbackCount = 0;

            foreach (var (docId, spanStart, methodKey) in tableSites)
            {
                var group = groupByCallee[methodKey];

                if (TryFindSeed(resolver, group, methodKey, out int seed))
                {
                    routes[(docId, spanStart)] = new ProxyTableRoute(group.Name, seed);
                }
                else
                {
                    directKeys.Add(methodKey);
                    fallbackCount++;
                }
            }

            if (routes.Count == 0)
                return null;

            return new ProxyTablePlan(
                groups,
                routes,
                directKeys,
                new HashSet<string>(groupByCallee.Keys, StringComparer.Ordinal),
                uniqueMethods,
                proxyNames,
                resolver,
                resolverName,
                fallbackCount);
        }

        public bool TryGetRoute(DocumentId documentId, int spanStart, out ProxyTableRoute route)
            => _routes.TryGetValue((documentId, spanStart), out route);

        /// <summary>
        /// True when at least one call site of the callee uses the direct shape and so
        /// needs the full wrapper (which already contains the thunk).
        /// </summary>
        public bool NeedsDirectWrapper(string methodKey)
            => _directKeys.Contains(methodKey);

        /// <summary>
        /// Builds every member the tables need: thunks of table-only callees, then per
        /// group the delegate type, table field, initializer, accessor and decoys, then
        /// the resolver. Returns false if any piece fails to parse into exactly the
        /// expected members, in which case nothing may be emitted from this plan.
        /// </summary>
        public bool TryBuildMembers(out IReadOnlyList<MemberDeclarationSyntax> members)
        {
            var result = new List<MemberDeclarationSyntax>();
            members = result;

            foreach (var (key, inv) in _uniqueMethods)
            {
                // A callee whose sites all fell back still has slots that reference
                // its thunk; the direct wrapper it then gets already contains it.
                if (_directKeys.Contains(key) || !_tabledKeys.Contains(key))
                    continue;

                if (!TryAppend(result, DelegateProxyPass.BuildThunkCode(_proxyNames[key], inv), expectedCount: 1))
                    return false;
            }

            foreach (var group in _groups)
            {
                if (!TryAppend(result, BuildGroupCode(group), expectedCount: 4))
                    return false;

                foreach (var decoyName in group.DecoyThunkNames)
                {
                    if (!TryAppend(result, BuildDecoyCode(group, decoyName), expectedCount: 1))
                        return false;
                }
            }

            return TryAppend(result, _resolver.BuildMethodCode(_resolverName), expectedCount: 1);
        }

        private static bool TryAppend(List<MemberDeclarationSyntax> target, string code, int expectedCount)
        {
            var parsed = DelegateProxyPass.ParseProxyMembers(code);
            if (parsed.Count != expectedCount)
                return false;

            target.AddRange(parsed);
            return true;
        }

        private static void LayOut(
            Group group,
            IReadOnlyDictionary<string, string> proxyNames,
            HashSet<string> usedNames)
        {
            group.Salt = RNG.NextInt32();

            foreach (var methodKey in group.Callees)
                group.Slots.Add(new Slot(methodKey, DelegateProxyPass.GetThunkName(proxyNames[methodKey])));

            int aliasCount = RNG.NextInt32(MinAliasSlots, MaxAliasSlots + 1);
            for (int i = 0; i < aliasCount; i++)
            {
                var methodKey = group.Callees[RNG.NextInt32(group.Callees.Count)];
                group.Slots.Add(new Slot(methodKey, DelegateProxyPass.GetThunkName(proxyNames[methodKey])));
            }

            int decoyCount = RNG.NextInt32(MinDecoySlots, MaxDecoySlots + 1);
            for (int i = 0; i < decoyCount; i++)
            {
                var decoyName = DelegateProxyPass.GetThunkName(NewName(usedNames));
                group.DecoyThunkNames.Add(decoyName);
                group.Slots.Add(new Slot(null, decoyName));
            }

            RNG.Shuffle(group.Slots);

            for (int index = 0; index < group.Slots.Count; index++)
            {
                var methodKey = group.Slots[index].MethodKey;
                if (methodKey == null)
                    continue;

                if (!group.CalleeSlots.TryGetValue(methodKey, out var slots))
                {
                    slots = new List<int>();
                    group.CalleeSlots[methodKey] = slots;
                }

                slots.Add(index);
            }

            // The table is filled in an order unrelated to slot numbers.
            var fillOrder = Enumerable.Range(0, group.Slots.Count).ToList();
            RNG.Shuffle(fillOrder);
            group.FillOrder = fillOrder;
        }

        private static bool TryFindSeed(
            ProxyIndexResolver resolver,
            Group group,
            string methodKey,
            out int seed)
        {
            seed = 0;
            var slots = group.CalleeSlots[methodKey];
            int slotCount = group.Slots.Count;
            int start = RNG.NextInt32(slots.Count);

            for (int offset = 0; offset < slots.Count; offset++)
            {
                int slot = slots[(start + offset) % slots.Count];
                if (!resolver.TryFindSeed(group.Salt, slotCount, slot, out int candidate))
                    continue;

                // Re-derive the slot exactly as the emitted accessor will and confirm
                // it holds this callee before the seed is allowed to reach a call site.
                int resolved = resolver.Evaluate(candidate ^ group.Salt, slotCount);
                if (resolved != slot
                    || !string.Equals(group.Slots[resolved].MethodKey, methodKey, StringComparison.Ordinal))
                {
                    continue;
                }

                seed = candidate;
                return true;
            }

            return false;
        }

        private string BuildGroupCode(Group group)
        {
            var signature = DelegateProxyPass.BuildThunkSignature(group.ParameterTypes);
            var slotCount = group.Slots.Count.ToString(CultureInfo.InvariantCulture);
            var salt = group.Salt.ToString(CultureInfo.InvariantCulture);
            var delegateName = group.DelegateName;
            var fieldName = group.FieldName;
            var initializerName = group.InitializerName;

            var code = new StringBuilder();
            code.AppendLine($"internal delegate {group.ReturnType} {delegateName}({signature});");
            code.AppendLine($"private static {delegateName}[] {fieldName};");

            code.AppendLine(NoInliningAttribute);
            code.AppendLine($"private static {delegateName}[] {initializerName}()");
            code.AppendLine("{");
            code.AppendLine($"    {delegateName}[] _t = new {delegateName}[{slotCount}];");
            foreach (var index in group.FillOrder)
            {
                code.AppendLine(
                    $"    _t[{index.ToString(CultureInfo.InvariantCulture)}] = {group.Slots[index].ThunkName};");
            }
            code.AppendLine("    return _t;");
            code.AppendLine("}");

            // The array is complete before it is published, and every thread that
            // races here builds an equivalent one, so no lock is needed.
            code.AppendLine($"internal static {delegateName} {group.Name}(int _p0)");
            code.AppendLine("{");
            code.AppendLine($"    {delegateName}[] _t = {fieldName} ?? ({fieldName} = {initializerName}());");
            code.AppendLine($"    return _t[{_resolverName}(_p0 ^ {salt}, {slotCount})];");
            code.AppendLine("}");

            return code.ToString();
        }

        private static string BuildDecoyCode(Group group, string decoyName)
        {
            var signature = DelegateProxyPass.BuildThunkSignature(group.ParameterTypes);

            return $@"
{NoInliningAttribute}
private static {group.ReturnType} {decoyName}({signature}) {{ throw new global::System.InvalidOperationException(); }}
";
        }

        // U+0001 cannot occur in a type display, so the key is unambiguous.
        private static string BuildSignatureKey(string returnType, IReadOnlyList<string> parameterTypes)
        {
            return returnType + "\u0001" + string.Join("\u0001", parameterTypes);
        }

        private static string NewName(HashSet<string> usedNames)
        {
            string name;
            do
            {
                name = "_" + RNG.NextString(8);
            }
            while (!usedNames.Add(name));

            return name;
        }
    }
}
