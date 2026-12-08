using System.Linq;
using System.Threading.Tasks;
using RoX.ControlFlow;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

/// <summary>
/// Directive placement bugs found by running Newtonsoft.Json's test suite against
/// obfuscated output (scripts/Test-CorpusRuntime.ps1). A directive must begin its own line,
/// so the token before it has to keep the line break it ended with, and a region
/// opened before a rewritten statement has to close after the rewrite, not inside it.
/// </summary>
public sealed class PreprocessorDirectiveRegressionTests
{
    // Newtonsoft.Json Utilities/AsyncUtils.cs FromCanceled<T>: the wrapped Assert
    // call lost its trailing line break, producing "}#pragma warning disable".
    [Fact]
    public async Task OpaquePredicate_KeepsLineBreakBeforeFollowingDirective()
    {
        const string source = """
            public static class C
            {
                public static string M(int value)
                {
                    System.Console.WriteLine(value);
            #pragma warning disable CS0168
                    return value.ToString();
            #pragma warning restore CS0168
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
            Assert.Contains("_", text); // the WriteLine was wrapped
            Assert.DoesNotContain("}#", text);
        }
    }

    // Newtonsoft.Json JsonSerializer.GetMatchingConverter: "#if DEBUG" led the
    // wrapped statement into the new block while its "#endif" stayed outside. The
    // region must bracket the whole wrapper, so the output compiles with the symbol
    // defined (the configuration RoX loaded) and undefined (another build).
    [Fact]
    public async Task OpaquePredicate_KeepsConditionalRegionAroundWrappedStatement()
    {
        const string source = """
            #define CHECKS
            public static class C
            {
                public static int M(int value)
                {
            #if CHECKS
                    System.Console.WriteLine(value);
            #endif
                    System.Console.WriteLine(value + 1);
                    return value;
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
            Assert.Contains("_", text); // the statements were wrapped
            Assert.DoesNotContain("}#", text);

            var otherBuild = TestWorkspaceBuilder.CreateProject(text.Replace("#define CHECKS", ""));
            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(otherBuild.Solution));
            var otherText = (await otherBuild.Documents.Single().GetSyntaxRootAsync())!
                .DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>()
                .Select(call => call.ToString())
                .ToList();
            Assert.DoesNotContain("System.Console.WriteLine(value)", otherText);
            Assert.Contains("System.Console.WriteLine(value + 1)", otherText);
        }
    }

    // Newtonsoft.Json Serialization/TraceJsonReader.cs ReadAsDateTimeOffset: the
    // stub body's closing brace dropped its line break, producing "}#endif".
    [Fact]
    public async Task VMStub_KeepsLineBreakBeforeDirectiveAfterMethod()
    {
        const string source = """
            #define FEATURE
            namespace Demo;

            public static class Sample
            {
            #if FEATURE
                public static int Run()
                {
                    int left = 20;
                    int right = left + 1;
                    return left + right;
                }
            #endif
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var obfuscator = new VMObfuscator();
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Equal(1, obfuscator.LastReport.Virtualized);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        var sampleDocument = virtualized.Projects.Single().Documents.First(d => d.Id == project.Documents.Single().Id);
        var text = (await sampleDocument.GetTextAsync()).ToString();
        Assert.DoesNotContain("}#", text);
        Assert.Equal(
            41,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Sample", "Run"));
    }

    // Bytecode carries only the active branch of an #if, so a virtualized body would
    // run the loaded configuration's code in every build. Such bodies stay as written.
    [Fact]
    public async Task VM_DoesNotVirtualizeBodyWithConditionalDirectives()
    {
        const string source = """
            #define FEATURE
            namespace Demo;

            public static class Sample
            {
                public static int Run()
                {
                    int left = 20;
            #if FEATURE
                    left = left + 1;
            #else
                    left = left - 1;
            #endif
                    return left;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var obfuscator = new VMObfuscator();
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Equal(0, obfuscator.LastReport.Virtualized);
        var method = Assert.Single(obfuscator.LastReport.Methods);
        Assert.Contains("Preprocessor directives", method.Reason);
        var text = (await virtualized.GetDocument(project.Documents.Single().Id)!.GetTextAsync()).ToString();
        Assert.Contains("#else", text);
    }

    // Found by review: a region opened before the method and closed inside its body
    // lost its #endregion with the body (CS1038).
    [Fact]
    public async Task VM_DoesNotVirtualizeBodyClosingOuterRegion()
    {
        const string source = """
            namespace Demo;

            public static class Sample
            {
                #region Helpers
                public static int Run()
                {
                    int left = 20;
                    left = left + 1;
                    return left;
                #endregion
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var obfuscator = new VMObfuscator();
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(0, obfuscator.LastReport.Virtualized);
        Assert.Equal(21, await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Sample", "Run"));
    }
}
