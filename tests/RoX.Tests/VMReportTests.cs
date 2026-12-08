using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

public sealed class VMReportTests
{
    [Fact]
    public async Task ReportAccountsForEveryMethodAndRoundTripsJson()
    {
        var project = TestWorkspaceBuilder.CreateProject("""
            public static class Sample
            {
                public static int Good(int n) { int a = n + 1; int b = a * 2; return b; }
                public static int Short() { return 1; }
                public static int Expression() => 1;
                public static int Decimals(decimal n) { decimal a = n + 1; decimal b = a + 1; return 1; }
                public static T Generic<T>(T n) { int a = 1; int b = a + 1; return n; }
            }
            """);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            var vm = new VMObfuscator { ReportPath = path };
            var output = await vm.VirtualizeAsync(project.Solution);
            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(output));
            Assert.Equal(5, vm.LastReport.Considered);
            Assert.Equal(1, vm.LastReport.Virtualized);
            Assert.Contains(vm.LastReport.Methods, m => m.Status == "below-minimum");
            Assert.Contains(vm.LastReport.Methods, m => m.Reason.Contains("decimal"));
            Assert.All(vm.LastReport.Methods, m => Assert.True(m.Line > 0));
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(5, json.RootElement.GetProperty("methods").GetArrayLength());

            vm.Probability = 0;
            await vm.VirtualizeAsync(project.Solution);
            Assert.Equal(0, vm.LastReport.Virtualized);
            Assert.Contains(vm.LastReport.Methods, m => m.Status == "excluded-probability");
            Assert.Equal(5, vm.LastReport.Considered); // report resets between runs
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SemanticFrontendDistinguishesUnexpectedFailureFromUnsupportedInput()
    {
        var project = TestWorkspaceBuilder.CreateProject("public class C { public static decimal M() { return 1.5m; } }");
        var document = project.Documents.Single();
        var root = await document.GetSyntaxRootAsync();
        var model = await document.GetSemanticModelAsync();
        var method = root!.DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var mapping = VMOpcodeMapping.GenerateRandom();
        var unsupported = VMSemanticVMCompiler.Compile(method, model!, mapping);
        Assert.False(unsupported.IsSuccess);
        Assert.False(unsupported.CompilerFailure);
        var foreign = TestWorkspaceBuilder.CreateProject("public class D { public static int M() { return 1; } }");
        var otherRoot = await foreign.Documents.Single().GetSyntaxRootAsync();
        var otherMethod = otherRoot!.DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var failure = VMSemanticVMCompiler.Compile(otherMethod, model!, mapping);
        Assert.False(failure.IsSuccess);
        Assert.True(failure.CompilerFailure);
    }

    [Fact]
    public async Task CompilerRejectsUnresolvedTargetTypedConstructor()
    {
        var project = TestWorkspaceBuilder.CreateProject("public class C { public static Missing M() { return new(); } }");
        var document = project.Documents.Single();
        var root = await document.GetSyntaxRootAsync();
        var model = await document.GetSemanticModelAsync();
        var method = root!.DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        Assert.Throws<NotSupportedException>(() => new VMCompiler(model!, VMOpcodeMapping.GenerateRandom()).Compile(method));
    }

    [Theory]
    [InlineData("decimal", "1.5m")]
    [InlineData("decimal", "decimal.MaxValue")]
    public async Task CompilerRejectsUnsupportedConstantsEvenWithoutEligibilityFilter(string type, string value)
    {
        var project = TestWorkspaceBuilder.CreateProject($"public class C {{ public static {type} M() {{ return {value}; }} }}");
        var document = project.Documents.Single();
        var root = await document.GetSyntaxRootAsync();
        var model = await document.GetSemanticModelAsync();
        var method = root!.DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        Assert.Throws<NotSupportedException>(() => new VMCompiler(model!, VMOpcodeMapping.GenerateRandom()).Compile(method));
    }
}
