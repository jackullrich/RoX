namespace RoX.StringEncryption
{
    public enum CipherOpKind
    {
        XorConst,
        AddConst,
        SubConst,
        Not,
        RotateLeft,
        RotateRight
    }

    public readonly struct CipherOp
    {
        public CipherOpKind Kind { get; }

        /// <summary>
        /// Constant operand. 0-255 for XOR/ADD/SUB, 1-7 for rotates, 0 (unused) for NOT.
        /// </summary>
        public byte Operand { get; }

        public CipherOp(CipherOpKind kind, byte operand)
        {
            Kind = kind;
            Operand = operand;
        }

        public byte Apply(byte input) => Kind switch
        {
            CipherOpKind.XorConst => (byte)(input ^ Operand),
            CipherOpKind.AddConst => (byte)(input + Operand),
            CipherOpKind.SubConst => (byte)(input - Operand),
            CipherOpKind.Not => (byte)~input,
            CipherOpKind.RotateLeft => (byte)((input << Operand) | (input >> (8 - Operand))),
            CipherOpKind.RotateRight => (byte)((input >> Operand) | (input << (8 - Operand))),
            _ => input
        };

        public byte Invert(byte input) => GetInverse().Apply(input);

        public CipherOp GetInverse() => Kind switch
        {
            CipherOpKind.XorConst => this,                                        // self-inverse
            CipherOpKind.AddConst => new CipherOp(CipherOpKind.SubConst, Operand),
            CipherOpKind.SubConst => new CipherOp(CipherOpKind.AddConst, Operand),
            CipherOpKind.Not => this,                                             // self-inverse
            CipherOpKind.RotateLeft => new CipherOp(CipherOpKind.RotateRight, Operand),
            CipherOpKind.RotateRight => new CipherOp(CipherOpKind.RotateLeft, Operand),
            _ => this
        };
    }
}
