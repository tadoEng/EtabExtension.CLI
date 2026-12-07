#Requires -Version 7
[CmdletBinding(DefaultParameterSetName='Library', PositionalBinding=$false)]
param(
    [Parameter(Mandatory,ParameterSetName='Start')][switch]$Start,
    [Parameter(Mandatory,ParameterSetName='Start')][string]$ModelPath,
    [Parameter(Mandatory,ParameterSetName='Start')][string]$ScriptHostPath,
    [Parameter(ParameterSetName='Start')][ValidateRange(1,599)][int]$TestClockSec,
    [Parameter(Mandatory,ParameterSetName='Write')][switch]$Write,
    [Parameter(Mandatory,ParameterSetName='Write')][string]$Label,
    [Parameter(Mandatory,ParameterSetName='Compare')][string]$Compare,
    [Parameter(Mandatory,ParameterSetName='Write')]
    [Parameter(Mandatory,ParameterSetName='Compare')][string]$Script,
    [Parameter(Mandatory,ParameterSetName='Complete')][switch]$Complete
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$script:RunnerRoot = $PSScriptRoot
$script:ComparisonPath = Join-Path $PSScriptRoot 'required-comparisons.v1.json'
$script:PolicyRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../src/EtabExtension.ScriptHost/Policy'))
$script:HomePath = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'film-runner'
$script:FixedFamilies = @('story','material','frameSection','areaProperty','pointObject','frameObject','areaObject','label','diaphragm','group','loadPattern','loadCase','function','combo','tables','analysis','application')

function Assert-Film($Condition, [string]$Predicate) {
    if (-not $Condition) { throw $Predicate }
}
function Get-FilmHash([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }
function Get-FilmDigest([string]$Code) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($Code))).ToLowerInvariant() }
function Read-FilmJson([string]$Path) { Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -AsHashtable }
function Save-FilmJson([string]$Path, $Value) {
    $tmp = "$Path.$([guid]::NewGuid().ToString('N')).tmp"
    [IO.File]::WriteAllText($tmp, ($Value | ConvertTo-Json -Depth 40), [Text.UTF8Encoding]::new($false))
    [IO.File]::Move($tmp, $Path, $true)
}
function Get-FilmField($Object, [string]$Path) {
    $value = $Object
    foreach ($key in $Path.Split('.')) {
        Assert-Film ($value -is [System.Collections.IDictionary] -and $value.Contains($key)) "missing-field:$Path"
        $value = $value[$key]
    }
    return ,$value
}
function Test-FilmInteger($Value) { ($Value -is [long] -or $Value -is [int] -or $Value -is [bigint]) -and $Value -ge 0 }
function Assert-FilmZero($Object, [string]$Path, [string]$Predicate) {
    $v = Get-FilmField $Object $Path
    Assert-Film ((Test-FilmInteger $v) -and $v -eq 0) $Predicate
}
function Test-FilmModelPath([string]$Observed, [string]$Expected) {
    if ([string]::IsNullOrWhiteSpace($Observed) -or -not [IO.Path]::IsPathFullyQualified($Observed)) { return $false }
    if (-not [IO.Path]::IsPathFullyQualified($Expected) -or [IO.Path]::GetExtension($Expected) -ine '.edb') { return $false }
    try {
        $a = [IO.Path]::GetFullPath($Observed)
        $b = [IO.Path]::GetFullPath($Expected)
        return $a.Equals($b,[StringComparison]::OrdinalIgnoreCase) -or $a.Equals([IO.Path]::ChangeExtension($b,'.$et'),[StringComparison]::OrdinalIgnoreCase)
    } catch { return $false }
}
# The only OS-process probe. Offline tests replace it, never the target process.
function Get-FilmProcesses {
    $freeGb=(Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1MB
    @(Get-Process | Where-Object { $_.ProcessName -in @('ETABS','cargo','rustc','ScriptHost') } | ForEach-Object {
        @{ name=$_.ProcessName; pid=$_.Id; startTimeUtcTicks=$_.StartTime.ToUniversalTime().Ticks; exePath=$_.MainModule.FileName; freeMemoryGb=$freeGb }
    })
}
# The only ScriptHost boundary. version/check do not attach; run is reached only after a good check.
function Invoke-FilmHost([string]$HostPath, [string]$Verb, [string]$RequestPath, [string]$OutputPrefix) {
    if ($Verb -eq 'version') {
        $output = & $HostPath version
        Assert-Film ($LASTEXITCODE -eq 0) 'host-version'
        return ($output -join "`n" | ConvertFrom-Json -AsHashtable)
    }
    & $HostPath $Verb --request $RequestPath 1> "$OutputPrefix.stdout.txt" 2> "$OutputPrefix.stderr.txt"
    return $LASTEXITCODE
}
function Get-FilmPins([string]$HostPath) {
    $pins = @{
        scriptHost = Get-FilmHash $HostPath
        memberPolicy = Get-FilmHash (Join-Path $script:PolicyRoot 'member-policy.v23.json')
        tablePolicy = Get-FilmHash (Join-Path $script:PolicyRoot 'table-policy.v23.json')
        comparisons = Get-FilmHash $script:ComparisonPath
    }
    # Framework-dependent apphosts can be unchanged while their managed payload changes.
    $dll = [IO.Path]::ChangeExtension($HostPath,'.dll')
    $pins.payload = Get-FilmHash $dll
    return $pins
}
function Assert-FilmPins($Session) {
    $now = Get-FilmPins $Session.hostPath
    foreach ($key in @('scriptHost','memberPolicy','tablePolicy','comparisons','payload')) {
        Assert-Film ($now[$key] -ceq $Session.pins[$key]) "pin-$key"
    }
}
function Get-FilmRequired {
    $items = @(Read-FilmJson $script:ComparisonPath)
    Assert-Film ($items.Count -eq 21) 'comparison-list'
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($item in $items) {
        Assert-Film ($item.name -is [string] -and $item.name -cmatch '^C-[A-Z-]+$' -and $item.results -is [bool] -and $seen.Add($item.name)) 'comparison-list'
    }
    Assert-Film (@($items | Where-Object results).Count -eq 3) 'comparison-list'
    return $items
}
function Enter-FilmLock {
    $repo=[IO.Path]::GetFullPath((Join-Path $script:RunnerRoot '../..')).TrimEnd('\','/')+[IO.Path]::DirectorySeparatorChar
    $stateDirFull=[IO.Path]::GetFullPath($script:HomePath).TrimEnd('\','/')+[IO.Path]::DirectorySeparatorChar
    Assert-Film (-not $stateDirFull.StartsWith($repo,[StringComparison]::OrdinalIgnoreCase)) 'state-in-checkout'
    [void][IO.Directory]::CreateDirectory($script:HomePath)
    try { return [IO.File]::Open((Join-Path $script:HomePath 'writer.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None) }
    catch { throw 'one-writer' }
}
# A lock refusal must survive without acquiring the writer lock.
function Write-FilmLockRefusal {
    $path=Join-Path $script:HomePath 'lock-refused.latch'
    try { [IO.File]::Open($path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read).Dispose() }
    catch [IO.IOException] { if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw } }
}
function Start-FilmSession([string]$Model, [string]$HostPath, [int]$TestClock = 0) {
    $processes = @(Get-FilmProcesses)
    Assert-Film (@($processes | Where-Object { $_.name -in @('cargo','rustc','ScriptHost') }).Count -eq 0) 'build-process'
    $etabs = @($processes | Where-Object { $_.name -ieq 'ETABS' })
    Assert-Film ($etabs.Count -eq 1) 'etabs-count'
    Assert-Film ($etabs[0].freeMemoryGb -ge 3) 'free-memory'
    Assert-Film ([IO.Path]::IsPathFullyQualified($Model) -and [IO.Path]::GetExtension($Model) -ieq '.edb' -and (Test-Path -LiteralPath $Model -PathType Leaf)) 'session-model'
    Assert-Film ($TestClock -ge 0 -and $TestClock -lt 600) 'test-clock'
    $hostFull = (Resolve-Path -LiteralPath $HostPath).Path
    $pins = Get-FilmPins $hostFull
    $version = Invoke-FilmHost $hostFull 'version' '' ''
    Assert-Film ($version.contract -ceq 'scripthost.v2' -and $version.memberPolicySha256 -ceq $pins.memberPolicy -and $version.tablePolicySha256 -ceq $pins.tablePolicy) 'host-policy'
    $null = Get-FilmRequired
    $target = $etabs[0]
    Assert-Film ($target.pid -gt 0 -and $target.startTimeUtcTicks -gt 0 -and [IO.Path]::IsPathFullyQualified($target.exePath)) 'target-identity'
    $id = [guid]::NewGuid().ToString('N')
    $folder = Join-Path $script:HomePath $id
    [void][IO.Directory]::CreateDirectory($folder)
    $session = @{
        id=$id; target=@{pid=$target.pid;startTimeUtcTicks=$target.startTimeUtcTicks;exePath=$target.exePath}
        modelPath=[IO.Path]::GetFullPath($Model); hostPath=$hostFull; hostBuildId=$version.hostBuildId
        schema='scripthost.result.v2'; families=$script:FixedFamilies; pins=$pins
        units=@{force='kip';length='ft';temperature='F'}; clock=$(if ($TestClock) { $TestClock } else { 600 })
        testSession=($TestClock -gt 0); latched=$false; pending=$false; sequence=0
    }
    Save-FilmJson (Join-Path $folder 'session.json') $session
    [IO.File]::WriteAllText((Join-Path $folder 'runs.jsonl'),'')
    Save-FilmJson (Join-Path $script:HomePath 'current.json') @{id=$id}
    return $session
}
function Get-FilmSession {
    $pointer = Read-FilmJson (Join-Path $script:HomePath 'current.json')
    Assert-Film ($pointer.id -cmatch '^[a-f0-9]{32}$') 'session-id'
    Read-FilmJson (Join-Path $script:HomePath "$($pointer.id)/session.json")
}
function Save-FilmSession($Session) { Save-FilmJson (Join-Path $script:HomePath "$($Session.id)/session.json") $Session }
function Read-FilmLog($Session) {
    $lines = @(Get-Content -LiteralPath (Join-Path $script:HomePath "$($Session.id)/runs.jsonl") | Where-Object { $_.Length -gt 0 })
    $rows = @($lines | ForEach-Object { $_ | ConvertFrom-Json -AsHashtable })
    Assert-Film ($rows.Count -eq $Session.sequence) 'log-sequence'
    for ($i=0; $i -lt $rows.Count; $i++) { Assert-Film ($rows[$i].sequence -eq ($i+1)) 'log-sequence' }
    return $rows
}
# Validate the closed v2 shape as well as the success facts. PowerShell equality coerces
# operands, so shape checks must precede any reliance on an otherwise unchecked field.
function Assert-FilmShape($Value, $Spec) {
    if ($Spec -is [string]) {
        $valid = switch ($Spec) {
            'text' { $Value -is [string] }
            'bool' { $Value -is [bool] }
            'int' { Test-FilmInteger $Value }
            'nullableText' { $null -eq $Value -or $Value -is [string] }
            'nullableBool' { $null -eq $Value -or $Value -is [bool] }
        }
        Assert-Film $valid 'receipt-shape'
        return
    }
    if ($Spec -is [array]) {
        Assert-Film ($Value -is [array]) 'receipt-shape'
        foreach ($entry in $Value) { Assert-FilmShape $entry $Spec[0] }
        return
    }
    Assert-Film ($Value -is [System.Collections.IDictionary] -and $Value.Keys.Count -eq $Spec.Keys.Count) 'receipt-shape'
    foreach ($key in $Spec.Keys) {
        Assert-Film ($Value.Contains($key)) 'receipt-shape'
        Assert-FilmShape $Value[$key] $Spec[$key]
    }
}
function Assert-FilmReceiptShape($Result, $Session) {
    $units=@{force='text';length='text';temperature='text'}
    $spec=@{
        schema='text';runId='text';hostBuildId='text';scriptDigest='text';class='text';uncertainReason='nullableText'
        attached='bool';diagnostics=@(@{line='int';column='int';severity='text';id='text';message='text'})
        denied=@(@{symbol='text';family='text';line='int';column='int'});stdout='text';stdoutTruncated='bool'
        # The gate has already required these nullable terminal facts to be null.
        thrown='nullableText'; timedOut='bool'
        observed=@{
            modelFileBefore='text';modelFileAfter='text';unitsBefore=$units;unitsSet=$units;unitsRestored=$units
            dialog='nullableText';modelIsLocked='nullableBool';unitStatuses=@{get='int';set='int';restore='int'}
            calls=@{entered='int';completed='int';threw='int';incomplete='int';refused='int';read='int';write='int';nonZeroStatus='int'}
            tableGuard='nullableText';trace=@{receipts='int';complete='bool';truncated='bool'}
            returnCodes=@(@{member='text';code='int';count='int';firstLine='int'})
            tableEdits=@(@{key='text';fieldCount='int';applied='bool';readBackObserved='bool'})
            familiesWritten=@(@{family='text';successful='int';failed='int';uncertain='int'})
        }
        claimed=@{claims=@(@{what='text';value='text'});expect=@{matched='int';mismatched=@(@{what='text';value='text'})}}
        timing=@{compileMs='int';attachMs='int';runMs='int';totalMs='int'}
        limits=@{wallClockSec='int';outputChars='int';maxDiagnostics='int';memoryMb='int';maxReceipts='int'}
    }
    Assert-FilmShape $Result $spec
    Assert-Film ($Result.attached -and -not $Result.timedOut -and -not $Result.stdoutTruncated -and $null -eq $Result.observed.dialog -and $Result.hostBuildId -ceq $Session.hostBuildId) 'receipt-shape'
}
function Assert-FilmGate($Result, $Session, $Context, [bool]$IsCompare) {
    Assert-Film ($Context.fresh -is [bool] -and $Context.fresh) 'receipt-fresh'
    Assert-Film ((Get-FilmField $Result 'schema') -ceq $Session.schema) 'receipt-schema'
    Assert-Film ((Get-FilmField $Result 'runId') -ceq $Context.runId) 'receipt-runId'
    Assert-Film ((Get-FilmField $Result 'scriptDigest') -ceq $Context.digest) 'receipt-digest'
    $class = Get-FilmField $Result 'class'
    Assert-Film ($class -cin @('readOnly','mutated')) 'outcome-class'
    Assert-Film (-not $IsCompare -or $class -ceq 'readOnly') 'compare-readOnly'
    Assert-Film ($null -eq (Get-FilmField $Result 'uncertainReason')) 'outcome-uncertainReason'
    Assert-Film ($null -eq (Get-FilmField $Result 'thrown')) 'outcome-thrown'
    $denied = Get-FilmField $Result 'denied'
    Assert-Film ($denied -is [array] -and $denied.Count -eq 0) 'outcome-denied'
    foreach ($name in @('nonZeroStatus','threw','refused','incomplete')) { Assert-FilmZero $Result "observed.calls.$name" "calls-$name" }
    Assert-Film ((Get-FilmField $Result 'observed.trace.complete') -is [bool] -and $Result.observed.trace.complete) 'trace-complete'
    Assert-Film ((Get-FilmField $Result 'observed.trace.truncated') -is [bool] -and -not $Result.observed.trace.truncated) 'trace-truncated'
    Assert-Film ($null -eq (Get-FilmField $Result 'observed.tableGuard')) 'trace-tableGuard'
    $families = Get-FilmField $Result 'observed.familiesWritten'
    Assert-Film ($families -is [array]) 'family-shape'
    foreach ($family in $families) {
        Assert-FilmZero $family 'failed' 'write-failed'
        Assert-FilmZero $family 'uncertain' 'write-uncertain'
        Assert-Film ((Get-FilmField $family 'family') -cin $Session.families -and (Test-FilmInteger (Get-FilmField $family 'successful'))) 'family-shape'
    }
    $edits = Get-FilmField $Result 'observed.tableEdits'
    Assert-Film ($edits -is [array]) 'table-shape'
    foreach ($edit in $edits) {
        Assert-Film ((Get-FilmField $edit 'applied') -is [bool] -and $edit.applied) 'table-applied'
        Assert-Film ((Get-FilmField $edit 'readBackObserved') -is [bool] -and $edit.readBackObserved) 'table-readBack'
    }
    foreach ($status in @('get','set','restore')) { Assert-FilmZero $Result "observed.unitStatuses.$status" "units-$status" }
    foreach ($unit in @('force','length','temperature')) {
        $before = Get-FilmField $Result "observed.unitsBefore.$unit"
        $after = Get-FilmField $Result "observed.unitsRestored.$unit"
        Assert-Film ($before -is [string] -and $before.Length -gt 0 -and $before -ceq $after) 'units-restored'
    }
    foreach ($path in @('modelFileBefore','modelFileAfter')) { Assert-Film (Test-FilmModelPath (Get-FilmField $Result "observed.$path") $Session.modelPath) "model-$path" }
    Assert-FilmReceiptShape $Result $Session
    Assert-FilmPins $Session
}
function Get-FilmComparisonCounts($Result, [string]$Name) {
    $stdout = Get-FilmField $Result 'stdout'
    Assert-Film ($stdout -is [string]) 'compare-summary'
    $lines = @($stdout.TrimEnd().Split("`n") | Where-Object { $_ -cmatch '^COMPARE ' })
    $pattern = '^COMPARE ' + [regex]::Escape($Name) + ' examined=([0-9]+) different=([0-9]+)\r?$'
    Assert-Film ($lines.Count -eq 1 -and $lines[0] -cmatch $pattern -and $stdout.TrimEnd().EndsWith($lines[0].TrimEnd())) 'compare-summary'
    $examined = [long]$Matches[1]; $different = [long]$Matches[2]
    return @{examined=$examined;different=$different}
}
function Test-FilmCompletion($Session, [array]$Rows, [array]$Required) {
    Assert-Film (-not $Session.latched -and -not $Session.pending) 'session-latched'
    Assert-Film ($Session.testSession -is [bool] -and -not $Session.testSession) 'test-session'
    Assert-FilmPins $Session
    $lastWrite=0; $lastOtherWrite=0
    for ($i=0; $i -lt $Rows.Count; $i++) {
        $row=$Rows[$i]
        Assert-Film ($row.sequence -eq ($i+1) -and $row.kind -cin @('write','compare')) 'log-sequence'
        if ($row.kind -ceq 'compare') { Assert-Film ($row.name -cin $Required.name) "unknown-comparison:$($row.name)" }
        else {
            Assert-Film ($row.gate -ceq 'OK') 'failed-write'
            $lastWrite=$row.sequence
            # Only an executed unlock-only last write qualifies for the results exception.
            $unlockOnly = $row.Contains('unlocked') -and $row.unlocked -is [bool] -and $row.unlocked -and $row.writeMembers -is [array] -and $row.writeMembers.Count -eq 1 -and $row.writeMembers[0] -ceq 'cSapModel.SetModelIsLocked'
            if (-not $unlockOnly) { $lastOtherWrite=$row.sequence }
        }
    }
    foreach ($item in $Required) {
        $attempts = @($Rows | Where-Object { $_.kind -ceq 'compare' -and $_.name -ceq $item.name })
        Assert-Film ($attempts.Count -gt 0) "missing-comparison:$($item.name)"
        $latest = $attempts[-1]
        Assert-Film ($latest.gate -ceq 'OK' -and (Test-FilmInteger $latest.examined) -and $latest.examined -gt 0 -and (Test-FilmInteger $latest.different) -and $latest.different -eq 0) "comparison-failed:$($item.name)"
        $boundary = $lastWrite
        if ($item.results -and $lastWrite -gt $lastOtherWrite) {
            $writesAfter = @($Rows | Where-Object { $_.kind -ceq 'write' -and $_.sequence -gt $lastOtherWrite })
            if ($writesAfter.Count -eq 1) { $boundary=$lastOtherWrite }
        }
        Assert-Film ($latest.sequence -gt $boundary) "comparison-stale:$($item.name)"
    }
    return 'COMPLETE'
}
function Invoke-FilmRun($Session, [string]$Kind, [string]$Name, [string]$ScriptPath) {
    Assert-Film (-not $Session.latched -and -not $Session.pending) 'session-latched'
    $rows = @(Read-FilmLog $Session)
    $compareRun = $Kind -ceq 'compare'
    if ($compareRun) { Assert-Film ($Name -cin (Get-FilmRequired).name) "unknown-comparison:$Name" }
    $Session.pending=$true
    if (-not $compareRun) { $Session.latched=$true }
    Save-FilmSession $Session
    $gate='FAILED host'; $counts=@{examined=$null;different=$null}; $members=@(); $unlocked=$false
    try {
        Assert-FilmPins $Session
        $code = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $ScriptPath).Path)
        $runId=[guid]::NewGuid().ToString('N'); $digest=Get-FilmDigest $code
        $folder=Join-Path $script:HomePath "$($Session.id)/$runId"
        [void][IO.Directory]::CreateDirectory($folder)
        $request=@{
            schema='scripthost.request.v1'; runId=$runId; etabsApiDll=(Join-Path ([IO.Path]::GetDirectoryName($Session.target.exePath)) 'ETABSv1.dll')
            units=$Session.units; writeFamilies=@()
            code=$code; limits=@{wallClockSec=$Session.clock}; resultPath=(Join-Path $folder 'check.result.json')
        }
        if (-not $compareRun) { $request.writeFamilies=@($Session.families) }
        foreach ($verb in @('check','run')) {
            if ($verb -ceq 'run') { $request.target=$Session.target; $request.expectedModelPath=$Session.modelPath; $request.resultPath=Join-Path $folder 'run.result.json' }
            $fresh = -not (Test-Path -LiteralPath $request.resultPath)
            Assert-Film $fresh 'receipt-fresh'
            $requestPath=Join-Path $folder "$verb.request.json"
            Save-FilmJson $requestPath $request
            $exitCode=Invoke-FilmHost $Session.hostPath $verb $requestPath (Join-Path $folder $verb)
            Assert-Film ($exitCode -eq 0) "host-$verb-exit"
            Assert-Film (Test-Path -LiteralPath $request.resultPath -PathType Leaf) 'receipt-missing'
            $result=Read-FilmJson $request.resultPath
            $context=@{fresh=$fresh;runId=$runId;digest=$digest}
            if ($verb -ceq 'check') {
                Assert-Film ($result.schema -ceq 'scripthost.check.v1' -and $result.runId -ceq $runId -and $result.scriptDigest -ceq $digest -and $result.passed -ceq $true -and $result.denied -is [array] -and $result.denied.Count -eq 0 -and $result.members -is [array]) 'check-receipt'
                Assert-FilmShape $result @{
                    schema='text';runId='text';hostBuildId='text';scriptDigest='text';passed='bool'
                    diagnostics=@(@{line='int';column='int';severity='text';id='text';message='text'})
                    denied=@(@{symbol='text';family='text';line='int';column='int'})
                    members=@(@{member='text';family='text';access='text';returns='text';callable='bool'})
                    timing=@{compileMs='int';totalMs='int'}
                }
                Assert-Film ($result.hostBuildId -ceq $Session.hostBuildId) 'check-build'
                if ($compareRun) { Assert-Film (@($result.members | Where-Object { $_.access -ceq 'write' }).Count -eq 0) 'compare-write-before-attach' }
                Assert-FilmPins $Session
            } else {
                Assert-FilmGate $result $Session $context $compareRun
                # Return-code entries include only executed CSI status members; the check list is
                # used conservatively for data-returning writes, which have no return-code entry.
                $writeNames=@($check.members | Where-Object { $_.access -ceq 'write' } | ForEach-Object member)
                $members=@($result.observed.returnCodes | Where-Object { $_.member -cin $writeNames } | ForEach-Object member)
                $dataWrites=@($check.members | Where-Object { $_.access -ceq 'write' -and $_.returns -cne 'csiStatus' } | ForEach-Object member)
                $members=@(@($members)+@($dataWrites) | Sort-Object -Unique)
                $unlocked=($result.observed.modelIsLocked -is [bool] -and -not $result.observed.modelIsLocked)
                if ($compareRun) {
                    $counts=Get-FilmComparisonCounts $result $Name
                    Assert-Film ($counts.examined -gt 0) 'compare-examined'
                    Assert-Film ($counts.different -eq 0) 'compare-different'
                }
            }
            if ($verb -ceq 'check') { $check=$result }
        }
        $gate='OK'
    } catch { $gate="FAILED $($_.Exception.Message)" }
    $Session.sequence++
    $row=@{sequence=$Session.sequence;kind=$Kind;name=$Name;gate=$gate;examined=$counts.examined;different=$counts.different;writeMembers=@($members);unlocked=$unlocked}
    [IO.File]::AppendAllText((Join-Path $script:HomePath "$($Session.id)/runs.jsonl"), ($row | ConvertTo-Json -Compress -Depth 10)+[Environment]::NewLine)
    $Session.pending=$false
    if (-not $compareRun -and $gate -ceq 'OK') { $Session.latched=$false }
    Save-FilmSession $Session
    return $gate
}
function Invoke-FilmCommand([string]$Mode, [string]$Name='', [string]$ScriptPath='', [string]$Model='', [string]$HostPath='', [int]$TestClock=0) {
    try { $lock = Enter-FilmLock }
    catch {
        if ($_.Exception.Message -ceq 'one-writer' -and $Mode -cin @('Write','Compare')) { Write-FilmLockRefusal }
        throw
    }
    try {
        $latchPath=Join-Path $script:HomePath 'lock-refused.latch'
        if ($Mode -ceq 'Start') {
            $null=Start-FilmSession $Model $HostPath $TestClock
            [IO.File]::Delete($latchPath)
            return 'STARTED'
        }
        Assert-Film (-not (Test-Path -LiteralPath $latchPath)) 'lock-refused.latch'
        $session=Get-FilmSession
        if ($Mode -ceq 'Complete') {
            return Test-FilmCompletion $session @(Read-FilmLog $session) @(Get-FilmRequired)
        }
        Invoke-FilmRun $session $Mode.ToLowerInvariant() $Name $ScriptPath
    } finally { $lock.Dispose() }
}
if ($MyInvocation.InvocationName -ne '.') {
    try {
        Assert-Film ($PSCmdlet.ParameterSetName -cne 'Library') 'arguments'
        $name=if ($Write) { $Label } else { $Compare }
        $answer=Invoke-FilmCommand $PSCmdlet.ParameterSetName $name $Script $ModelPath $ScriptHostPath $TestClockSec
        Write-Output $answer
        if ($answer.StartsWith('FAILED')) { exit 1 }
        exit 0
    } catch { Write-Output "FAILED $($_.Exception.Message)"; exit 1 }
}
