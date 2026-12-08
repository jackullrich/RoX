using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.PInvoke;
using Xunit;

namespace RoX.Tests;

public sealed class PInvokeTests
{
    [Fact]
    public async Task RunPassAsync_RequireMode_RewritesSelectedImportFromUnselectedCaller()
    {
        const string source = """
            using System.Reflection;
            using System.Runtime.InteropServices;

            public static class Native
            {
                [Obfuscation(Exclude = false, Feature = "pinvoke", StripAfterObfuscation = false)]
                [DllImport("kernel32.dll")]
                public static extern uint SelectedGetTickCount();

                [DllImport("kernel32.dll")]
                public static extern uint UnselectedGetTickCount();

                public static uint UnselectedCaller() => SelectedGetTickCount();
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var policy = new ObfuscationTargetPolicy(
            new SymbolFilterConfig(),
            ObfuscationAttributeMode.Require);
        var pass = new PInvokePass(policy);
        var rewritten = await pass.RunPassAsync(project.Solution);

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten);
        Assert.Empty(errors);

        var sourceDocument = rewritten.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs");
        var root = await sourceDocument.GetSyntaxRootAsync();
        var methodNames = root!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Select(method => method.Identifier.ValueText)
            .ToArray();

        Assert.DoesNotContain("SelectedGetTickCount", methodNames);
        Assert.Contains("UnselectedGetTickCount", methodNames);
        Assert.Contains("UnselectedCaller", methodNames);

        var caller = root.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "UnselectedCaller");
        var invocation = caller.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single();
        var memberAccess = Assert.IsType<MemberAccessExpressionSyntax>(invocation.Expression);
        Assert.NotEqual("SelectedGetTickCount", memberAccess.Name.Identifier.ValueText);
        Assert.Equal(1, pass.CollectedCount);
        Assert.Equal(1, pass.RewrittenCount);
    }

    [Fact]
    public async Task RunPassAsync_PreservesUnsupportedImportsInAffectedDocument()
    {
        const string source = """
            using System;
            using System.Runtime.InteropServices;

            public static unsafe class Native
            {
                [DllImport("kernel32.dll")]
                public static extern uint GetTickCount();

                [DllImport("native.dll")]
                public static extern delegate* unmanaged<int> Unsupported();

                public static uint CallSupported() => GetTickCount();
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var pass = new PInvokePass();
        var rewritten = await pass.RunPassAsync(project.Solution);

        var sourceDocument = rewritten.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs");
        var root = await sourceDocument.GetSyntaxRootAsync();
        var methodNames = root!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Select(method => method.Identifier.ValueText)
            .ToArray();

        Assert.DoesNotContain("GetTickCount", methodNames);
        Assert.Contains("Unsupported", methodNames);
        Assert.Contains("CallSupported", methodNames);
    }

    [Fact]
    public async Task RunPassAsync_PreservesAbiMetadataAndDoesNotDeduplicateDifferentImports()
    {
        const string source = """
            using System.Runtime.InteropServices;

            public static class Native
            {
                [return: MarshalAs(UnmanagedType.I1)]
                [DllImport("native.dll", EntryPoint = "Check", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
                public static extern bool CheckAnsi([MarshalAs(UnmanagedType.LPStr)] string value);

                [return: MarshalAs(UnmanagedType.Bool)]
                [DllImport("native.dll", EntryPoint = "Check", CallingConvention = CallingConvention.ThisCall, CharSet = CharSet.Unicode)]
                public static extern bool CheckUnicode([MarshalAs(UnmanagedType.LPWStr)] string value);

                public static bool Call(string value) => CheckAnsi(value) || CheckUnicode(value);
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var pass = new PInvokePass();
        var rewritten = await pass.RunPassAsync(project.Solution);

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten);
        Assert.Empty(errors);

        var helperDocument = rewritten.Projects.Single().Documents
            .Single(document => document.Name != "Test1.cs");
        var helperRoot = await helperDocument.GetSyntaxRootAsync();
        var delegates = helperRoot!.DescendantNodes().OfType<DelegateDeclarationSyntax>().ToArray();

        // Three resolver bootstrap delegates plus one per distinct native ABI.
        Assert.Equal(5, delegates.Length);

        var helperText = (await helperDocument.GetTextAsync()).ToString();
        Assert.Contains("CallingConvention.Cdecl", helperText);
        Assert.Contains("CallingConvention.ThisCall", helperText);
        Assert.Contains("return:", helperText);
        Assert.Contains("UnmanagedType.LPStr", helperText);
        Assert.Contains("UnmanagedType.LPWStr", helperText);
    }

    [Fact]
    public async Task RunPassAsync_EmitsAnsiSuffixAndExactNameFallback()
    {
        const string source = """
            using System.Runtime.InteropServices;

            public static class Native
            {
                [DllImport("user32.dll", EntryPoint = "MessageBox", CharSet = CharSet.Ansi, ExactSpelling = false)]
                public static extern int MessageBox(nint hwnd, string text, string caption, uint type);

                public static int Call() => MessageBox(0, "text", "caption", 0);
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewritten = await new PInvokePass().RunPassAsync(project.Solution);

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten);
        Assert.Empty(errors);

        var helperText = (await rewritten.Projects.Single().Documents
            .Single(document => document.Name != "Test1.cs")
            .GetTextAsync()).ToString();

        Assert.Contains("\"MessageBoxA\", \"MessageBox\"", helperText);
    }

    [Fact]
    public async Task RunPassAsync_PreservesImportWithPrivateNestedSignatureType()
    {
        const string source = """
            using System;
            using System.Runtime.InteropServices;

            public static class Native
            {
                private struct FindData
                {
                    public int Value;
                }

                [DllImport("kernel32.dll")]
                private static extern IntPtr FindFirstFile(string path, out FindData data);

                public static IntPtr Call()
                {
                    return FindFirstFile("*", out _);
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var pass = new PInvokePass();
        var rewritten = await pass.RunPassAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        Assert.Equal(0, pass.CollectedCount);
        Assert.Single(rewritten.Projects.Single().Documents);
        var text = (await rewritten.Projects.Single().Documents.Single().GetTextAsync()).ToString();
        Assert.Contains("extern IntPtr FindFirstFile", text);
    }

    [Fact]
    public async Task RunPassAsync_ResolverUsesQualifiedProcessTypesWhenNamespaceShadowsProcess()
    {
        const string source = """
            using System.Runtime.InteropServices;

            namespace Process;

            public static class Native
            {
                [DllImport("kernel32.dll")]
                public static extern uint GetTickCount();

                public static uint Call() => GetTickCount();
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewritten = await new PInvokePass().RunPassAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        var helperText = (await rewritten.Projects.Single().Documents
            .Single(document => document.Name != "Test1.cs")
            .GetTextAsync()).ToString();
        Assert.Contains("global::System.Diagnostics.Process.GetCurrentProcess()", helperText);
    }
}
