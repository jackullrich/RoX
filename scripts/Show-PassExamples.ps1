<#
.SYNOPSIS
Runs each registered pass on its own over samples/examples and checks the result.

.DESCRIPTION
The pages in docs/passes show what each pass does to one small program. This script
produces those outputs: it copies samples/examples to a work folder, restores it,
runs RoX once per pass with only that pass enabled and a fixed seed, builds each
output, runs it, and compares what it prints with the original program.

The outputs stay under <WorkRoot>\<pass> so they can be read next to the input.
A pass that changed nothing, an output that does not build, or one that prints
something else makes the script exit non-zero.
#>
[CmdletBinding()]
param(
    [int]$Seed = 1337,
    [string]$WorkRoot,
    [switch]$SkipRoXBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# samples/examples calls kernel32, so the program only runs on Windows.
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw "Show-PassExamples.ps1 needs Windows: the example program calls a Windows API."
}

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
if ([string]::IsNullOrWhiteSpace($WorkRoot)) {
    $WorkRoot = Join-Path ([IO.Path]::GetTempPath()) "rox-pass-examples"
}
$WorkRoot = [IO.Path]::GetFullPath($WorkRoot)

# One entry per pass, in registry order. Probabilities are raised to 100 where a
# pass rolls per site, so every eligible site in the small input is transformed.
$passes = [ordered]@{
    "fix-unbraced"   = @()
    "asm-info"       = @()
    "vm"             = @("--vm-probability", "100", "--vm-min-statements", "1")
    "pinvoke"        = @()
    "method-mux"     = @("--method-mux-probability", "100")
    "delegate-proxy" = @("--delegate-proxy-probability", "100")
    "coordinated-state" = @()
    "runtime-arithmetic" = @("--runtime-arithmetic-probability", "100")
    "encoded-locals" = @("--encoded-locals-probability", "100")
    "string-encrypt" = @()
    "const-encode"   = @("--const-encode-probability", "100")
    "opaque-pred"    = @("--opaque-pred-probability", "100")
    "control-flow"   = @()
    "ns-flatten"     = @()
    "rename"         = @()
}

function Invoke-Quiet {
    param([Parameter(Mandatory)] [string]$Command, [Parameter(Mandatory)] [string[]]$Arguments, [Parameter(Mandatory)] [string]$Log)
    $saved = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try { & $Command @Arguments *> $Log } finally { $ErrorActionPreference = $saved }
    return $LASTEXITCODE
}

function Get-ProgramOutput {
    param([Parameter(Mandatory)] [string]$Root, [Parameter(Mandatory)] [string]$Log)
    $project = Join-Path $Root "Examples\Examples.csproj"
    if ((Invoke-Quiet "dotnet" @("build", $project, "-c", "Release", "--nologo", "-v", "quiet") $Log) -ne 0) {
        return $null
    }
    $saved = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try { return (& dotnet run --project $project -c Release --no-build 2>&1 | Out-String).Trim() }
    finally { $ErrorActionPreference = $saved }
}

New-Item -ItemType Directory -Force -Path $WorkRoot | Out-Null
$rox = Join-Path $repoRoot "src\RoX\bin\Release\net10.0\RoX.exe"
if (-not $SkipRoXBuild) {
    Write-Host "[examples] Building RoX"
    if ((Invoke-Quiet "dotnet" @("build", (Join-Path $repoRoot "src\RoX\RoX.csproj"), "-c", "Release", "--nologo", "-v", "quiet") (Join-Path $WorkRoot "rox-build.log")) -ne 0) {
        throw "RoX did not build; see $(Join-Path $WorkRoot 'rox-build.log')."
    }
}

# RoX reads the restored copy, never the samples folder itself.
$source = Join-Path $WorkRoot "input"
if (Test-Path $source) { Remove-Item -Recurse -Force $source }
Copy-Item -Recurse -LiteralPath (Join-Path $repoRoot "samples\examples") -Destination $source
if ((Invoke-Quiet "dotnet" @("restore", (Join-Path $source "Examples.slnx"), "--nologo") (Join-Path $WorkRoot "restore.log")) -ne 0) {
    throw "Restore failed; see $(Join-Path $WorkRoot 'restore.log')."
}

$expected = Get-ProgramOutput -Root $source -Log (Join-Path $WorkRoot "input-build.log")
if ($null -eq $expected) { throw "The input does not build; see $(Join-Path $WorkRoot 'input-build.log')." }
Write-Host "[examples] The input prints:"
$expected -split "`r?`n" | ForEach-Object { Write-Host "    $_" }

$summary = New-Object System.Collections.Generic.List[object]
foreach ($pass in $passes.Keys) {
    $output = Join-Path $WorkRoot $pass
    $log = Join-Path $WorkRoot "$pass.rox.log"
    # --format-output only changes whitespace; it makes the output readable next to the input.
    $arguments = @($source, $output, "--enable", $pass, "--seed", "$Seed", "--format-output", "--force") + $passes[$pass]
    $exit = Invoke-Quiet $rox $arguments $log

    $status = "ok"
    $changed = 0
    if ($exit -ne 0) {
        $status = "rox-failed"
    } else {
        # Files RoX changed or added, compared with the input it read.
        $changed = @(Get-ChildItem -LiteralPath $output -Recurse -File |
            Where-Object { $_.Extension -in ".cs", ".csproj" -and $_.FullName -notmatch '\\(bin|obj)\\' } |
            Where-Object {
                $original = Join-Path $source $_.FullName.Substring($output.Length).TrimStart('\')
                -not (Test-Path -LiteralPath $original) -or
                    (Get-FileHash -LiteralPath $original).Hash -ne (Get-FileHash -LiteralPath $_.FullName).Hash
            }).Count
        $actual = Get-ProgramOutput -Root $output -Log (Join-Path $WorkRoot "$pass.build.log")
        if ($changed -eq 0) { $status = "unchanged" }
        elseif ($null -eq $actual) { $status = "build-failed" }
        elseif ($actual -ne $expected) { $status = "prints-differ" }
    }

    $summary.Add([pscustomobject]@{ Pass = $pass; Status = $status; ChangedFiles = $changed; Output = $output })
}

Write-Host ""
$summary | Format-Table -AutoSize | Out-Host
if ($summary | Where-Object { $_.Status -ne "ok" }) { exit 1 }
