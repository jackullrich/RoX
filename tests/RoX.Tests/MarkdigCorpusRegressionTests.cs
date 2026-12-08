using System.Linq;
using System.Threading.Tasks;
using RoX.ControlFlow;
using RoX.StringEncryption;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

/// <summary>
/// Defects found by running Markdig's test suite against obfuscated output
/// (scripts/Test-CorpusRuntime.ps1).
/// </summary>
public sealed class MarkdigCorpusRegressionTests
{
    // Markdig LinkHelper.Urilize and Markdown.ToHtml: junk code in an opaque-predicate
    // branch read `local.GetHashCode()` on a ref struct local (ValueStringBuilder, a
    // rented renderer). A ref struct cannot be converted to System.ValueType, so the
    // output failed with CS0029. Span<T> compiles but its GetHashCode always throws.
    [Fact]
    public async Task OpaquePredicate_JunkDoesNotReadRefStructVariables()
    {
        const string source = """
            using System;

            public ref struct Cursor
            {
                public int Position;
            }

            public ref struct Reader
            {
                private Cursor _cursor;
                private ReadOnlySpan<char> _text;

                public Reader(ReadOnlySpan<char> text)
                {
                    _text = text;
                    _cursor = default;
                }

                public int Next()
                {
                    Console.WriteLine(1);
                    Console.WriteLine(2);
                    Console.WriteLine(3);
                    return _cursor.Position + _text.Length;
                }
            }

            public static class C
            {
                public static int Run(ReadOnlySpan<char> text, Cursor start)
                {
                    var cursor = new Cursor { Position = start.Position };
                    Span<int> numbers = new int[2];
                    Console.WriteLine(1);
                    Console.WriteLine(2);
                    Console.WriteLine(3);
                    Console.WriteLine(4);
                    return cursor.Position + text.Length + numbers.Length;
                }
            }
            """;

        for (var i = 0; i < 40; i++)
        {
            var context = new PassContext { Solution = TestWorkspaceBuilder.CreateProject(source).Solution };
            context.SetOptions(new OpaquePredicateOptions { WrapProbability = 100 });

            var result = await new OpaquePredicateObfuscationPass().ExecuteAsync(context);

            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result));
            var text = (await result.Projects.Single().Documents.Single().GetTextAsync()).ToString();
            Assert.NotEqual(source, text); // the WriteLine calls were still wrapped
            Assert.DoesNotContain("cursor.GetHashCode", text);
            Assert.DoesNotContain("start.GetHashCode", text);
            Assert.DoesNotContain("text.GetHashCode", text);
            Assert.DoesNotContain("numbers.GetHashCode", text);
            Assert.DoesNotContain("_cursor.GetHashCode", text);
            Assert.DoesNotContain("_text.GetHashCode", text);
        }
    }

    // Markdig HtmlHelper.TryParseHtmlTagHtmlComment: `builder.Append("--")` on a
    // `ref ValueStringBuilder` parameter became a string sink proxy that took the
    // builder by value. The append ran on a copy, so "<!-- x -->" rendered as
    // "<! x -->" (7 raw HTML tests failed). The same applies to any struct receiver
    // whose method can change it.
    [Fact]
    public async Task StringEncryption_SinkProxyDoesNotCopyMutableStructReceiver()
    {
        const string source = """
            namespace Demo;

            public struct Builder
            {
                private string _text;

                public void Append(string value)
                {
                    _text = (_text ?? "") + value;
                }

                public readonly string Describe(string prefix)
                {
                    return prefix + (_text ?? "");
                }
            }

            public ref struct RefBuilder
            {
                private string _text;

                public void Append(string value)
                {
                    _text = (_text ?? "") + value;
                }

                public string Text
                {
                    get { return _text ?? ""; }
                }
            }

            public static class Program
            {
                private static void Fill(ref Builder builder)
                {
                    builder.Append("<!");
                    builder.Append("--");
                }

                private static void FillRef(ref RefBuilder builder)
                {
                    builder.Append("--");
                    builder.Append(">");
                }

                public static string Run()
                {
                    var builder = new Builder();
                    Fill(ref builder);
                    builder.Append(" x ");
                    var tail = new RefBuilder();
                    FillRef(ref tail);
                    return builder.Describe("html:") + tail.Text;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Demo.Program", "Run");
        Assert.Equal("html:<!-- x -->", expected);

        for (var seed = 1; seed <= 5; seed++)
        {
            RNG.Seed(seed);
            var rewritten = await new StringEncryptor().EncryptAsync(
                project.Solution,
                new StringEncryptionOptions
                {
                    StateProbability = 100,
                    SinkProbability = 100,
                    CompareProbability = 100,
                });

            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
            Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(rewritten, "Demo.Program", "Run"));

            var helperText = (await rewritten.Projects.Single().Documents
                .Single(document => document.Name != "Test1.cs")
                .GetTextAsync()).ToString();
            Assert.DoesNotContain(".Append(", helperText);
            // A readonly member cannot change the receiver, so it is still proxied.
            Assert.Contains(".Describe(", helperText);
        }
    }

    // Markdig MarkdownExtensions.Configure:
    // `pipeline.UsePipeTables(new PipeTableOptions { UseGfmRules = true })` ran
    // virtualized without the initializer, so "gfm-pipetables" configured plain pipe
    // tables and 10 table tests failed.
    [Fact]
    public async Task VM_KeepsObjectInitializerOnArgumentOfExtensionCall()
    {
        const string source = """
            namespace Demo;

            public sealed class Options
            {
                public bool Gfm { get; set; }
                public int Level { get; set; }
            }

            public sealed class Builder
            {
                public int Score;

                public Builder Add(Options options)
                {
                    Score = Score + (options.Gfm ? 1000 : 0) + options.Level;
                    return this;
                }
            }

            public static class BuilderExtensions
            {
                public static Builder Use(this Builder builder, Options? options = null)
                {
                    if (options != null && options.Gfm)
                    {
                        builder.Score = builder.Score + 100 + options.Level;
                    }
                    else
                    {
                        builder.Score = builder.Score + 1;
                    }

                    return builder;
                }

                public static Builder Mark(this Builder builder, int amount, int scale = 2)
                {
                    builder.Score = builder.Score + amount * scale;
                    return builder;
                }
            }

            public static class Program
            {
                public static int Straight(Builder builder)
                {
                    builder.Use(new Options { Gfm = true, Level = 4 });
                    builder.Mark(3);
                    builder.Mark(3, 5);
                    return builder.Score;
                }

                public static int Extension(Builder builder, string name)
                {
                    switch (name)
                    {
                        case "plain":
                            builder.Use();
                            break;
                        case "gfm":
                            builder.Use(new Options { Gfm = true, Level = 5 });
                            break;
                    }

                    return builder.Score;
                }

                public static int Instance(Builder builder)
                {
                    builder.Add(new Options { Gfm = true, Level = 7 });
                    return builder.Score;
                }

                public static int Static(Builder builder)
                {
                    BuilderExtensions.Use(builder, new Options { Gfm = true, Level = 9 });
                    return builder.Score;
                }

                public static int Local()
                {
                    var options = new Options { Gfm = true, Level = 3 };
                    return options.Level + (options.Gfm ? 10 : 0);
                }

                public static string Run()
                {
                    return Extension(new Builder(), "gfm") + "," + Extension(new Builder(), "plain") + ","
                        + Instance(new Builder()) + "," + Static(new Builder()) + "," + Local() + ","
                        + Straight(new Builder());
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Demo.Program", "Run");
        Assert.Equal("105,1,1007,109,13,125", expected);

        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Program", "Run"));

        // With arguments matched to the right parameters these calls are virtualized.
        // Before, a required extension argument made the compiler give up on the method.
        var report = obfuscator.LastReport.Methods.ToDictionary(m => m.Method, m => m.Status);
        Assert.Equal("virtualized", report.Single(kv => kv.Key.Contains("Program.Extension(")).Value);
        Assert.Equal("virtualized", report.Single(kv => kv.Key.Contains("Program.Straight(")).Value);
    }

    // Found while fixing the extension-call arguments above: the VM emits arguments in
    // parameter order, but C# evaluates them in the order they are written. Named
    // arguments written out of parameter order ran their side effects in the wrong
    // order.
    [Fact]
    public async Task VM_KeepsMethodWithNamedArgumentsOutOfParameterOrder()
    {
        const string source = """
            namespace Demo;

            public sealed class Counter
            {
                private int _next;

                public int Next()
                {
                    _next = _next + 1;
                    return _next;
                }

                public Counter(int start)
                {
                    _next = start;
                }

                public Counter(int low, int high)
                {
                    _next = low * 10 + high;
                }
            }

            public static class Program
            {
                private static int Pack(int first, int second)
                {
                    return first * 10 + second;
                }

                private static int PackMore(this Counter counter, int first, int second)
                {
                    return first * 10 + second;
                }

                public static int OutOfOrder()
                {
                    var counter = new Counter(0);
                    return Pack(second: counter.Next(), first: counter.Next());
                }

                public static int OutOfOrderExtension()
                {
                    var counter = new Counter(0);
                    return counter.PackMore(second: counter.Next(), first: counter.Next());
                }

                public static int OutOfOrderConstructor()
                {
                    var counter = new Counter(0);
                    return new Counter(high: counter.Next(), low: counter.Next()).Next();
                }

                public static int InOrder()
                {
                    var counter = new Counter(0);
                    return Pack(first: counter.Next(), second: counter.Next());
                }

                public static string Run()
                {
                    return OutOfOrder() + "," + OutOfOrderExtension() + "," + OutOfOrderConstructor() + "," + InOrder();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Demo.Program", "Run");
        Assert.Equal("21,21,22,12", expected);

        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Program", "Run"));

        var report = obfuscator.LastReport.Methods.ToDictionary(m => m.Method, m => m.Status);
        Assert.NotEqual("virtualized", report.Single(kv => kv.Key.Contains("Program.OutOfOrder()")).Value);
        Assert.NotEqual("virtualized", report.Single(kv => kv.Key.Contains("Program.OutOfOrderExtension()")).Value);
        Assert.NotEqual("virtualized", report.Single(kv => kv.Key.Contains("Program.OutOfOrderConstructor()")).Value);
        Assert.Equal("virtualized", report.Single(kv => kv.Key.Contains("Program.InOrder()")).Value);
    }

    // Found by rerunning Newtonsoft.Json after the extension-call fix above made more
    // methods virtualizable (seed 666433084): a virtualized method that mentions
    // `typeof(void)` got a thunk spelled `typeof(global::System.Void)` (CS0673).
    [Fact]
    public async Task VM_SpellsTypeOfVoidWithTheKeyword()
    {
        const string source = """
            namespace Demo;

            public static class Program
            {
                public static int Classify(System.Type type)
                {
                    if (type == typeof(void))
                    {
                        return 1;
                    }

                    if (type == typeof(int))
                    {
                        return 2;
                    }

                    return 3;
                }

                public static int Run()
                {
                    return Classify(typeof(void)) * 100 + Classify(typeof(int)) * 10 + Classify(typeof(string));
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        var report = obfuscator.LastReport.Methods.ToDictionary(m => m.Method, m => m.Status);
        Assert.Equal("virtualized", report.Single(kv => kv.Key.Contains("Program.Classify(")).Value);
        Assert.Equal(123, await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Program", "Run"));
    }

    // Markdig RoundtripRenderer : TextRendererBase<RoundtripRenderer>: a virtualized
    // method used a non-public member declared in the generic base class. The bridge
    // was keyed by the constructed type's name, which matches no declaration, so it was
    // never injected and the call table referred to a method that did not exist
    // (CS0117).
    [Fact]
    public async Task VM_InjectsBridgeIntoGenericBaseClassDeclaration()
    {
        const string source = """
            namespace Demo;

            public abstract class RendererBase<T> where T : RendererBase<T>
            {
                protected int indent;
                private protected int Depth { get { return indent * 2; } }
                protected int Bump(int by) { indent = indent + by; return indent; }
                protected static int Scale(int value) { return value * 100; }
            }

            public sealed class Renderer : RendererBase<Renderer>
            {
                public int Run(int by)
                {
                    Bump(by);
                    indent = indent + 1;
                    return Scale(indent) + Depth;
                }

                public static int Go()
                {
                    return new Renderer().Run(3);
                }
            }

            public sealed class Other : RendererBase<Other>
            {
                public int Run(int by)
                {
                    Bump(by);
                    return Scale(indent) + Depth;
                }

                public static int Go()
                {
                    return new Other().Run(5);
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        var report = obfuscator.LastReport.Methods.ToDictionary(m => m.Method, m => m.Status);
        Assert.Equal("virtualized", report.Single(kv => kv.Key.EndsWith("Renderer.Run(int)")).Value);
        Assert.Equal("virtualized", report.Single(kv => kv.Key.EndsWith("Other.Run(int)")).Value);
        Assert.Equal(408, await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Renderer", "Go"));
        Assert.Equal(510, await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Other", "Go"));
    }
}
