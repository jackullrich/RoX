# RoX CLI

This page lists the general options of the `RoX` command. The options that tune an individual pass are on that pass's page under [Passes](passes/index.md), and `RoX --help` prints everything.

## Overview

The CLI supports four operations:

- **Obfuscation**: Copy a source folder and obfuscate the copy
- **Inspection**: List passes, show what a run would do, or resolve targets, without writing anything
- **Custom passes**: Load passes from C# source files
- **Pass testing**: Check a pass against a fixture with `RoX test-pass`

```powershell
RoX <source-dir> <dest-dir> [options]
RoX test-pass <fixture-dir> [options]
```

RoX exits with 0 on success and a non-zero code on any failure.

## Basic Usage

```powershell
# Obfuscate with the default passes
RoX .\MyApp .\MyApp-obf

# Reproducible run
RoX .\MyApp .\MyApp-obf --seed 1337

# Choose the passes
RoX .\MyApp .\MyApp-obf --enable rename,string-encrypt,control-flow

# Limit the run to one type
RoX .\MyApp .\MyApp-obf --target "T:MyApp.Licensing.LicenseChecker"

# Show the passes that would run
RoX .\MyApp .\MyApp-obf --dry-run

# Replace a destination folder that RoX did not create
RoX .\MyApp .\MyApp-obf --force
```

## Options Reference

### Pass Selection

| Option | Description |
|---|---|
| `--list-passes` | Lists all passes and exits |
| `--enable <passes>` | Comma-separated passes to run. Replaces the default set |
| `--disable <passes>` | Comma-separated passes to remove from the default set |
| `--dry-run` | Shows which passes would run, without running them |
| `--seed <seed>` | Seeds all randomness for a reproducible run |

### Targeting

| Option | Description |
|---|---|
| `--target <target>` | Obfuscates only this target (repeatable): `*`, a documentation ID such as `T:Demo.Program`, `file:<glob>` or `project:<glob>`. Prefix with `<pass>=` to scope it to one pass |
| `--plan` | Loads `<source-dir>` read-only, resolves the targets and prints the run plan as JSON. Exits with 1 if a target matches nothing |
| `--include-ns`, `--exclude-ns` | Namespace include and exclude globs |
| `--include-type`, `--exclude-type` | Type include and exclude globs |
| `--include-method`, `--exclude-method` | Method include and exclude globs |
| `--include-field`, `--exclude-field` | Field include and exclude globs |
| `--attribute-mode <mode>` | How `[Obfuscation]` attributes are handled: `ignore` (default), `honor` or `require` |

See [Targeting](usage_guide.md#targeting) for examples.

### Output

| Option | Description |
|---|---|
| `--force` | Allows replacing a non-empty `<dest-dir>` that RoX did not create |
| `--format-output` | Formats rewritten files before saving (slower) |
| `--suppress-warnings` | Suppresses the compiler warnings that obfuscation introduces, so projects that treat warnings as errors still build |
| `--rename-files` | Gives source, project and solution files random names and rewrites the references to them |
| `--rename-files-map-out <file>` | Writes the `--rename-files` old-to-new file name map as JSON |
| `--diagnostics-format <text\|json>` | With `json`, stdout carries exactly one JSON document describing the result and all log lines go to stderr. See [Diagnostic Codes](diagnostics.md) |

### Custom Passes

| Option | Description |
|---|---|
| `--pass-file <file>` | A C# source file declaring custom passes (repeatable) |
| `--pass-dir <dir>` | A folder of C# pass sources, searched recursively (repeatable) |
| `--pass-option <pass>:<key>=<value>` | A setting for a custom pass (repeatable) |
| `--allow-unseeded-custom-passes` | Reports randomness or clock use that `--seed` does not control as a warning instead of an error |

See [Writing Custom Passes](custom_passes.md).

## Pass Testing

`RoX test-pass` runs passes on a copy of a fixture solution with a fixed seed. It checks that the output builds, that two runs give identical output, and, with `--run`, that the program behaves like the original:

```powershell
RoX test-pass .\samples\fixtures\Demo --pass-file .\passes\MyPass.cs `
    --run "dotnet run --project Demo -c Release --no-build"
```

| Option | Default | Description |
|---|---|---|
| `<fixture-dir>` | | A folder with a `.sln` or `.slnx`. It is copied, never changed |
| `--pass <pass>` | every loaded custom pass | Passes to run, by name (repeatable or comma-separated). Built-in passes can be tested too |
| `--seed <seed>` | 1337 | Seed for every run |
| `--runs <n>` | 2 | Number of separate runs whose output is compared |
| `--run <command>` | | A command run from the root of the copy, before and after. Its exit code and stdout are compared |
| `--compare <stdout\|exit>` | `stdout` | `exit` compares only the exit code. Use it for test runners that print timings |
| `--run-timeout <seconds>` | 300 | Time limit for each restore, transform, build or `--run` command |
| `--work-dir <dir>` | a temporary folder | Where copies and logs are kept |
| `--keep` | | Keeps the temporary work folder even when every check passes |

Options after `--` are passed to the obfuscation runs, for example `-- --suppress-warnings`.
