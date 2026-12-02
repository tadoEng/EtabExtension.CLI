#Requires -Version 7
<#
.SYNOPSIS
Publishes ScriptHost (Code Mode, CM-1 card section 4) and writes its file manifest.

.DESCRIPTION
- Publishes src/EtabExtension.ScriptHost: Release, framework-dependent (needs the .NET 10 runtime,
  D-CM1-4), NOT single-file, with -p:ScriptHostBuildId=<BuildId>. A Release build refuses to run
  without a build id.
- Writes scripthost-files.sha256 into the output folder: one line "name  sha256" for every
  published file except the manifest itself.
  - name is the path relative to the output folder, with "/" as the separator.
  - sha256 is lowercase hex.
  - Lines are sorted by name (ordinal), end with LF, and are UTF-8 without a BOM.
- Runs the published "ScriptHost version", which starts no ETABS, and checks that it reports this
  build id.
- Prints the lock inputs (card section 10) in the shape of sidecar.lock. The lead writes
  scripthost.lock in the app repo and adds version and source-commit.

The output folder must be missing or empty, so that no stale file enters the manifest. This script
deletes nothing.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateScript({ -not [string]::IsNullOrWhiteSpace($_) })]
    [string]$BuildId,
    [string]$Runtime = "win-x64",
    [string]$OutputDir = "dist/scripthost"
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$ManifestName = "scripthost-files.sha256"
$scriptRoot = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$projectPath = Join-Path $scriptRoot "src/EtabExtension.ScriptHost/EtabExtension.ScriptHost.csproj"
$outPath = if ([System.IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $scriptRoot $OutputDir }
$outPath = [System.IO.Path]::GetFullPath($outPath)

function Get-Sha256Hex {
    param([Parameter(Mandatory = $true)][string]$Path)
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

if (-not (Test-Path -LiteralPath $projectPath)) {
    throw "Project file not found: $projectPath"
}
if ((Test-Path -LiteralPath $outPath) -and (Get-ChildItem -LiteralPath $outPath -Force | Select-Object -First 1)) {
    throw "The output folder is not empty: $outPath. Name a new folder; this script deletes nothing."
}

& dotnet publish $projectPath `
    -c Release `
    -r $Runtime `
    --self-contained false `
    -p:PublishSingleFile=false `
    "-p:ScriptHostBuildId=$BuildId" `
    --disable-build-servers `
    -o $outPath
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed (exit $LASTEXITCODE)."
}

# Framework-dependent and not single-file: the host assembly sits beside the apphost, the runtime config
# names a shared framework, and no runtime is bundled.
$exePath = Join-Path $outPath "ScriptHost.exe"
$runtimeConfigPath = Join-Path $outPath "ScriptHost.runtimeconfig.json"
foreach ($required in @($exePath, (Join-Path $outPath "ScriptHost.dll"), $runtimeConfigPath)) {
    if (-not (Test-Path -LiteralPath $required)) {
        throw "The publish is missing $required (single-file or wrong project?)."
    }
}
$runtimeOptions = (Get-Content -LiteralPath $runtimeConfigPath -Raw | ConvertFrom-Json).runtimeOptions
if (-not ($runtimeOptions.PSObject.Properties.Name -contains "framework" -or $runtimeOptions.PSObject.Properties.Name -contains "frameworks")) {
    throw "ScriptHost.runtimeconfig.json names no shared framework: the publish is not framework-dependent."
}
if (Test-Path -LiteralPath (Join-Path $outPath "coreclr.dll")) {
    throw "The publish bundles the runtime (coreclr.dll): it is not framework-dependent."
}

$manifestPath = Join-Path $outPath $ManifestName
$lines = Get-ChildItem -LiteralPath $outPath -Recurse -File -Force |
    ForEach-Object {
        $name = [System.IO.Path]::GetRelativePath($outPath, $_.FullName).Replace('\', '/')
        [pscustomobject]@{ Name = $name; Path = $_.FullName }
    } |
    Where-Object { $_.Name -ne $ManifestName } |
    ForEach-Object { "$($_.Name)  $(Get-Sha256Hex -Path $_.Path)" }
# Ordinal order (Sort-Object is culture-aware, so it is not used).
$sorted = [string[]]@($lines)
[System.Array]::Sort($sorted, [System.StringComparer]::Ordinal)
$text = (($sorted | ForEach-Object { "$_`n" }) -join "")
[System.IO.File]::WriteAllText($manifestPath, $text, [System.Text.UTF8Encoding]::new($false))

$versionJson = & $exePath version
if ($LASTEXITCODE -ne 0) {
    throw "ScriptHost version failed (exit $LASTEXITCODE)."
}
$version = $versionJson | ConvertFrom-Json
if ($version.hostBuildId -ne $BuildId) {
    throw "The published ScriptHost reports build id '$($version.hostBuildId)', not '$BuildId'."
}

Write-Output "# scripthost.lock inputs (CM-1 card section 10); the lead adds version and source-commit"
Write-Output "build-id = `"$BuildId`""
Write-Output "sha256 = `"$(Get-Sha256Hex -Path $exePath)`""
Write-Output "files-sha256 = `"$(Get-Sha256Hex -Path $manifestPath)`""
Write-Output "contract = `"$($version.contract)`""
Write-Output "denied-manifest-sha256 = `"$($version.deniedManifestSha256)`""
Write-Output "member-policy-sha256 = `"$($version.memberPolicySha256)`""
Write-Output "table-policy-sha256 = `"$($version.tablePolicySha256)`""
Write-Output "# published files: $($sorted.Count); manifest: $manifestPath"
