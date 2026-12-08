using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using RoX.ConstantEncoding;
using RoX.ControlFlow;
using RoX.PInvoke;
using RoX.RoXRenamer;
using Xunit;

namespace RoX.Tests;

/// <summary>
/// Defects found by running SharpHoundCommon's test suite against obfuscated output
/// (scripts/Test-CorpusRuntime.ps1).
/// </summary>
public sealed class SharpHoundCommonCorpusRegressionTests
{
    // SharpHoundCommon PSOpenAD SSPI.AcquireCredentialsHandle: an import that takes
    // `SEC_WINNT_AUTH_IDENTITY_W*` was replaced by a delegate and a wrapper in the
    // generated resolver class. Both repeated the pointer type without `unsafe`
    // (CS0214).
    [Fact]
    public async Task PInvoke_GeneratedSignaturesWithPointersAreUnsafe()
    {
        const string source = """
            using System;
            using System.Runtime.InteropServices;

            public static class Native
            {
                public struct Handle
                {
                    public IntPtr Lower;
                    public IntPtr Upper;
                }

                [DllImport("secur32.dll")]
                public static extern unsafe int FreeCredentialsHandle(Handle* handle);

                [DllImport("kernel32.dll")]
                public static extern unsafe void* GetCurrentProcess();

                [DllImport("kernel32.dll")]
                public static extern uint GetTickCount();

                public static unsafe int Release()
                {
                    Handle handle = default;
                    void* process = GetCurrentProcess();
                    return FreeCredentialsHandle(&handle) + (process == null ? 1 : 0);
                }

                public static uint Ticks()
                {
                    return GetTickCount();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        project = project.WithCompilationOptions(
            ((CSharpCompilationOptions)project.CompilationOptions!).WithAllowUnsafe(true));
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(project.Solution));

        var pass = new PInvokePass();
        var rewritten = await pass.RunPassAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        Assert.Equal(3, pass.CollectedCount);

        var helperText = (await rewritten.Projects.Single().Documents
            .Single(document => document.Name != "Test1.cs")
            .GetTextAsync()).ToString();

        // Two imports have a pointer in their signature; the third must stay safe.
        Assert.Equal(2, Regex.Matches(helperText, @"private unsafe delegate ").Count);
        Assert.Equal(2, Regex.Matches(helperText, @"internal static unsafe ").Count);
        Assert.Matches(@"internal static (global::System\.UInt32|uint) ", helperText);
    }

    // SharpHoundCommon GroupAction.ToString:
    // `$"{nameof(Action)}: {Action}, {nameof(Target)}: {Target}"` on an internal class
    // printed the new member names after renaming ("xkguaaTJuA: Add, ..."), and a test
    // compared the text.
    [Theory]
    [InlineData(RenameSafetyMode.Balanced, true)]
    [InlineData(RenameSafetyMode.Strict, true)]
    [InlineData(RenameSafetyMode.Aggressive, false)]
    public async Task RenameAsync_KeepsNamesWhoseNameOfValueIsUsed(RenameSafetyMode safetyMode, bool kept)
    {
        const string source = """
            namespace Demo
            {
                internal sealed class GroupAction
                {
                    internal string Action { get; set; } = "Add";
                    internal int Target;
                    internal int Unrelated = 3;

                    internal static int Measure(int value) { return value; }
                    internal static int Measure(string value) { return value.Length; }

                    public override string ToString()
                    {
                        int local = Unrelated;
                        return $"{nameof(Action)}: {Action}, {nameof(Target)}: {Target + local}, "
                            + nameof(GroupAction) + "." + nameof(Measure) + "." + nameof(local);
                    }
                }

                public static class Program
                {
                    public static string Run()
                    {
                        return new GroupAction().ToString();
                    }
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Demo.Program", "Run");
        Assert.Equal("Action: Add, Target: 3, GroupAction.Measure.local", expected);

        var rewritten = await new RoX.RoXRenamer.RoXRenamer().RenameAsync(
            project.Solution,
            new RenamerOptions { SafetyMode = safetyMode });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten));
        var text = (await rewritten.Projects.Single().Documents.Single().GetTextAsync()).ToString();
        if (kept)
        {
            Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(rewritten, "Demo.Program", "Run"));
        }
        else
        {
            // Aggressive mode preserves nothing, the entry point included.
            Assert.DoesNotContain("nameof(Action)", text);
            Assert.DoesNotContain("nameof(Measure)", text);
        }

        // A name no nameof mentions is still renamed.
        Assert.DoesNotContain("Unrelated", text);
    }

    // SharpHoundCommon WebClientServiceProcessor.TestPathExists: `CreateFile(...)`
    // followed by `Marshal.GetHRForLastWin32Error()`. Generated code that ran between
    // the two evaluated a runtime seed such as Environment.UserName, which makes a
    // SetLastError P/Invoke of its own on .NET and reset the saved error to 0. The
    // method then threw for HRESULT 0x80070000 instead of reporting "path not found"
    // (1 test failed with the mixed profile, seed 1602445434).
    //
    // Every seed generated code may evaluate must leave the last P/Invoke error alone.
    // This checks them on the runtime the tests run on.
    [Fact]
    public async Task RuntimeSeeds_DoNotChangeTheLastPInvokeError()
    {
        var seeds = PredicateGenerator.RuntimeSeeds
            .Concat(ConstantHelperRegistry.SeedExpressions)
            .Distinct()
            .ToArray();

        // The probe fails a call that sets the last error: CreateFileW with
        // ERROR_PATH_NOT_FOUND (3) on Windows, rmdir with ENOENT (2) on Linux.
        var windows = System.OperatingSystem.IsWindows();
        var expected = windows ? "3" : "2";
        var import = windows
            ? """
              [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
                  private static extern IntPtr CreateFileW(
                      string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
              """
            : """
              [DllImport("libc", SetLastError = true)]
                  private static extern int rmdir(string path);
              """;
        var failingCall = windows
            ? """CreateFileW("C:/rox-no-such-directory/none/x.bin", 0x80000000, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);"""
            : """rmdir("/rox-no-such-directory/none");""";

        var checks = string.Join(
            System.Environment.NewLine,
            seeds.Select((seed, index) =>
                $"        Fail(); Use({seed}); if (Marshal.GetLastWin32Error() != {expected}) changed.Append(\"[{index}]\");"));

        var source = """
            using System;
            using System.Runtime.InteropServices;
            using System.Text;

            public static class Probe
            {
                IMPORT

                private static void Fail()
                {
                    FAILING_CALL
                }

                private static void Use(long value)
                {
                }

                public static string Run()
                {
                    var changed = new StringBuilder();
                    Fail();
                    if (Marshal.GetLastWin32Error() != EXPECTED) return "probe did not fail with error EXPECTED";
            CHECKS
                    return changed.ToString();
                }
            }
            """
            .Replace("IMPORT", import)
            .Replace("FAILING_CALL", failingCall)
            .Replace("EXPECTED", expected)
            .Replace("CHECKS", checks);

        var project = TestWorkspaceBuilder.CreateProject(source);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(project.Solution));

        var changed = (string)(await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Probe", "Run"))!;
        var offenders = Regex.Matches(changed, @"\[(\d+)\]").Select(match => seeds[int.Parse(match.Groups[1].Value)]);
        Assert.Empty(offenders);
        Assert.Equal("", changed);

        // DateTime.Now resets the error only the first time a process reads it, so the
        // check above cannot be relied on to catch it.
        Assert.DoesNotContain(seeds, seed => seed.Contains("DateTime.Now"));
    }
}
