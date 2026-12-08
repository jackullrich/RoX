using Microsoft.CodeAnalysis;
using System;
using System.Globalization;

namespace RoX.VMObfuscation;

internal static class VMNumericSupport
{
    internal static bool IsSupported(ITypeSymbol? type) => type?.SpecialType is
        SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16
        or SpecialType.System_UInt16 or SpecialType.System_Char or SpecialType.System_Int32
        or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
        or SpecialType.System_Single or SpecialType.System_Double;

    internal static bool NeedsExactBox(ITypeSymbol? type) => type?.SpecialType is
        SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16
        or SpecialType.System_UInt16 or SpecialType.System_Char
        or SpecialType.System_UInt32 or SpecialType.System_UInt64;
}

// Typed C# bridges preserve conversion/operator semantics and the exact boxed type.
// Evaluation of operands and assignment locations remains in the VM.
public sealed partial class CallTableBuilder
{
    internal ushort AddNumericConstant(ITypeSymbol type, object value)
    {
        if (!VMNumericSupport.NeedsExactBox(type)) throw new NotSupportedException("Unsupported exact VM constant.");
        string literal = value is char character ? ((int)character).ToString(CultureInfo.InvariantCulture)
            : Convert.ToString(value, CultureInfo.InvariantCulture)!;
        literal += value is ulong ? "UL" : "L";
        string expression = $"({FormatType(type)})({literal})";
        return AddEntry(CallTableEntryKind.Cast, "numeric-constant:" + expression,
            $"a => (object)unchecked({expression})");
    }

    internal ushort AddNumericConversion(ITypeSymbol source, ITypeSymbol target, bool isChecked = false)
    {
        if (!VMNumericSupport.IsSupported(source) || !VMNumericSupport.IsSupported(target))
            throw new NotSupportedException("Unsupported VM numeric conversion.");
        string expression = $"({FormatType(target)})(({FormatType(source)})a[0])";
        string mode = isChecked ? "checked" : "unchecked";
        return AddEntry(CallTableEntryKind.Cast, $"numeric-conversion:{mode}:{expression}",
            $"a => (object){mode}({expression})");
    }

    internal ushort AddNumericOperation(ITypeSymbol left, ITypeSymbol? right, string token,
        bool isChecked = false, bool compound = false, bool increment = false)
    {
        if (!VMNumericSupport.IsSupported(left) || (right != null && !VMNumericSupport.IsSupported(right)))
            throw new NotSupportedException("Unsupported VM numeric operand.");
        string mode = isChecked ? "checked" : "unchecked";
        string l = $"({FormatType(left)})a[0]";
        string r = right == null ? "" : $"({FormatType(right)})a[1]";
        // Materializing a constant RHS loses C# constant-expression conversions.
        // Spell out the compound assignment's final conversion to the location type.
        string update = compound
            ? $"v = ({FormatType(left)})(v {token[..^1]} ({r}));"
            : $"v{token};";
        string body = compound || increment
            ? $"a => {{ {mode} {{ var v = {l}; {update} return (object)v; }} }}"
            : $"a => (object){mode}({(right == null ? token + "(" + l + ")" : "(" + l + ") " + token + " (" + r + ")")})";
        return AddEntry(CallTableEntryKind.OperatorOverload, "numeric-operation:" + body, body);
    }
}
