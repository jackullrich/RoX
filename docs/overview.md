# Overview

RoX is a source-to-source obfuscation engine for C#. It loads solutions through Roslyn, applies a configurable sequence of passes, and writes the transformed source into a separate destination tree.

## Project Structure

- **./src/RoX/** - The engine and the command line. One folder per pass or subsystem
- **./tests/RoX.Tests/** - xUnit tests
- **./docs/** - Documentation that's published to the GitHub page
- **./samples/** - The example program used in the docs, test fixtures and sample custom passes
- **./scripts/** - Validation against real open-source projects
- **./tools/RoX.VMLab/** - Coverage and benchmark harness for the VM

The main entry points in `src/RoX`:

- `Program.cs` - Command line parsing
- `RoXEngine.cs` - Loads solutions, runs the pipeline and writes the result
- `ObfuscationPipeline.cs` - The pass registry, pass ordering and target resolution
- `IObfuscationPass.cs`, `PassContext.cs` - The interface every pass implements

## Design Choices

- **Source in, source out.** RoX rewrites C# syntax trees and never touches compiled assemblies. The output can be read, diffed and built with the same toolchain as the input.
- **Passes fail closed.** When a pass cannot show that a rewrite is safe, it leaves the code as written. Unresolved symbols and missing semantic models are expected and skipped.
- **Deterministic for a fixed seed.** All randomness comes from one seeded generator, and passes walk projects, files and symbols in a stable order. The same seed, input and options give the same output.
- **The source is never modified.** RoX works on a copy, and refuses to delete a destination folder it did not create unless told to.

## The Pipeline

Passes run in a fixed order, grouped into four phases:

| Phase | Passes | Purpose |
|---|---|---|
| `Prepare` | `fix-unbraced`, `asm-info` | Normalize the code for later passes |
| `Generate` | `vm`, `pinvoke`, `method-mux`, `delegate-proxy`, `coordinated-state`, `runtime-arithmetic`, `encoded-locals`, `string-encrypt`, `const-encode` | Passes that add helper code |
| `Structure` | `opaque-pred`, `control-flow` | Reshape method bodies |
| `Naming` | `ns-flatten`, `rename` | Rename last, when all code exists |

Generating passes run early so that the helpers they add are processed by every later pass: the VM interpreter and the string decryption helpers are themselves constant-encoded, flattened and renamed.

Before the first pass, a rename-safety analysis scans the whole solution for names that are used through reflection or serialization. It has to run first, because later passes encrypt the strings it looks for.

After the last pass, two output stages run: formatting (`--format-output`) and warning suppression (`--suppress-warnings`). File renaming (`--rename-files`) works on disk after every solution is written.

## Known Gaps

- Members looked up by a name that only exists at run time cannot be detected. `balanced` renames them, `strict` keeps them.
- Passes only see the code of the configuration that was loaded. Building the output in another configuration is untested.
- `pinvoke` has run-time evidence for few imports. Most of its validation is that the output compiles. Its output only runs on Windows.
- On Linux, RoX is checked by its unit tests and by comparing its output for the example program with a Windows run. The validation scripts have only been run on Windows.
- A passing validation run is evidence for the code, seed and options that ran, and nothing more.
