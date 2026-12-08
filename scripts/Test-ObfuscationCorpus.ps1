[CmdletBinding()]
param(
    [string[]]$Target = @("all"),
    [ValidateRange(1, 100)]
    [int]$Runs = 1,
    [Nullable[int]]$Seed = $null,
    [ValidateSet("balanced", "strict", "aggressive")]
    [string]$RenameSafety = "balanced",
    [string]$WorkRoot,
    [switch]$ListTargets
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
if ([string]::IsNullOrWhiteSpace($WorkRoot)) {
    $WorkRoot = Join-Path $repoRoot "artifacts\corpus"
}
$WorkRoot = [IO.Path]::GetFullPath($WorkRoot)

$targets = [ordered]@{
    Seatbelt = [pscustomobject]@{
        Repository = "https://github.com/GhostPack/Seatbelt.git"
        Ref = "392171df84472591d4eae7ebd5b1cdc96ba91377"
        Build = "Seatbelt\Seatbelt.csproj"
        BuildKind = "Framework"
        Framework = "v4.8"
        Tfm = $null
    }
    Rubeus = [pscustomobject]@{
        Repository = "https://github.com/GhostPack/Rubeus.git"
        Ref = "74215f68ea70bd6a66c008da91bf5fe21d20b154"
        Build = "Rubeus\Rubeus.csproj"
        BuildKind = "Framework"
        Framework = "v4.8"
        Tfm = $null
    }
    Newtonsoft = [pscustomobject]@{
        Repository = "https://github.com/JamesNK/Newtonsoft.Json.git"
        Ref = "4f73e74372445108d2c1bda37b36e6f5e43402e0"
        Build = "Src\Newtonsoft.Json\Newtonsoft.Json.csproj"
        BuildKind = "DotNet"
        Framework = $null
        Tfm = "net8.0"
    }
    MoreLINQ = [pscustomobject]@{
        Repository = "https://github.com/morelinq/MoreLINQ.git"
        Ref = "d217ab1e8eac68247650c27e977b767dd66bcab0"
        Build = "MoreLinq\MoreLinq.csproj"
        BuildKind = "DotNet"
        Framework = $null
        Tfm = $null
    }
    BloodHound = [pscustomobject]@{
        # BloodHound CE is Go/TypeScript. SharpHound is its official C# collector
        # and is therefore the source-compatible RoX corpus target.
        Repository = "https://github.com/SpecterOps/SharpHound.git"
        Ref = "4dca07136fc0c911dd8119373de7e1a30bf73a24"
        Build = "Sharphound.csproj"
        BuildKind = "SharpHound"
        Framework = $null
        Tfm = $null
    }
    Apollo = [pscustomobject]@{
        Repository = "https://github.com/MythicAgents/Apollo.git"
        Ref = "dcf59612cc36e24114beb19e2c9325953ff8ca0c"
        Build = "Payload_Type\apollo\apollo\agent_code\Apollo\Apollo.csproj"
        BuildKind = "DotNet"
        # DEBUG enables every task implementation in the unprepared checkout;
        # release payloads receive an equivalent command list from Mythic.
        Configuration = "Debug"
        # Apollo's Costura step strips library outputs before the downstream
        # project consumes them in a direct project build. Mythic normally
        # builds the prepared solution into one output directory; disabling
        # post-compilation weaving keeps this gate focused on source validity.
        BuildProperties = @(
            "-p:DisableFody=true",
            "-p:DefineConstants=DEBUG%3BLOCAL_BUILD%3BHTTP%3BWEBSOCKET%3BTCP%3BSMB%3BAZURE_BLOB%3BHTTPX")
        Framework = $null
        Tfm = $null
    }
}

$sharpHoundCommon = [pscustomobject]@{
    Repository = "https://github.com/SpecterOps/SharpHoundCommon.git"
    Ref = "73ecc6c3efb62730aad48646fa51cbcef1031f9d"
}

if ($ListTargets) {
    $targets.Keys | ForEach-Object { Write-Output $_ }
    return
}

function Invoke-Checked {
    param(
        [Parameter(Mandatory)] [string]$Command,
        [Parameter(Mandatory)] [string[]]$Arguments
    )

    & $Command @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "Command failed with exit code ${LASTEXITCODE}: $Command $($Arguments -join ' ')"
    }
}

function Invoke-PinnedGit {
    param(
        [Parameter(Mandatory)] [string]$Checkout,
        [Parameter(Mandatory)] [string[]]$Arguments
    )

    Invoke-Checked "git" (@("-c", "safe.directory=$Checkout", "-C", $Checkout) + $Arguments)
}

function Ensure-PinnedCheckout {
    param(
        [Parameter(Mandatory)] [string]$Name,
        [Parameter(Mandatory)] [string]$Repository,
        [Parameter(Mandatory)] [string]$Ref
    )

    $checkout = Join-Path (Join-Path $WorkRoot "sources") $Name
    if (-not (Test-Path (Join-Path $checkout ".git"))) {
        New-Item -ItemType Directory -Force -Path $checkout | Out-Null
        Invoke-Checked "git" @("-c", "safe.directory=$checkout", "-C", $checkout, "init")
        Invoke-PinnedGit $checkout @("remote", "add", "origin", $Repository)
    }

    $dirty = & git -c "safe.directory=$checkout" -C $checkout status --porcelain
    if ($LASTEXITCODE -ne 0) {
        throw "Unable to inspect corpus checkout: $checkout"
    }
    if ($dirty) {
        throw "Corpus checkout has local changes; refusing to overwrite it: $checkout"
    }

    $head = & git -c "safe.directory=$checkout" -C $checkout rev-parse HEAD 2>$null
    if ($LASTEXITCODE -ne 0 -or $head.Trim() -ne $Ref) {
        Write-Host "[corpus] Fetching $Name @ $Ref"
        Invoke-PinnedGit $checkout @("fetch", "--depth", "1", "origin", $Ref)
        Invoke-PinnedGit $checkout @("checkout", "--detach", "FETCH_HEAD")
        $head = (& git -c "safe.directory=$checkout" -C $checkout rev-parse HEAD).Trim()
    }

    if ($head -ne $Ref) {
        throw "Pinned checkout mismatch for ${Name}: expected $Ref, got $head"
    }

    return $checkout
}

function Resolve-MSBuild {
    $command = Get-Command msbuild -ErrorAction SilentlyContinue
    if ($command) {
        return $command.Source
    }

    $vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        $candidate = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\MSBuild.exe" |
            Select-Object -First 1
        if ($candidate) {
            return $candidate
        }
    }

    throw "MSBuild was not found. Install Visual Studio Build Tools for the .NET Framework corpus targets."
}

function Build-SharpHoundCommon {
    param([Parameter(Mandatory)] [string]$Checkout)

    foreach ($project in @(
        "src\SharpHoundRPC\SharpHoundRPC.csproj",
        "src\CommonLib\SharpHoundCommonLib.csproj")) {
        Invoke-Checked "dotnet" @(
            "build", (Join-Path $Checkout $project),
            "-c", "Release", "--nologo", "-v", "minimal")
    }
}

function Get-SharpHoundBuildProperties {
    param([Parameter(Mandatory)] [string]$CommonCheckout)

    $commonDll = Join-Path $CommonCheckout "src\CommonLib\bin\Release\net472\SharpHoundCommonLib.dll"
    $rpcDll = Join-Path $CommonCheckout "src\SharpHoundRPC\bin\Release\net472\SharpHoundRPC.dll"
    return @(
        "-p:CommonSource=Local",
        "-p:_CommonLibPath=$commonDll",
        "-p:_RPCPath=$rpcDll",
        "-p:RestoreSources=https://api.nuget.org/v3/index.json")
}

function Invoke-TargetBuild {
    param(
        [Parameter(Mandatory)] $Spec,
        [Parameter(Mandatory)] [string]$Root,
        [string]$CommonCheckout
    )

    $project = Join-Path $Root $Spec.Build
    $configuration = if ($Spec.PSObject.Properties.Name -contains "Configuration") {
        $Spec.Configuration
    } else {
        "Release"
    }
    if ($Spec.BuildKind -eq "Framework") {
        $msbuild = Resolve-MSBuild
        Invoke-Checked $msbuild @(
            $project,
            "/p:Configuration=$configuration",
            "/p:TargetFrameworkVersion=$($Spec.Framework)",
            "/p:TreatWarningsAsErrors=false",
            "/t:Rebuild", "/nologo", "/verbosity:minimal", "/clp:ErrorsOnly")
        return
    }

    $arguments = @(
        "build", $project, "-c", $configuration,
        "--no-incremental", "-p:TreatWarningsAsErrors=false", "--nologo", "-v", "minimal")
    if ($Spec.PSObject.Properties.Name -contains "BuildProperties") {
        $arguments += @($Spec.BuildProperties)
    }
    if ($Spec.Tfm) {
        $arguments += @("-f", $Spec.Tfm)
    }
    if ($Spec.BuildKind -eq "SharpHound") {
        if (-not $CommonCheckout) {
            throw "SharpHoundCommon checkout was not provided."
        }
        $arguments += Get-SharpHoundBuildProperties $CommonCheckout
    }

    Invoke-Checked "dotnet" $arguments
}

$selectedNames = if ($Target -contains "all") {
    @($targets.Keys)
} else {
    @($Target | ForEach-Object {
        $requested = if ($_ -ieq "SharpHound") { "BloodHound" } else { $_ }
        $matched = $targets.Keys | Where-Object { $_ -ieq $requested } | Select-Object -First 1
        if (-not $matched) {
            throw "Unknown corpus target '$requested'. Use -ListTargets to see valid names."
        }
        $matched
    })
}

foreach ($name in $selectedNames) {
    if (-not $targets.Contains($name)) {
        throw "Unknown corpus target '$name'. Use -ListTargets to see valid names."
    }
}

New-Item -ItemType Directory -Force -Path $WorkRoot | Out-Null

$dotnetHome = Join-Path $WorkRoot ".dotnet-cli"
New-Item -ItemType Directory -Force -Path $dotnetHome | Out-Null
$env:DOTNET_CLI_HOME = $dotnetHome
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"

Write-Host "[corpus] Building RoX"
Invoke-Checked "dotnet" @("build", (Join-Path $repoRoot "RoX.sln"), "-c", "Release", "--nologo", "-v", "minimal")
$roxDll = Join-Path $repoRoot "src\RoX\bin\Release\net10.0\RoX.dll"

$commonCheckout = $null
if ($selectedNames -contains "BloodHound") {
    $commonCheckout = Ensure-PinnedCheckout `
        -Name "SharpHoundCommon" `
        -Repository $sharpHoundCommon.Repository `
        -Ref $sharpHoundCommon.Ref
    Write-Host "[corpus] Building SharpHound runtime dependencies"
    Build-SharpHoundCommon $commonCheckout
}

$roxFlags = @(
    "--enable", "fix-unbraced,asm-info,vm,pinvoke,delegate-proxy,string-encrypt,const-encode,opaque-pred,control-flow,ns-flatten,rename",
    "--delegate-proxy-probability", "100",
    "--opaque-pred-probability", "100",
    "--const-encode-probability", "100",
    "--const-encode-state-probability", "100",
    "--string-encrypt-state-probability", "100",
    "--string-encrypt-sink-probability", "100",
    "--string-encrypt-compare-probability", "100",
    "--vm-probability", "100",
    "--rename-safety", $RenameSafety,
    "--suppress-warnings")

foreach ($name in $selectedNames) {
    $spec = $targets[$name]
    $source = Ensure-PinnedCheckout -Name $name -Repository $spec.Repository -Ref $spec.Ref

    Write-Host "[corpus] Baseline build: $name"
    Invoke-TargetBuild -Spec $spec -Root $source -CommonCheckout $commonCheckout

    for ($run = 1; $run -le $Runs; $run++) {
        $runSeed = if ($null -ne $Seed) {
            [int]([int64]$Seed + $run - 1)
        } else {
            Get-Random -Minimum 1 -Maximum 2147483646
        }
        $output = Join-Path (Join-Path (Join-Path $WorkRoot "outputs") $name) "seed-$runSeed"

        Write-Host "[corpus] Obfuscating $name run $run/$Runs (seed=$runSeed, rename-safety=$RenameSafety)"
        Invoke-Checked "dotnet" (@($roxDll, $source, $output) + $roxFlags + @("--seed", "$runSeed"))

        Write-Host "[corpus] Obfuscated build: $name (seed=$runSeed)"
        try {
            Invoke-TargetBuild -Spec $spec -Root $output -CommonCheckout $commonCheckout
        } catch {
            Write-Error "Obfuscated $name failed. Output retained at '$output'. Reproduce with -Target $name -Seed $runSeed."
            throw
        }
    }
}

Write-Host "[corpus] All selected corpus runs passed."
