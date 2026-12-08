using System.Linq;
using System.Threading.Tasks;
using RoX.AssemblyVersion;
using Xunit;

namespace RoX.Tests;

public sealed class AssemblyInfoTests
{
    [Fact]
    public async Task AssemblyInfoVisitor_PreservesIdentityBearingAttributes()
    {
        const string source = """
            using System.Reflection;
            using System.Runtime.InteropServices;

            [assembly: AssemblyVersion("1.2.3.4")]
            [assembly: AssemblyFileVersion("1.2.3.4")]
            [assembly: AssemblyTitle("Original Title")]
            [assembly: Guid("11111111-1111-1111-1111-111111111111")]
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var document = project.Documents.First();
        var model = await document.GetSemanticModelAsync();
        var root = await document.GetSyntaxRootAsync();

        var visitor = new AssemblyInfoVisitor(model!);
        var result = visitor.Visit(root!).ToFullString();

        // Identity-bearing attributes are preserved.
        Assert.Contains("AssemblyVersion(\"1.2.3.4\")", result);
        Assert.Contains("11111111-1111-1111-1111-111111111111", result);

        // Informational metadata is still randomized.
        Assert.DoesNotContain("Original Title", result);
    }
}
