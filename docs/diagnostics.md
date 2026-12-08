# Diagnostic Codes

RoX gives every problem it reports an id. This page lists the ids and what they mean.

Ids that start with `ROX` come from RoX. Compiler and build ids (`CS....`, `MSB....`) from a custom pass that does not compile, or from an output that does not build, are passed through unchanged.

## Where They Appear

An error stops the run with a non-zero exit code. The log prints its message, and with `--diagnostics-format json` each error is an entry in the `diagnostics` list of the result:

```powershell
RoX .\MyApp .\MyApp-obf --enable nope --diagnostics-format json
```

```json
{
  "version": 1,
  "command": "run",
  "ok": false,
  "exitCode": 1,
  "sources": [],
  "customPasses": [],
  "diagnostics": [
    {
      "id": "ROXCLI001",
      "severity": "error",
      "stage": "cli",
      "message": "Unknown pass name(s) for --enable: nope. Known passes: asm-info, const-encode, control-flow, coordinated-state, delegate-proxy, encoded-locals, fix-unbraced, method-mux, ns-flatten, opaque-pred, pinvoke, rename, runtime-arithmetic, string-encrypt, vm."
    }
  ]
}
```

| Field | Description |
|---|---|
| `id` | The code |
| `severity` | `error` or `warning` |
| `stage` | Where it happened: `cli`, `load` or `run`, and for `test-pass` also `fixture`, `deterministic`, `outputBuild` or `behavior` |
| `message` | What went wrong |
| `file`, `line`, `column` | The location, when known. Lines and columns start at 1 |
| `pass` | The CLI name of the pass involved, when known |
| `detail` | More text, such as a stack trace or the end of a build log |

**NOTE:** The `ROXREN` codes are warnings and do not stop the run. They are printed in the log and written to the `--rename-safety-report` file, not to the `diagnostics` list above.

## General

| Id | Meaning |
|---|---|
| `ROXCLI001` | The command line cannot be run as given: an unknown pass name or option value, a source folder that does not exist, a destination folder RoX will not replace, or a `--target` that matched nothing |
| `ROX0001` | Any other failure |

## Renaming

Warnings from the analysis that decides which names `rename` keeps. Each one marks a place where RoX could not tell exactly which names the code depends on. They appear in the log as `[!] ROXREN001: <message> (<file>)`.

| Id | Meaning |
|---|---|
| `ROXREN001` | A member, interface or type name passed to a reflection call is computed at run time |
| `ROXREN002` | The type or member a reflection call works on cannot be determined from the source |
| `ROXREN003` | A name passed to a reflection call does not match any declaration in the source |
| `ROXREN004` | The type a serializer call reads or writes cannot be determined from the source |

`--rename-safety strict` keeps more names around these places than the default `balanced`. See [Renaming](passes/rename.md).

## Custom Passes

Errors from loading and running [custom passes](custom_passes.md).

| Id | Meaning |
|---|---|
| `ROXPASS001` | Randomness or a clock that `--seed` does not control |
| `ROXPASS002` | A pass file or folder is missing, empty or unreadable |
| `ROXPASS003` | No pass type in the sources |
| `ROXPASS004` | A pass type is not public, has no public parameterless constructor, or its constructor threw |
| `ROXPASS005` | Invalid or reserved CLI name |
| `ROXPASS006` | The CLI name is already taken |
| `ROXPASS007` | Unknown phase |
| `ROXPASS008` | Malformed `--pass-option`, or one naming a pass that is not loaded |
| `ROXPASS009` | A pass file is inside the source or fixture folder |
| `ROXPASS010` | The pass threw. The diagnostic points at the line in the pass source |
| `ROXPASS011` | The pass added a document without a path or outside its project's folder, or moved one |

## Pass Testing

Errors from [`RoX test-pass`](custom_passes.md#testing).

| Id | Meaning |
|---|---|
| `ROXTEST001` | The fixture has no solution, or does not restore or build before any pass runs |
| `ROXTEST002` | `--run` gave a different exit code or stdout |
| `ROXTEST003` | Two runs with the same seed differ |
| `ROXTEST004` | A command timed out |
| `ROXTEST005` | The passes changed no file |
| `ROXTEST006` | A requested pass was skipped |
| `ROXTEST007` | The output does not build |
