using System.Linq;
using System.Threading.Tasks;
using RoX.ControlFlow;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

/// <summary>
/// Scope and accessibility bugs found by running Newtonsoft.Json's test suite against
/// obfuscated output (scripts/Test-CorpusRuntime.ps1).
/// </summary>
public sealed class CorpusScopeAndAccessRegressionTests
{
    // Newtonsoft.Json JToken.Annotations<T>: the if statement declaring the pattern
    // variable was wrapped in a nested block, so `yield return annotation;` no longer
    // saw it (CS0103).
    [Fact]
    public async Task OpaquePredicate_DoesNotWrapStatementDeclaringPatternVariable()
    {
        const string source = """
            using System.Collections.Generic;

            public static class C
            {
                public static IEnumerable<T> Single<T>(object o)
                {
                    System.Console.WriteLine(o);
                    if (!(o is T value))
                    {
                        yield break;
                    }

                    yield return value;
                }

                public static int Count(object o)
                {
                    System.Console.WriteLine(o);
                    if (o is not int number)
                        number = -1;
                    return number;
                }
            }
            """;

        for (var i = 0; i < 10; i++)
        {
            var context = new PassContext { Solution = TestWorkspaceBuilder.CreateProject(source).Solution };
            context.SetOptions(new OpaquePredicateOptions { WrapProbability = 100 });

            var result = await new OpaquePredicateObfuscationPass().ExecuteAsync(context);

            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result));
            var text = (await result.Projects.Single().Documents.Single().GetTextAsync()).ToString();
            Assert.Contains("_", text); // the WriteLine calls were still wrapped
        }
    }

    // Newtonsoft.Json DefaultJsonNameTable: `_entries[index]` on an array of the private
    // nested type Entry produced a thunk in the generated top-level data class that
    // named `DefaultJsonNameTable.Entry[]` (CS0122). The method must stay as written.
    [Fact]
    public async Task VM_KeepsMethodWhoseArrayElementTypeIsPrivate()
    {
        const string source = """
            namespace Demo;

            public class Table
            {
                private sealed class Entry
                {
                }

                private readonly Entry[] _entries = new Entry[] { new Entry(), null! };

                public int CountSet()
                {
                    int total = 0;
                    if (_entries[0] != null) total = total + 1;
                    if (_entries[1] != null) total = total + 1;
                    return total;
                }

                public int Grow()
                {
                    int size = 3;
                    object grown = new Entry[size];
                    return size;
                }

                public static int Run()
                {
                    var table = new Table();
                    return table.CountSet() * 10 + table.Grow();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        var report = obfuscator.LastReport.Methods.ToDictionary(m => m.Method, m => m.Status);
        Assert.NotEqual("virtualized", report.Single(kv => kv.Key.Contains("CountSet")).Value);
        Assert.NotEqual("virtualized", report.Single(kv => kv.Key.Contains("Grow")).Value);
        Assert.Equal(
            13,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Table", "Run"));
    }

    // Found by review of the array-thunk fix: operator and extension thunks also spelled
    // types in the top-level data class, so a private nested operand type or a private
    // derived receiver produced CS0122 there.
    [Fact]
    public async Task VM_OperatorAndExtensionThunksDoNotNamePrivateNestedTypes()
    {
        const string source = """
            namespace Demo;

            public class Animal
            {
                public int Legs = 2;
            }

            public static class AnimalExtensions
            {
                public static int Twice(this Animal animal) { return animal.Legs * 2; }
            }

            public class Outer
            {
                private struct Money
                {
                    public int V;
                    public Money(int v) { V = v; }
                    public static Money operator +(Money a, Money b) { return new Money(a.V + b.V); }
                    public static Money operator -(Money a) { return new Money(-a.V); }
                }

                private sealed class Dog : Animal
                {
                }

                public int Add()
                {
                    Money a = new Money(2);
                    Money b = new Money(3);
                    return (a + b).V;
                }

                public int Negate()
                {
                    Money a = new Money(7);
                    Money b = -a;
                    return b.V;
                }

                public int Extension()
                {
                    Dog dog = new Dog();
                    dog.Legs = 4;
                    return dog.Twice();
                }

                public static int Run()
                {
                    var outer = new Outer();
                    return outer.Add() * 100 + outer.Negate() * 10 + outer.Extension();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(
            500 - 70 + 8,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Outer", "Run"));

        // The extension call casts to the extension's parameter type instead.
        var report = obfuscator.LastReport.Methods.ToDictionary(m => m.Method, m => m.Status);
        Assert.Equal("virtualized", report.Single(kv => kv.Key.EndsWith("Outer.Extension()")).Value);
    }
}
