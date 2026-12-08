using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace RoX.StringEncryption
{
    public sealed class CipherPipeline
    {
        public IReadOnlyList<CipherOp> ForwardOps { get; }
        public IReadOnlyList<CipherOp> InverseOps { get; }

        private CipherPipeline(IReadOnlyList<CipherOp> forwardOps)
        {
            ForwardOps = forwardOps;
            InverseOps = forwardOps.Reverse().Select(op => op.GetInverse()).ToArray();
        }

        public static CipherPipeline Generate(int minOps = 8, int maxOps = 16)
        {
            int count = RNG.NextInt32(minOps, maxOps + 1);
            var ops = new CipherOp[count];

            for (int i = 0; i < count; i++)
            {
                var kind = RNG.RandomEnumValue<CipherOpKind>();
                byte operand = kind switch
                {
                    CipherOpKind.XorConst => (byte)RNG.NextInt32(1, 256),
                    CipherOpKind.AddConst => (byte)RNG.NextInt32(1, 256),
                    CipherOpKind.SubConst => (byte)RNG.NextInt32(1, 256),
                    CipherOpKind.Not => 0,
                    CipherOpKind.RotateLeft => (byte)RNG.NextInt32(1, 8),
                    CipherOpKind.RotateRight => (byte)RNG.NextInt32(1, 8),
                    _ => 0
                };
                ops[i] = new CipherOp(kind, operand);
            }

            return new CipherPipeline(ops);
        }

        /// <summary>
        /// Encrypt a string: XOR with per-string key, then apply forward ops.
        /// </summary>
        public byte[] Encrypt(string plainText, byte[] perStringKey)
        {
            byte[] buffer = Encoding.Unicode.GetBytes(plainText);

            for (int i = 0; i < buffer.Length; i++)
            {
                buffer[i] ^= perStringKey[i % perStringKey.Length];

                foreach (var op in ForwardOps)
                {
                    buffer[i] = op.Apply(buffer[i]);
                }
            }

            return buffer;
        }
    }
}
