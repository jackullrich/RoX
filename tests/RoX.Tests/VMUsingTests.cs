using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

public sealed class VMUsingTests
{
    [Theory]
    [InlineData("using (R a = Open(\"a\"), b = Open(\"b\")) { Log += \"body;\"; }", "open-a;open-b;body;close-b;close-a;")]
    [InlineData("using var a = Open(\"a\"); using var b = Open(\"b\"); Log += \"body;\"; return;", "open-a;open-b;body;close-b;close-a;")]
    [InlineData("using (R a = Open(\"a\"), b = Open(\"fail\")) { Log += \"body;\"; }", "open-a;open-fail;close-a;:acquire")]
    [InlineData("using R a = Open(\"a\"), b = Open(\"fail\"); Log += \"body;\";", "open-a;open-fail;close-a;:acquire")]
    [InlineData("using (Open(\"null\")) { Log += \"body;\"; }", "open-null;body;")]
    [InlineData("using (Open(\"a\")) { throw new System.Exception(\"body\"); }", "open-a;close-a;:body")]
    [InlineData("using (var a = Open(\"a\")) using (var b = Open(\"throws\")) { throw new System.Exception(\"body\"); }", "open-a;open-throws;close-throws;close-a;:dispose")]
    [InlineData("try { using (Open(\"throws\")) { return; } } catch (System.Exception) { Log += \"caught;\"; }", "open-throws;close-throws;caught;")]
    [InlineData("for (int i = 0; i < 3; i++) { using var a = Open(\"a\"); if (i == 0) continue; break; }", "open-a;close-a;open-a;close-a;")]
    [InlineData("R a = Open(\"a\"); using (a) { a = Open(\"b\"); }", "open-a;open-b;close-a;")]
    public async Task UsingMatchesRuntimeTraceAfterSerialization(string body, string trace)
    {
        var project = TestWorkspaceBuilder.CreateProject("""
            using System;
            public sealed class R : IDisposable {
                public string Name;
                public R(string name) { Name = name; }
                void IDisposable.Dispose() => Sample.Close(Name);
                public void Dispose() => throw new Exception("wrong-dispose");
            }
            public static class Sample {
                public static string Log = "";
                public static R Open(string name) { Log += "open-" + name + ";"; return Create(name); }
                public static R Create(string name) => name == "fail" ? throw new Exception("acquire") : name == "null" ? null : new R(name);
                public static void Close(string name) { Log += "close-" + name + ";"; if (name == "throws") throw new Exception("dispose"); }
                public static void Work() { int marker = 1; int other = marker;
            """ + body + """
                }
                public static string Run() { Log = ""; return Execute(); }
                public static string Execute() { try { Work(); return Log; } catch (Exception e) { return Log + ":" + e.Message; } }
            }
            """);
        Assert.Equal(trace, await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Sample", "Run"));
        var vm = new VMObfuscator();
        var output = await vm.VirtualizeAsync(project.Solution);
        Assert.Contains(vm.LastReport.Methods, m => m.Method.Contains("Work()") && m.Status == "virtualized");
        foreach (var document in output.Projects.Single().Documents)
        {
            var root = await document.GetSyntaxRootAsync();
            output = output.WithDocumentText(document.Id, SourceText.From(root!.NormalizeWhitespace().ToFullString()));
        }
        Assert.Equal(trace, await TestWorkspaceBuilder.CompileAndInvokeAsync(output, "Sample", "Run"));
    }

    [Fact]
    public async Task ReturnValueIsCapturedBeforeDisposalAndConditionalChainUsesCleanupFrontend()
    {
        var project = TestWorkspaceBuilder.CreateProject("""
            public sealed class R : System.IDisposable {
                public R Next;
                public int Value = 7;
                public void Dispose() => Sample.Closed++;
            }
            public static class Sample {
                public static int Closed;
                public static int Work() {
                    using var resource = new R();
                    int n = resource?.Next?.Value ?? 3;
                    return n + Closed;
                }
                public static string Run() => Work() + ":" + Closed;
            }
            """);
        var vm = new VMObfuscator();
        var output = await vm.VirtualizeAsync(project.Solution);
        Assert.Contains(vm.LastReport.Methods, m => m.Method.Contains("Work()") && m.Status == "virtualized" && m.Frontend == "legacy");
        Assert.Equal("3:1", await TestWorkspaceBuilder.CompileAndInvokeAsync(output, "Sample", "Run"));
    }

    [Fact]
    public async Task StructUsingRemainsUnchangedWithReason()
    {
        var project = TestWorkspaceBuilder.CreateProject("""
            public struct R : System.IDisposable { public void Dispose() {} }
            public static class Sample { public static int Run() { using var r = new R(); int n = 1; return n; } }
            """);
        var vm = new VMObfuscator();
        var output = await vm.VirtualizeAsync(project.Solution);
        Assert.Contains(vm.LastReport.Methods, m => m.Method.Contains("Run()") && m.Status == "unsupported" && m.Reason.Contains("reference-type"));
        Assert.Equal(1, await TestWorkspaceBuilder.CompileAndInvokeAsync(output, "Sample", "Run"));
    }
}
