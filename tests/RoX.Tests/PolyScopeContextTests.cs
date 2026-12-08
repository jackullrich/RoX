using System.Linq;
using Microsoft.CodeAnalysis;
using RoX.Poly;
using Xunit;

namespace RoX.Tests;

public sealed class PolyScopeContextTests
{
    [Theory]
    [InlineData(SpecialType.System_Double)]   // bitwise ops not defined (CS0019)
    [InlineData(SpecialType.System_Single)]
    [InlineData(SpecialType.System_UInt64)]   // ulong ^ int has no common type (CS0034)
    public void ScopeContext_ExcludedNumericTypes_AreNotJunkEligible(SpecialType specialType)
    {
        var scope = new ScopeContext();
        scope.Locals.Add(new ScopeVariable
        {
            Name = "v",
            SpecialType = specialType,
            IsValueType = true,
        });

        // The invariant that matters: HasNumericLocals must agree with NumericLocals,
        // otherwise the generator reports work to do but has nothing to pick (crash).
        Assert.Equal(scope.HasNumericLocals, scope.NumericLocals.Any());
        Assert.False(scope.HasNumericLocals);
    }

    [Fact]
    public void ScopeContext_Int32Local_IsJunkEligible()
    {
        var scope = new ScopeContext();
        scope.Locals.Add(new ScopeVariable
        {
            Name = "n",
            SpecialType = SpecialType.System_Int32,
            IsValueType = true,
        });

        Assert.True(scope.HasNumericLocals);
        Assert.Single(scope.NumericLocals);
    }
}
