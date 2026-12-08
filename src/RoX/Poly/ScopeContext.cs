using Microsoft.CodeAnalysis;
using System.Collections.Generic;
using System.Linq;

namespace RoX.Poly
{
    public sealed class ScopeVariable
    {
        public string Name { get; init; } = string.Empty;
        public string QualifiedTypeName { get; init; } = string.Empty;
        public SpecialType SpecialType { get; init; }
        public bool IsArray { get; init; }
        public bool IsValueType { get; init; }
    }

    public sealed class ScopeMember
    {
        public string Name { get; init; } = string.Empty;
        public string QualifiedTypeName { get; init; } = string.Empty;
        public SpecialType SpecialType { get; init; }
        public bool IsStatic { get; init; }
        public bool IsProperty { get; init; }
        public bool IsValueType { get; init; }
    }

    public sealed class ScopeContext
    {
        public List<ScopeVariable> Locals { get; } = new();
        public List<ScopeMember> Members { get; } = new();
        public bool IsStatic { get; init; }

        // Types the polymorphic junk generator can safely use in integer operations
        // (XOR, AND, etc.). ulong is excluded because `ulong ^ int` has no common type
        // (CS0034); double/float are excluded because bitwise ops aren't defined on them
        // (CS0019). HasNumericLocals and NumericLocals MUST use the same predicate, or a
        // scope with only excluded numerics reports HasNumericLocals=true while
        // NumericLocals is empty, crashing the generator on an empty pick.
        private static bool IsJunkNumeric(SpecialType type) => type is
            SpecialType.System_Int32
            or SpecialType.System_Int64
            or SpecialType.System_Int16
            or SpecialType.System_Byte
            or SpecialType.System_UInt32;

        public bool HasNumericLocals => Locals.Any(v => IsJunkNumeric(v.SpecialType));

        public bool HasStringLocals =>
            Locals.Any(v => v.SpecialType == SpecialType.System_String);

        public bool HasReferenceLocals =>
            Locals.Any(v => !v.IsValueType);

        public bool HasArrayLocals =>
            Locals.Any(v => v.IsArray);

        public bool HasAnyContext =>
            Locals.Count > 0 || Members.Count > 0;

        public IEnumerable<ScopeVariable> NumericLocals =>
            Locals.Where(v => IsJunkNumeric(v.SpecialType));

        public IEnumerable<ScopeVariable> StringLocals =>
            Locals.Where(v => v.SpecialType == SpecialType.System_String);

        public IEnumerable<ScopeVariable> ReferenceLocals =>
            Locals.Where(v => !v.IsValueType);

        public IEnumerable<ScopeVariable> ArrayLocals =>
            Locals.Where(v => v.IsArray);
    }
}
