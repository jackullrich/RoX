using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace RoX.DelegateProxy
{
    internal enum IndexStepKind
    {
        Xor,
        Or,
        Add,
        Multiply,
        ShiftRight,
        RotateLeft,
        XorShiftRight,
        Modulus
    }

    /// <summary>
    /// One 32-bit unsigned arithmetic step of a generated index resolver. The same
    /// value is both evaluated by the pass (<see cref="Apply"/>) and emitted as C#
    /// (<see cref="Emit"/>), so the two cannot drift apart.
    /// </summary>
    internal readonly struct IndexStep
    {
        public IndexStepKind Kind { get; }
        public uint Operand { get; }

        public IndexStep(IndexStepKind kind, uint operand)
        {
            switch (kind)
            {
                case IndexStepKind.ShiftRight:
                case IndexStepKind.RotateLeft:
                case IndexStepKind.XorShiftRight:
                    if (operand is < 1 or > 31)
                        throw new ArgumentOutOfRangeException(nameof(operand));
                    break;
                case IndexStepKind.Modulus:
                    if (operand == 0)
                        throw new ArgumentOutOfRangeException(nameof(operand));
                    break;
            }

            Kind = kind;
            Operand = operand;
        }

        public uint Apply(uint value)
        {
            unchecked
            {
                int count = (int)Operand;
                return Kind switch
                {
                    IndexStepKind.Xor => value ^ Operand,
                    IndexStepKind.Or => value | Operand,
                    IndexStepKind.Add => value + Operand,
                    IndexStepKind.Multiply => value * Operand,
                    IndexStepKind.ShiftRight => value >> count,
                    IndexStepKind.RotateLeft => (value << count) | (value >> (32 - count)),
                    IndexStepKind.XorShiftRight => value ^ (value >> count),
                    IndexStepKind.Modulus => value % Operand,
                    _ => throw new InvalidOperationException($"Unknown index step: {Kind}"),
                };
            }
        }

        /// <summary>
        /// Returns a C# expression of type <c>uint</c> over the <c>uint</c> variable
        /// <paramref name="variable"/>. Every operand is a <c>uint</c> literal or an
        /// <c>int</c> shift count, so no step promotes to <c>long</c>.
        /// </summary>
        public string Emit(string variable)
        {
            var count = Operand.ToString(CultureInfo.InvariantCulture);
            var constant = "0x" + Operand.ToString("X8", CultureInfo.InvariantCulture) + "u";

            return Kind switch
            {
                IndexStepKind.Xor => $"{variable} ^ {constant}",
                IndexStepKind.Or => $"{variable} | {constant}",
                IndexStepKind.Add => $"{variable} + {constant}",
                IndexStepKind.Multiply => $"{variable} * {constant}",
                IndexStepKind.ShiftRight => $"{variable} >> {count}",
                IndexStepKind.RotateLeft =>
                    $"({variable} << {count}) | ({variable} >> {(32 - Operand).ToString(CultureInfo.InvariantCulture)})",
                IndexStepKind.XorShiftRight => $"{variable} ^ ({variable} >> {count})",
                IndexStepKind.Modulus => $"{variable} % {constant}",
                _ => throw new InvalidOperationException($"Unknown index step: {Kind}"),
            };
        }
    }

    internal enum IndexResolverShape
    {
        /// <summary><c>((x ^ k | a) &gt;&gt; r)</c> followed by a fold and an odd multiply.</summary>
        XorOrShift,

        /// <summary>Two xor-shifts around an odd multiply, then an add.</summary>
        XorShiftMultiply,

        /// <summary>Rotate, add, xor, odd multiply, xor-shift.</summary>
        RotateAddXor,

        /// <summary>Xor and odd multiply reduced by a large odd modulus, then folded.</summary>
        ModularFold
    }

    /// <summary>
    /// The per-project arithmetic that turns a call-site key into a table slot. The
    /// shape and every constant come from <see cref="RNG"/>.
    /// </summary>
    internal sealed class ProxyIndexResolver
    {
        // Rejection sampling needs slotCount draws on average. The bound keeps the
        // chance of a false "no seed" below e^-48 for a well-mixing shape while still
        // terminating when a slot is genuinely unreachable.
        private const int SeedSearchBaseAttempts = 64;
        private const int SeedSearchAttemptsPerSlot = 48;

        public IndexResolverShape Shape { get; }
        public IReadOnlyList<IndexStep> Steps { get; }

        internal ProxyIndexResolver(IndexResolverShape shape, IReadOnlyList<IndexStep> steps)
        {
            if (steps.Count == 0)
                throw new ArgumentException("An index resolver needs at least one step.", nameof(steps));

            Shape = shape;
            Steps = steps;
        }

        public static ProxyIndexResolver Create()
            => Create(RNG.RandomEnumValue<IndexResolverShape>());

        public static ProxyIndexResolver Create(IndexResolverShape shape)
        {
            var steps = new List<IndexStep>();

            switch (shape)
            {
                case IndexResolverShape.XorOrShift:
                    steps.Add(new IndexStep(IndexStepKind.Xor, NextConstant()));
                    steps.Add(new IndexStep(IndexStepKind.Or, NextSparseMask()));
                    steps.Add(new IndexStep(IndexStepKind.ShiftRight, NextCount(3, 7)));
                    steps.Add(new IndexStep(IndexStepKind.XorShiftRight, NextCount(5, 13)));
                    steps.Add(new IndexStep(IndexStepKind.Multiply, NextOddMultiplier()));
                    break;

                case IndexResolverShape.XorShiftMultiply:
                    steps.Add(new IndexStep(IndexStepKind.XorShiftRight, NextCount(11, 17)));
                    steps.Add(new IndexStep(IndexStepKind.Multiply, NextOddMultiplier()));
                    steps.Add(new IndexStep(IndexStepKind.XorShiftRight, NextCount(9, 15)));
                    steps.Add(new IndexStep(IndexStepKind.Add, NextConstant()));
                    break;

                case IndexResolverShape.RotateAddXor:
                    steps.Add(new IndexStep(IndexStepKind.RotateLeft, NextCount(3, 29)));
                    steps.Add(new IndexStep(IndexStepKind.Add, NextConstant()));
                    steps.Add(new IndexStep(IndexStepKind.Xor, NextConstant()));
                    steps.Add(new IndexStep(IndexStepKind.Multiply, NextOddMultiplier()));
                    steps.Add(new IndexStep(IndexStepKind.XorShiftRight, NextCount(13, 17)));
                    break;

                case IndexResolverShape.ModularFold:
                    steps.Add(new IndexStep(IndexStepKind.Xor, NextConstant()));
                    steps.Add(new IndexStep(IndexStepKind.Multiply, NextOddMultiplier()));
                    steps.Add(new IndexStep(IndexStepKind.Modulus, RNG.NextUInt32() | 0x80000001u));
                    steps.Add(new IndexStep(IndexStepKind.XorShiftRight, NextCount(7, 12)));
                    steps.Add(new IndexStep(IndexStepKind.Add, NextConstant()));
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(shape));
            }

            return new ProxyIndexResolver(shape, steps);
        }

        /// <summary>
        /// Evaluates exactly what the method emitted by <see cref="BuildMethodCode"/>
        /// computes for the same arguments.
        /// </summary>
        public int Evaluate(int key, int slotCount)
        {
            if (slotCount <= 0)
                throw new ArgumentOutOfRangeException(nameof(slotCount));

            unchecked
            {
                uint value = (uint)key;
                foreach (var step in Steps)
                    value = step.Apply(value);

                return (int)(value % (uint)slotCount);
            }
        }

        /// <summary>
        /// Searches for a non-negative seed whose salted key resolves to
        /// <paramref name="slot"/>. Every candidate is checked with
        /// <see cref="Evaluate"/>, so a returned seed is verified, never assumed.
        /// </summary>
        public bool TryFindSeed(int salt, int slotCount, int slot, out int seed)
        {
            seed = 0;
            if (slotCount <= 0 || slot < 0 || slot >= slotCount)
                return false;

            long attempts = SeedSearchBaseAttempts + (long)SeedSearchAttemptsPerSlot * slotCount;
            for (long attempt = 0; attempt < attempts; attempt++)
            {
                int candidate = RNG.NextInt32();
                if (Evaluate(candidate ^ salt, slotCount) != slot)
                    continue;

                seed = candidate;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Emits <c>private static int name(int key, int slotCount)</c>. Each statement
        /// carries its own <c>unchecked(...)</c> so the arithmetic wraps the same way in
        /// projects compiled with overflow checks and survives later statement-level
        /// restructuring.
        /// </summary>
        public string BuildMethodCode(string methodName)
        {
            var code = new StringBuilder();
            code.AppendLine($"private static int {methodName}(int _p0, int _p1)");
            code.AppendLine("{");
            code.AppendLine("    uint _v = unchecked((uint)_p0);");

            foreach (var step in Steps)
                code.AppendLine($"    _v = unchecked({step.Emit("_v")});");

            code.AppendLine("    return unchecked((int)(_v % (uint)_p1));");
            code.AppendLine("}");
            return code.ToString();
        }

        private static uint NextConstant()
        {
            uint value;
            do
            {
                value = RNG.NextUInt32();
            }
            while (value < 0x10000u);

            return value;
        }

        private static uint NextOddMultiplier()
        {
            return NextConstant() | 1u;
        }

        private static uint NextCount(int minInclusive, int maxInclusive)
        {
            return (uint)RNG.NextInt32(minInclusive, maxInclusive + 1);
        }

        // Two forced bits: enough to make the step lossy, few enough that every slot
        // of a realistic table stays reachable.
        private static uint NextSparseMask()
        {
            int first = RNG.NextInt32(10, 30);
            int second;
            do
            {
                second = RNG.NextInt32(10, 30);
            }
            while (second == first);

            return (1u << first) | (1u << second);
        }
    }
}
