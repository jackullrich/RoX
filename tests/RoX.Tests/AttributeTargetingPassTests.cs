using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.CodeFixes;
using RoX.ConstantEncoding;
using RoX.ControlFlow;
using RoX.DelegateProxy;
using RoX.StringEncryption;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

public sealed class AttributeTargetingPassTests
{
    [Theory]
    [InlineData(StringEncryptionProfile.Legacy)]
    [InlineData(StringEncryptionProfile.Mixed)]
    [InlineData(StringEncryptionProfile.Pooled)]
    public async Task StringEncryption_RequireMode_OnlyRewritesSelectedMethod(StringEncryptionProfile profile)
    {
        const string source = """
            using System.Reflection;

            public static class Sample
            {
                [Obfuscation(Exclude = false, Feature = "string-encrypt", StripAfterObfuscation = false)]
                public static string Selected() => "chosen-secret";

                public static string Unselected() => "untouched-secret";
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewritten = await new StringEncryptor().EncryptAsync(
            project.Solution,
            new StringEncryptionOptions { Profile = profile },
            default,
            CreateRequirePolicy());

        var text = await GetSourceTextAsync(rewritten);
        Assert.DoesNotContain("chosen-secret", text);
        Assert.Contains("untouched-secret", text);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
    }

    [Fact]
    public async Task ConstantEncoding_RequireMode_OnlyRewritesSelectedMethod()
    {
        const string source = """
            using System.Reflection;

            public static class Sample
            {
                [Obfuscation(Exclude = false, Feature = "const-encode", StripAfterObfuscation = false)]
                public static int Selected() => 2468;

                public static int Unselected() => 9753;
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var encoder = new ConstantEncoder
        {
            Profile = ConstantEncodingProfile.Mba,
            EncodeProbability = 100,
        };
        var rewritten = await encoder.EncodeAsync(
            project.Solution,
            default,
            CreateRequirePolicy());

        var text = await GetSourceTextAsync(rewritten);
        Assert.DoesNotContain("=> 2468", text);
        Assert.Contains("=> 9753", text);
        Assert.Equal(1, encoder.EncodedCount);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
    }

    [Fact]
    public async Task Vm_RequireMode_OnlyVirtualizesSelectedMethod()
    {
        const string source = """
            using System.Reflection;

            public static class Sample
            {
                [Obfuscation(Exclude = false, Feature = "vm", StripAfterObfuscation = false)]
                public static int Selected()
                {
                    int value = 1;
                    value += 2;
                    return value;
                }

                public static int Unselected()
                {
                    int value = 4;
                    value += 5;
                    return value;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewritten = await new VMObfuscator
        {
            Probability = 100,
            MinStatements = 3,
        }.VirtualizeAsync(project.Solution, default, CreateRequirePolicy());

        var sourceRoot = await GetSourceRootAsync(rewritten);
        var selected = GetMethod(sourceRoot, "Selected");
        var unselected = GetMethod(sourceRoot, "Unselected");

        Assert.Single(selected.Body!.Statements);
        Assert.Contains("value += 5", unselected.Body!.ToString());
        Assert.Equal(3, rewritten.Projects.Single().Documents.Count());
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
    }

    [Fact]
    public async Task DelegateProxy_RequireMode_OnlyRewritesCallsInSelectedMethod()
    {
        const string source = """
            using System;
            using System.Reflection;

            public static class Sample
            {
                [Obfuscation(Exclude = false, Feature = "delegate-proxy", StripAfterObfuscation = false)]
                public static int Selected() => Math.Abs(-7);

                public static int Unselected() => Math.Abs(-9);
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var pass = new DelegateProxyPass { ProxyProbability = 100 };
        var rewritten = await pass.RunPassAsync(
            project.Solution,
            default,
            CreateRequirePolicy());

        var sourceRoot = await GetSourceRootAsync(rewritten);
        Assert.DoesNotContain("Math.Abs", GetMethod(sourceRoot, "Selected").ToString());
        Assert.Contains("Math.Abs", GetMethod(sourceRoot, "Unselected").ToString());
        Assert.Equal(1, pass.ProxiedCount);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
    }

    [Fact]
    public async Task OpaquePredicate_RequireMode_OnlyWrapsSelectedMethod()
    {
        const string source = """
            using System.Reflection;

            public static class Sample
            {
                private static int _value;

                [Obfuscation(Exclude = false, Feature = "opaque-pred", StripAfterObfuscation = false)]
                public static int Selected()
                {
                    _value++;
                    return _value;
                }

                public static int Unselected()
                {
                    _value++;
                    return _value;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var pass = new OpaquePredicatePass { WrapProbability = 100 };
        var rewritten = await pass.RunPassAsync(
            project.Solution,
            default,
            CreateRequirePolicy());

        var sourceRoot = await GetSourceRootAsync(rewritten);
        Assert.NotEmpty(GetMethod(sourceRoot, "Selected").DescendantNodes().OfType<IfStatementSyntax>());
        Assert.Empty(GetMethod(sourceRoot, "Unselected").DescendantNodes().OfType<IfStatementSyntax>());
        Assert.Equal(1, pass.WrappedCount);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
    }

    [Fact]
    public async Task ControlFlow_RequireMode_OnlyFlattensSelectedMethod()
    {
        const string source = """
            using System.Reflection;

            public static class Sample
            {
                [Obfuscation(Exclude = false, Feature = "control-flow", StripAfterObfuscation = false)]
                public static int Selected()
                {
                    int value;
                    value = 1;
                    value += 2;
                    return value;
                }

                public static int Unselected()
                {
                    int value;
                    value = 4;
                    value += 5;
                    return value;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var pass = new ControlFlowPass { SuppressWarnings = false };
        var rewritten = await pass.RunPassAsync(
            project.Solution,
            default,
            CreateRequirePolicy());

        var sourceRoot = await GetSourceRootAsync(rewritten);
        Assert.Contains(GetMethod(sourceRoot, "Selected").DescendantNodes(),
            node => node is WhileStatementSyntax or ForStatementSyntax or DoStatementSyntax);
        Assert.DoesNotContain(GetMethod(sourceRoot, "Unselected").DescendantNodes(),
            node => node is WhileStatementSyntax or ForStatementSyntax or DoStatementSyntax);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
    }

    [Fact]
    public async Task ControlFlow_SelectedButIneligibleMethod_DoesNotRewriteItsFile()
    {
        const string source = """
            using System.Reflection;

            public static class Sample
            {
                [Obfuscation(Exclude = false, Feature = "control-flow", StripAfterObfuscation = false)]
                public static int TooShort()
                {
                    int value = 1;
                    return value;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await GetSourceTextAsync(project.Solution);
        var rewritten = await new ControlFlowPass().RunPassAsync(
            project.Solution,
            default,
            CreateRequirePolicy());

        Assert.Equal(original, await GetSourceTextAsync(rewritten));
    }

    [Fact]
    public async Task FixUnbraced_RequireMode_OnlyChangesSelectedMethod()
    {
        const string source = """
            using System.Reflection;

            public static class Sample
            {
                [Obfuscation(Exclude = false, Feature = "fix-unbraced", StripAfterObfuscation = false)]
                public static int Selected(bool value)
                {
                    if (value) return 1;
                    return 0;
                }

                public static int Unselected(bool value)
                {
                    if (value) return 2;
                    return 0;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewritten = await FixUnbracedIfStatements.FixAsync(
            project.Solution,
            CreateRequirePolicy());

        var sourceRoot = await GetSourceRootAsync(rewritten);
        Assert.IsType<BlockSyntax>(GetMethod(sourceRoot, "Selected")
            .DescendantNodes().OfType<IfStatementSyntax>().Single().Statement);
        Assert.IsType<ReturnStatementSyntax>(GetMethod(sourceRoot, "Unselected")
            .DescendantNodes().OfType<IfStatementSyntax>().Single().Statement);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
    }

    private static ObfuscationTargetPolicy CreateRequirePolicy()
        => new(new SymbolFilterConfig(), ObfuscationAttributeMode.Require);

    private static async Task<SyntaxNode> GetSourceRootAsync(Solution solution)
        => (await solution.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs")
            .GetSyntaxRootAsync())!;

    private static async Task<string> GetSourceTextAsync(Solution solution)
        => (await solution.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs")
            .GetTextAsync()).ToString();

    private static MethodDeclarationSyntax GetMethod(SyntaxNode root, string name)
        => root.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == name);
}
