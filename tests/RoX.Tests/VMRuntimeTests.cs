using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

public sealed class VMRuntimeTests
{
    [Fact]
    public async Task VirtualizeAsync_PreservesCoreControlFlowAndArrayBehavior()
    {
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static int Run()
                {
                    int total = 0;
                    for (int i = 0; i < 6; i++)
                    {
                        if ((i & 1) == 0)
                            total += i * 3;
                        else
                            total -= i;
                    }

                    int[] values = new[] { 2, 4, 6 };
                    foreach (int value in values)
                        total += value;

                    return total;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Sample", "Run");

        var virtualized = await new VMObfuscator
        {
            Probability = 100,
            MinStatements = 3,
        }.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));

        var sourceRoot = await virtualized.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs")
            .GetSyntaxRootAsync();
        var runMethod = sourceRoot!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Run");

        Assert.DoesNotContain("for", runMethod.Body!.ToString());
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());

        var result = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            virtualized, "Demo.Sample", "Run");

        Assert.Equal(original, result);
        Assert.Equal(21, result);
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesBuiltInReferenceEquality()
    {
        const string source = """
            namespace Demo;

            public sealed class AlwaysEqual
            {
                public override bool Equals(object obj) => true;
                public override int GetHashCode() => 1;
            }

            public static class Sample
            {
                public static int Run()
                {
                    var left = new AlwaysEqual();
                    var right = new AlwaysEqual();
                    int same = left == right ? 1 : 0;
                    int different = left != right ? 10 : 0;
                    return same + different;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Sample", "Run");

        var virtualized = await new VMObfuscator
        {
            Probability = 100,
            MinStatements = 3,
        }.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());

        var result = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            virtualized, "Demo.Sample", "Run");

        Assert.Equal(10, original);
        Assert.Equal(original, result);
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesStringValueEquality()
    {
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static int Run()
                {
                    string left = string.Join("", new[] { "r", "o", "x" });
                    string right = "rox";
                    int equal = left == right ? 100 : 0;
                    int distinct = object.ReferenceEquals(left, right) ? 0 : 1;
                    return equal + distinct;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var virtualized = await new VMObfuscator().VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());
        Assert.Equal(
            101,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized, "Demo.Sample", "Run"));
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesSinglePrecisionArithmetic()
    {
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static float Run()
                {
                    float left = 1.5f;
                    float right = left * 2.0f;
                    float result = right + 0.25f;
                    return result;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Sample", "Run");
        var virtualized = await new VMObfuscator().VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());
        Assert.Equal(
            original,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized, "Demo.Sample", "Run"));
        Assert.Equal(3.25f, original);
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesTypedCatchBehavior()
    {
        const string source = """
            using System;

            namespace Demo;

            public static class Sample
            {
                public static int Run()
                {
                    try
                    {
                        throw new InvalidOperationException("boom");
                    }
                    catch (InvalidOperationException ex)
                    {
                        int length = ex.Message.Length;
                        return length;
                    }
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Sample", "Run");
        var virtualized = await new VMObfuscator
        {
            Probability = 100,
            MinStatements = 1,
        }.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());
        Assert.Equal(
            original,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized, "Demo.Sample", "Run"));
        Assert.Equal(4, original);
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesNestedInstanceCallsAndPrivateFieldBridges()
    {
        const string source = """
            namespace Demo;

            public sealed class Counter
            {
                private int _value = 5;

                public int Compute()
                {
                    _value += 2;
                    int scaled = _value * 3;
                    _value = scaled - 1;
                    return _value;
                }
            }

            public static class Sample
            {
                public static int Run()
                {
                    var counter = new Counter();
                    int first = counter.Compute();
                    int second = counter.Compute();
                    return first * 100 + second;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Sample", "Run");
        var virtualized = await new VMObfuscator().VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());

        var sourceText = (await virtualized.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs")
            .GetTextAsync()).ToString();
        Assert.DoesNotContain("_value += 2", sourceText);
        Assert.DoesNotContain("counter.Compute()", sourceText);

        Assert.Equal(
            original,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized, "Demo.Sample", "Run"));
        Assert.Equal(2065, original);
    }

    [Fact]
    public async Task VirtualizeAsync_BridgesProtectedMetadataMembersThroughDerivedSourceType()
    {
        const string source = """
            using System;
            using Microsoft.Win32.SafeHandles;

            namespace Demo;

            public sealed class DemoHandle : SafeHandleZeroOrMinusOneIsInvalid
            {
                public DemoHandle(IntPtr value) : base(true)
                {
                    SetHandle(value);
                }

                protected override bool ReleaseHandle() => true;

                public IntPtr RewriteHandle(IntPtr value)
                {
                    SetHandle(value);
                    IntPtr first = handle;
                    handle = first;
                    return handle;
                }
            }

            public static class Sample
            {
                public static int Run()
                {
                    using var handle = new DemoHandle(new IntPtr(42));
                    return handle.RewriteHandle(new IntPtr(47)).ToInt32();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var virtualized = await new VMObfuscator
        {
            Probability = 100,
            MinStatements = 3,
        }.VirtualizeAsync(project.Solution);

        var sourceDocument = virtualized.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs");
        var sourceRoot = await sourceDocument.GetSyntaxRootAsync();
        var rewriteMethod = sourceRoot!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "RewriteHandle");
        var rewriteBody = rewriteMethod.Body!.ToFullString();
        Assert.DoesNotContain("SetHandle(value)", rewriteBody);
        Assert.DoesNotContain("IntPtr first = handle", rewriteBody);

        var generatedText = string.Join(
            Environment.NewLine,
            await Task.WhenAll(virtualized.Projects.Single().Documents.Select(
                async document => (await document.GetTextAsync()).ToString())));
        Assert.Contains("global::Demo.DemoHandle.__rox_vm_b_", generatedText);
        Assert.DoesNotContain("SafeHandle.__rox_vm_b_", generatedText);

        foreach (var documentId in virtualized.Projects.Single().DocumentIds.ToArray())
        {
            var documentText = await virtualized.GetDocument(documentId)!.GetTextAsync();
            virtualized = virtualized.WithDocumentText(
                documentId,
                Microsoft.CodeAnalysis.Text.SourceText.From(documentText.ToString()));
        }

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));

        Assert.Equal(
            47,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized, "Demo.Sample", "Run"));
    }

    [Fact]
    public async Task VirtualizeAsync_BridgesProtectedGenericMetadataProperty()
    {
        const string source = """
            using System.Collections.ObjectModel;

            namespace Demo;

            public sealed class DemoCollection : Collection<int>
            {
                public int ReadItems()
                {
                    int first = Items[0];
                    int count = Items.Count;
                    int again = Items[0];
                    return first * 100 + count * 10 + again;
                }
            }

            public static class Sample
            {
                public static int Run()
                {
                    var collection = new DemoCollection();
                    collection.Add(6);
                    return collection.ReadItems();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var virtualized = await new VMObfuscator
        {
            Probability = 100,
            MinStatements = 4,
        }.VirtualizeAsync(project.Solution);

        var sourceText = (await virtualized.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs")
            .GetTextAsync()).ToString();
        Assert.DoesNotContain("int first = Items[0]", sourceText);

        var generatedText = string.Join(
            Environment.NewLine,
            await Task.WhenAll(virtualized.Projects.Single().Documents.Select(
                async document => (await document.GetTextAsync()).ToString())));
        Assert.Contains("global::Demo.DemoCollection.__rox_vm_b_", generatedText);
        Assert.DoesNotContain("Collection<global::System.Int32>.__rox_vm_b_", generatedText);

        foreach (var documentId in virtualized.Projects.Single().DocumentIds.ToArray())
        {
            var documentText = await virtualized.GetDocument(documentId)!.GetTextAsync();
            virtualized = virtualized.WithDocumentText(
                documentId,
                Microsoft.CodeAnalysis.Text.SourceText.From(documentText.ToString()));
        }

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(
            616,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized, "Demo.Sample", "Run"));
    }

    [Fact]
    public async Task VirtualizeAsync_BridgesProtectedInternalMembersAcrossAssemblyBoundary()
    {
        const string baseSource = """
            namespace External;

            public class Base
            {
                protected internal int Value;

                protected internal int Bump(int delta)
                {
                    Value += delta;
                    return Value;
                }
            }
            """;

        var baseProject = TestWorkspaceBuilder.CreateProject(baseSource);
        var baseCompilation = await baseProject.GetCompilationAsync();
        Assert.NotNull(baseCompilation);
        baseCompilation = baseCompilation!.WithAssemblyName(
            "RoXExternalBridgeFixture_" + Guid.NewGuid().ToString("N"));

        using var baseImage = new MemoryStream();
        var baseEmit = baseCompilation.Emit(baseImage);
        Assert.True(
            baseEmit.Success,
            string.Join(Environment.NewLine, baseEmit.Diagnostics));
        var baseBytes = baseImage.ToArray();
        using (var dependencyStream = new MemoryStream(baseBytes))
        {
            _ = System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromStream(
                dependencyStream);
        }

        const string source = """
            namespace Demo;

            public sealed class Derived : External.Base
            {
                public int Compute()
                {
                    Value = 40;
                    int bumped = Bump(2);
                    return Value + bumped;
                }
            }

            public static class Sample
            {
                public static int Run()
                {
                    var value = new Derived();
                    return value.Compute();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source)
            .AddMetadataReference(
                Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(baseBytes));
        var virtualized = await new VMObfuscator
        {
            Probability = 100,
            MinStatements = 3,
        }.VirtualizeAsync(project.Solution);

        var sourceText = (await virtualized.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs")
            .GetTextAsync()).ToString();
        Assert.DoesNotContain("Value = 40", sourceText);

        var generatedText = string.Join(
            Environment.NewLine,
            await Task.WhenAll(virtualized.Projects.Single().Documents.Select(
                async document => (await document.GetTextAsync()).ToString())));
        Assert.Contains("global::Demo.Derived.__rox_vm_b_", generatedText);
        Assert.DoesNotContain("global::External.Base.__rox_vm_b_", generatedText);

        foreach (var documentId in virtualized.Projects.Single().DocumentIds.ToArray())
        {
            var documentText = await virtualized.GetDocument(documentId)!.GetTextAsync();
            virtualized = virtualized.WithDocumentText(
                documentId,
                Microsoft.CodeAnalysis.Text.SourceText.From(documentText.ToString()));
        }

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(
            84,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized, "Demo.Sample", "Run"));
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesSupportedImplicitNumericConversions()
    {
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static double Run()
                {
                    int narrow = 3;
                    long wide = narrow;
                    double floating = wide;
                    return floating + 0.5;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var virtualized = await new VMObfuscator().VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());
        Assert.Equal(
            3.5d,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized, "Demo.Sample", "Run"));
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesSinglePrecisionDefaultsAndExplicitConversion()
    {
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static float Run()
                {
                    float implicitDefault = default;
                    float explicitDefault = default(float);
                    float converted = (float)1.25d;
                    return implicitDefault + explicitDefault + converted;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var virtualized = await new VMObfuscator().VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());
        Assert.Equal(
            1.25f,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized, "Demo.Sample", "Run"));
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesNameOfConstants()
    {
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static string Run()
                {
                    string type = nameof(Sample);
                    string method = nameof(Run);
                    string separator = ".";
                    return type + separator + method;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var virtualized = await new VMObfuscator().VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());
        Assert.Equal(
            "Sample.Run",
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized, "Demo.Sample", "Run"));
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesConsumedAndChainedLocalAssignments()
    {
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static int Run()
                {
                    int first = 0;
                    int second = 0;
                    int chained = first = second = 5;
                    int compound = (first += 2);
                    return (second = 3) + chained * 10 + compound * 100 + first * 1000;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Sample", "Run");
        var virtualized = await new VMObfuscator().VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());
        Assert.Equal(
            original,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized, "Demo.Sample", "Run"));
        Assert.Equal(7753, original);
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesFormattedAlignedInterpolation()
    {
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static string Run()
                {
                    const int width = 8;
                    double value = 12.345;
                    string formatted = $"{{{value,width:F2}}}";
                    string padded = $"{42:D4}";
                    formatted += "|" + padded;
                    return formatted;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Sample", "Run");
        var virtualized = await new VMObfuscator().VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());
        Assert.Equal(
            original,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized, "Demo.Sample", "Run"));
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesSimpleConditionalMemberAndMethodAccess()
    {
        const string source = """
            namespace Demo;

            public sealed class Node
            {
                public Node(string name) => Name = name;
                public string Name { get; }
                public string Echo(string suffix) => Name + suffix;
            }

            public static class Sample
            {
                public static string Run()
                {
                    Node present = new Node("rox");
                    Node missing = null;
                    string property = present?.Name ?? "none";
                    string method = present?.Echo("!") ?? "none";
                    string absent = missing?.Name ?? "none";
                    return property + "|" + method + "|" + absent;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Sample", "Run");
        var virtualized = await new VMObfuscator().VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());
        Assert.Equal(
            original,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized, "Demo.Sample", "Run"));
        Assert.Equal("rox|rox!|none", original);
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesEnumEqualityCallsAndSwitches()
    {
        const string source = """
            namespace Demo;

            public enum Mode
            {
                Off = 0,
                Ready = 2,
                Busy = 4,
            }

            public static class Sample
            {
                public static int Weight(Mode mode) => mode == Mode.Ready ? 100 : 0;

                public static int Run()
                {
                    Mode mode = Mode.Ready;
                    int equality = mode == Mode.Ready ? 10 : 0;
                    int switched = 0;
                    switch (mode)
                    {
                        case Mode.Ready:
                            switched = 20;
                            break;
                        default:
                            switched = -1;
                            break;
                    }

                    int different = mode != Mode.Busy ? 1 : 0;
                    return equality + switched + different + Weight(mode);
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Sample", "Run");
        var virtualized = await new VMObfuscator().VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());
        Assert.Equal(
            original,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized, "Demo.Sample", "Run"));
        Assert.Equal(131, original);
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesConstantSwitchExpressions()
    {
        const string source = """
            namespace Demo;

            public enum State
            {
                Off,
                On,
                Unknown,
            }

            public static class Sample
            {
                public static int Run()
                {
                    State state = State.On;
                    int score = state switch
                    {
                        State.Off => 1,
                        State.On => 10,
                        _ => -1,
                    };
                    string label = score switch
                    {
                        10 => "ten",
                        _ => "other",
                    };
                    int bonus = label == "ten" ? 100 : 0;
                    return score + bonus;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Sample", "Run");
        var virtualized = await new VMObfuscator().VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());
        Assert.Equal(
            original,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(
                virtualized, "Demo.Sample", "Run"));
        Assert.Equal(110, original);
    }
}
