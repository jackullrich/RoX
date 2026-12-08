using System.Threading.Tasks;
using RoX.NamespaceFlattening;
using Xunit;

namespace RoX.Tests;

public sealed class NamespaceFlattenTests
{
    [Fact]
    public async Task FlattenAsync_PreservesUsingsDeclaredInsideNestedNamespaces()
    {
        // `using System.Text;` is declared inside the nested namespace. When Inner is
        // unwrapped into Outer the using must come along, or StringBuilder no longer
        // resolves (CS0246).
        const string source = """
            namespace Outer
            {
                namespace Inner
                {
                    using System.Text;

                    public sealed class Builder
                    {
                        public static string Make() => new StringBuilder().Append('x').ToString();
                    }
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var pass = new NamespaceFlattenPass();
        var result = await pass.FlattenAsync(project.Solution);

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task FlattenAsync_ResolvesRelativeUsingToSiblingNamespace()
    {
        // `using Reactive;` inside Demo.Experimental binds to Demo.Reactive via C#'s
        // outward namespace search. Flattening merges both into one namespace, so the
        // relative using must be rewritten, not left dangling (CS0246). Mirrors MoreLINQ's
        // Aggregate.g.cs (`using Reactive;` inside namespace MoreLinq.Experimental).
        const string source = """
            namespace Demo.Reactive
            {
                public sealed class Subject { public int Value => 1; }
            }

            namespace Demo.Experimental
            {
                using Reactive;

                public sealed class Agg
                {
                    public static int Run() => new Subject().Value;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var result = await new NamespaceFlattenPass().FlattenAsync(project.Solution);

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result);
        Assert.Empty(errors);
    }
}
