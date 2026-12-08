using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using RoX.RoXRenamer;
using Xunit;

namespace RoX.Tests;

/// <summary>
/// The renamer resolves the method name of a call through the call expression, not
/// through the name (SemanticBatchRenamer.TryGetInvokedMethodInfo). These check that
/// it still renames every kind of callee correctly, and that it stays fast where
/// asking about the name was not.
/// </summary>
public sealed class RenamerCallResolutionTests
{
    // Every way an identifier can sit in front of an argument list. A delegate field,
    // a delegate property and a delegate local are invoked through Invoke, so their
    // names must still be resolved as the field, property or local.
    [Fact]
    public async Task RenameAsync_RenamesEveryKindOfCalleeConsistently()
    {
        const string source = """
            using System;

            namespace Demo
            {
                internal static class Extensions
                {
                    internal static int Twice(this int value) { return value * 2; }
                    internal static T Same<T>(this T value) { return value; }
                }

                internal sealed class Worker
                {
                    internal Func<int, int> Callback = value => value + 1;
                    internal Func<int, int> Property { get; } = value => value + 2;

                    internal static int Add(int left, int right) { return left + right; }
                    internal static int Add(string left, int right) { return left.Length + right; }
                    internal int Instance(int value) { return value + 3; }
                    internal static T Generic<T>(T value) { return value; }
                    internal Worker Self() { return this; }

                    internal int Run()
                    {
                        Func<int, int> local = value => value + 4;
                        int Inner(int value) { return value + 5; }
                        Worker maybe = this;

                        return Add(1, 2)                      // static method, overload 1
                            + Add("ab", 1)                    // static method, overload 2
                            + Worker.Add(1, 1)                // qualified
                            + global::Demo.Worker.Add(2, 2)   // alias qualified
                            + Instance(1)                     // instance method
                            + this.Instance(2)
                            + (maybe?.Instance(3) ?? 0)       // conditional access
                            + Self().Self().Instance(4)       // chained calls
                            + Callback(10)                    // delegate field
                            + this.Property(10)               // delegate property
                            + local(10)                       // delegate local
                            + Inner(10)                       // local function
                            + Generic<int>(7)                 // generic, explicit
                            + Generic(8)                      // generic, inferred
                            + 5.Twice()                       // extension method
                            + 6.Same().Twice()
                            + nameof(Add).Length;             // nameof on a method group
                    }
                }

                public static class Program
                {
                    public static int Run() { return new Worker().Run(); }
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(project.Solution));
        var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Demo.Program", "Run");

        var rewritten = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions { SafetyMode = RenameSafetyMode.Balanced });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(rewritten, "Demo.Program", "Run"));

        var text = (await rewritten.Projects.Single().Documents.Single().GetTextAsync()).ToString();
        // Local functions are not renamed, so Inner is not in this list.
        foreach (var renamed in new[] { "Instance", "Callback", "Property", "Generic", "Twice", "Self" })
            Assert.DoesNotContain(renamed + "(", text);

        // nameof(Add) keeps Add and both of its overloads (rename safety, NameOfValue).
        Assert.Contains("Add(1, 2)", text);
    }

    // A field initializer with thousands of calls is what the VM's bytecode array
    // looks like after const-encode. Asking the semantic model about each method name
    // there re-binds the whole initializer, so the time grew with the square of its
    // size: this input took minutes. It should take a second or two; the limit is
    // generous so that a loaded machine does not fail the test, and far below what
    // the quadratic path needs.
    [Fact]
    public async Task RenameAsync_StaysFastInsideAVeryLargeInitializer()
    {
        const int count = 3000;
        var elements = string.Join(", ", Enumerable.Range(0, count)
            .Select(i => $"unchecked(((byte)(global::Demo.Helper.Nested.Decode({i}))))"));

        var source = new StringBuilder()
            .AppendLine("namespace Demo")
            .AppendLine("{")
            .AppendLine("    internal static class Helper")
            .AppendLine("    {")
            .AppendLine("        internal static class Nested { internal static int Decode(int value) { return value + 1; } }")
            .AppendLine("    }")
            .AppendLine("    internal static class Data")
            .AppendLine("    {")
            .Append("        internal static readonly byte[] Code = new byte[] { ").Append(elements).AppendLine(" };")
            .AppendLine("    }")
            .AppendLine("    public static class Program")
            .AppendLine("    {")
            .AppendLine("        public static int Run() { int sum = 0; foreach (byte b in Data.Code) { sum = sum + b; } return sum; }")
            .AppendLine("    }")
            .AppendLine("}")
            .ToString();

        var project = TestWorkspaceBuilder.CreateProject(source);
        var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Demo.Program", "Run");

        // The renamer logs how long each of its phases took; a failure shows them.
        var log = new System.IO.StringWriter();
        var previousOut = Console.Out;
        Console.SetOut(log);
        var clock = Stopwatch.StartNew();
        Microsoft.CodeAnalysis.Solution rewritten;
        try
        {
            rewritten = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
                project.Solution,
                new RenamerOptions { SafetyMode = RenameSafetyMode.Balanced });
        }
        finally
        {
            clock.Stop();
            Console.SetOut(previousOut);
        }

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(rewritten, "Demo.Program", "Run"));

        var text = (await rewritten.Projects.Single().Documents.Single().GetTextAsync()).ToString();
        Assert.DoesNotContain("Decode", text);
        Assert.DoesNotContain("Nested", text);

        Assert.True(
            clock.Elapsed < TimeSpan.FromSeconds(30),
            $"Renaming a {count}-element initializer took {clock.Elapsed.TotalSeconds:F1} s.{Environment.NewLine}{log}");
    }
}
