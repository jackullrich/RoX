# RoX Usage Guide

This page covers usage of RoX after it is [built](quickstart.md).

For a general overview of the RoX project structure, see the [overview](overview.md).

## Running RoX

RoX takes a source folder and a destination folder:

```powershell
RoX <source-dir> <dest-dir> [options]
```

On each run, RoX:

1. Copies the source folder to the destination folder.
2. Finds every `.sln` and `.slnx` file in the copy.
3. Loads each solution with Roslyn and runs the enabled [passes](passes/index.md) over it, in a fixed order.
4. Writes the rewritten source files into the copy.

The source folder is never modified. Build the destination folder the same way you build the original.

**NOTE:** The destination folder is deleted first. RoX only replaces a folder that is empty or that an earlier RoX run created (it leaves a `.rox-output` marker file in its output). For any other non-empty folder it stops and asks for `--force`.

**NOTE:** Run `dotnet restore` on the source solution before running RoX. Passes skip code whose types and references do not resolve.

**NOTE:** RoX runs on Windows and Linux. The commands on these pages use Windows paths; on Linux write `./MyApp` in place of `.\MyApp`. The output of the [`pinvoke`](passes/pinvoke.md) pass, which is on by default, only runs on Windows: add `--disable pinvoke` when code that uses P/Invoke has to run on Linux.

## Selecting Passes

Eight passes run by default. Use the following options to change that:

- `--list-passes` - Shows every pass, whether it is on by default, and a one-line description.
- `--enable <passes>` - Runs **only** the listed passes. This replaces the default set, so list everything you want.
- `--disable <passes>` - Runs the default set without the listed passes.
- `--dry-run` - Prints the passes that would run and exits.

```powershell
# Only rename and encrypt strings
RoX .\MyApp .\MyApp-obf --enable rename,string-encrypt

# The defaults without control flow flattening
RoX .\MyApp .\MyApp-obf --disable control-flow

# The defaults plus the VM and opaque predicates
RoX .\MyApp .\MyApp-obf --enable fix-unbraced,asm-info,vm,pinvoke,delegate-proxy,string-encrypt,const-encode,opaque-pred,control-flow,rename
```

Passes always run in the order shown on the [Passes](passes/index.md) page, whatever order you list them in.

## Reproducible Runs

RoX draws names, constants and layout decisions from a random number generator. Pass `--seed` to fix it:

```powershell
RoX .\MyApp .\MyApp-obf --seed 1337
```

The same seed, input and options give the same output, byte for byte. A Windows run and a Linux run differ in line endings and nothing else. Use a fixed seed in CI, and include the seed and the full command line when you report a problem.

## Targeting

By default RoX obfuscates everything it can. `--target` limits a run to the code you name, and can be repeated:

```powershell
# One type
RoX .\MyApp .\MyApp-obf --target "T:MyApp.Licensing.LicenseChecker"

# One method
RoX .\MyApp .\MyApp-obf --target "M:MyApp.Crypto.Derive(System.Byte[])"

# Every type in a namespace
RoX .\MyApp .\MyApp-obf --target "T:MyApp.Licensing.*"

# Files or projects, by glob
RoX .\MyApp .\MyApp-obf --target "file:src/Licensing/*.cs" --target "project:MyApp.Core"
```

Symbol targets are [documentation comment IDs](https://learn.microsoft.com/dotnet/csharp/language-reference/xmldoc/#id-strings): `T:` for a type, `M:` for a method, `N:` for a namespace, `F:` for a field, `P:` for a property and `E:` for an event. Globs (`*`, `?`) are allowed.

A target without a prefix applies to every pass. Prefix it with `<pass>=` to apply it to a single pass. This is how you virtualize one method while other passes cover everything:

```powershell
RoX .\MyApp .\MyApp-obf --enable vm,rename,string-encrypt `
    --target "vm=M:MyApp.Crypto.Derive(System.Byte[])" `
    --target "rename=*" --target "string-encrypt=*"
```

Things to know about `--target`:

- A target that matches nothing fails the run.
- A pass that no target applies to is skipped, so in the example above `rename` and `string-encrypt` need their own `=*` targets.
- Passes that rewrite the whole solution, such as `asm-info`, are skipped unless you name them (`--target "asm-info=*"`).
- `--plan` loads the source folder read-only, resolves the targets and prints the run plan as JSON, without writing anything. Use it to check your selectors before a real run:

```powershell
RoX .\MyApp --plan --target "T:MyApp.Licensing.*"
```

### Filters

The include and exclude options select code by name with globs, and work with or without `--target`:

```powershell
RoX .\MyApp .\MyApp-obf --exclude-ns "MyApp.Generated.*" --exclude-type "*Dto"
```

There is a pair for namespaces (`--include-ns`, `--exclude-ns`), types (`--include-type`, `--exclude-type`), methods (`--include-method`, `--exclude-method`) and fields (`--include-field`, `--exclude-field`).

### Attributes

RoX can also read the standard [`[Obfuscation]`](https://learn.microsoft.com/dotnet/api/system.reflection.obfuscationattribute) attribute from the source. Attributes are ignored unless you set `--attribute-mode`:

- `ignore` - Attributes have no effect (the default).
- `honor` - Everything is selected, and attributes include or exclude code.
- `require` - Only code that an attribute explicitly includes is selected.

```csharp
// Never rename this type or its members
[Obfuscation(Exclude = true, Feature = "rename")]
public sealed class ApiContract { }

// Exclude this method from every pass
[Obfuscation(Exclude = true)]
public void Callback() { }
```

`Feature` is a pass name, `default` for the passes that are on by default, or `all`.

## Renaming and Reflection

Renaming is the pass most likely to change behavior, because code can find members by name at run time: reflection, serializers, data binding, `Enum.ToString()`. Before any pass runs, RoX analyzes the solution for these uses and keeps the names involved. `--rename-safety` sets how careful it is:

- `balanced` - Keeps public API, enum member names and the reflection and serializer uses RoX can resolve (the default).
- `strict` - Also keeps names where RoX found a use it could not fully resolve. Try this first when the output misbehaves.
- `aggressive` - Keeps nothing automatically. Use it only with explicit filters or attributes.

`--rename-safety-report <file>` writes the names RoX kept, and why, as JSON. See the [Renaming](passes/rename.md#options) page for the other rename options.

## Output Options

- `--format-output` - Formats the rewritten files. Slower, but the output is easier to read while you evaluate RoX.
- `--suppress-warnings` - Adds `#pragma` lines for the warnings obfuscation introduces (unused or unreachable code, nullable warnings), so projects that treat warnings as errors still build.
- `--rename-files` - Gives source, project and solution files random names and rewrites the references to them. `--rename-files-map-out <file>` saves the old-to-new map.
- `--force` - Replaces a non-empty destination folder that RoX did not create.

## Custom Passes

RoX can load passes you write yourself from C# source files:

```powershell
RoX .\MyApp .\MyApp-obf --seed 1337 --pass-file .\passes\MyPass.cs
```

See [Writing Custom Passes](custom_passes.md) for the interface, the rules a pass has to follow and how to test one.

## Scripting and CI

RoX exits with 0 on success and a non-zero code on any failure. A failed run leaves the plain copy of the source in the destination folder, so always check the exit code before you build or ship the output.

With `--diagnostics-format json`, RoX writes exactly one JSON document describing the result to stdout and sends all log lines to stderr:

```powershell
RoX .\MyApp .\MyApp-obf --seed 1337 --diagnostics-format json > result.json
```

Each failure in that document has an id. See [Diagnostic Codes](diagnostics.md) for the format and the list of ids.

The full list of options is in the [CLI reference](cli.md).
