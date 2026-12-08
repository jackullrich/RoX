using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.DelegateProxy;
using Xunit;

namespace RoX.Tests;

public sealed class DelegateProxyTests
{
    [Fact]
    public async Task RunPassAsync_ProxiesSourceCallsConstructorsAndSafeExternalCalls()
    {
        const string source = """
            namespace Demo;

            public sealed class Widget
            {
                public enum Choice
                {
                    Default
                }

                public Widget(string name)
                {
                    Name = name;
                }

                public string Name { get; }

                internal static string StaticBuild(int value)
                {
                    return value.ToString();
                }

                internal string InstanceBuild(string value)
                {
                    return value.Trim();
                }

                private string Hidden()
                {
                    return Name;
                }

                internal static string Generic<T>(T value)
                {
                    return value.ToString();
                }

                public string Use()
                {
                    var a = StaticBuild(3);
                    var b = InstanceBuild(" x ");
                    var c = new Widget(a + b);
                    return string.Concat(c.Name, b);
                }

                public string SkipNamed()
                {
                    return StaticBuild(value: 1);
                }

                public string SkipGeneric()
                {
                    return Generic(1);
                }

                public string SkipPrivate()
                {
                    return Hidden();
                }

                public string SkipConditional(Widget w)
                {
                    return w?.InstanceBuild("x") ?? "";
                }

                public string SkipDefaultConstructor(Choice choice = new Choice())
                {
                    return choice.ToString();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var pass = new DelegateProxyPass
        {
            ProxyProbability = 100
        };

        var rewrittenSolution = await pass.RunPassAsync(project.Solution);

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution);
        Assert.Empty(errors);
        Assert.True(pass.ProxiedCount >= 4);

        var rewrittenProject = rewrittenSolution.Projects.Single();
        Assert.Equal(2, rewrittenProject.Documents.Count());

        var originalRoot = await rewrittenProject.Documents
            .Single(document => document.Name == "Test1.cs")
            .GetSyntaxRootAsync();
        var useMethod = originalRoot!.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Use");

        Assert.Empty(useMethod.DescendantNodes().OfType<ObjectCreationExpressionSyntax>());

        var originalText = originalRoot.ToFullString();
        Assert.Contains("StaticBuild(value: 1)", originalText);
        Assert.Contains("Generic(1)", originalText);
        Assert.Contains("Hidden()", originalText);
        Assert.Contains("?.InstanceBuild", originalText);
        Assert.Contains("Choice choice = new Choice()", originalText);

        var wrapperText = (await rewrittenProject.Documents
            .Single(document => document.Name != "Test1.cs")
            .GetTextAsync()).ToString();
        Assert.Contains("delegate", wrapperText);
        Assert.Contains("MethodImplOptions.NoInlining", wrapperText);
        Assert.Contains("??", wrapperText);
        Assert.Contains("new global::Demo.Widget", wrapperText);
        Assert.Contains("global::Demo.Widget.StaticBuild", wrapperText);
    }

    [Fact]
    public async Task RunPassAsync_DoesNotProxyCallsInsideConditionalRegions()
    {
        // A call inside #if ... #endif may be excluded under a different build
        // configuration than the one RoX analyzed, but the proxy table is always
        // compiled — proxying it would leave the wrapper referencing a type that does
        // not exist in that configuration (CS0234).
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static int Run()
                {
                    int n = 0;
            #if true
                    n = "abc".IndexOf("b");
            #endif
                    return n;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var pass = new DelegateProxyPass { ProxyProbability = 100 };
        var result = await pass.RunPassAsync(project.Solution);

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result);
        Assert.Empty(errors);

        var originalDoc = result.Projects.Single().Documents.Single(d => d.Name == "Test1.cs");
        var text = (await originalDoc.GetTextAsync()).ToString();

        // The conditional-region call was left in place, not lifted into the table.
        Assert.Contains(".IndexOf(", text);
    }

    [Fact]
    public async Task RunPassAsync_DoesNotProxyCallsWithUnresolvedNestedTypeArguments()
    {
        const string source = """
            using System.Collections.Generic;

            namespace Demo;

            internal static class External
            {
                internal static Dictionary<string, MissingMetadataType> Create()
                {
                    return null!;
                }
            }

            internal static class Sample
            {
                internal static object Run()
                {
                    return External.Create();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var pass = new DelegateProxyPass { ProxyProbability = 100 };

        var result = await pass.RunPassAsync(project.Solution);

        Assert.Equal(0, pass.ProxiedCount);
        Assert.Single(result.Projects.Single().Documents);
        var text = (await result.Projects.Single().Documents.Single().GetTextAsync()).ToString();
        Assert.Contains("External.Create()", text);
    }

    [Fact]
    public async Task RunPassAsync_PreservesDirectiveTriviaBeforeProxiedCall()
    {
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static void Run()
                {
            #if DEBUG
                    System.Console.WriteLine("debug");
            #endif
                    System.Console.WriteLine("active");
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var pass = new DelegateProxyPass { ProxyProbability = 100 };
        var result = await pass.RunPassAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result));
        var text = (await result.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs")
            .GetTextAsync()).ToString();
        Assert.Contains("#endif", text);
        Assert.Equal(1, pass.ProxiedCount);
    }
}
