#requires -Version 7
<#
.SYNOPSIS
  Generates the ScriptHost deny manifest and callable member metadata from ETABSv1.dll.
  Checks the interface-family map. Optionally reports Cardex documentation for chosen members.

  Reads DLL METADATA only (Roslyn). It never starts, attaches to or closes ETABS.
#>
param(
    [string]$EtabsApiDll = "C:\Program Files\Computers and Structures\ETABS 23\ETABSv1.dll",
    [string]$ProposeMembers,
    [string]$CardexPages = "D:\Work\Cardex\.cardex\etabs-api-23.3\pages.jsonl",
    [string]$ProposalOut
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$tool = Join-Path $PSScriptRoot 'ScriptHostPolicyGen\ScriptHostPolicyGen.csproj'
$members = Join-Path $root 'src\EtabExtension.ScriptHost\Policy\member-policy.v23.json'
$manifest = Join-Path $root 'src\EtabExtension.ScriptHost\Policy\denied-members.v23.json'

if (-not (Test-Path $EtabsApiDll)) { throw "ETABSv1.dll not found: $EtabsApiDll" }

dotnet build $tool -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'tool build failed' }
$run = @('run', '--no-build', '--project', $tool, '--')

& dotnet @run manifest --dll $EtabsApiDll --out $manifest
if ($LASTEXITCODE -ne 0) { throw 'manifest generation failed' }
& dotnet @run families --dll $EtabsApiDll
if ($LASTEXITCODE -ne 0) { throw 'the interface-family map does not match the DLL' }
& dotnet @run members --dll $EtabsApiDll --out $members
if ($LASTEXITCODE -ne 0) { throw 'member metadata generation failed' }

if ($ProposeMembers) {
    if (-not $ProposalOut) { throw '-ProposalOut is required with -ProposeMembers' }
    & dotnet @run propose --dll $EtabsApiDll --members $ProposeMembers --cardex $CardexPages --out $ProposalOut
    if ($LASTEXITCODE -ne 0) { throw 'proposal failed' }
}
Write-Host 'done: rebuild ScriptHost so the embedded manifest is refreshed; T20 checks it byte for byte.'
