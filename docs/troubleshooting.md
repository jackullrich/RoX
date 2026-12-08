# Troubleshooting

Most problems with RoX fall into one of the cases below. When you report one, include the RoX version (`RoX --version`), the full command line and the seed, and keep the output folder.

## RoX Changed Little or Nothing

RoX skips code whose types and references it cannot resolve, so a solution that was not restored comes out almost unchanged. Restore it first:

```powershell
dotnet restore .\MyApp\MyApp.sln
```

If the solution was restored, check which passes ran. The log has a line for every pass, and a skipped pass says why:

```text
[!] Skipping pass 'asm-info': it rewrites the whole solution; add --target asm-info=* to run it.
```

`--dry-run` shows the passes that would run, and `--plan` shows what each `--target` matched.

## The Destination Folder Is Not Empty

```text
[-] Destination directory C:\work\out is not empty and was not created by RoX; it would be deleted.
```

RoX deletes the destination folder before it writes to it, and only replaces a folder that is empty or that it created itself. Choose another folder, or pass `--force` if you are sure the folder can be deleted.

## A Target Matched Nothing

```text
[-] --target 'T:Nope.Missing' matched nothing in any solution.
```

Symbol targets are documentation comment IDs and must be fully qualified: `T:Namespace.Type`, or `M:Namespace.Type.Method(System.Int32)` with the parameter types. Run with `--plan` to see what each target resolves to.

## The Output Does Not Build

- **Warnings treated as errors.** Obfuscation introduces warnings about unused and unreachable code. Add `--suppress-warnings`.
- **A compiler error in rewritten code.** This is a bug in a pass. Find the pass with `--enable <pass>` or `--disable <pass>`, then report it with the seed. Until it is fixed, disable the pass or exclude the code with `--exclude-type` or `--exclude-method`.
- **The original does not build either.** RoX needs a solution that restores and builds before obfuscation.

## The Output Builds But Behaves Differently

Run the original and the output with the same input and compare. Then narrow it down:

1. **Renaming.** Code that finds members by name at run time (reflection, serializers, data binding) breaks when those names change. Run again with `--rename-safety strict`, or with `--disable rename` to confirm. `--rename-safety-report <file>` shows the names RoX kept and why. Exclude what it could not detect with `--exclude-type`, or with `[Obfuscation(Exclude = true, Feature = "rename")]` and `--attribute-mode honor`.
2. **One pass at a time.** Run with `--enable <pass>` for each pass, using the same seed, until the difference appears.
3. **Another seed.** If the problem depends on the seed, report both a seed that fails and one that works.

**NOTE:** P/Invoke code deserves extra testing. The `pinvoke` pass resolves imports at run time, and its resolver can replace the last error left by an earlier import.

## The Output Fails on Linux With "kernel32.dll not found"

```text
Unhandled exception. System.InvalidOperationException: kernel32.dll not found
```

The [`pinvoke`](passes/pinvoke.md) pass is on by default, and the resolver it generates only works on Windows. Run RoX again with `--disable pinvoke`.

## The VM Virtualized Nothing

Many methods are left as written because the VM does not support what they use; the [Limitations](passes/vm.md#limitations) list says what. Run with `--vm-report <file>` and read the reason recorded for each method. Methods below `--vm-min-statements` (3 by default) are skipped as well.

## A Run Failed Part Way

RoX copies the source folder to the destination before any pass runs. A run that fails leaves that plain copy on disk, so check the exit code and never ship from a failed run. With `--diagnostics-format json` the failure is reported as a structured diagnostic with an id; [Diagnostic Codes](diagnostics.md) lists them.
