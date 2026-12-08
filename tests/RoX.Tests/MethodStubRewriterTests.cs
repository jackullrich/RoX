using System;
using Microsoft.CodeAnalysis.CSharp;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

public sealed class MethodStubRewriterTests
{
    [Fact]
    public void BuildExecCallExpression_SerializesAsValidCSharpWithoutFormatter()
    {
        var stub = new MethodStubInfo
        {
            InterpreterClassName = "Interpreter",
            ExecMethodName = "Exec",
            DataClassName = "Data",
            MethodIndex = 1,
            NumLocals = 2,
            MaxStack = 3,
            IsStatic = false,
            ParameterNames = ["value"],
        };

        var serialized = stub.BuildExecCallExpression().ToFullString();

        Assert.Contains("new object[]", serialized);
        Assert.DoesNotContain("newobject", serialized);

        var reparsed = SyntaxFactory.ParseExpression(serialized);
        Assert.False(
            reparsed.ContainsDiagnostics,
            string.Join(Environment.NewLine, reparsed.GetDiagnostics()));
    }
}
