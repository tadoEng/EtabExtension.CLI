#requires -Version 7
<#
.SYNOPSIS
  Regenerates the ScriptHost deny manifest from an installed ETABSv1.dll and checks the interface-family
  table and the reviewed member policy against it (CM-1 card section 4). Optionally PROPOSES member-policy
  rows from Cardex for review: a proposed row counts only after the reviewer signs it and it is copied
  into src/EtabExtension.ScriptHost/Policy/member-policy.v23.json by hand.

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
$manifest = Join-Path $root 'src\EtabExtension.ScriptHost\Policy\denied-members.v23.json'

if (-not (Test-Path $EtabsApiDll)) { throw "ETABSv1.dll not found: $EtabsApiDll" }

dotnet build $tool -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'tool build failed' }
$run = @('run', '--no-build', '--project', $tool, '--')

& dotnet @run manifest --dll $EtabsApiDll --out $manifest
if ($LASTEXITCODE -ne 0) { throw 'manifest generation failed' }
& dotnet @run families --dll $EtabsApiDll
if ($LASTEXITCODE -ne 0) { throw 'the interface-family table does not match the DLL' }
& dotnet @run check-policy --dll $EtabsApiDll
if ($LASTEXITCODE -ne 0) { throw 'the member policy does not match the DLL' }

if ($ProposeMembers) {
    if (-not $ProposalOut) { throw '-ProposalOut is required with -ProposeMembers' }
    & dotnet @run propose --dll $EtabsApiDll --members $ProposeMembers --cardex $CardexPages --out $ProposalOut
    if ($LASTEXITCODE -ne 0) { throw 'proposal failed' }
}
Write-Host 'done: rebuild ScriptHost so the embedded manifest is refreshed; T20 checks it byte for byte.'
