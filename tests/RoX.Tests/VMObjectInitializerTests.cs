using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

/// <summary>
/// The VM runs an object initializer as a constructor thunk followed by one
/// setter thunk per member. Init-only and required members are only assignable
/// inside the initializer itself, so methods that need them stay unvirtualized.
/// </summary>
public sealed class VMObjectInitializerTests
{
    private const string Source = """
        using System.Diagnostics.CodeAnalysis;

        namespace Demo;

        public sealed class Plain
        {
            public int Width { get; set; }
            public string Name = "";
        }

        public sealed class InitOnly
        {
            public int Width { get; init; }
            public string Name { get; set; } = "";
        }

        public class RequiredBase
        {
            public required string Host { get; set; }
        }

        public sealed class RequiredDerived : RequiredBase
        {
            public int Port { get; set; }
        }

        public sealed class RequiredField
        {
            public required int Id;

            public RequiredField()
            {
            }

            [SetsRequiredMembers]
            public RequiredField(int id) => Id = id;
        }

        public static class Sample
        {
            public static int RunPlain()
            {
                int width = 4;
                var value = new Plain { Width = width, Name = "plain" };
                return value.Width + value.Name.Length;
            }

            public static int RunInitOnly()
            {
                int width = 5;
                var value = new InitOnly { Width = width, Name = "init" };
                return value.Width + value.Name.Length;
            }

            public static int RunRequiredInherited()
            {
                string host = "localhost";
                var value = new RequiredDerived { Host = host, Port = 80 };
                return value.Host.Length + value.Port;
            }

            public static int RunRequiredField()
            {
                int id = 7;
                RequiredField value = new() { Id = id };
                return value.Id * 2;
            }

            public static int RunSetsRequiredMembers()
            {
                int id = 8;
                var value = new RequiredField(id);
                return value.Id * 3;
            }

            public static string Run()
            {
                string first = RunPlain() + "|" + RunInitOnly() + "|" + RunRequiredInherited();
                string second = RunRequiredField() + "|" + RunSetsRequiredMembers();
                return first + "|" + second;
            }
        }
        """;

    [Fact]
    public async Task VirtualizeAsync_KeepsMethodsAssigningInitOnlyOrRequiredMembers()
    {
        var project = TestWorkspaceBuilder.CreateProject(Source);
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Sample", "Run");
        var virtualized = await new VMObfuscator().VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));

        Assert.Contains("new InitOnly", await GetMethodBodyAsync(virtualized, "RunInitOnly"));
        Assert.Contains("new RequiredDerived", await GetMethodBodyAsync(virtualized, "RunRequiredInherited"));
        Assert.Contains("new()", await GetMethodBodyAsync(virtualized, "RunRequiredField"));

        // Ordinary settable members and a [SetsRequiredMembers] constructor need
        // no initializer context and are still virtualized.
        Assert.DoesNotContain("new Plain", await GetMethodBodyAsync(virtualized, "RunPlain"));
        Assert.DoesNotContain("new RequiredField", await GetMethodBodyAsync(virtualized, "RunSetsRequiredMembers"));

        Assert.Equal("9|9|89|14|24", original);
        Assert.Equal(
            original,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Sample", "Run"));
    }

    private static async Task<string> GetMethodBodyAsync(Solution solution, string methodName)
    {
        var root = await solution.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs")
            .GetSyntaxRootAsync();
        return root!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == methodName)
            .Body!.ToString();
    }
}
