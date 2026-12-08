# Testing and Validation

RoX is checked at three levels: unit tests, a per-pass example run, and runs against real open-source projects.

## Build and Unit Tests

```powershell
dotnet build RoX.sln -c Release
dotnet test RoX.sln -c Release --no-build --no-restore
```

The Release build is kept at 0 warnings and 0 errors. Every transformation or compatibility fix gets a regression test in `tests/RoX.Tests`. Both commands run on Windows and on Linux.

## Validation Scripts

The scripts in `scripts/` check RoX against more than its unit tests. They are run manually, with PowerShell on Windows.

| Script | What it checks |
|---|---|
| `Show-PassExamples.ps1` | Runs each pass alone on `samples/examples` with seed 1337. Fails if a pass changes nothing, the output does not build, or the program prints something else |
| `Test-ObfuscationCorpus.ps1` | Builds pinned real projects (Seatbelt, Rubeus, Newtonsoft.Json, MoreLINQ, SharpHound, Apollo) before and after obfuscation. Proves compilation, not run-time behavior |
| `Test-CorpusRuntime.ps1` | Runs a project's own test suite before and after obfuscating its library projects, and fails when any test's outcome differs. Newtonsoft.Json and MoreLINQ by default; Markdig, SharpHoundCommon or RoX itself with `-Target` |

```powershell
# Reproduce one corpus run
.\scripts\Test-CorpusRuntime.ps1 -Target MoreLINQ -Profile direct -Seed 1337
```

**NOTE:** An obfuscated Newtonsoft.Json test suite takes 5 to 26 minutes to run.

`Show-PassExamples.ps1` also produces the output shown on the [pass pages](passes/index.md). Its results land in `%TEMP%\rox-pass-examples\<pass>`.

## Reporting Results

A passing run is evidence for the code that ran, at those seeds and options, and nothing more. When a randomized run fails, record the seed, keep the output, and reduce the failure to a test in `tests/RoX.Tests`.

## Building the Documentation

The documentation is built with [Zensical](https://zensical.org) from the Markdown files in `docs/` and the `zensical.toml` file in the repository root:

```powershell
pip install zensical
zensical serve
```

Or, without Python, with Docker:

```powershell
docker run --rm -p 8000:8000 -v "${PWD}:/docs" zensical/zensical serve -a 0.0.0.0:8000
```
