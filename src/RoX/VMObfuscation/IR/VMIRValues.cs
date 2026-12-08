using Microsoft.CodeAnalysis;

namespace RoX.VMObfuscation.IR
{
    internal readonly record struct VMValueId(int Value)
    {
        public override string ToString() => $"v{Value}";
    }

    internal readonly record struct VMBlockId(int Value)
    {
        public override string ToString() => $"B{Value}";
    }

    internal readonly record struct VMLocalId(int Value)
    {
        public override string ToString() => $"l{Value}";
    }

    internal readonly record struct VMArgumentId(int Value)
    {
        public override string ToString() => $"a{Value}";
    }

    internal sealed record VMValue(VMValueId Id, VMIRType Type);

    internal sealed record VMIRLocal(
        VMLocalId Id,
        VMIRType Type,
        ILocalSymbol? Symbol,
        bool IsTemporary);

    internal sealed record VMIRArgument(
        VMArgumentId Id,
        VMIRType Type,
        IParameterSymbol? Symbol,
        bool IsInstanceReceiver);
}
