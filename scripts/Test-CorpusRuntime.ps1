<#
.SYNOPSIS
Runs each corpus target's own upstream test suite before and after RoX obfuscation.

.DESCRIPTION
Test-ObfuscationCorpus.ps1 proves that obfuscated targets compile. This sibling
script goes one step further for targets that ship a runnable test suite: it runs
that suite against an unmodified baseline copy, obfuscates the library with every
registered pass at full probability and a logged seed, and runs the same suite
against the obfuscated copy.

Only the library under test is obfuscated. Each target's --target selectors name
the library project, so the test project's own declarations, string literals and
control flow are left as written. The renamer still rewrites references in the
test project to library symbols it renamed (internal members reached through
InternalsVisibleTo), because the test code could not compile otherwise.

A passing suite is evidence of runtime equivalence on the code that suite
exercises, for the seeds and options that were run. It is not a proof of
equivalence for the whole library. Results are appended as JSON lines to
<WorkRoot>\results.jsonl; failing outputs and TRX files are kept.

Harness adjustments shared by the baseline and the obfuscated copy are applied
to a "prepared" copy of the pinned checkout (never to the checkout itself):
global.json roll-forward is widened so the installed SDK is accepted, and
multi-targeted projects are narrowed to the one framework that is tested. The
prepared copy is restored before RoX loads it.

RoX's workspace is loaded with the same -Configuration the tests build (Release by
default), so the code RoX analyzes is the code that is compiled and tested.
#>
[CmdletBinding()]
param(
    [ValidateSet("Newtonsoft", "MoreLINQ", "Markdig", "SharpHoundCommon", "RoX")]
    [string[]]$Target = @("Newtonsoft", "MoreLINQ"),
    [ValidateSet("direct", "table", "mixed")]
    [string[]]$Profile = @("direct", "table", "mixed"),
    [Nullable[int]]$Seed = $null,
    [ValidateRange(1, 100)]
    [int]$Runs = 1,
    # Default: balanced, or the target's own setting where it has one.
    [ValidateSet("balanced", "strict", "aggressive")]
    [string]$RenameSafety,
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",
    [string]$WorkRoot,
    [switch]$SkipBaseline,
    [switch]$SkipRoXBuild,
    [switch]$ListTargets
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
if ([string]::IsNullOrWhiteSpace($WorkRoot)) {
    # Outside the repository: RoX's own self-target copies the repository tree.
    $WorkRoot = Join-Path ([IO.Path]::GetTempPath()) "rox-corpus-runtime"
}
$WorkRoot = [IO.Path]::GetFullPath($WorkRoot)

function Set-GlobalJsonRollForward {
    param([Parameter(Mandatory)] [string]$Path)
    $json = Get-Content -Raw -LiteralPath $Path | ConvertFrom-Json
    $json.sdk.rollForward = "latestMajor"
    $json | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $Path -Encoding utf8
}

function Set-ProjectText {
    param([Parameter(Mandatory)] [string]$Path, [Parameter(Mandatory)] [hashtable]$Replacements)
    $text = Get-Content -Raw -LiteralPath $Path
    foreach ($key in $Replacements.Keys) {
        if (-not $text.Contains($key)) {
            throw "Harness adjustment no longer applies to ${Path}: '$key' not found."
        }
        $text = $text.Replace($key, $Replacements[$key])
    }
    Set-Content -LiteralPath $Path -Value $text -NoNewline -Encoding utf8
}

$targets = [ordered]@{
    Newtonsoft = [pscustomobject]@{
        Repository = "https://github.com/JamesNK/Newtonsoft.Json.git"
        Ref = "4f73e74372445108d2c1bda37b36e6f5e43402e0"
        TestProject = "Src\Newtonsoft.Json.Tests\Newtonsoft.Json.Tests.csproj"
        TestArguments = @("-f", "net8.0")
        # Environment variables are visible to MSBuild as properties, so these
        # narrow both RoX's design-time load and the build to one target
        # framework. net8.0 test hosts run on the installed runtime by rolling
        # forward to the next major version.
        Environment = @{
            LibraryFrameworks = "net8.0"
            TestFrameworks = "net8.0"
            DOTNET_ROLL_FORWARD = "Major"
        }
        RoXTargets = @("project:Newtonsoft.Json", "asm-info=*")
        Prepare = { param($root) Set-GlobalJsonRollForward (Join-Path $root "Src\global.json") }
    }
    MoreLINQ = [pscustomobject]@{
        Repository = "https://github.com/morelinq/MoreLINQ.git"
        Ref = "d217ab1e8eac68247650c27e977b767dd66bcab0"
        TestProject = "MoreLinq.Test\MoreLinq.Test.csproj"
        TestArguments = @("-f", "net10.0")
        Environment = @{}
        # Prepare narrows MoreLinq to one framework, so the workspace project is "MoreLinq".
        RoXTargets = @("project:MoreLinq", "asm-info=*")
        Prepare = {
            param($root)
            Set-GlobalJsonRollForward (Join-Path $root "global.json")
            # One target framework per project. RoX transforms each project of a
            # multi-targeted library separately and refuses to write a file whose
            # linked copies came out different.
            Set-ProjectText (Join-Path $root "MoreLinq\MoreLinq.csproj") @{
                "<TargetFrameworks>netstandard2.0;netstandard2.1;net8.0;net9.0</TargetFrameworks>" =
                    "<TargetFrameworks>net9.0</TargetFrameworks>"
            }
            # The test project compiles three library files by link. It gets its own
            # copies so the obfuscated library's versions do not reach the tests. They
            # sit outside the test project folder, which the SDK globs for Compile items.
            $testDir = Join-Path $root "MoreLinq.Test"
            $linked = Join-Path $root "MoreLinq.Test.Linked"
            New-Item -ItemType Directory -Force -Path $linked | Out-Null
            foreach ($file in @("Debug.cs", "Disposable.cs", "Reactive\Subject.cs")) {
                Copy-Item -LiteralPath (Join-Path $root "MoreLinq\$file") -Destination $linked
            }
            Set-ProjectText (Join-Path $testDir "MoreLinq.Test.csproj") @{
                "<TargetFrameworks>net10.0;net9.0;net8.0;net471</TargetFrameworks>" =
                    "<TargetFrameworks>net10.0</TargetFrameworks>"
                '<Compile Include="..\MoreLinq\Debug.cs" Link="Debug.cs" />' =
                    '<Compile Include="..\MoreLinq.Test.Linked\Debug.cs" Link="Debug.cs" />'
                '<Compile Include="..\MoreLinq\Disposable.cs" Link="Disposable.cs" />' =
                    '<Compile Include="..\MoreLinq.Test.Linked\Disposable.cs" Link="Disposable.cs" />'
                '<Compile Include="..\MoreLinq\Reactive\Subject.cs" Link="Subject.cs" />' =
                    '<Compile Include="..\MoreLinq.Test.Linked\Subject.cs" Link="Subject.cs" />'
            }
        }
    }
    Markdig = [pscustomobject]@{
        Repository = "https://github.com/xoofx/markdig.git"
        Ref = "797ae6637eb85a3a6cf94c285344e41760a076fc"
        TestProject = "src\Markdig.Tests\Markdig.Tests.csproj"
        TestArguments = @("-f", "net10.0")
        Environment = @{}
        RoXTargets = @("project:Markdig", "asm-info=*")
        Prepare = {
            param($root)
            # One target framework per project, for the reason given under MoreLINQ.
            # SpecFileGen is built and run by the test project's build.
            Set-ProjectText (Join-Path $root "src\Markdig\Markdig.targets") @{
                "<TargetFrameworks>net462;netstandard2.0;netstandard2.1;net8.0;net10.0</TargetFrameworks>" =
                    "<TargetFrameworks>net10.0</TargetFrameworks>"
            }
            Set-ProjectText (Join-Path $root "src\Markdig.Tests\Markdig.Tests.csproj") @{
                "<TargetFrameworks>net8.0;net10.0</TargetFrameworks>" =
                    "<TargetFrameworks>net10.0</TargetFrameworks>"
            }
            Set-ProjectText (Join-Path $root "src\SpecFileGen\SpecFileGen.csproj") @{
                "<TargetFrameworks>net6.0;net8.0;net10.0</TargetFrameworks>" =
                    "<TargetFrameworks>net10.0</TargetFrameworks>"
            }
        }
    }
    SharpHoundCommon = [pscustomobject]@{
        # Two net472 libraries (C# 7.3) tested from a net10.0 xUnit project.
        Repository = "https://github.com/SpecterOps/SharpHoundCommon.git"
        Ref = "96f54e8d39f1c69c0f56011f169811089a04d7fc"
        TestProject = "test\unit\CommonLibTest.csproj"
        # The project instruments its assemblies for coverage on every test run.
        # That rewrites the IL under test and measures nothing these runs compare,
        # so both sides run without it.
        TestArguments = @("-p:CollectCoverage=false")
        Environment = @{}
        RoXTargets = @("project:SharpHoundCommonLib", "project:SharpHoundRPC", "asm-info=*")
        # Five tests call private library methods through a helper that finds them
        # by a name passed in as a string. RoX reports that lookup as ROXREN002 and,
        # in balanced mode, still renames the methods; strict mode keeps them.
        RenameSafety = "strict"
        Prepare = {
            param($root)
            # The coverage report target runs after every test run and fails the
            # command when there is no coverage data, so it is tied to the switch.
            Set-ProjectText (Join-Path $root "test\unit\CommonLibTest.csproj") @{
                '<Target Name="Report" AfterTargets="VSTest" DependsOnTargets="GenerateCoverageResult">' =
                    '<Target Name="Report" AfterTargets="VSTest" DependsOnTargets="GenerateCoverageResult" Condition="''$(CollectCoverage)'' == ''true''">'
            }
        }
    }
    RoX = [pscustomobject]@{
        # The committed HEAD of this repository, exported with git archive.
        Repository = $null
        Ref = "HEAD"
        TestProject = "tests\RoX.Tests\RoX.Tests.csproj"
        TestArguments = @()
        Environment = @{}
        RoXTargets = @("project:RoX", "asm-info=*")
        Prepare = { param($root) }
    }
}

if ($ListTargets) {
    $targets.Keys | ForEach-Object { Write-Output $_ }
    return
}

# Windows PowerShell turns each stderr line of a native command redirected with
# *>&1 into an error record, and under ErrorActionPreference=Stop the first one
# (an xUnit "[FAIL]" line, say) ends the script. Exit codes are checked instead.
function Invoke-Native {
    param([Parameter(Mandatory)] [scriptblock]$Body)
    $saved = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try { & $Body } finally { $ErrorActionPreference = $saved }
}

function Invoke-Checked {
    param(
        [Parameter(Mandatory)] [string]$Command,
        [Parameter(Mandatory)] [string[]]$Arguments,
        [string]$LogPath
    )

    Invoke-Native {
        if ($LogPath) {
            & $Command @Arguments *>&1 | Tee-Object -FilePath $LogPath -Append | Out-Host
        } else {
            & $Command @Arguments | Out-Host
        }
    }
    if ($LASTEXITCODE -ne 0) {
        throw "Command failed with exit code ${LASTEXITCODE}: $Command $($Arguments -join ' ')"
    }
}

function Use-Environment {
    param([hashtable]$Variables, [scriptblock]$Body)
    $saved = @{}
    foreach ($key in $Variables.Keys) {
        $saved[$key] = [Environment]::GetEnvironmentVariable($key)
        [Environment]::SetEnvironmentVariable($key, $Variables[$key])
    }
    try { & $Body } finally {
        foreach ($key in $saved.Keys) {
            [Environment]::SetEnvironmentVariable($key, $saved[$key])
        }
    }
}

function Ensure-PinnedCheckout {
    param([Parameter(Mandatory)] [string]$Name, [Parameter(Mandatory)] $Spec)

    $checkout = Join-Path (Join-Path $WorkRoot "sources") $Name
    if ($null -eq $Spec.Repository) {
        # Self target: export the committed tree so local artifacts stay out.
        $head = (& git -C $repoRoot rev-parse HEAD).Trim()
        $stamp = Join-Path $checkout ".rox-export-head"
        if ((Test-Path $stamp) -and (Get-Content -Raw $stamp).Trim() -eq $head) {
            return $checkout
        }
        if (Test-Path $checkout) { Remove-Item -Recurse -Force $checkout }
        New-Item -ItemType Directory -Force -Path $checkout | Out-Null
        $archive = Join-Path $WorkRoot "rox-head.zip"
        Invoke-Checked "git" @("-C", $repoRoot, "archive", "--format=zip", "-o", $archive, $head)
        Expand-Archive -LiteralPath $archive -DestinationPath $checkout
        Remove-Item -LiteralPath $archive
        Set-Content -LiteralPath $stamp -Value $head
        return $checkout
    }

    if (-not (Test-Path (Join-Path $checkout ".git"))) {
        New-Item -ItemType Directory -Force -Path $checkout | Out-Null
        Invoke-Checked "git" @("-C", $checkout, "init", "-q")
        Invoke-Checked "git" @("-C", $checkout, "remote", "add", "origin", $Spec.Repository)
    }
    $dirty = & git -c "safe.directory=$checkout" -C $checkout status --porcelain
    if ($dirty) {
        throw "Corpus checkout has local changes; refusing to use it: $checkout"
    }
    # A checkout that was just initialized has no HEAD yet. --quiet keeps git from
    # writing to stderr, which Windows PowerShell would turn into a terminating error.
    $head = Invoke-Native { & git -c "safe.directory=$checkout" -C $checkout rev-parse --verify --quiet HEAD }
    if ($LASTEXITCODE -ne 0 -or -not $head -or $head.Trim() -ne $Spec.Ref) {
        Write-Host "[runtime] Fetching $Name @ $($Spec.Ref)"
        Invoke-Checked "git" @("-C", $checkout, "fetch", "-q", "--depth", "1", "origin", $Spec.Ref)
        Invoke-Checked "git" @("-C", $checkout, "checkout", "-q", "--detach", "FETCH_HEAD")
        $head = (& git -C $checkout rev-parse HEAD).Trim()
    }
    if ($head.Trim() -ne $Spec.Ref) {
        throw "Pinned checkout mismatch for ${Name}: expected $($Spec.Ref), got $head"
    }
    return $checkout
}

function Copy-Tree {
    param([Parameter(Mandatory)] [string]$From, [Parameter(Mandatory)] [string]$To)
    if (Test-Path $To) { Remove-Item -Recurse -Force $To }
    New-Item -ItemType Directory -Force -Path $To | Out-Null
    & robocopy $From $To /E /XD .git bin obj /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) {
        throw "robocopy failed ($LASTEXITCODE) copying '$From' to '$To'"
    }
    $global:LASTEXITCODE = 0
}

function Read-TrxCounters {
    param([Parameter(Mandatory)] [string]$Directory)
    $trx = Get-ChildItem -LiteralPath $Directory -Filter *.trx -Recurse -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $trx) { return $null }
    [xml]$xml = Get-Content -Raw -LiteralPath $trx.FullName
    $counters = $xml.TestRun.ResultSummary.Counters
    $total = [int]$counters.total
    $passed = [int]$counters.passed
    $failed = [int]$counters.failed + [int]$counters.error + [int]$counters.timeout + [int]$counters.aborted
    # A run whose test host never started writes a TRX with counters but no Results.
    $failedNames = @()
    if ($xml.TestRun.PSObject.Properties["Results"]) {
        $failedNames = @($xml.TestRun.Results.UnitTestResult |
            Where-Object { $_.outcome -eq "Failed" } |
            ForEach-Object { $_.testName })
    }
    return [pscustomobject]@{
        Total = $total
        Passed = $passed
        Failed = $failed
        Skipped = $total - $passed - $failed
        FailedTests = $failedNames
        Trx = $trx.FullName
    }
}

function Read-TrxOutcomes {
    param([Parameter(Mandatory)] [string]$Path)

    if (-not (Test-Path -LiteralPath $Path)) {
        throw "Test results file is missing, so outcomes cannot be compared: $Path"
    }
    [xml]$xml = Get-Content -Raw -LiteralPath $Path

    # Tests are keyed by class and method. A display name can carry argument
    # text (a type name, say) that renaming changes while the test stays the
    # same test, so display names are compared separately and only reported.
    $methodById = @{}
    if ($xml.TestRun.PSObject.Properties["TestDefinitions"]) {
        foreach ($definition in $xml.TestRun.TestDefinitions.UnitTest) {
            $method = $definition.TestMethod
            $methodName = $method.name -replace '\(.*$', ''
            $methodById[$definition.id] = $method.className + "::" + $methodName
        }
    }

    $byMethod = @{}
    $byName = @{}
    if ($xml.TestRun.PSObject.Properties["Results"]) {
        foreach ($result in $xml.TestRun.Results.UnitTestResult) {
            $method = $methodById[$result.testId]
            if (-not $method) { $method = $result.testName -replace '\(.*$', '' }
            $methodKey = "$method [$($result.outcome)]"
            $nameKey = "$($result.testName) [$($result.outcome)]"
            $byMethod[$methodKey] = 1 + [int]$byMethod[$methodKey]
            $byName[$nameKey] = 1 + [int]$byName[$nameKey]
        }
    }
    return [pscustomobject]@{ ByMethod = $byMethod; ByName = $byName }
}

# Lists every key whose count differs between two outcome tables.
function Compare-OutcomeTables {
    param([Parameter(Mandatory)] [hashtable]$Before, [Parameter(Mandatory)] [hashtable]$After)

    $differences = New-Object System.Collections.Generic.List[string]
    foreach ($key in (@($Before.Keys) + @($After.Keys) | Sort-Object -Unique)) {
        $was = [int]$Before[$key]
        $now = [int]$After[$key]
        if ($was -ne $now) { $differences.Add("$key before=$was after=$now") }
    }
    return $differences.ToArray()
}

function Invoke-TargetTests {
    param(
        [Parameter(Mandatory)] $Spec,
        [Parameter(Mandatory)] [string]$Root,
        [Parameter(Mandatory)] [string]$ResultsDirectory,
        [Parameter(Mandatory)] [string]$LogPath
    )

    if (Test-Path $ResultsDirectory) { Remove-Item -Recurse -Force $ResultsDirectory }
    New-Item -ItemType Directory -Force -Path $ResultsDirectory | Out-Null
    $project = Join-Path $Root $Spec.TestProject
    $arguments = @(
        "test", $project, "-c", $Configuration, "--nologo", "-v", "minimal",
        # Style and code-quality analyzers do not change what the program does, and
        # projects that raise them to errors reject generated code that is valid C#
        # (CA1307 on string.GetHashCode() in junk branches). Both sides skip them.
        "-p:TreatWarningsAsErrors=false", "-p:RunAnalyzers=false",
        "--logger", "trx", "--results-directory", $ResultsDirectory) + $Spec.TestArguments

    $status = "ok"
    Push-Location $Root
    try {
        Use-Environment $Spec.Environment {
            Invoke-Native { & dotnet @arguments *>&1 | Tee-Object -FilePath $LogPath | Out-Host }
        }
        $exit = $LASTEXITCODE
    } finally { Pop-Location }

    $counters = Read-TrxCounters $ResultsDirectory
    if (-not $counters) {
        $status = "build-failed"
    } elseif ($counters.Total -eq 0) {
        $status = "tests-not-run"
    } elseif ($counters.Failed -gt 0 -or $exit -ne 0) {
        $status = "tests-failed"
    }
    return [pscustomobject]@{ Status = $status; ExitCode = $exit; Counters = $counters; Log = $LogPath }
}

function Write-Result {
    param([Parameter(Mandatory)] [hashtable]$Record)
    $Record["timestamp"] = (Get-Date).ToString("o")
    $Record["roxCommit"] = (& git -C $repoRoot rev-parse --short HEAD).Trim()
    ($Record | ConvertTo-Json -Compress -Depth 6) | Add-Content -LiteralPath (Join-Path $WorkRoot "results.jsonl")
}

New-Item -ItemType Directory -Force -Path $WorkRoot | Out-Null
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"

$roxBin = Join-Path $WorkRoot "rox-bin"
if (-not $SkipRoXBuild) {
    Write-Host "[runtime] Building RoX into $roxBin"
    Invoke-Checked "dotnet" @(
        "build", (Join-Path $repoRoot "src\RoX\RoX.csproj"), "-c", "Release", "--nologo", "-v", "minimal",
        "-o", $roxBin)
}
$roxDll = Join-Path $roxBin "RoX.dll"

$allPasses = "fix-unbraced,asm-info,vm,pinvoke,method-mux,delegate-proxy,string-encrypt,const-encode,opaque-pred,control-flow,ns-flatten,rename"
$baseFlags = @(
    "--enable", $allPasses,
    "--vm-probability", "100",
    "--method-mux-probability", "100",
    "--delegate-proxy-probability", "100",
    "--string-encrypt-state-probability", "100",
    "--string-encrypt-sink-probability", "100",
    "--string-encrypt-compare-probability", "100",
    "--const-encode-probability", "100",
    "--const-encode-state-probability", "100",
    "--opaque-pred-probability", "100",
    "--suppress-warnings")

$summary = New-Object System.Collections.Generic.List[object]

foreach ($name in $Target) {
    $spec = $targets[$name]
    $renameSafetyForTarget = if ($PSBoundParameters.ContainsKey("RenameSafety")) {
        $RenameSafety
    } elseif ($spec.PSObject.Properties["RenameSafety"]) {
        $spec.RenameSafety
    } else {
        "balanced"
    }
    $checkout = Ensure-PinnedCheckout -Name $name -Spec $spec
    $prepared = Join-Path (Join-Path $WorkRoot "prepared") $name
    Copy-Tree -From $checkout -To $prepared
    & $spec.Prepare $prepared

    $logs = Join-Path (Join-Path $WorkRoot "logs") $name
    New-Item -ItemType Directory -Force -Path $logs | Out-Null

    # RoX reads project.assets.json through MSBuild. Without a restore its
    # compilations lack framework and package references, and passes see
    # unresolved types instead of the real program.
    Write-Host "[runtime] Restoring prepared tree: $name"
    Push-Location $prepared
    try {
        Use-Environment (@{ Configuration = $Configuration } + $spec.Environment) {
            # Same warning policy as the test runs below (NU1510 on .NET 10 for MoreLINQ).
            Invoke-Checked "dotnet" @("restore", (Join-Path $prepared $spec.TestProject), "--nologo", "-v", "minimal",
                "-p:TreatWarningsAsErrors=false") `
                -LogPath (Join-Path $logs "prepared-restore.log")
        }
    } finally { Pop-Location }

    $baseline = $null
    $baselineFile = Join-Path $logs "baseline-$Configuration.json"
    if ($SkipBaseline -and (Test-Path $baselineFile)) {
        $baseline = Get-Content -Raw $baselineFile | ConvertFrom-Json
        Write-Host "[runtime] Reusing baseline for ${name}: $($baseline.Counters.Passed) passed"
    } else {
        $baselineRoot = Join-Path (Join-Path $WorkRoot "baseline") $name
        Copy-Tree -From $prepared -To $baselineRoot
        Write-Host "[runtime] Baseline tests: $name"
        $baseline = Invoke-TargetTests -Spec $spec -Root $baselineRoot `
            -ResultsDirectory (Join-Path $logs "baseline-$Configuration-trx") -LogPath (Join-Path $logs "baseline-$Configuration.log")
        $baseline | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $baselineFile
        if ($baseline.Status -ne "ok") {
            throw "Baseline test run for $name did not pass ($($baseline.Status)); see $($baseline.Log)."
        }
    }
    $baselineOutcomes = Read-TrxOutcomes $baseline.Counters.Trx

    foreach ($proxyProfile in $Profile) {
        for ($run = 1; $run -le $Runs; $run++) {
            $runSeed = if ($null -ne $Seed) {
                [int]([int64]$Seed + $run - 1)
            } else {
                Get-Random -Minimum 1 -Maximum 2147483646
            }
            $label = "$proxyProfile-seed-$runSeed"
            $output = Join-Path (Join-Path (Join-Path $WorkRoot "outputs") $name) $label
            # `prepared\.` rather than `prepared`: run as `dotnet RoX.dll`, the parser takes
            # an argument whose last segment is the command name (`...\prepared\RoX` for the
            # self target) as the command itself, and the source directory comes out empty.
            # Program.DisambiguateDirectoryArguments only covers a process named RoX.
            $roxArguments = @($roxDll, (Join-Path $prepared "."), $output) + $baseFlags + @(
                "--rename-safety", $renameSafetyForTarget,
                "--delegate-proxy-profile", $proxyProfile,
                "--seed", "$runSeed")
            foreach ($selector in $spec.RoXTargets) { $roxArguments += @("--target", $selector) }
            if (Test-Path $output) { $roxArguments += "--force" }

            Write-Host "[runtime] Obfuscating $name (profile=$proxyProfile, seed=$runSeed, rename-safety=$renameSafetyForTarget)"
            $roxLog = Join-Path $logs "$label.rox.log"
            if (Test-Path $roxLog) { Remove-Item $roxLog }
            $obfuscated = $null
            $roxStatus = "ok"
            # MSBuild reads environment variables as properties, so this makes RoX's
            # design-time load evaluate the configuration the tests build. Without it
            # the workspace loads Debug, and #if DEBUG code is what RoX analyzes.
            $roxEnvironment = @{ Configuration = $Configuration } + $spec.Environment
            try {
                Use-Environment $roxEnvironment {
                    Invoke-Checked "dotnet" $roxArguments -LogPath $roxLog
                }
            } catch {
                $roxStatus = "rox-failed"
                Write-Warning "RoX failed on $name (seed=$runSeed): $_"
            }

            if ($roxStatus -eq "ok") {
                Write-Host "[runtime] Obfuscated tests: $name (profile=$proxyProfile, seed=$runSeed)"
                $obfuscated = Invoke-TargetTests -Spec $spec -Root $output `
                    -ResultsDirectory (Join-Path $logs "$label-trx") -LogPath (Join-Path $logs "$label.test.log")
                $roxStatus = $obfuscated.Status
            }

            # No failures is not the same as the same results: a run that lost
            # tests, or skipped ones that ran before, would still have none.
            $differences = @()
            $differingMethods = 0
            $renamedCases = 0
            if ($obfuscated -and $obfuscated.Counters) {
                $obfuscatedOutcomes = Read-TrxOutcomes $obfuscated.Counters.Trx
                $differences = @(Compare-OutcomeTables $baselineOutcomes.ByMethod $obfuscatedOutcomes.ByMethod)
                $nameDifferences = @(Compare-OutcomeTables $baselineOutcomes.ByName $obfuscatedOutcomes.ByName)
                $diffLog = Join-Path $logs "$label.outcome-diff.txt"
                if (Test-Path $diffLog) { Remove-Item $diffLog }
                # One test that goes from passed to failed changes two counts, so
                # methods are counted once each.
                $differingMethods = @($differences |
                    ForEach-Object { $_ -replace ' \[[^\]]*\] before=\d+ after=\d+$', '' } |
                    Sort-Object -Unique).Count
                if ($differences.Count -gt 0) {
                    if ($roxStatus -eq "ok") { $roxStatus = "tests-differ" }
                    Set-Content -LiteralPath $diffLog -Value $differences
                    Write-Warning "$differingMethods test method(s) differ from the baseline; see $diffLog"
                } elseif ($nameDifferences.Count -gt 0) {
                    # Same methods, same outcomes, different display names.
                    $renamedCases = $nameDifferences.Count
                    Set-Content -LiteralPath $diffLog -Value (@("Display names only:") + $nameDifferences)
                }
            }

            $after = if ($obfuscated) { $obfuscated.Counters } else { $null }
            Write-Result @{
                target = $name
                ref = $spec.Ref
                profile = $proxyProfile
                seed = $runSeed
                renameSafety = $renameSafetyForTarget
                configuration = $Configuration
                passes = $allPasses
                targets = $spec.RoXTargets
                status = $roxStatus
                before = $baseline.Counters
                after = $after
                outcomeDifferences = @($differences | Select-Object -First 50)
                differingMethodCount = $differingMethods
                displayNameDifferenceCount = $renamedCases
                output = $output
            }
            $summary.Add([pscustomobject]@{
                Target = $name
                Profile = $proxyProfile
                Seed = $runSeed
                Status = $roxStatus
                Before = "$($baseline.Counters.Passed)/$($baseline.Counters.Failed)/$($baseline.Counters.Skipped)"
                After = if ($after) { "$($after.Passed)/$($after.Failed)/$($after.Skipped)" } else { "-" }
                Differ = if ($after) { $differingMethods } else { "-" }
                Output = $output
            })
            if ($roxStatus -ne "ok") {
                Write-Warning "$name $label did not match the baseline ($roxStatus). Output retained at '$output'. Reproduce with -Target $name -Profile $proxyProfile -Seed $runSeed."
            }
        }
    }
}

Write-Host ""
Write-Host "[runtime] passed/failed/skipped before and after obfuscation:"
$summary | Format-Table -AutoSize | Out-Host
if ($summary | Where-Object { $_.Status -ne "ok" }) {
    exit 1
}
