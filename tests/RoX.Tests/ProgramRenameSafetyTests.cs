using System.IO;
using RoX.RoXRenamer;
using Xunit;

namespace RoX.Tests;

public sealed class ProgramRenameSafetyTests
{
    [Theory]
    [InlineData("balanced", RenameSafetyMode.Balanced)]
    [InlineData("STRICT", RenameSafetyMode.Strict)]
    [InlineData("Aggressive", RenameSafetyMode.Aggressive)]
    public void TryParseRenameSafetyMode_AcceptsNamedValues(
        string value,
        RenameSafetyMode expected)
    {
        Assert.True(Program.TryParseRenameSafetyMode(value, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("3")]
    [InlineData("999")]
    [InlineData("unknown")]
    public void TryParseRenameSafetyMode_RejectsUndefinedAndNumericValues(string value)
    {
        Assert.False(Program.TryParseRenameSafetyMode(value, out _));
    }

    [Fact]
    public void GetRenameSafetyReportPath_LeavesSingleSolutionPathUnchanged()
    {
        var configured = Path.Combine("reports", "rename-safety.json");

        var actual = Program.GetRenameSafetyReportPath(
            configured,
            Path.Combine("source", "Demo.sln"),
            solutionIndex: 0,
            solutionCount: 1);

        Assert.Equal(configured, actual);
    }

    [Fact]
    public void GetRenameSafetyReportPath_DerivesDistinctMultiSolutionPaths()
    {
        var configured = Path.Combine("reports", "rename-safety.json");

        var first = Program.GetRenameSafetyReportPath(
            configured,
            Path.Combine("source", "Alpha.sln"),
            solutionIndex: 0,
            solutionCount: 2);
        var second = Program.GetRenameSafetyReportPath(
            configured,
            Path.Combine("source", "Beta.slnx"),
            solutionIndex: 1,
            solutionCount: 2);

        Assert.Equal(Path.Combine("reports", "rename-safety.1-Alpha.json"), first);
        Assert.Equal(Path.Combine("reports", "rename-safety.2-Beta.json"), second);
        Assert.NotEqual(first, second);
    }
}
