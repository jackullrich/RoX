# RoX - Agent Guide

## Project

RoX (Roslyn-based Obfuscation eXperiment) is a source-to-source obfuscation
engine for C# and .NET solutions. It loads solutions through Roslyn, applies a
configurable sequence of passes, and writes the transformed source into a
separate destination tree.

RoX is an experimental, dual-use security research project. Keep changes
focused on authorized software-protection, reverse-engineering, and detection
research. Do not describe the output as unbreakable or undetectable.

- Target: `net10.0`, unsafe code and nullable enabled. RoX builds, tests and
  runs on Windows and Linux; macOS is not supported.
- Release build: 0 warnings, 0 errors. Fix new flow-analysis diagnostics; do
  not suppress warning classes.
- The version is `<Version>` in `src/RoX/RoX.csproj`; releases are tagged
  `v<version>`.
- GitHub Actions workflows are manual-only (`workflow_dispatch`). Do not
  restore automatic triggers unless the repository owner asks.

## Layout

```text
RoX.sln
src/RoX/                 engine and CLI; one folder per subsystem, RoX.* namespaces
  Program.cs             System.CommandLine entry point
  RoXEngine.cs           load, execute, persist
  ObfuscationPipeline.cs registry, ordering, target resolution
  VMObfuscation/IR/      typed VM model, verifier, lowerer, bytecode emitter
tests/RoX.Tests/         xUnit
docs/                    documentation pages (Markdown, built with Zensical)
samples/                 examples, fixtures/Demo, passes, vm
scripts/                 validation against real projects
tools/RoX.VMLab/         VM coverage and benchmark harness
```

Tests find the repository root by walking up to `RoX.sln` and read `samples/`;
keep both at the root. `src/RoX/VmBridgeSmoke*` and `src/RoX/.dotnet-cli/` are
local development artifacts: do not stage, edit, or delete them unless a task
puts them in scope.

## Build and test

```powershell
dotnet build RoX.sln -c Release
dotnet test RoX.sln -c Release --no-build --no-restore
```

Add a regression test for every transformation or compatibility fix. Never
weaken a test to make a run pass: record the seed, keep the output, reduce the
failure to a test in `tests/RoX.Tests`, and fix the pass.

Both commands must pass on Windows and on Linux, and the Tests workflow runs
them on both. Without a Linux machine, build and test a copy of the tree in
the `mcr.microsoft.com/dotnet/sdk:10.0` container: leave out `bin` and `obj`,
and convert the text files to LF, which is what a Linux checkout has. A test
that needs an OS facility picks the equivalent for each OS; do not return
early or skip on one of them. For the same seed and input, the output of the
two systems may differ in line endings and in nothing else.

Manual local checks, none of which run in Actions. The scripts are PowerShell
and have only been run on Windows:

- `scripts/Show-PassExamples.ps1` runs each pass alone on `samples/examples`
  with seed 1337 and fails if a pass changes nothing, the output does not
  build, or the program prints something else.
- `scripts/Test-ObfuscationCorpus.ps1` builds pinned real projects (Seatbelt,
  Rubeus, Newtonsoft.Json, MoreLINQ, SharpHound, Apollo) before and after
  full-probability obfuscation with a logged seed. It proves compilation, not
  runtime equivalence.
- `scripts/Test-CorpusRuntime.ps1` runs a target's own test suite before and
  after obfuscating only its library projects, once per delegate-proxy
  profile: Newtonsoft.Json and MoreLINQ by default, Markdig, SharpHoundCommon
  or RoX with `-Target`. It exits non-zero when any test method's outcome
  differs. Work goes to `%TEMP%\rox-corpus-runtime`; `-Target <name> -Profile
  <profile> -Seed <n>` reproduces one run. An obfuscated Newtonsoft.Json suite
  takes 5 to 26 minutes, so run it in the background. `-Target RoX` obfuscates
  the committed `HEAD` (via `git archive`) with the engine built from the
  working tree, so commit first when the change must be in both.
- Self-virtualization: export `HEAD` to a scratch folder, `dotnet restore`,
  run RoX over it with `--enable vm --vm-report <file>`, then build and test
  the output. Check RoX's exit code first; a drop to zero virtualized methods
  is a failure. Repeat it after changing call, argument or conversion
  lowering, because none of the defects it found produced a compile error.

A passing run is evidence for the code that ran, at those seeds and options,
and nothing more. The corpus scripts use the established twelve-pass profile;
`coordinated-state`, `runtime-arithmetic` and `encoded-locals` are not in it.
Do not overstate results.

## Documentation

`docs/` is the whole user documentation: Markdown pages that Zensical builds
into a site from `zensical.toml`. The owner's model for structure and wording
is the SpecterOps Nemesis documentation.

| Section | Pages |
|---|---|
| top | `index.md` (overview), `quickstart.md` (numbered steps) |
| Usage | `usage_guide.md`, `passes/` (`index.md` and one page per pass, named by CLI name), `cli.md`, `diagnostics.md`, `troubleshooting.md` |
| Developer | `overview.md`, `custom_passes.md`, `testing.md` |

- Write for a C# developer or security practitioner who uses the tool. Say
  what a feature does, how to turn it on and what to watch for, with a
  command or a before/after block. Use `**NOTE:**` for caveats, tables for
  options, and Title Case headings.
- Usage pages describe behavior, not implementation. Internals from this
  file (helper names, planners, refusal rules) belong in `overview.md` at
  most, and only in a sentence.
- One topic per page, kept short. Do not add design notes, measurement
  files, example dumps or one-off Lab tools.
- Every command and output block must be real. The "after" blocks are RoX
  output for seed 1337: one pass alone on each pass page, with the options
  that page names, and the default run in `quickstart.md`. Rerun
  `Show-PassExamples.ps1` (outputs land in `%TEMP%\rox-pass-examples\<pass>`)
  and update the page when a pass changes the shape of what it emits.
- A pass page has the same sections in the same order: what the pass does,
  Example, Options, and Things to Know when there is something to warn
  about. A new pass gets a page, a row in `passes/index.md` and a `nav` entry
  in `zensical.toml`.
- The line under a pass page's title is its default-state tag, `<span
  class="md-tag tag-on">On by default</span>` or `<span class="md-tag
  tag-off">Off by default</span>`; the text does not repeat it. The tag is
  styled in `docs/stylesheets/extra.css` and must match the pass registry.
- Update `cli.md` when a general option changes, the pass's page when one of
  its options or its behavior changes, `custom_passes.md` when
  `IObfuscationPass`, `PassContext` or `PassPhase` change, and
  `diagnostics.md` when a diagnostic id is added or changes meaning.
- `passes/vm.md` has a Limitations section after Things to Know: what keeps
  a method from being virtualized, each item checked against a `--vm-report`
  run. Update it with `VMMethodFilter` and the two frontends.
- Preview with `zensical serve` (`pip install zensical`), or without Python:
  `docker run --rm -p 8000:8000 -v "${PWD}:/docs" zensical/zensical serve -a
  0.0.0.0:8000`. `site/` is build output and is ignored.
  `.github/workflows/docs.yml` publishes to GitHub Pages when run manually.
- The AI usage policy in `CONTRIBUTING.md` applies to agent work: have a human
  validate it, reuse existing helpers, be concise in code comments, commit
  messages and pull requests, and use no emojis.

## CLI model

`RoX <source-dir> <dest-dir> [options]` copies the source to the destination,
discovers `.sln` and `.slnx` files in the copy, transforms them, and persists
the rewritten documents. `RoX --help` lists every option; `docs/cli.md` has
the general ones and each page in `docs/passes/` the options of its pass.

- Never make the source and destination the same path.
- The destination is deleted first. `Program.GetDestinationReplaceError` only
  allows an empty directory, one with the `.rox-output` marker, or `--force`.
  Never weaken that check.
- Use a fixed `--seed` for bug reports and tests.

## Pass registry

`ObfuscationPipeline.CreateDefaultRegistry()` registers fifteen passes.

| Order | CLI name | Default | Phase |
|---:|---|:---:|---|
| 1 | `fix-unbraced` | ON | Prepare |
| 2 | `asm-info` | ON | Prepare |
| 3 | `vm` | OFF | Generate |
| 4 | `pinvoke` | ON | Generate |
| 5 | `method-mux` | OFF | Generate |
| 6 | `delegate-proxy` | ON | Generate |
| 7 | `coordinated-state` | OFF | Generate |
| 8 | `runtime-arithmetic` | OFF | Generate |
| 9 | `encoded-locals` | OFF | Generate |
| 10 | `string-encrypt` | ON | Generate |
| 11 | `const-encode` | ON | Generate |
| 12 | `opaque-pred` | OFF | Structure |
| 13 | `control-flow` | ON | Structure |
| 14 | `ns-flatten` | OFF | Naming |
| 15 | `rename` | ON | Naming |

- Generator passes run first so their helpers are visible to later passes. A
  generating pass snapshots the documents that existed when it began, so it
  never processes its own helper.
- The registry must stay in non-decreasing phase order, because
  `CreateRegistry()` inserts each custom pass after the last pass of its
  phase. Give a new built-in pass the phase that matches its position.
- Formatting and warning suppression are output stages, not passes.
- Keep pass ordering explicit and output deterministic for a fixed seed.

## Subsystem invariants

Every pass fails closed: when it cannot show a rewrite is safe, it leaves the
code as written. Never emit placeholder behavior. Add a refusal rule, with a
test, before widening what a pass accepts.

### Rename

- A whole-solution name-contract preflight runs before any transform can hide
  reflection strings. `balanced` keeps enum text, externally visible API,
  known reflection and serializer contracts, and symbols named by `nameof`
  outside an attribute. `strict` widens unresolved candidates; `aggressive`
  disables automatic preservation. Entry points, interop-sensitive symbols and
  compiler-generated declarations are excluded in every mode.
- Keep cross-project source-symbol remapping, override/interface
  rename-family closure and existing-name reservation intact.
- `ns-flatten` is skipped when a balanced or strict preflight found protected
  names.
- Names shared by several symbols move together or not at all. A positional
  record parameter and its member are preserved. An inferred tuple element or
  anonymous member name is written out explicitly. Parameters carry a
  cross-project key (owner documentation ID plus ordinal) so named arguments
  follow them, and indexer accessor parameters map to the declared parameter.
- Roslyn has no bound node for a method group, namespace or alias; asking
  about one rebinds the whole enclosing statement or initializer, which is
  quadratic in a large generated table. `SemanticBatchRenamer` asks about the
  call (`TryGetInvokedMethodInfo`), derives namespace qualifiers
  (`TryGetQualifyingNamespace`) and skips `global`.
  `RenameAsync_StaysFastInsideAVeryLargeInitializer` guards this. Do not add a
  per-identifier semantic query to a rewriter without checking it on a large
  initializer. Key `ReflectionContractAnalyzer` caches by the exact symbol
  when the answer depends on type arguments.

### Method multiplexing

- `MethodMuxEligibility` holds the refusal rules and `MethodMuxPlanner` the
  usage rules.
- Keep the `default:` case throwing: an unknown selector is a defect.
- `MethodMultiplexer` rolls a project back when the rewritten text does not
  re-parse to the same structure or gains a compiler error. The check walks
  nodes and tokens because `SyntaxFactory.AreEquivalent` is false for a
  factory-built tree against the parse of its own text.
- Dispatch profiles must preserve `plain` output and RNG behavior.
  Interleaving only opens annotated generated mux switches after semantic
  rebinding; unsupported groups keep the encoded-switch fallback.

### Delegate proxy

- Eligibility lives in `InvocationCollector` and is shared by every profile.
- `direct` must stay byte-identical for a fixed seed: it builds no plan and
  draws nothing extra from `RNG`. `DelegateProxyTableTests` pins a hash of the
  output and the next RNG value. Re-capture it only for a deliberate change.
- `table`: `ProxyTablePlan` groups callees by exact thunk signature, each with
  its own delegate type and array, so slots are never cast, boxed or invoked
  dynamically. Tables are filled lazily by the accessor, not by a type
  initializer. `IndexStep.Apply` and `IndexStep.Emit` must change together. A
  seed reaches a call site only after the pass evaluated it to a slot holding
  that callee.
- The table shape fails closed to `direct`: per callee for ref-like
  signatures, per call site when the seed search finds nothing, per project
  when a generated table member does not parse. Seeds and resolver constants
  stay plain literals so later passes process them.

### String encryption and constant encoding

- Compile-time contexts must stay valid C#: attributes, case labels, default
  parameter values, enum member values, constants, every kind of pattern,
  interpolation alignments and fixed-buffer declarations. Const fields and
  locals are preserved, not downgraded.
- Stateful helpers thread a rolling key through consecutive calls, so a call
  that is skipped, repeated or compiled away corrupts later values.
  `EvaluationOrder.RunsOncePerStatement` gates them; keep every new stateful
  shape behind that check.
- A sink proxy passes the call's receiver by value, so it is not used when
  the receiver is a struct and the member is not `readonly`. `delegate-proxy`
  has the same rule in `InvocationCollector`; keep the two in step.
- Interpolated strings become `string.Format` calls. Only raw interpolated
  strings need braces escaped. A rewritten interpolation hole is parenthesized
  so `global::` is not read as a format specifier.

### Control flow, opaque predicates and generated state

- Respect directives, definite assignment, `using` semantics and the older
  language versions the tests exercise.
- A method is not flattened when a pattern variable or `out var` declared by
  one statement is used by another, or when it returns by reference. Ref
  struct, `ref`, `scoped` and `stackalloc` locals are never hoisted.
- Junk code reads variables through object members, so `Poly.ScopeCollector`
  leaves out pointer, function pointer and ref struct variables.
- Runtime seeds (`PredicateGenerator.RuntimeSeeds`,
  `ConstantHelperRegistry.SeedExpressions`) must not make a `SetLastError`
  P/Invoke, because generated code can run between a caller's P/Invoke and
  its `Marshal.GetLastWin32Error()`.
  `RuntimeSeeds_DoNotChangeTheLastPInvokeError` checks both lists on the OS
  it runs on, and the answer differs by OS, so run it on Windows and Linux.
  Replace an entry in place: the lists are indexed by `RNG`. Apply the same
  rule to any new generated code that calls into the framework.
- `--control-flow-basic-blocks` must not change the default profile or its
  seeded output.
- `coordinated-state`: its `IBlockValuePlan`/`BlockStateBinding` contract
  reads dispatcher state without advancing it. Original-bound whole-literal
  eligibility and the solution-wide intern-observer preflight are correctness
  gates.
- `runtime-arithmetic`: keep the checked, overloaded, lifted, deferred and
  caller-argument-expression refusals, operand evaluation order and count,
  per-document budgets, and whole-project compile rollback.
- `encoded-locals`: keep the capture, ref, address, fixed, dynamic and
  source-observer refusals. Require a direct encoded update before selecting
  a local; never mix raw and encoded writes.

### P/Invoke

Interop signatures and marshalling are fragile; validate changes against the
unit tests and a representative Windows target. The generated delegate and
wrapper carry `unsafe` when the import's signature has a pointer.

The pass runs on any OS, and what it emits only runs on Windows: the resolver
needs `kernel32.dll`. This is by design and documented on the pass page; do
not add a second resolver unless the owner asks.

### VM

- Two source-only frontends. `VMCompiler` is the legacy syntax compiler.
  `VMSemanticVMCompiler` lowers `IOperation` and `ControlFlowGraph` into typed
  IR, verifies it, and emits through the same interpreter. The semantic
  frontend owns reference-valued conditional-access and coalescing chains and
  rejects exception regions; structured cleanup goes to the legacy frontend.
- The checks in `VMMethodFilter` are part of correctness. Extend lowering,
  emission and eligibility together, with serialized-source and
  runtime-equivalence tests.
- `CallTableBuilder` injects a bridge for a protected metadata member into
  the accessible source-derived type and casts the receiver through it.
  Metadata types are never injection hosts. A host reached as `Base<Derived>`
  is keyed by `Base<T>`; a bridge that finds no declaration stops the pass.
- Arguments are emitted in parameter order, matched through the parameters of
  the bound method (for a reduced extension call, the static method it
  reduces from). An argument that matches no parameter fails closed, and
  arguments written out of parameter order are refused.
- Every value is an `object` and every call crosses an `object[]` thunk. A
  compiler-synthesized argument reports the whole call as its syntax; never
  compile one by syntax, because that recurses until the stack overflows.
  `TryEmitOperationSyntax` takes the enclosing call for that reason.
- The legacy compiler captures assignment receivers and indices before the
  right side. `finally` bodies are emitted for fallthrough and every abrupt
  exit, with split protected ranges so a throwing cleanup neither runs twice
  nor is caught by its own sibling clauses.
- Still refused: async, iterators, generic targets, managed-reference
  operations, ref-like or pointer values, `required` and `init` members,
  decimal and lifted nullable arithmetic, value-type or async disposal,
  bodies with preprocessor directives, calls to `[Conditional]` methods, and
  non-readonly member calls on struct variables.
- Bytecode, XOR-key and exception-table fields stay on one source line.
- The `diverse` instruction profile keeps logical operations, widths and
  eligibility. Keep branch fixups and interpreter decoders paired, and
  preserve `plain` output and RNG consumption.

### Custom passes

- `CustomPasses.CustomPassLoader` compiles pass sources into one in-memory
  assembly in its own `AssemblyLoadContext`, before the source tree is
  copied. Every load problem is an error with a non-zero exit, and a pass
  that throws stops the pipeline. Never turn a load or run failure into a
  silent skip: the output would look protected and not be.
- `ROXPASS001` rejects randomness and clocks that `--seed` does not control.
- The pipeline snapshots documents before each pass, records each result in
  `PassContext.PassResults`, and stops with `ROXPASS011` when a pass adds a
  document without a path or outside its project's directory.
- `--diagnostics-format json` writes exactly one `RunReport` on stdout: `ok`
  equals `exitCode == 0`, and a failure always has an error diagnostic.
  Report a new failure through `Program.Fail`, and start child processes with
  redirected output.
- `RoX test-pass` fails when a requested pass was skipped or nothing changed,
  because a fixture that does not resolve would otherwise pass vacuously.
- `CustomPassLoaderTests`, `PassAuthoringTests` and `PassTestCommandTests`
  load `samples/passes` and `samples/fixtures/Demo` from disk.

### Output stages and targeting

- `ObfuscationWarningSuppressor` adds targeted pragmas only to changed or
  injected documents and is idempotent. Do not use it on RoX's own build.
- `OutputFileRenamer` (`--rename-files`) works on disk after every solution
  is written. Any occurrence of a file name in a build file that is not a
  resolved, rewritable reference keeps every file with that name. Renamed
  projects pin their evaluated `AssemblyName` and `RootNamespace`.
- `--target` selectors are a gate in `ObfuscationTargetPolicy.IsSelected`,
  ahead of the glob filters and attributes. A new pass must route all
  selection through the policy, or `--target` will not narrow it. Selectors
  unmatched in every solution fail the run.
- `fix-unbraced` adds only the two brace tokens, keeps an `else if` chain,
  and leaves a body that carries a preprocessor directive as written.

## Known gaps

- Members found by a name that arrives at run time give RoX nothing to
  protect: `balanced` reports `ROXREN002` and renames them, `strict` keeps
  them. SharpHoundCommon needs `strict` for this reason.
- `[CallerArgumentExpression]` helpers and guard helpers that throw elsewhere
  still report a renamed identifier.
- Implicit implementations of an interface that does not resolve are renamed.
- The generated P/Invoke resolver makes `SetLastError` calls the first time
  an import is used, which can replace an earlier import's last error.
- Passes see only the loaded configuration's code. Output loaded in one
  configuration and built in another is untested.
- `pinvoke` has runtime evidence for few imports; most is compile evidence.
  `ns-flatten` is skipped on every corpus target.
- Linux evidence is the unit tests and a seed-1337 comparison of
  `samples/examples` output with Windows. The corpus scripts have not run
  there. Path comparisons ignore case on every OS, so two paths that differ
  only in case are treated as one; the destination check refuses more for it,
  never less.

## Development rules

- Preserve unrelated work and untracked local artifacts.
- Prefer focused Roslyn transformations over textual replacement, and
  preserve trivia and preprocessor regions when practical.
- Treat null semantic models and unresolved symbols as expected; skip safely.
- `RoXEngine` drops analyzer references from the solution the passes see and
  restores them before `TryApplyChanges`. Never apply a project-level change
  the passes did not make: the workspace edits project files to match, and
  throws when the item came from an imported SDK file.
- Verify a Release build and the relevant tests before handing off. Run the
  full suite for changes that affect several passes or project loading.
- For randomized failures, report the seed and keep the failing output.
- A change made for speed must not change output: run the same seed before
  and after and compare the trees byte for byte. For the rename-safety
  analyzer, also compare the preserved names and reasons.
