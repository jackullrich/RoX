using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

public sealed class VMDataSyntaxGenTests
{
    [Fact]
    public void Generate_KeepsPayloadArraysOnOneLineAfterFormatting()
    {
        var method = new VMMethodData
        {
            Index = 83,
            Result = new VMCompilationResult
            {
                Bytecode = [205, 158, 127, 207, 23, 45, 84, 14],
                Key = [129, 158, 127, 63, 23, 45, 85, 189],
                StringTable = ["first", "second"],
                ExceptionTable = [0, 31, 48, 72, -1],
            },
        };
        var emptyExceptionMethod = new VMMethodData
        {
            Index = 84,
            Result = new VMCompilationResult
            {
                Bytecode = [1],
                Key = [2],
            },
        };

        var (unit, _) = VMDataSyntaxGen.Generate(
            [method, emptyExceptionMethod],
            "Interpreter");
        using var workspace = new AdhocWorkspace();
        var formatted = Formatter.Format(unit, workspace);

        var bytecodeField = GetFieldText(formatted, "_bc_83");
        var keyField = GetFieldText(formatted, "_key_83");
        var exceptionField = GetFieldText(formatted, "_ex_83");

        Assert.Equal(
            "internal static readonly byte[] _bc_83 = new byte[] { 205, 158, 127, 207, 23, 45, 84, 14 };",
            bytecodeField);
        Assert.Equal(
            "internal static readonly byte[] _key_83 = new byte[] { 129, 158, 127, 63, 23, 45, 85, 189 };",
            keyField);
        Assert.Equal(
            "internal static readonly int[] _ex_83 = new int[] { 0, 31, 48, 72, -1 };",
            exceptionField);
        Assert.Equal(
            "internal static readonly int[] _ex_84 = new int[0];",
            GetFieldText(formatted, "_ex_84"));

        var stringField = GetFieldText(formatted, "_str_83");
        Assert.Contains('\n', stringField);
    }

    private static string GetFieldText(SyntaxNode root, string variableName)
    {
        return root.DescendantNodes()
            .OfType<FieldDeclarationSyntax>()
            .Single(field => field.Declaration.Variables.Any(
                variable => variable.Identifier.ValueText == variableName))
            .ToFullString()
            .Trim();
    }
}
