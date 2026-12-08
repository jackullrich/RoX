using System.Threading.Tasks;
using RoX.RoXRenamer;
using RoX.StringEncryption;
using Xunit;
using Renamer = RoX.RoXRenamer.RoXRenamer;

namespace RoX.Tests;

public sealed class RuntimeEquivalenceTests
{
    // Exercises the bug classes the renamer fixes touched (constructor, interface +
    // implementation, override, enum switch) end to end: the obfuscated assembly must
    // produce the same result as the original.
    private const string Source = """
        namespace Demo;

        public interface IShape
        {
            double Area();
        }

        public abstract class Shape : IShape
        {
            public abstract double Area();
            public virtual string Describe() => "shape";
        }

        public sealed class Square : Shape
        {
            private readonly double _side;
            public Square(double side) { _side = side; }
            public override double Area() => _side * _side;
            public override string Describe() => "square:" + Area();
        }

        public enum Mode { Off, On }

        public static class Program
        {
            public static int Run()
            {
                Shape s = new Square(3);
                Mode mode = Mode.On;

                int areaFlag = s.Area() == 9.0 ? 1 : 0;
                int modeFlag = mode switch { Mode.On => 10, _ => 0 };
                int describeFlag = s.Describe() == "square:9" ? 100 : 0;

                return areaFlag + modeFlag + describeFlag;
            }
        }
        """;

    [Fact]
    public async Task Renamer_ProducesIdenticalRuntimeBehavior()
    {
        var project = TestWorkspaceBuilder.CreateProject(Source);

        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Program", "Run");

        // Keep the entry point stable so it can be invoked by name after renaming;
        // everything else (constructor, interface, override, enum) is still renamed.
        var config = new RoX.SymbolFilterConfig();
        config.ExcludeNamespaces.Add("Demo");
        config.ExcludeTypes.Add("Demo.Program");
        config.ExcludeMethods.Add("Demo.Program.Run");

        var renamed = await new Renamer(config).RenameAsync(
            project.Solution,
            new RenamerOptions { SafetyMode = RenameSafetyMode.Aggressive });

        var obfuscated = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            renamed, "Demo.Program", "Run");

        Assert.Equal(111, original);
        Assert.Equal(original, obfuscated);
    }

    [Fact]
    public async Task RenamerAndStringEncryption_ProduceIdenticalRuntimeBehavior()
    {
        var project = TestWorkspaceBuilder.CreateProject(Source);

        var config = new RoX.SymbolFilterConfig();
        config.ExcludeNamespaces.Add("Demo");
        config.ExcludeTypes.Add("Demo.Program");
        config.ExcludeMethods.Add("Demo.Program.Run");

        var solution = await new Renamer(config).RenameAsync(
            project.Solution,
            new RenamerOptions { SafetyMode = RenameSafetyMode.Aggressive });
        solution = await new StringEncryptor().EncryptAsync(solution);

        var obfuscated = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            solution, "Demo.Program", "Run");

        Assert.Equal(111, obfuscated);
    }
}
