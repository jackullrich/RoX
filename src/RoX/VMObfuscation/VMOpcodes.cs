using System;
using System.Collections.Generic;
using System.Linq;

namespace RoX.VMObfuscation
{
    public enum VMOpcode
    {
        // Constants
        LDC_I4,
        LDC_I8,
        LDC_R4,
        LDC_R8,
        LDC_STR,
        LDC_TRUE,
        LDC_FALSE,
        LDC_NULL,

        // Locals/Args
        LDLOC,
        STLOC,
        LDARG,
        STARG,

        // Arithmetic
        ADD,
        SUB,
        MUL,
        DIV,
        MOD,
        NEG,

        // Bitwise
        AND,
        OR,
        XOR,
        NOT,
        SHL,
        SHR,

        // Comparison
        CEQ,
        CNE,
        CEQ_REF,
        CNE_REF,
        CGT,
        CGE,
        CLT,
        CLE,

        // Control flow
        BR,
        BRTRUE,
        BRFALSE,

        // Conversions
        CONV_I4,
        CONV_I8,
        CONV_R4,
        CONV_R8,
        CONV_BOOL,

        // Calls
        CALL,
        CALLVOID,

        // Array
        NEWARR,
        LDELEM,
        STELEM,
        LDLEN,

        // Stack
        DUP,
        POP,

        // Return
        RET,
        RET_VOID,

        // Exception
        THROW,

        // Misc
        NOP,
    }

    public sealed class VMOpcodeMapping
    {
        private readonly byte[] _opcodeToBytes;
        private readonly VMOpcode[] _byteToOpcode;
        internal byte? ZigZagI4 { get; private set; }
        internal byte? MaskedI4 { get; private set; }
        internal uint ImmediateMask { get; private set; }
        internal int ImmediateRotation { get; private set; }
        internal Dictionary<VMOpcode, byte> RelativeBranches { get; } = new();

        public VMOpcodeMapping(byte[] opcodeToBytes)
        {
            _opcodeToBytes = opcodeToBytes;

            _byteToOpcode = new VMOpcode[256];
            for (int i = 0; i < opcodeToBytes.Length; i++)
                _byteToOpcode[opcodeToBytes[i]] = (VMOpcode)i;
        }

        public byte GetByte(VMOpcode op) => _opcodeToBytes[(int)op];
        public VMOpcode GetOpcode(byte b) => _byteToOpcode[b];

        public static VMOpcodeMapping GenerateRandom()
            => GenerateRandom(VMInstructionProfile.Plain);

        public static VMOpcodeMapping GenerateRandom(VMInstructionProfile profile)
        {
            if (!Enum.IsDefined(profile)) throw new ArgumentOutOfRangeException(nameof(profile));
            var opcodeCount = Enum.GetValues<VMOpcode>().Length;
            var allBytes = Enumerable.Range(0, 256).Select(i => (byte)i).ToList();
            allBytes.Shuffle();

            var mapping = new byte[opcodeCount];
            for (int i = 0; i < opcodeCount; i++)
                mapping[i] = allBytes[i];

            var result = new VMOpcodeMapping(mapping);
            if (profile == VMInstructionProfile.Diverse)
            {
                if (opcodeCount + 5 > allBytes.Count)
                    throw new InvalidOperationException("VM diversity requires five unused physical opcode bytes.");
                // Spare physical bytes represent existing logical instructions.
                // Their operand encodings differ; instruction widths do not.
                result.ZigZagI4 = allBytes[opcodeCount++];
                result.MaskedI4 = allBytes[opcodeCount++];
                result._byteToOpcode[result.ZigZagI4.Value] = VMOpcode.LDC_I4;
                result._byteToOpcode[result.MaskedI4.Value] = VMOpcode.LDC_I4;
                foreach (var branch in new[] { VMOpcode.BR, VMOpcode.BRTRUE, VMOpcode.BRFALSE })
                {
                    byte physical = allBytes[opcodeCount++];
                    result.RelativeBranches.Add(branch, physical);
                    result._byteToOpcode[physical] = branch;
                }
                result.ImmediateMask = RNG.NextUInt32() | 1u;
                result.ImmediateRotation = RNG.NextInt32(1, 32);
            }
            return result;
        }

        public IReadOnlyDictionary<VMOpcode, byte> ToDictionary()
        {
            var dict = new Dictionary<VMOpcode, byte>();
            for (int i = 0; i < _opcodeToBytes.Length; i++)
                dict[(VMOpcode)i] = _opcodeToBytes[i];
            return dict;
        }
    }
}
