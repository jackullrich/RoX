using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace RoX.StringEncryption
{
    // Each entry restarts feedback; storage order and runtime access order are independent.
    internal static class StringPoolPlan
    {
        internal static byte[] Encrypt(string text, byte[] key, uint feedback, CipherPipeline family)
        {
            var buffer = new byte[checked(text.Length * 2)];
            unchecked
            {
                for (int i = 0; i < buffer.Length; i++)
                {
                    byte plain = (byte)(text[i / 2] >> ((i & 1) * 8));
                    byte value = (byte)(plain ^ key[i % key.Length] ^ (byte)feedback);
                    feedback = feedback * 33u + plain + (uint)i;
                    foreach (var op in family.ForwardOps)
                        value = op.Apply(value);
                    buffer[i] = value;
                }
            }
            return buffer;
        }

        internal static void AppendStorage(StringBuilder sb, IReadOnlyList<StringHelperSlot> slots)
        {
            var order = slots.ToArray();
            for (int i = order.Length - 1; i > 0; i--)
            {
                int j = RNG.NextInt32(0, i + 1);
                (order[i], order[j]) = (order[j], order[i]);
            }
            var bytes = new List<byte>();
            var offsets = new uint[slots.Count];
            var lengths = new uint[slots.Count];
            var keyLengths = new uint[slots.Count];
            foreach (var slot in order)
            {
                var padding = new byte[RNG.NextInt32(0, 8)];
                RNG.NextBytes(padding);
                bytes.AddRange(padding);
                offsets[slot.Id] = (uint)bytes.Count;
                lengths[slot.Id] = (uint)slot.EncryptedPayload.Length;
                keyLengths[slot.Id] = (uint)slot.MaskedKey.Length;
                bytes.AddRange(slot.EncryptedPayload);
                bytes.AddRange(slot.MaskedKey);
            }
            sb.AppendLine("    private static readonly byte[] _pool = _b64(\"" + Convert.ToBase64String(bytes.ToArray()) + "\");");
            AppendTable(sb, "_offset", offsets);
            AppendTable(sb, "_length", lengths);
            AppendTable(sb, "_keyLength", keyLengths);
            AppendTable(sb, "_fs", slots.Select(s => s.FeedbackSeed));
            sb.AppendLine("    private static byte[] _slice(int i, bool key)");
            sb.AppendLine("    {");
            sb.AppendLine("        int start = (int)_offset[i];");
            sb.AppendLine("        int length = (int)_length[i];");
            sb.AppendLine("        if (key) { start += length; length = (int)_keyLength[i]; }");
            sb.AppendLine("        byte[] result = new byte[length];");
            sb.AppendLine("        global::System.Buffer.BlockCopy(_pool, start, result, 0, length);");
            sb.AppendLine("        return result;");
            sb.AppendLine("    }");
        }

        private static void AppendTable(StringBuilder sb, string name, IEnumerable<uint> values)
        {
            var bytes = new List<byte>();
            foreach (uint value in values)
            {
                bytes.Add(unchecked((byte)value));
                bytes.Add(unchecked((byte)(value >> 8)));
                bytes.Add(unchecked((byte)(value >> 16)));
                bytes.Add((byte)(value >> 24));
            }
            sb.AppendLine("    private static readonly uint[] " + name + " = _u32(\""
                + Convert.ToBase64String(bytes.ToArray()) + "\");");
        }
    }
}
