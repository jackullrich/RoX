using System.Linq;
using System.Threading.Tasks;
using RoX.CodeFixes;
using Xunit;

namespace RoX.Tests;

public sealed class CodeFixTests
{
    [Fact]
    public async Task FixUninitializedVariables_PreservesExistingInitializers()
    {
        // `int x = 5, y;` must become `int x = 5, y = default;` — only the
        // uninitialized declarator gets a default; the 5 must not be overwritten.
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static int Run()
                {
                    int x = 5, y;
                    y = x;
                    return x + y;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var result = await FixUnintializedVariables.FixAsync(project.Solution);

        var text = (await result.Projects.Single().Documents.First().GetTextAsync()).ToString();
        Assert.Contains("int x = 5", text);
        Assert.DoesNotContain("x = default", text);
    }
}
