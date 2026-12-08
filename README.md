# RoX

RoX (Roslyn-based Obfuscation eXperiment) is a source-to-source obfuscator for
C# and .NET. It loads a solution with Roslyn, rewrites the C# through a
sequence of passes, and writes the result to a separate folder that you build
the way you build the original.

Documentation: <https://jackullrich.github.io/RoX/>

RoX is an experimental research project for authorized software protection,
reverse-engineering and detection research. It makes code harder to read and
analyze. It does not make it unbreakable or undetectable.

## Quick start

Requires the .NET 10 SDK on Windows or Linux. The commands below are for
PowerShell on Windows; on Linux the executable is `./rox/RoX`, and the
`pinvoke` pass should be disabled (`--disable pinvoke`) for code that has to
run there, because its output only runs on Windows.

```powershell
git clone https://github.com/jackullrich/RoX
cd RoX
dotnet publish src/RoX/RoX.csproj -c Release -o rox

dotnet restore .\MyApp\MyApp.sln
.\rox\RoX.exe .\MyApp .\MyApp-obf --seed 1337
dotnet build .\MyApp-obf\MyApp.sln -c Release
```

RoX deletes and recreates the destination folder, so give it one of its own.
Run your tests against the output before you ship it: code that compiles can
still behave differently. The
[quickstart guide](https://jackullrich.github.io/RoX/quickstart/) walks
through these steps with the example program in `samples/examples`.

## Passes

Passes run in this order. Eight are on by default; the rest are enabled with
`--enable`.

| Pass | Default | What it does |
|---|:---:|---|
| `fix-unbraced` | on | Adds braces to `if` and `else` bodies so later passes can insert statements |
| `asm-info` | on | Randomizes assembly metadata such as title, company and file version |
| `vm` | | Compiles method bodies to bytecode run by a generated interpreter |
| `pinvoke` | on | Replaces `[DllImport]` declarations with delegates resolved at run time |
| `method-mux` | | Merges same-shaped private methods into one method with a selector |
| `delegate-proxy` | on | Routes method and constructor calls through generated delegates |
| `coordinated-state` | | Ties string and integer decoding to a method's control flow state |
| `runtime-arithmetic` | | Replaces 32-bit integer arithmetic with calls to generated helpers |
| `encoded-locals` | | Keeps selected `uint` locals in an encoded form between uses |
| `string-encrypt` | on | Encrypts string literals and decrypts them at run time |
| `const-encode` | on | Replaces numeric literals with values rebuilt at run time |
| `opaque-pred` | | Wraps statements in always-true conditions with dead branches |
| `control-flow` | on | Flattens method bodies into dispatch loops |
| `ns-flatten` | | Moves every type into one randomly named namespace |
| `rename` | on | Renames symbols, keeping names that outside code depends on |

## Usage

See the [RoX Usage Guide](https://jackullrich.github.io/RoX/usage_guide/). Each
pass has [its own page](https://jackullrich.github.io/RoX/passes/) with what it
does to real code and the options that tune it, and there is a guide to
[writing your own pass](https://jackullrich.github.io/RoX/custom_passes/).

## Repository layout

```text
src/RoX/          the engine and command line
tests/RoX.Tests/  xUnit tests
docs/             the documentation pages (Markdown, built with Zensical)
samples/          example inputs, test fixtures and sample custom passes
scripts/          validation against real projects
tools/RoX.VMLab/  VM coverage and benchmark harness
```

## Development

```powershell
dotnet build RoX.sln -c Release
dotnet test RoX.sln -c Release --no-build --no-restore
```

The Release build is kept at zero warnings. Three scripts check RoX against
more than its unit tests.

| Script | What it checks |
|---|---|
| `scripts/Show-PassExamples.ps1` | Each pass alone on `samples/examples`: the output builds and prints what the input prints |
| `scripts/Test-ObfuscationCorpus.ps1` | Real open-source projects still compile after every pass |
| `scripts/Test-CorpusRuntime.ps1` | Real projects' own test suites give the same results before and after |

A passing run is evidence for the code, seed and options that ran, and nothing
more.

The documentation is built with [Zensical](https://zensical.org). To preview
it, run `pip install zensical` once and then `zensical serve`.

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md), including the AI usage policy.

## License

[MIT](LICENSE)
