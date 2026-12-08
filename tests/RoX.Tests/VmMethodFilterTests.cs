using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

public sealed class VmMethodFilterTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;

        namespace Demo;

        public enum Color { Red, Green }

        public readonly struct Delta
        {
            public Delta(int value) => Value = value;
            public int Value { get; }
            public static int operator +(int left, Delta right) => left + right.Value + 100;
        }

        public sealed class OptionalValues
        {
        }

        public sealed class OptionalEnumerator
        {
            private int _index;
            public int Current => _index;
            public bool MoveNext() => ++_index <= 2;
        }

        public static class OptionalValuesExtensions
        {
            public static OptionalEnumerator GetEnumerator(
                this OptionalValues values,
                int ignored = 0) => new OptionalEnumerator();
        }

        public static class Sample
        {
            public static int Counter;

            public static int Supported(int a, int b)
            {
                int x = a + b;
                int y = x * 2;
                return y - 1;
            }

            public static int ForeachArray(int[] items)
            {
                int sum = 0;
                foreach (var i in items) sum = sum + i;
                return sum;
            }

            public static int EnumCompare(Color c)
            {
                int r = 0;
                if (c == Color.Red) r = 1;
                return r;
            }

            public static int ByteArithmetic(byte a, byte b)
            {
                int x = a + b;
                int y = x + 1;
                return y;
            }

            public static int ForeachList(List<int> items)
            {
                int sum = 0;
                foreach (var i in items) sum = sum + i;
                return sum;
            }

            public static int ForeachOptionalExtension(OptionalValues items)
            {
                int sum = 0;
                foreach (var i in items) sum = sum + i;
                return sum;
            }

            public static int IncrementField()
            {
                int a = 1;
                Counter++;
                return a + Counter;
            }

            public static int Rethrow(int a)
            {
                int x = a + 1;
                int y = x + 1;
                try { return y; }
                catch { throw; }
            }

            public static long Widen(int a)
            {
                int x = a + 1;
                long y = x;
                return y + 1;
            }

            public static string FormatInterpolation(double value)
            {
                int n = 1;
                string s = $"{value:F2}";
                return s + n;
            }

            public static int DelegateAdd(Action left, Action right)
            {
                int n = 1;
                left += right;
                return n + 1;
            }

            public static int TruncateCast(double value)
            {
                int n = 1;
                int x = (int)value;
                return x + n;
            }

            public static int Callback() => 7;

            public static int MethodGroup()
            {
                Func<int> callback = Callback;
                int value = callback();
                return value + 1;
            }

            public static string NameOf()
            {
                string type = nameof(Sample);
                string method = nameof(NameOf);
                return type + method;
            }

            public static int UserDefinedCompound(Delta delta)
            {
                int total = 1;
                total += delta;
                return total;
            }

            public static int UserDefinedCompoundRun()
            {
                int total = 1;
                total += new Delta(2);
                return total;
            }
        }
        """;

    [Theory]
    [InlineData("Supported", true)]
    [InlineData("ForeachArray", true)]
    [InlineData("EnumCompare", true)]
    [InlineData("ByteArithmetic", true)]
    [InlineData("ForeachList", true)]
    [InlineData("ForeachOptionalExtension", false)]
    [InlineData("IncrementField", true)]
    [InlineData("Rethrow", false)]
    [InlineData("Widen", true)]
    [InlineData("FormatInterpolation", true)]
    [InlineData("DelegateAdd", false)]
    [InlineData("TruncateCast", true)]
    [InlineData("MethodGroup", false)]
    [InlineData("NameOf", true)]
    [InlineData("UserDefinedCompound", false)]
    [InlineData("UserDefinedCompoundRun", false)]
    public async Task IsEligible_MatchesExpectation(string methodName, bool expectedEligible)
    {
        var project = TestWorkspaceBuilder.CreateProject(Source);
        var document = project.Documents.First();
        var model = await document.GetSemanticModelAsync();
        var root = await document.GetSyntaxRootAsync();

        var method = root!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == methodName);

        Assert.Equal(expectedEligible, VMMethodFilter.IsEligible(method, model!));
    }

    [Fact]
    public async Task VirtualizeAsync_RetainsUserDefinedCompoundAssignment()
    {
        var project = TestWorkspaceBuilder.CreateProject(Source);
        var virtualized = await new VMObfuscator
        {
            Probability = 100,
            MinStatements = 3,
        }.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(
            103,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized,
                "Demo.Sample",
                "UserDefinedCompoundRun"));

        var root = await virtualized.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs")
            .GetSyntaxRootAsync();
        var method = root!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(candidate => candidate.Identifier.ValueText == "UserDefinedCompoundRun");
        Assert.Contains("+=", method.Body!.ToString());
    }

    [Fact]
    public async Task BridgeAnalysis_FailsClosedForForeignSourceCompilationSymbol()
    {
        var solution = TestWorkspaceBuilder.CreateSolution(
            new TestWorkspaceBuilder.TestProjectSpec(
                "Library",
                [
                    """
                    namespace Library;
                    public sealed class ForeignValue
                    {
                        public int Value { get; set; }
                    }
                    """
                ]),
            new TestWorkspaceBuilder.TestProjectSpec(
                "App",
                [
                    """
                    using Library;
                    namespace App;
                    public static class Consumer
                    {
                        public static int Read(ForeignValue value)
                        {
                            int current = value.Value;
                            int result = current + 1;
                            return result;
                        }
                    }
                    """
                ],
                ["Library"]));

        var libraryCompilation = await solution.Projects
            .Single(project => project.Name == "Library")
            .GetCompilationAsync();
        var appCompilation = await solution.Projects
            .Single(project => project.Name == "App")
            .GetCompilationAsync();
        var foreignProperty = libraryCompilation!
            .GetTypeByMetadataName("Library.ForeignValue")!
            .GetMembers("Value")
            .Single();
        var accessContext = appCompilation!
            .GetTypeByMetadataName("App.Consumer");

        Assert.True(VMBridgeSupport.RequiresBridge(foreignProperty, appCompilation));
        Assert.Null(VMBridgeSupport.FindBridgeTarget(foreignProperty, accessContext, appCompilation));
    }
}
