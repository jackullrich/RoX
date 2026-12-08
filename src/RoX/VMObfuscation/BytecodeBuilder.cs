using System;
using System.Collections.Generic;

namespace RoX.VMObfuscation
{
    public sealed class BytecodeBuilder
    {
        private readonly List<byte> _code = new();
        private readonly VMOpcodeMapping _mapping;
        private readonly Dictionary<int, int> _labelPositions = new();
        private readonly List<(int offset, int label, bool relative)> _fixups = new();
        private int _nextLabel;

        public BytecodeBuilder(VMOpcodeMapping mapping)
        {
            _mapping = mapping;
        }

        public int Position => _code.Count;

        public int AllocLabel() => _nextLabel++;

        public void MarkLabel(int label)
        {
            _labelPositions[label] = _code.Count;
        }

        public void Emit(VMOpcode op)
        {
            _code.Add(_mapping.GetByte(op));
        }

        public void EmitBranch(VMOpcode op, int label)
        {
            bool relative = _mapping.RelativeBranches.TryGetValue(op, out byte alias) && RNG.Roll(50);
            _code.Add(relative ? alias : _mapping.GetByte(op));
            _fixups.Add((_code.Count, label, relative));
            _code.Add(0); // placeholder high byte
            _code.Add(0); // placeholder low byte
        }

        public void EmitI4(VMOpcode op, int value)
        {
            if (op == VMOpcode.LDC_I4 && _mapping.ZigZagI4.HasValue)
            {
                int shape = RNG.NextInt32(3);
                if (shape == 1)
                {
                    uint bits = unchecked(((uint)value << 1) ^ (uint)(value >> 31));
                    _code.Add(_mapping.ZigZagI4.Value);
                    for (int shift = 0; shift < 32; shift += 8) _code.Add((byte)(bits >> shift));
                    return;
                }
                if (shape == 2)
                {
                    uint bits = unchecked((uint)value) ^ _mapping.ImmediateMask ^ (uint)Position;
                    int rotation = _mapping.ImmediateRotation;
                    bits = (bits << rotation) | (bits >> (32 - rotation));
                    _code.Add(_mapping.MaskedI4!.Value);
                    for (int shift = 24; shift >= 0; shift -= 8) _code.Add((byte)(bits >> shift));
                    return;
                }
            }
            _code.Add(_mapping.GetByte(op));
            _code.Add((byte)(value >> 24));
            _code.Add((byte)(value >> 16));
            _code.Add((byte)(value >> 8));
            _code.Add((byte)value);
        }

        public void EmitI8(VMOpcode op, long value)
        {
            _code.Add(_mapping.GetByte(op));
            for (int i = 56; i >= 0; i -= 8)
                _code.Add((byte)(value >> i));
        }

        public void EmitR8(VMOpcode op, double value)
        {
            _code.Add(_mapping.GetByte(op));
            var bytes = BitConverter.GetBytes(value);
            // big-endian
            for (int i = 7; i >= 0; i--)
                _code.Add(bytes[i]);
        }

        public void EmitR4(VMOpcode op, float value)
        {
            _code.Add(_mapping.GetByte(op));
            var bytes = BitConverter.GetBytes(value);
            // big-endian
            for (int i = 3; i >= 0; i--)
                _code.Add(bytes[i]);
        }

        public void EmitU16(VMOpcode op, ushort value)
        {
            _code.Add(_mapping.GetByte(op));
            _code.Add((byte)(value >> 8));
            _code.Add((byte)value);
        }

        public void EmitCall(VMOpcode op, ushort tableIndex, byte argCount)
        {
            _code.Add(_mapping.GetByte(op));
            _code.Add((byte)(tableIndex >> 8));
            _code.Add((byte)tableIndex);
            _code.Add(argCount);
        }

        public void EmitByte(VMOpcode op, byte index)
        {
            _code.Add(_mapping.GetByte(op));
            _code.Add(index);
        }

        public byte[] Finish()
        {
            if (_code.Count > ushort.MaxValue)
            {
                throw new InvalidOperationException(
                    $"VM bytecode length {_code.Count} exceeds the 16-bit branch-address limit of {ushort.MaxValue} bytes.");
            }

            foreach (var (offset, label, relative) in _fixups)
            {
                if (!_labelPositions.TryGetValue(label, out int target))
                    throw new InvalidOperationException($"Unresolved label {label}");

                if ((uint)target > ushort.MaxValue)
                    throw new InvalidOperationException(
                        $"VM branch target {target} exceeds the 16-bit address limit.");

                int operand = relative ? (target - (offset + 2)) & ushort.MaxValue : target;
                _code[offset] = (byte)(operand >> 8);
                _code[offset + 1] = (byte)operand;
            }

            return _code.ToArray();
        }
    }
}
