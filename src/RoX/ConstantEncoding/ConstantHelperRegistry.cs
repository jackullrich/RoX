using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace RoX.ConstantEncoding
{
    internal sealed class ConstantRewriteScope
    {
        public int Id { get; }
        public string AName { get; }
        public string BName { get; }
        public string NName { get; }
        public uint InitialA { get; }
        public uint InitialB { get; }
        public uint InitialN { get; }
        public uint A { get; set; }
        public uint B { get; set; }
        public uint N { get; set; }
        public bool Used { get; set; }

        public ConstantRewriteScope(int id, uint a, uint b, uint n)
        {
            Id = id;
            InitialA = a;
            InitialB = b;
            InitialN = n;
            A = a;
            B = b;
            N = n;
            AName = "__rox_ca" + id.ToString(CultureInfo.InvariantCulture);
            BName = "__rox_cb" + id.ToString(CultureInfo.InvariantCulture);
            NName = "__rox_cn" + id.ToString(CultureInfo.InvariantCulture);
        }

        public IReadOnlyList<StatementSyntax> BuildDeclarations()
        {
            return new[]
            {
                ParseDeclaration("uint " + AName + " = " + Hex(ConstantHelperRegistry.StoreA(InitialA, InitialN)) + ";"),
                ParseDeclaration("uint " + BName + " = " + Hex(ConstantHelperRegistry.StoreB(InitialB, InitialN)) + ";"),
                ParseDeclaration("uint " + NName + " = " + Hex(InitialN) + ";")
            };
        }

        private static StatementSyntax ParseDeclaration(string text)
        {
            // These declarations are inserted before existing statements. A statement can
            // carry a leading #if/#endif directive, which must start on a fresh line.
            return ((StatementSyntax)SyntaxFactory.ParseStatement(text))
                .WithTrailingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed);
        }

        public string BuildRefArguments()
        {
            return "ref " + AName + ", ref " + BName + ", ref " + NName;
        }

        private static string Hex(uint value)
        {
            return "0x" + value.ToString("X8", CultureInfo.InvariantCulture) + "u";
        }
    }

    internal sealed class ConstantHelperSlot
    {
        public int Id { get; init; }
        public ConstantShapePlan Plan { get; init; }
        public uint Payload { get; init; }
        public uint ConstantMask { get; init; }
        public uint SaltA { get; init; }
        public uint SaltB { get; init; }
        public uint MutA { get; init; }
        public uint MutB { get; init; }
        public uint NoiseA { get; init; }
        public uint NoiseB { get; init; }
        public uint Odd { get; init; }
        public uint OddInverse { get; init; }
        public byte Shift { get; init; }
    }

    internal sealed class ConstantHelperRegistry
    {
        // A seed must leave the last P/Invoke error alone; see the note on
        // PredicateGenerator.RuntimeSeeds for what was removed and why.
        internal static readonly string[] SeedExpressions =
        {
            "global::System.Environment.ProcessorCount",
            "global::System.Environment.CommandLine.GetHashCode()",
            "global::System.Environment.NewLine.GetHashCode()",
            "global::System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(global::System.DBNull.Value)",
            "global::System.Environment.Version.GetHashCode()",
            "global::System.Threading.Thread.CurrentThread.ManagedThreadId",
            "global::System.Threading.Thread.CurrentThread.GetHashCode()",
            "global::System.GC.MaxGeneration.GetHashCode()",
            "global::System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(global::System.Type.EmptyTypes)",
            "global::System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(global::System.String.Empty)",
            "global::System.AppDomain.CurrentDomain.GetHashCode()",
            "global::System.AppDomain.CurrentDomain.BaseDirectory.GetHashCode()",
            "global::System.Diagnostics.Process.GetCurrentProcess().Id",
            "global::System.Diagnostics.Process.GetCurrentProcess().GetHashCode()"
        };

        private readonly List<ConstantHelperSlot> _slots = new();
        private int _nextSlotId;
        private int _nextScopeId;
        private bool _seedUsed;

        public string ClassName { get; }
        public bool Used => _seedUsed || _slots.Count > 0;
        public int SlotCount => _slots.Count;

        public ConstantHelperRegistry()
        {
            ClassName = "RoX" + RNG.NextString(14);
        }

        public ConstantRewriteScope CreateScope()
        {
            return new ConstantRewriteScope(
                _nextScopeId++,
                RNG.NextUInt32(),
                RNG.NextUInt32(),
                RNG.NextUInt32());
        }

        public ExpressionSyntax BuildInt32Expression(
            int target,
            ConstantRewriteScope? scope,
            ConstantEncoderOptions options)
        {
            var useState = options.Profile == ConstantEncodingProfile.Stateful
                && scope != null
                && RNG.Roll(options.StateProbability);

            var slot = CreateSlot(unchecked((uint)target), useState ? scope : null);
            return SyntaxFactory.ParseExpression(BuildInvocationText(slot, useState ? scope : null));
        }

        public string BuildSeedExpression()
        {
            _seedUsed = true;
            var index = RNG.NextInt32(SeedExpressions.Length);
            return "global::" + ClassName + "._z("
                + index.ToString(CultureInfo.InvariantCulture) + ")";
        }

        public SourceText GenerateHelperText()
        {
            return SourceText.From(GenerateHelperCode(), Encoding.UTF8);
        }

        private ConstantHelperSlot CreateSlot(uint target, ConstantRewriteScope? scope)
        {
            var id = _nextSlotId++;
            var plan = CreatePlan(id, scope == null
                ? ConstantCallsiteShape.Stateless
                : ConstantCallsiteShape.Stateful);

            var saltA = RNG.NextUInt32();
            var saltB = RNG.NextUInt32();
            var mutA = RNG.NextUInt32();
            var mutB = RNG.NextUInt32();
            var noiseA = RNG.NextUInt32();
            var noiseB = RNG.NextUInt32();
            var constantMask = RNG.NextUInt32();
            var odd = NextOddUInt32();
            var oddInverse = MultiplicativeInverse(odd);
            var shift = (byte)RNG.NextInt32(3, 29);

            var a = scope?.A ?? constantMask;
            var b = scope?.B ?? (constantMask ^ 0xA5A5A5A5u);
            var mask = ComputeMask(a, b, saltA, saltB, plan.Mask);
            var payload = EncodePayload(target, mask, saltB, odd, shift, plan.Payload);

            if (scope != null)
            {
                ApplyMutation(ref a, ref b, mutA, mutB, plan.Mutation);
                scope.A = a;
                scope.B = b;
                scope.Used = true;
            }

            var slot = new ConstantHelperSlot
            {
                Id = id,
                Plan = plan,
                Payload = payload,
                ConstantMask = constantMask,
                SaltA = saltA,
                SaltB = saltB,
                MutA = mutA,
                MutB = mutB,
                NoiseA = noiseA,
                NoiseB = noiseB,
                Odd = odd,
                OddInverse = oddInverse,
                Shift = shift
            };
            _slots.Add(slot);
            return slot;
        }

        private static ConstantShapePlan CreatePlan(int id, ConstantCallsiteShape callsite)
        {
            return new ConstantShapePlan(
                callsite,
                (ConstantMaskShape)(id % 4),
                (ConstantMutationShape)((id / 2) % 4),
                (ConstantPayloadShape)((id / 3) % 4),
                (ConstantHelperShape)(id % 3));
        }

        private string BuildInvocationText(ConstantHelperSlot slot, ConstantRewriteScope? scope)
        {
            var method = scope == null ? "_s" : "_i";
            var target = slot.Plan.Helper switch
            {
                ConstantHelperShape.NestedClass => "global::" + ClassName + "._n." + method,
                ConstantHelperShape.DelegateProperty => "global::" + ClassName + (scope == null ? "._sd" : "._id"),
                _ => "global::" + ClassName + "." + method
            };

            var args = new List<string> { slot.Id.ToString(CultureInfo.InvariantCulture) };
            if (scope != null)
                args.Add(scope.BuildRefArguments());

            return target + "(" + string.Join(", ", args) + ")";
        }

        private string GenerateHelperCode()
        {
            var slots = _slots.OrderBy(slot => slot.Id).ToList();
            var sb = new StringBuilder();

            sb.AppendLine("internal static class " + ClassName);
            sb.AppendLine("{");
            if (slots.Count > 0)
            {
                AppendDataTables(sb, slots);
                AppendDelegates(sb);
                AppendEntryPoints(sb);
                AppendCoreHelpers(sb);
            }

            if (_seedUsed)
                AppendSeedMethod(sb);

            sb.AppendLine("}");
            return sb.ToString();
        }

        private static void AppendDataTables(StringBuilder sb, IReadOnlyList<ConstantHelperSlot> slots)
        {
            AppendUIntDataField(sb, "_p", slots.Select(slot => slot.Payload));
            AppendUIntDataField(sb, "_cm", slots.Select(slot => slot.ConstantMask));
            AppendUIntDataField(sb, "_sa", slots.Select(slot => slot.SaltA));
            AppendUIntDataField(sb, "_sb", slots.Select(slot => slot.SaltB));
            AppendUIntDataField(sb, "_ma", slots.Select(slot => slot.MutA));
            AppendUIntDataField(sb, "_mb", slots.Select(slot => slot.MutB));
            AppendUIntDataField(sb, "_na", slots.Select(slot => slot.NoiseA));
            AppendUIntDataField(sb, "_nb", slots.Select(slot => slot.NoiseB));
            AppendUIntDataField(sb, "_od", slots.Select(slot => slot.Odd));
            AppendUIntDataField(sb, "_oi", slots.Select(slot => slot.OddInverse));
            AppendByteDataField(sb, "_mk", slots.Select(slot => (byte)slot.Plan.Mask));
            AppendByteDataField(sb, "_mu", slots.Select(slot => (byte)slot.Plan.Mutation));
            AppendByteDataField(sb, "_pl", slots.Select(slot => (byte)slot.Plan.Payload));
            AppendByteDataField(sb, "_sh", slots.Select(slot => slot.Shift));
        }

        private static void AppendDelegates(StringBuilder sb)
        {
            sb.AppendLine("    internal delegate int _I(int i, ref uint a, ref uint b, ref uint n);");
            sb.AppendLine("    internal delegate int _S(int i);");
            sb.AppendLine("    private static uint _sink;");
            sb.AppendLine("    internal static _I _id { get { return _i; } }");
            sb.AppendLine("    internal static _S _sd { get { return _s; } }");
            sb.AppendLine();
            sb.AppendLine("    internal static class _n");
            sb.AppendLine("    {");
            sb.AppendLine("        internal static int _i(int i, ref uint a, ref uint b, ref uint n)");
            sb.AppendLine("        {");
            sb.AppendLine("            return " + "_i_owner" + "(i, ref a, ref b, ref n);");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        internal static int _s(int i)");
            sb.AppendLine("        {");
            sb.AppendLine("            return " + "_s_owner" + "(i);");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        private static void AppendEntryPoints(StringBuilder sb)
        {
            sb.AppendLine("    internal static int _i(int i, ref uint a, ref uint b, ref uint n)");
            sb.AppendLine("    {");
            sb.AppendLine("        return _i_owner(i, ref a, ref b, ref n);");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    internal static int _s(int i)");
            sb.AppendLine("    {");
            sb.AppendLine("        return _s_owner(i);");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static int _i_owner(int i, ref uint a, ref uint b, ref uint n)");
            sb.AppendLine("    {");
            sb.AppendLine("        unchecked");
            sb.AppendLine("        {");
            sb.AppendLine("            uint x = _loadA(a, n);");
            sb.AppendLine("            uint y = _loadB(b, n);");
            sb.AppendLine("            uint e = _env(i, n, x, y);");
            sb.AppendLine("            int r = _core(i, x, y);");
            sb.AppendLine("            _mut(i, ref x, ref y);");
            sb.AppendLine("            _next(i, e, ref n);");
            sb.AppendLine("            _save(i, x, y, n, e, ref a, ref b);");
            sb.AppendLine("            return r;");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static int _s_owner(int i)");
            sb.AppendLine("    {");
            sb.AppendLine("        unchecked");
            sb.AppendLine("        {");
            sb.AppendLine("            uint x = _cm[i];");
            sb.AppendLine("            uint y = _cm[i] ^ 0xA5A5A5A5u;");
            sb.AppendLine("            uint n = _cm[i] ^ _sa[i];");
            sb.AppendLine("            uint e = _env(i, n, x, y);");
            sb.AppendLine("            uint a = _storeA(x, e ^ n);");
            sb.AppendLine("            uint b = _storeB(y, e ^ n);");
            sb.AppendLine("            x = _loadA(a, e ^ n);");
            sb.AppendLine("            y = _loadB(b, e ^ n);");
            sb.AppendLine("            int r = _core(i, x, y);");
            sb.AppendLine("            _save(i, x, y, e ^ n, e, ref a, ref b);");
            sb.AppendLine("            _sink ^= a ^ _rot(b + e, (_sh[i] & 15) + 1);");
            sb.AppendLine("            return r;");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        private static void AppendCoreHelpers(StringBuilder sb)
        {
            sb.AppendLine("    private static int _core(int i, uint a, uint b)");
            sb.AppendLine("    {");
            sb.AppendLine("        unchecked");
            sb.AppendLine("        {");
            sb.AppendLine("            uint m = _mask(i, a, b);");
            sb.AppendLine("            return (int)_dec(i, _p[i], m);");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static uint _dec(int i, uint p, uint m)");
            sb.AppendLine("    {");
            sb.AppendLine("        unchecked");
            sb.AppendLine("        {");
            sb.AppendLine("            switch (_pl[i])");
            sb.AppendLine("            {");
            sb.AppendLine("                case 1:");
            sb.AppendLine("                    return p - _rot(m, _sh[i]);");
            sb.AppendLine("                case 2:");
            sb.AppendLine("                    return _ror(p ^ _sb[i], _sh[i]) ^ m;");
            sb.AppendLine("                case 3:");
            sb.AppendLine("                    return (p * _oi[i]) ^ m;");
            sb.AppendLine("                default:");
            sb.AppendLine("                    return p ^ m;");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static uint _mask(int i, uint a, uint b)");
            sb.AppendLine("    {");
            sb.AppendLine("        uint x = _sa[i];");
            sb.AppendLine("        uint y = _sb[i];");
            sb.AppendLine("        unchecked");
            sb.AppendLine("        {");
            sb.AppendLine("            switch (_mk[i])");
            sb.AppendLine("            {");
            sb.AppendLine("                case 1:");
            sb.AppendLine("                    return _rot(a + x, 7) ^ _mix(b ^ y);");
            sb.AppendLine("                case 2:");
            sb.AppendLine("                    return _mix((a + x) ^ (b - y)) + ((a & 7u) - (a & 7u));");
            sb.AppendLine("                case 3:");
            sb.AppendLine("                    return _mix(((a & 0xFFFFu) << 16) | (b & 0xFFFFu)) ^ x ^ _rot(y, 11);");
            sb.AppendLine("                default:");
            sb.AppendLine("                    return _mix(a ^ x) ^ _mix(b + y);");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static uint _loadA(uint a, uint n)");
            sb.AppendLine("    {");
            sb.AppendLine("        return a ^ _ka(n);");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static uint _loadB(uint b, uint n)");
            sb.AppendLine("    {");
            sb.AppendLine("        unchecked");
            sb.AppendLine("        {");
            sb.AppendLine("            return b - _kb(n);");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static uint _storeA(uint a, uint n)");
            sb.AppendLine("    {");
            sb.AppendLine("        return a ^ _ka(n);");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static uint _storeB(uint b, uint n)");
            sb.AppendLine("    {");
            sb.AppendLine("        unchecked");
            sb.AppendLine("        {");
            sb.AppendLine("            return b + _kb(n);");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static void _mut(int i, ref uint a, ref uint b)");
            sb.AppendLine("    {");
            sb.AppendLine("        uint x = _ma[i];");
            sb.AppendLine("        uint y = _mb[i];");
            sb.AppendLine("        unchecked");
            sb.AppendLine("        {");
            sb.AppendLine("            switch (_mu[i])");
            sb.AppendLine("            {");
            sb.AppendLine("                case 1:");
            sb.AppendLine("                    a = _rot(a ^ x, 5) + y;");
            sb.AppendLine("                    b = _mix(b + a + x);");
            sb.AppendLine("                    break;");
            sb.AppendLine("                case 2:");
            sb.AppendLine("                    b = _rot(b + y, 11) ^ a;");
            sb.AppendLine("                    a = _mix(a ^ b ^ x);");
            sb.AppendLine("                    break;");
            sb.AppendLine("                case 3:");
            sb.AppendLine("                    a = _mix((a & 0xFFFF0000u) | (b & 0xFFFFu));");
            sb.AppendLine("                    b = _mix((b ^ y) + _rot(a, 3) + x);");
            sb.AppendLine("                    break;");
            sb.AppendLine("                default:");
            sb.AppendLine("                    a = _mix(a + x);");
            sb.AppendLine("                    b = _mix((b ^ y) + a);");
            sb.AppendLine("                    break;");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static uint _env(int i, uint n, uint a, uint b)");
            sb.AppendLine("    {");
            sb.AppendLine("        unchecked");
            sb.AppendLine("        {");
            sb.AppendLine("            uint z = _mix(n ^ _na[i]);");
            sb.AppendLine("            z += _mix(a + _nb[i]);");
            sb.AppendLine("            z ^= _rot(b ^ _sa[i], (_sh[i] & 15) + 1);");
            sb.AppendLine("            z += (uint)global::System.Environment.ProcessorCount;");
            sb.AppendLine("            z ^= (uint)global::System.Threading.Thread.CurrentThread.ManagedThreadId;");
            sb.AppendLine("            z += (uint)global::System.Environment.TickCount;");
            sb.AppendLine("            z ^= (uint)global::System.GC.CollectionCount(0);");
            sb.AppendLine("            z += (uint)global::System.AppDomain.CurrentDomain.Id;");
            sb.AppendLine("            return _mix(z);");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static void _next(int i, uint e, ref uint n)");
            sb.AppendLine("    {");
            sb.AppendLine("        unchecked");
            sb.AppendLine("        {");
            sb.AppendLine("            uint v = _mix((n ^ _na[i]) + _nb[i]);");
            sb.AppendLine("            if ((e & 1u) == 0u)");
            sb.AppendLine("                n = _mix(v + e + (uint)i);");
            sb.AppendLine("            else");
            sb.AppendLine("                n = _mix((v ^ e) + _rot(e, (_sh[i] & 15) + 1));");
            sb.AppendLine("            _sink ^= _rot(n + e, (_sh[i] & 15) + 1);");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static void _save(int i, uint x, uint y, uint n, uint e, ref uint a, ref uint b)");
            sb.AppendLine("    {");
            sb.AppendLine("        unchecked");
            sb.AppendLine("        {");
            sb.AppendLine("            uint t = _mix(e ^ _na[i]);");
            sb.AppendLine("            if ((e & 2u) == 0u)");
            sb.AppendLine("            {");
            sb.AppendLine("                a = _storeA(x ^ t, n) ^ t;");
            sb.AppendLine("                b = (_storeB(y + t, n) - t);");
            sb.AppendLine("            }");
            sb.AppendLine("            else");
            sb.AppendLine("            {");
            sb.AppendLine("                a = _storeA(x, n);");
            sb.AppendLine("                b = _storeB(y, n);");
            sb.AppendLine("            }");
            sb.AppendLine("            _sink ^= a + _rot(b ^ n, (_sh[i] & 15) + 1);");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static uint _ka(uint n)");
            sb.AppendLine("    {");
            sb.AppendLine("        unchecked");
            sb.AppendLine("        {");
            sb.AppendLine("            return _mix(n ^ 0x9E3779B9u) + 0x7F4A7C15u;");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static uint _kb(uint n)");
            sb.AppendLine("    {");
            sb.AppendLine("        return _rot(_mix(n + 0xBB67AE85u), 13) ^ 0xC2B2AE3Du;");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static uint _mix(uint x)");
            sb.AppendLine("    {");
            sb.AppendLine("        unchecked");
            sb.AppendLine("        {");
            sb.AppendLine("            x ^= x >> 16;");
            sb.AppendLine("            x *= 0x7FEB352Du;");
            sb.AppendLine("            x ^= x >> 15;");
            sb.AppendLine("            x *= 0x846CA68Bu;");
            sb.AppendLine("            x ^= x >> 16;");
            sb.AppendLine("            return x;");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static uint _rot(uint x, int n)");
            sb.AppendLine("    {");
            sb.AppendLine("        return (x << n) | (x >> (32 - n));");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static uint _ror(uint x, int n)");
            sb.AppendLine("    {");
            sb.AppendLine("        return (x >> n) | (x << (32 - n));");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        private static void AppendSeedMethod(StringBuilder sb)
        {
            sb.AppendLine("    internal static int _z(int i)");
            sb.AppendLine("    {");
            sb.AppendLine("        unchecked");
            sb.AppendLine("        {");
            sb.AppendLine("            switch (i)");
            sb.AppendLine("            {");
            for (var i = 0; i < SeedExpressions.Length; i++)
            {
                sb.AppendLine("                case " + i.ToString(CultureInfo.InvariantCulture) + ":");
                sb.AppendLine("                    return " + SeedExpressions[i] + ";");
            }
            sb.AppendLine("                default:");
            sb.AppendLine("                    return global::System.AppDomain.CurrentDomain.GetHashCode();");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
        }

        private static void AppendUIntDataField(StringBuilder sb, string name, IEnumerable<uint> values)
        {
            sb.AppendLine("    private static readonly uint[] " + name + " = new uint[]");
            sb.AppendLine("    {");
            AppendFormattedValues(
                sb,
                values.Select(value => "0x" + value.ToString("X8", CultureInfo.InvariantCulture) + "u"),
                valuesPerLine: 8);
            sb.AppendLine("    };");
            sb.AppendLine();
        }

        private static void AppendByteDataField(StringBuilder sb, string name, IEnumerable<byte> values)
        {
            sb.AppendLine("    private static readonly byte[] " + name + " = new byte[]");
            sb.AppendLine("    {");
            AppendFormattedValues(
                sb,
                values.Select(value => "0x" + value.ToString("X2", CultureInfo.InvariantCulture)),
                valuesPerLine: 24);
            sb.AppendLine("    };");
            sb.AppendLine();
        }

        private static void AppendFormattedValues(
            StringBuilder sb,
            IEnumerable<string> values,
            int valuesPerLine)
        {
            var line = new StringBuilder("        ");
            var count = 0;

            foreach (var value in values)
            {
                if (count == valuesPerLine)
                {
                    sb.AppendLine(line.ToString());
                    line.Clear();
                    line.Append("        ");
                    count = 0;
                }

                if (count > 0)
                    line.Append(' ');
                line.Append(value);
                line.Append(',');
                count++;
            }

            if (count > 0)
                sb.AppendLine(line.ToString());
        }

        private static uint EncodePayload(
            uint value,
            uint mask,
            uint salt,
            uint odd,
            int shift,
            ConstantPayloadShape shape)
        {
            unchecked
            {
                return shape switch
                {
                    ConstantPayloadShape.AddRotate => value + RotateLeft(mask, shift),
                    ConstantPayloadShape.RotateXor => RotateLeft(value ^ mask, shift) ^ salt,
                    ConstantPayloadShape.MulOdd => (value ^ mask) * odd,
                    _ => value ^ mask
                };
            }
        }

        private static uint ComputeMask(
            uint a,
            uint b,
            uint saltA,
            uint saltB,
            ConstantMaskShape shape)
        {
            unchecked
            {
                return shape switch
                {
                    ConstantMaskShape.AddRotateXor => RotateLeft(a + saltA, 7) ^ Mix(b ^ saltB),
                    ConstantMaskShape.MbaMask => Mix((a + saltA) ^ (b - saltB)) + ((a & 7u) - (a & 7u)),
                    ConstantMaskShape.SplitLane => Mix(((a & 0xFFFFu) << 16) | (b & 0xFFFFu)) ^ saltA ^ RotateLeft(saltB, 11),
                    _ => Mix(a ^ saltA) ^ Mix(b + saltB)
                };
            }
        }

        internal static uint StoreA(uint value, uint n)
        {
            return value ^ KeyA(n);
        }

        internal static uint StoreB(uint value, uint n)
        {
            unchecked
            {
                return value + KeyB(n);
            }
        }

        private static uint KeyA(uint n)
        {
            unchecked
            {
                return Mix(n ^ 0x9E3779B9u) + 0x7F4A7C15u;
            }
        }

        private static uint KeyB(uint n)
        {
            return RotateLeft(Mix(n + 0xBB67AE85u), 13) ^ 0xC2B2AE3Du;
        }

        private static void ApplyMutation(
            ref uint a,
            ref uint b,
            uint mutA,
            uint mutB,
            ConstantMutationShape shape)
        {
            unchecked
            {
                switch (shape)
                {
                    case ConstantMutationShape.RotateAdd:
                        a = RotateLeft(a ^ mutA, 5) + mutB;
                        b = Mix(b + a + mutA);
                        break;
                    case ConstantMutationShape.XorCascade:
                        b = RotateLeft(b + mutB, 11) ^ a;
                        a = Mix(a ^ b ^ mutA);
                        break;
                    case ConstantMutationShape.SplitLane:
                        a = Mix((a & 0xFFFF0000u) | (b & 0xFFFFu));
                        b = Mix((b ^ mutB) + RotateLeft(a, 3) + mutA);
                        break;
                    default:
                        a = Mix(a + mutA);
                        b = Mix((b ^ mutB) + a);
                        break;
                }
            }
        }

        private static uint NextOddUInt32()
        {
            return RNG.NextUInt32() | 1u;
        }

        private static uint MultiplicativeInverse(uint value)
        {
            unchecked
            {
                uint x = value;
                x *= 2u - value * x;
                x *= 2u - value * x;
                x *= 2u - value * x;
                x *= 2u - value * x;
                x *= 2u - value * x;
                return x;
            }
        }

        private static uint Mix(uint x)
        {
            unchecked
            {
                x ^= x >> 16;
                x *= 0x7FEB352Du;
                x ^= x >> 15;
                x *= 0x846CA68Bu;
                x ^= x >> 16;
                return x;
            }
        }

        private static uint RotateLeft(uint value, int shift)
        {
            return (value << shift) | (value >> (32 - shift));
        }
    }
}
