using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX;
using RoX.ControlFlow;
using RoX.Poly;
using Xunit;

namespace RoX.Tests;

public class OpaquePredicateTests
{
    [Fact]
    public async Task Collect_ExcludesLocalsNotDefinitelyAssignedAtInjectionPoint()
    {
        // `notYetAssigned` is declared before the injection point but first assigned
        // after it. Reading it in opaque-predicate junk (even a dead branch) is CS0165,
        // so the collector must not offer it; `initialized` and `p` are safe.
        const string source = @"
class C
{
    void M(int p)
    {
        int notYetAssigned;
        int initialized = 5;
        System.Console.WriteLine(""target"");
        notYetAssigned = 7;
        System.Console.WriteLine(notYetAssigned + initialized + p);
    }
}";
        var document = TestWorkspaceBuilder.CreateProject(source).Documents.Single();
        var root = await document.GetSyntaxRootAsync();
        var model = await document.GetSemanticModelAsync();

        var target = root!.DescendantNodes().OfType<ExpressionStatementSyntax>()
            .First(s => s.ToString().Contains("\"target\""));

        var scope = ScopeCollector.Collect(model!, target);

        Assert.NotNull(scope);
        var localNames = scope!.Locals.Select(v => v.Name).ToList();
        Assert.Contains("p", localNames);
        Assert.Contains("initialized", localNames);
        Assert.DoesNotContain("notYetAssigned", localNames);
    }

    [Fact]
    public async Task OpaquePredicatePass_DoesNotReadUnassignedLocalsInJunk()
    {
        // `status` is declared uninitialized and assigned only after the two WriteLine
        // injection points. Junk-variable selection is randomized, so run several times.
        const string source = @"
public class C
{
    public static int M(int p)
    {
        int status;
        int seed = p + 1;
        System.Console.WriteLine(seed);
        System.Console.WriteLine(seed + 1);
        status = seed * 2;
        return status;
    }
}";
        for (var i = 0; i < 10; i++)
        {
            var context = new PassContext { Solution = TestWorkspaceBuilder.CreateProject(source).Solution };
            context.SetOptions(new OpaquePredicateOptions { WrapProbability = 100 });

            var result = await new OpaquePredicateObfuscationPass().ExecuteAsync(context);

            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result));
        }
    }

    [Fact]
    public async Task Collect_ExcludesExplicitInterfacePropertiesFromJunkMembers()
    {
        const string source = """
            interface ICounted
            {
                int Count { get; }
            }

            sealed class Collection : ICounted
            {
                int ICounted.Count => 1;
                public int VisibleCount => 2;

                public void RemoveAt(int index)
                {
                    System.Console.WriteLine(index);
                }
            }
            """;
        var document = TestWorkspaceBuilder.CreateProject(source).Documents.Single();
        var root = await document.GetSyntaxRootAsync();
        var model = await document.GetSemanticModelAsync();
        var target = root!.DescendantNodes()
            .OfType<ExpressionStatementSyntax>()
            .Single();

        var scope = ScopeCollector.Collect(model!, target);

        Assert.NotNull(scope);
        Assert.Contains(scope!.Members, member => member.Name == "VisibleCount");
        Assert.DoesNotContain(scope.Members, member => member.Name.Contains("ICounted"));
    }
}
