using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace RoX.StringEncryption
{
    internal static class StringHelperSyntaxGen
    {
        public static string GenerateHelperCode(
            string className,
            IReadOnlyList<CipherPipeline> families,
            IReadOnlyList<StringHelperSlot> slots,
            bool pooled = false,
            int tokenMask = 0)
        {
            var orderedSlots = slots.OrderBy(slot => slot.Id).ToList();
            var sb = new StringBuilder();

            sb.AppendLine("internal static class " + className);
            sb.AppendLine("{");
            AppendContextHelpers(sb);
            AppendDataTables(sb, orderedSlots, pooled);
            AppendPayloadHelpers(sb, pooled);
            AppendMaskHelpers(sb);

            for (var i = 0; i < families.Count; i++)
                AppendDecryptFamily(sb, "_dec" + i.ToString(CultureInfo.InvariantCulture), families[i], pooled);

            AppendCoreHelpers(sb, families.Count, pooled, tokenMask);
            AppendReturnTemplates(sb, orderedSlots);
            AppendCompareTemplates(sb, orderedSlots);
            AppendSinkTemplates(sb, orderedSlots);

            sb.AppendLine("}");
            return sb.ToString();
        }

        private static void AppendContextHelpers(StringBuilder sb)
        {
            sb.AppendLine("    internal struct Ctx");
            sb.AppendLine("    {");
            sb.AppendLine("        internal uint A;");
            sb.AppendLine("        internal uint B;");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    internal static Ctx C(uint a, uint b)");
            sb.AppendLine("    {");
            sb.AppendLine("        Ctx c;");
            sb.AppendLine("        c.A = a;");
            sb.AppendLine("        c.B = b;");
            sb.AppendLine("        return c;");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        private static void AppendDataTables(StringBuilder sb, IReadOnlyList<StringHelperSlot> slots, bool pooled)
        {
            if (pooled)
                StringPoolPlan.AppendStorage(sb, slots);
            else
            {
                AppendStringArray(sb, "_p", slots.Select(slot => Convert.ToBase64String(slot.EncryptedPayload)));
                AppendStringArray(sb, "_k", slots.Select(slot => Convert.ToBase64String(slot.MaskedKey)));
            }
            AppendUIntDataField(sb, "_cm", slots.Select(slot => slot.ConstantMask));
            AppendUIntDataField(sb, "_sa", slots.Select(slot => slot.SaltA));
            AppendUIntDataField(sb, "_sb", slots.Select(slot => slot.SaltB));
            AppendUIntDataField(sb, "_pa", slots.Select(slot => slot.PreA));
            AppendUIntDataField(sb, "_pb", slots.Select(slot => slot.PreB));
            AppendUIntDataField(sb, "_oa", slots.Select(slot => slot.PostA));
            AppendUIntDataField(sb, "_ob", slots.Select(slot => slot.PostB));
            AppendByteDataField(sb, "_ks", slots.Select(slot => (byte)slot.Plan.Key));
            AppendByteDataField(sb, "_mu", slots.Select(slot => (byte)slot.Plan.Mutation));
            if (!pooled) AppendByteDataField(sb, "_ps", slots.Select(slot => (byte)slot.Plan.Payload));
            AppendByteDataField(sb, "_fa", slots.Select(slot => (byte)slot.Plan.FamilyId));
            AppendByteDataField(sb, "_cmpm", slots.Select(slot => (byte)slot.CompareMode));
        }

        private static void AppendStringArray(StringBuilder sb, string name, IEnumerable<string> values)
        {
            sb.AppendLine("    private static readonly string[] " + name + " = new string[]");
            sb.AppendLine("    {");
            foreach (var value in values)
                sb.AppendLine("        \"" + value + "\",");
            sb.AppendLine("    };");
            sb.AppendLine();
        }

        private static void AppendUIntDataField(StringBuilder sb, string name, IEnumerable<uint> values)
        {
            var bytes = new List<byte>();
            foreach (var value in values)
            {
                bytes.Add((byte)value);
                bytes.Add((byte)(value >> 8));
                bytes.Add((byte)(value >> 16));
                bytes.Add((byte)(value >> 24));
            }

            sb.AppendLine("    private static readonly uint[] " + name
                + " = _u32(\"" + Convert.ToBase64String(bytes.ToArray()) + "\");");
            sb.AppendLine();
        }

        private static void AppendByteDataField(StringBuilder sb, string name, IEnumerable<byte> values)
        {
            sb.AppendLine("    private static readonly byte[] " + name
                + " = _b64(\"" + Convert.ToBase64String(values.ToArray()) + "\");");
            sb.AppendLine();
        }

        private static void AppendPayloadHelpers(StringBuilder sb, bool pooled)
        {
            sb.AppendLine("    private static byte[] _b64(string value)");
            sb.AppendLine("    {");
            sb.AppendLine("        return global::System.Convert.FromBase64String(value);");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static uint[] _u32(string value)");
            sb.AppendLine("    {");
            sb.AppendLine("        byte[] bytes = _b64(value);");
            sb.AppendLine("        uint[] result = new uint[bytes.Length / 4];");
            sb.AppendLine("        for (int i = 0, o = 0; i < result.Length; i++, o += 4)");
            sb.AppendLine("        {");
            sb.AppendLine(pooled ? "            result[i] = unchecked((uint)(bytes[o] | (bytes[o + 1] << 8) | (bytes[o + 2] << 16) | (bytes[o + 3] << 24)));" : "            result[i] = (uint)(bytes[o] | (bytes[o + 1] << 8) | (bytes[o + 2] << 16) | (bytes[o + 3] << 24));");
            sb.AppendLine("        }");
            sb.AppendLine("        return result;");
            sb.AppendLine("    }");
            sb.AppendLine();
            if (pooled) return;
            sb.AppendLine("    private static uint[] _pack(byte[] p)");
            sb.AppendLine("    {");
            sb.AppendLine("        uint[] r = new uint[(p.Length + 3) / 4];");
            sb.AppendLine("        for (int i = 0; i < p.Length; i++)");
            sb.AppendLine("            r[i >> 2] |= (uint)p[i] << ((i & 3) << 3);");
            sb.AppendLine("        return r;");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static byte[] _even(byte[] p)");
            sb.AppendLine("    {");
            sb.AppendLine("        byte[] r = new byte[(p.Length + 1) / 2];");
            sb.AppendLine("        for (int i = 0, j = 0; i < p.Length; i += 2)");
            sb.AppendLine("            r[j++] = p[i];");
            sb.AppendLine("        return r;");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static byte[] _odd(byte[] p)");
            sb.AppendLine("    {");
            sb.AppendLine("        byte[] r = new byte[p.Length / 2];");
            sb.AppendLine("        for (int i = 1, j = 0; i < p.Length; i += 2)");
            sb.AppendLine("            r[j++] = p[i];");
            sb.AppendLine("        return r;");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static byte[] _up(uint[] p, int len)");
            sb.AppendLine("    {");
            sb.AppendLine("        byte[] r = new byte[len];");
            sb.AppendLine("        int o = 0;");
            sb.AppendLine("        for (int i = 0; i < p.Length && o < len; i++)");
            sb.AppendLine("        {");
            sb.AppendLine("            uint v = p[i];");
            sb.AppendLine("            for (int j = 0; j < 4 && o < len; j++)");
            sb.AppendLine("            {");
            sb.AppendLine("                r[o++] = (byte)(v >> (j << 3));");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine("        return r;");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static byte[] _sp(byte[] a, byte[] b, int len)");
            sb.AppendLine("    {");
            sb.AppendLine("        byte[] r = new byte[len];");
            sb.AppendLine("        int x = 0;");
            sb.AppendLine("        int y = 0;");
            sb.AppendLine("        for (int i = 0; i < len; i++)");
            sb.AppendLine("        {");
            sb.AppendLine("            r[i] = (i & 1) == 0 ? a[x++] : b[y++];");
            sb.AppendLine("        }");
            sb.AppendLine("        return r;");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static byte[] _load(string[] table, int i)");
            sb.AppendLine("    {");
            sb.AppendLine("        byte[] p = _b64(table[i]);");
            sb.AppendLine("        switch (_ps[i])");
            sb.AppendLine("        {");
            sb.AppendLine("            case 1:");
            sb.AppendLine("                return _up(_pack(p), p.Length);");
            sb.AppendLine("            case 2:");
            sb.AppendLine("                return _sp(_even(p), _odd(p), p.Length);");
            sb.AppendLine("            default:");
            sb.AppendLine("                return p;");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        private static void AppendMaskHelpers(StringBuilder sb)
        {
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
            sb.AppendLine("    private static uint _mask(int i, uint a, uint b)");
            sb.AppendLine("    {");
            sb.AppendLine("        uint saltA = _sa[i];");
            sb.AppendLine("        uint saltB = _sb[i];");
            sb.AppendLine("        unchecked");
            sb.AppendLine("        {");
            sb.AppendLine("            switch (_ks[i])");
            sb.AppendLine("            {");
            sb.AppendLine("                case 0:");
            sb.AppendLine("                    return _mix(a ^ saltA) ^ _mix(b + saltB);");
            sb.AppendLine("                case 1:");
            sb.AppendLine("                    return _rot(a + saltA, 7) ^ _mix(b ^ saltB);");
            sb.AppendLine("                case 2:");
            sb.AppendLine("                    return _mix((a + saltA) ^ (b - saltB)) + ((a & 7u) - (a & 7u));");
            sb.AppendLine("                case 3:");
            sb.AppendLine("                    return _mix(((a & 0xFFFFu) << 16) | (b & 0xFFFFu)) ^ saltA ^ _rot(saltB, 11);");
            sb.AppendLine("                default:");
            sb.AppendLine("                    return _mix(a ^ b ^ saltA ^ saltB);");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static void _mut(ref uint a, ref uint b, uint add, uint xor)");
            sb.AppendLine("    {");
            sb.AppendLine("        unchecked");
            sb.AppendLine("        {");
            sb.AppendLine("            a = _mix(a + add);");
            sb.AppendLine("            b = _mix((b ^ xor) + a);");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static void _pre(int i, ref uint a, ref uint b)");
            sb.AppendLine("    {");
            sb.AppendLine("        byte m = _mu[i];");
            sb.AppendLine("        if (m == 1 || m == 3)");
            sb.AppendLine("            _mut(ref a, ref b, _pa[i], _pb[i]);");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static void _post(int i, ref uint a, ref uint b)");
            sb.AppendLine("    {");
            sb.AppendLine("        byte m = _mu[i];");
            sb.AppendLine("        if (m == 2 || m == 3)");
            sb.AppendLine("            _mut(ref a, ref b, _oa[i], _ob[i]);");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        private static void AppendDecryptFamily(StringBuilder sb, string methodName, CipherPipeline family, bool pooled)
        {
            sb.AppendLine("    private static string " + methodName + "(byte[] buffer, byte[] key" + (pooled ? ", uint feedback" : "") + ")");
            sb.AppendLine("    {");
            if (pooled) sb.AppendLine("        unchecked {");
            sb.AppendLine("        for (int i = 0; i < buffer.Length; i++)");
            sb.AppendLine("        {");
            sb.AppendLine("            byte v = buffer[i];");
            foreach (var op in family.InverseOps)
                sb.AppendLine("            " + BuildInverseOp("v", op));
            sb.AppendLine("            v = (byte)(v ^ key[i % key.Length]);");
            if (pooled)
            {
                sb.AppendLine("            v = (byte)(v ^ (byte)feedback);");
                sb.AppendLine("            feedback = feedback * 33u + v + (uint)i;");
            }
            sb.AppendLine("            buffer[i] = v;");
            sb.AppendLine("        }");
            if (pooled)
            {
                sb.AppendLine("        char[] chars = new char[buffer.Length / 2];");
                sb.AppendLine("        for (int j = 0; j < chars.Length; j++) chars[j] = (char)(buffer[j * 2] | (buffer[j * 2 + 1] << 8));");
                sb.AppendLine("        return new string(chars);");
                sb.AppendLine("        }");
            }
            else sb.AppendLine("        return global::System.Text.Encoding.Unicode.GetString(buffer);");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        private static void AppendCoreHelpers(StringBuilder sb, int familyCount, bool pooled, int tokenMask)
        {
            sb.AppendLine("    private static string _run(int i, byte[] buffer, byte[] key)");
            sb.AppendLine("    {");
            sb.AppendLine("        switch (_fa[i])");
            sb.AppendLine("        {");
            for (var i = 0; i < familyCount; i++)
            {
                sb.AppendLine("            case " + i.ToString(CultureInfo.InvariantCulture) + ":");
                sb.AppendLine("                return _dec" + i.ToString(CultureInfo.InvariantCulture) + "(buffer, key" + (pooled ? ", _fs[i]" : "") + ");");
            }
            sb.AppendLine("            default:");
            sb.AppendLine("                return _dec0(buffer, key" + (pooled ? ", _fs[i]" : "") + ");");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static string _open(int i, uint a, uint b)");
            sb.AppendLine("    {");
            sb.AppendLine("        uint m = _mask(i, a, b);");
            sb.AppendLine(pooled ? "        byte[] k = _slice(i, true);" : "        byte[] k = _load(_k, i);");
            sb.AppendLine("        for (int j = 0; j < k.Length; j++)");
            sb.AppendLine(pooled ? "            k[j] = unchecked((byte)(k[j] ^ (byte)(m >> ((j & 3) << 3))));" : "            k[j] = (byte)(k[j] ^ (byte)(m >> ((j & 3) << 3)));");
            sb.AppendLine(pooled ? "        return _run(i, _slice(i, false), k);" : "        return _run(i, _load(_p, i), k);");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static string _ret(int i)");
            sb.AppendLine("    {");
            if (pooled) sb.AppendLine("        i ^= " + tokenMask.ToString(CultureInfo.InvariantCulture) + ";");
            sb.AppendLine("        uint a = _cm[i];");
            sb.AppendLine("        uint b = _cm[i] ^ 0xA5A5A5A5u;");
            sb.AppendLine("        return _open(i, a, b);");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static string _ret(int i, ref uint a, ref uint b)");
            sb.AppendLine("    {");
            if (pooled) sb.AppendLine("        i ^= " + tokenMask.ToString(CultureInfo.InvariantCulture) + ";");
            sb.AppendLine("        _pre(i, ref a, ref b);");
            sb.AppendLine("        string r = _open(i, a, b);");
            sb.AppendLine("        _post(i, ref a, ref b);");
            sb.AppendLine("        return r;");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static string _ret(int i, ref Ctx c)");
            sb.AppendLine("    {");
            sb.AppendLine("        uint a = c.A;");
            sb.AppendLine("        uint b = c.B;");
            if (pooled) sb.AppendLine("        i ^= " + tokenMask.ToString(CultureInfo.InvariantCulture) + ";");
            sb.AppendLine("        _pre(i, ref a, ref b);");
            sb.AppendLine("        string r = _open(i, a, b);");
            sb.AppendLine("        _post(i, ref a, ref b);");
            sb.AppendLine("        c.A = a;");
            sb.AppendLine("        c.B = b;");
            sb.AppendLine("        return r;");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static bool _cmp(int i, string p0, string r)");
            sb.AppendLine("    {");
            if (pooled) sb.AppendLine("        i ^= " + tokenMask.ToString(CultureInfo.InvariantCulture) + ";");
            sb.AppendLine("        switch (_cmpm[i])");
            sb.AppendLine("        {");
            sb.AppendLine("            case 1:");
            sb.AppendLine("                return !global::System.String.Equals(p0, r, global::System.StringComparison.Ordinal);");
            sb.AppendLine("            case 2:");
            sb.AppendLine("                return p0.Equals(r);");
            sb.AppendLine("            case 3:");
            sb.AppendLine("                return r.Equals(p0);");
            sb.AppendLine("            default:");
            sb.AppendLine("                return global::System.String.Equals(p0, r, global::System.StringComparison.Ordinal);");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        private static void AppendReturnTemplates(StringBuilder sb, IReadOnlyList<StringHelperSlot> slots)
        {
            foreach (var slot in UniqueTemplateSlots(slots.Where(slot =>
                         slot.Plan.Callsite == CallsiteShape.DirectReturn
                         || slot.Plan.Callsite == CallsiteShape.StateReturn)))
            {
                var parameters = BuildTemplateParameterList(slot);
                var body = "{\n    return " + BuildRetCall(slot.Plan.Context) + ";\n}";
                AppendTemplateMember(sb, slot, "string", parameters, body);
            }
        }

        private static void AppendCompareTemplates(StringBuilder sb, IReadOnlyList<StringHelperSlot> slots)
        {
            foreach (var slot in UniqueTemplateSlots(slots.Where(slot => slot.Plan.Callsite == CallsiteShape.CompareProxy)))
            {
                var parameters = BuildTemplateParameterList(slot);
                var body = "{\n    string r = " + BuildRetCall(slot.Plan.Context) + ";\n    return _cmp(i, p0, r);\n}";
                AppendTemplateMember(sb, slot, "bool", parameters, body);
            }
        }

        private static void AppendSinkTemplates(StringBuilder sb, IReadOnlyList<StringHelperSlot> slots)
        {
            foreach (var slot in UniqueTemplateSlots(slots.Where(slot => slot.Plan.Callsite == CallsiteShape.SinkProxy)))
            {
                if (slot.SinkTarget == null)
                    continue;

                var parameters = BuildTemplateParameterList(slot);
                var returnType = slot.SinkTarget.ReturnTypeDisplay;
                var call = BuildSinkTargetCall(slot.SinkTarget);
                var body = new StringBuilder();
                body.AppendLine("{");
                body.AppendLine("    string r = " + BuildRetCall(slot.Plan.Context) + ";");
                if (slot.SinkTarget.ReturnsVoid)
                    body.AppendLine("    " + call + ";");
                else
                    body.AppendLine("    return " + call + ";");
                body.AppendLine("}");
                AppendTemplateMember(sb, slot, returnType, parameters, body.ToString());
            }
        }

        private static IEnumerable<StringHelperSlot> UniqueTemplateSlots(IEnumerable<StringHelperSlot> slots)
        {
            return slots
                .GroupBy(slot => slot.MethodName + "|" + slot.NestedClassName)
                .Select(group => group.First())
                .OrderBy(slot => slot.Id);
        }

        private static void AppendTemplateMember(
            StringBuilder sb,
            StringHelperSlot slot,
            string returnType,
            string parameters,
            string body)
        {
            if (slot.Plan.Helper == HelperShape.NestedClass)
            {
                sb.AppendLine("    internal static class " + slot.NestedClassName);
                sb.AppendLine("    {");
                sb.AppendLine("        internal static " + returnType + " " + slot.MethodName + "(" + parameters + ")");
                AppendIndentedBlock(sb, body, 2);
                sb.AppendLine("    }");
                sb.AppendLine();
                return;
            }

            if (slot.Plan.Helper == HelperShape.DelegateProperty)
            {
                var delegateName = slot.MethodName + "_D";
                var fieldName = slot.MethodName + "_F";
                var thunkName = slot.MethodName + "_T";
                sb.AppendLine("    internal delegate " + returnType + " " + delegateName + "(" + parameters + ");");
                sb.AppendLine("    private static " + delegateName + " " + fieldName + ";");
                sb.AppendLine("    internal static " + delegateName + " " + slot.MethodName);
                sb.AppendLine("    {");
                sb.AppendLine("        get");
                sb.AppendLine("        {");
                sb.AppendLine("            return " + fieldName + " ?? (" + fieldName + " = " + thunkName + ");");
                sb.AppendLine("        }");
                sb.AppendLine("    }");
                sb.AppendLine("    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]");
                sb.AppendLine("    private static " + returnType + " " + thunkName + "(" + parameters + ")");
                AppendIndentedBlock(sb, body, 1);
                sb.AppendLine();
                return;
            }

            sb.AppendLine("    internal static " + returnType + " " + slot.MethodName + "(" + parameters + ")");
            AppendIndentedBlock(sb, body, 1);
            sb.AppendLine();
        }

        private static string BuildTemplateParameterList(StringHelperSlot slot)
        {
            var parameters = new List<string> { "int i" };
            if (slot.Plan.Context == ContextShape.TwoLocals)
            {
                parameters.Add("ref uint a");
                parameters.Add("ref uint b");
            }
            else if (slot.Plan.Context == ContextShape.Struct)
            {
                parameters.Add("ref Ctx c");
            }

            if (slot.Plan.Callsite == CallsiteShape.CompareProxy)
            {
                parameters.Add("string p0");
            }
            else if (slot.Plan.Callsite == CallsiteShape.SinkProxy && slot.SinkTarget != null)
            {
                var index = 0;
                if (!slot.SinkTarget.IsStatic)
                    parameters.Add(slot.SinkTarget.ContainingTypeDisplay + " p" + index++);

                for (var i = 0; i < slot.SinkTarget.ParameterTypeDisplays.Count; i++)
                {
                    if (i == slot.SinkTarget.LiteralParameterIndex)
                        continue;

                    parameters.Add(slot.SinkTarget.ParameterTypeDisplays[i] + " p" + index++);
                }
            }

            return string.Join(", ", parameters);
        }

        private static string BuildRetCall(ContextShape context)
        {
            return context switch
            {
                ContextShape.TwoLocals => "_ret(i, ref a, ref b)",
                ContextShape.Struct => "_ret(i, ref c)",
                _ => "_ret(i)"
            };
        }

        private static string BuildSinkTargetCall(SinkProxyTarget target)
        {
            var nextParameter = target.IsStatic ? 0 : 1;
            var args = new List<string>();
            for (var i = 0; i < target.ParameterTypeDisplays.Count; i++)
            {
                if (i == target.LiteralParameterIndex)
                {
                    args.Add("r");
                }
                else
                {
                    args.Add("p" + nextParameter.ToString(CultureInfo.InvariantCulture));
                    nextParameter++;
                }
            }

            if (target.IsStatic)
                return target.ContainingTypeDisplay + "." + target.MethodName + "(" + string.Join(", ", args) + ")";

            return "p0." + target.MethodName + "(" + string.Join(", ", args) + ")";
        }

        private static string BuildInverseOp(string variable, CipherOp op)
        {
            return op.Kind switch
            {
                CipherOpKind.XorConst => variable + " = (byte)(" + variable + " ^ " + op.Operand.ToString(CultureInfo.InvariantCulture) + ");",
                CipherOpKind.AddConst => variable + " = (byte)(" + variable + " + " + op.Operand.ToString(CultureInfo.InvariantCulture) + ");",
                CipherOpKind.SubConst => variable + " = (byte)(" + variable + " - " + op.Operand.ToString(CultureInfo.InvariantCulture) + ");",
                CipherOpKind.Not => variable + " = (byte)(~" + variable + ");",
                CipherOpKind.RotateLeft => variable + " = (byte)((" + variable + " << " + op.Operand.ToString(CultureInfo.InvariantCulture) + ") | (" + variable + " >> " + (8 - op.Operand).ToString(CultureInfo.InvariantCulture) + "));",
                CipherOpKind.RotateRight => variable + " = (byte)((" + variable + " >> " + op.Operand.ToString(CultureInfo.InvariantCulture) + ") | (" + variable + " << " + (8 - op.Operand).ToString(CultureInfo.InvariantCulture) + "));",
                _ => ""
            };
        }

        private static void AppendIndentedBlock(StringBuilder sb, string block, int indentLevel)
        {
            var indent = new string(' ', indentLevel * 4);
            using var reader = new System.IO.StringReader(block);
            string? line;
            while ((line = reader.ReadLine()) != null)
                sb.AppendLine(indent + line);
        }
    }
}
