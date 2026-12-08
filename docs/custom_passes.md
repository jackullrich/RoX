# Custom Pass Development Guide

This guide covers how to write your own passes for RoX. A custom pass is a C# source file that lives outside the RoX repository. RoX compiles it at startup against itself and its own Roslyn, and slots it into the pipeline next to the built-in passes, so you can add a transformation without forking RoX.

The quickest way to start is to copy one of the [reference passes](#reference-passes).

## Pass Structure

A pass is a public, non-abstract class with a public parameterless constructor that implements `RoX.IObfuscationPass`:

```csharp
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using RoX;

public sealed class MyPass : IObfuscationPass
{
    public string Name => "My Pass";
    public string CliName => "my-pass";          // lowercase letters, digits, single hyphens
    public string Description => "What it does";
    public bool EnabledByDefault => true;
    public PassPhase Phase => PassPhase.Prepare; // optional; default is Generate
    public AttributeTargetingSupport AttributeTargeting => AttributeTargetingSupport.Targetable;

    public async Task<Solution> ExecuteAsync(PassContext context)
    {
        var solution = context.Solution;
        // Rewrite documents and return the new solution
        return solution;
    }
}
```

`ExecuteAsync` receives an immutable Roslyn `Solution` in `context.Solution` and returns a new one. A pass that throws stops the run.

All files given in one run are compiled into one assembly, so a pass can be split across files and passes can share helper types.

## PassContext

| Member | Use |
|---|---|
| `Solution`, `CancellationToken` | The input snapshot and the run's cancellation |
| `GetPassInputDocuments(projectId)` | The project's documents as they were when the pass started, sorted by path. Iterate this: the order is stable, and it never includes a document the pass added |
| `AddGeneratedDocument(project, "Helper.cs", rootOrText)` | Adds a helper file next to the project and registers it as generated. Continue from `document.Project.Solution` |
| `IsGeneratedDocument(documentId)` | Whether a document is a helper added during this run |
| `TargetPolicy.IsSelected(documentId, node, model, CliName, EnabledByDefault)` | Whether `--target`, the filters and `[Obfuscation]` attributes select this code |
| `GetPassSettings(CliName)` | The `--pass-option my-pass:key=value` values, as strings |

## Phases

A custom pass runs after every built-in pass of its phase and before the first pass of the next phase. Custom passes in one phase keep the order they were given in.

| Phase | Built-in passes | What later passes do to your output |
|---|---|---|
| `Prepare` | `fix-unbraced`, `asm-info` | Everything: virtualized, encrypted, encoded, flattened, renamed |
| `Generate` (default) | `vm` through `const-encode` | Flattened and renamed. Literals are not encoded |
| `Structure` | `opaque-pred`, `control-flow` | Renamed |
| `Naming` | `ns-flatten`, `rename` | Nothing. Names are final |

Pick `Prepare` for a pass whose output should get every later layer, as both sample passes do.

## Rules

The loader checks the first rule, and `RoX test-pass` checks the second. The rest are on the author.

1. **Draw randomness from `RoX.RNG`** (`NextInt32`, `Roll`, `NextString`, `Shuffle`, ...). `System.Random`, `Guid.NewGuid`, `DateTime.Now` and similar sources stop the load with `ROXPASS001`, because `--seed` does not control them.
2. **Be deterministic in every other way.** Iterate projects by path, documents through `GetPassInputDocuments`, and symbols sorted by name. Do not depend on `GetHashCode()` of strings or on `HashSet`/`Dictionary` order.
3. **Fail closed.** When the pass cannot show that a rewrite is safe, leave the code as written.
4. **Expect unresolved symbols and null semantic models.** Skip the document or node.
5. **Decide on the original syntax.** The semantic model only knows the tree it was built from, so check a node before you rewrite it.
6. **Leave compile-time contexts alone.** Attributes, `const`, `case` labels, patterns, default parameter values and enum members need constants, not run-time calls.
7. **Respect `--target`.** Route selection through `context.TargetPolicy.IsSelected` and set `AttributeTargeting` to `Targetable`.

## Loading a Pass

```powershell
# List the pipeline with the pass loaded. This catches compile errors and name problems
RoX --list-passes --pass-file .\passes\MyPass.cs

# Run it
RoX .\MyApp .\MyApp-obf --seed 1337 --pass-file .\passes\MyPass.cs

# Pass a setting to it
RoX .\MyApp .\MyApp-obf --pass-file .\passes\MyPass.cs --pass-option my-pass:probability=50
```

Custom passes appear in `--list-passes` and `--dry-run` marked `[custom]`, and `--enable` and `--disable` take their names like any other pass.

**NOTE:** Pass files must live outside `<source-dir>`. A pass file inside the tree would be copied to the destination and could be compiled into the target, so RoX refuses to run.

**NOTE:** A custom pass is arbitrary code that runs with your source tree in hand, like a Roslyn analyzer or an MSBuild task. RoX prints the path and SHA-256 of every pass source it loads. Review a pass before it reaches CI.

## Testing

`RoX test-pass` runs a pass on a fixture solution with a fixed seed:

```powershell
RoX test-pass .\samples\fixtures\Demo --pass-file .\passes\MyPass.cs `
    --run "dotnet run --project Demo -c Release --no-build"
```

It works on copies, never on the fixture itself, and runs these checks in order:

| Check | What it does |
|---|---|
| `restore` | Copies the fixture and runs `dotnet restore` |
| `transform` | Runs RoX with the pass. Fails if the pass was skipped or changed no file |
| `deterministic` | Runs RoX again with the same seed and compares the output byte for byte |
| `baselineBuild`, `baselineRun` | Builds the original and runs the `--run` command |
| `outputBuild` | Builds the output |
| `behavior` | Runs the `--run` command on the output and compares exit code and stdout with the baseline |

See the [CLI reference](cli.md#pass-testing) for the options.

A passing `test-pass` covers the fixture, the seed and the options it ran with, and nothing more. Test on code that looks like your target, and try a few seeds.

## Diagnostics

Every failure stops the run with a non-zero exit code. With `--diagnostics-format json`, each failure is also a structured diagnostic with an id, a message and, when known, a file and line.

Loading and running a pass reports `ROXPASS001` to `ROXPASS011`, and `test-pass` reports `ROXTEST001` to `ROXTEST007`. Compiler errors in a pass source keep their own ids (`CS....`). See [Diagnostic Codes](diagnostics.md) for what each id means.

## Reference Passes

- [SwapIfElsePass.cs](https://github.com/jackullrich/RoX/blob/master/samples/passes/SwapIfElsePass.cs) - Rewrites code in place: negates `if` conditions and swaps the two branches. Shows targeting, settings and the fail-closed checks.
- [BoolHelperPass.cs](https://github.com/jackullrich/RoX/blob/master/samples/passes/BoolHelperPass.cs) - Also injects a helper file with `AddGeneratedDocument`.
- [samples/fixtures/Demo](https://github.com/jackullrich/RoX/tree/master/samples/fixtures/Demo) - A small console application to test a pass on.
