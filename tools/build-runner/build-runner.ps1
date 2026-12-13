#Requires -Version 7
# For alpha.4, the agent reaches ETABS only through MCP run_script.
# The flight kit must deny direct invocation of ScriptHost.exe and both runners.
# A direct caller shares their OS identity and could read any key they hold.
# Issue #1000 tracks a broker that holds the key under a separate OS identity.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$script:RunnerRoot = $PSScriptRoot
$script:ComparisonPath = Join-Path $PSScriptRoot 'required-comparisons.v1.json'
$script:PolicyRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../src/EtabExtension.ScriptHost/Policy'))
$script:HomePath = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'EtabExtension/build-sessions'
$script:FixedFamilies = @('story','grid','material','frameSection','areaProperty','pointObject','frameObject','areaObject','label','diaphragm','group','loadPattern','loadCase','function','combo','tables','edit','options','analysis','application','model')
$script:ViewRefreshMembers = @('cView.RefreshView','cView.RefreshWindow')
$script:RefusalVerdict = 'REFUSED-NO-CHANGE'
$script:ThrownVerdict = 'NO-CHANGE (thrown)'
$script:ReadStatusVerdict = 'NO-CHANGE read-status'
$script:NoChangeVerdicts = @($script:RefusalVerdict,$script:ThrownVerdict,$script:ReadStatusVerdict)
$script:RefusalLimit = 3
$script:AnalysisRunLimit = 2

function Assert-Build($Condition, [string]$Predicate) {
    if (-not $Condition) { throw $Predicate }
}
function Get-BuildHash([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }
function Get-BuildModelHash([string]$Path) {
    try { $file=Get-Item -LiteralPath $Path -Force -ErrorAction Stop }
    catch [Management.Automation.ItemNotFoundException] { return $null }
    Assert-Build ($file -is [IO.FileInfo]) 'refusal-model-file'
    Get-BuildHash $Path
}
function Assert-BuildUnchangedModel($Session, $Observed, $ModelHashBefore) {
    Assert-Build ($null -ne $Observed.modelIsLocked -and $ModelHashBefore.checked -and $null -ne $ModelHashBefore.hash -and
        $ModelHashBefore.hash -ceq (Get-BuildModelHash $Session.modelPath)) 'refusal-model-file'
}
function Get-BuildDigest([string]$Code) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($Code))).ToLowerInvariant() }
function Read-BuildJson([string]$Path) { Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -AsHashtable }
function Save-BuildJson([string]$Path, $Value) {
    $tmp = "$Path.$([guid]::NewGuid().ToString('N')).tmp"
    [IO.File]::WriteAllText($tmp, ($Value | ConvertTo-Json -Depth 40), [Text.UTF8Encoding]::new($false))
    [IO.File]::Move($tmp, $Path, $true)
}
function Get-BuildInputFile([string]$Path, [string]$BasePath) {
    Assert-Build (-not [IO.Path]::IsPathRooted($Path) -or $Path -match '^[a-z]:[\\/]') 'inputs-local-path'
    $full = [IO.Path]::GetFullPath($Path, $BasePath)
    Assert-Build ($full -match '^[a-z]:[\\/][^:]+$' -and [IO.DriveInfo]::new($full.Substring(0,3)).DriveType -ne 'Network') 'inputs-local-path'
    $checked = [IO.Path]::GetPathRoot($full)
    foreach ($segment in $full.Substring($checked.Length).Split([IO.Path]::DirectorySeparatorChar)) {
        $checked = Join-Path $checked $segment
        $item = Get-Item -LiteralPath $checked -Force
        Assert-Build (-not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) 'inputs-local-path'
    }
    Assert-Build ($item -is [IO.FileInfo]) 'inputs-file'
    return $item
}
function Get-BuildInputProperty($Object, [string]$Name, [string]$Kind, [string]$At) {
    $value = [Text.Json.JsonElement]::new()
    Assert-Build ($Object.ValueKind -eq 'Object' -and $Object.TryGetProperty($Name, [ref]$value) -and $value.ValueKind -eq $Kind) "inputs-schema:${At}.$Name"
    if ($Kind -eq 'String') {
        Assert-Build (-not [string]::IsNullOrWhiteSpace($value.GetString())) "inputs-schema:${At}.$Name"
    }
    return $value
}
function Assert-BuildInputValues($Value, [string]$At) {
    switch ($Value.ValueKind) {
        'Number' {
            $number = 0.0
            Assert-Build ($Value.TryGetDouble([ref]$number) -and [double]::IsFinite($number)) "inputs-schema:${At}:finite"
        }
        'Array' {
            foreach ($item in $Value.EnumerateArray()) { Assert-BuildInputValues $item "$At[]" }
        }
        'Object' {
            $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            foreach ($property in $Value.EnumerateObject()) {
                Assert-Build ($seen.Add($property.Name)) "inputs-schema:${At}:duplicate"
                Assert-BuildInputValues $property.Value "$At.$($property.Name)"
            }
        }
    }
}
function Read-BuildInputSources([byte[]]$Bytes, [string]$BasePath) {
    $encoding = [Text.UTF8Encoding]::new($false, $true)
    try {
        $json = $encoding.GetString($Bytes)
        if ($json.StartsWith([char]0xFEFF)) { $json = $json.Substring(1) }
        $doc = [Text.Json.JsonDocument]::Parse($json, [Text.Json.JsonDocumentOptions]::new())
    }
    catch { throw 'inputs-schema:json' }
    try {
        $root = $doc.RootElement
        $sources = Get-BuildInputProperty $root 'sources' 'Array' '$'
        $units = Get-BuildInputProperty $root 'units' 'Object' '$'
        foreach ($name in @('length','force')) { $null = Get-BuildInputProperty $units $name 'String' 'units' }
        $arrays = @('stories','grids','columns','walls','slabs','materials','sections')
        foreach ($property in $root.EnumerateObject()) {
            $name = $property.Name
            if ($name -cin $arrays) { $null = Get-BuildInputProperty $root $name 'Array' '$' }
            elseif ($name -cin @('loads','extra')) { $null = Get-BuildInputProperty $root $name 'Object' '$' }
            else { Assert-Build ($name -cin @('sources','units')) 'inputs-schema:unknown-top-level-key' }
        }
        Assert-BuildInputValues $root '$'
        $columns = [Text.Json.JsonElement]::new()
        if ($root.TryGetProperty('columns', [ref]$columns)) {
            foreach ($column in $columns.EnumerateArray()) {
                foreach ($name in @('id','story','section')) { $null = Get-BuildInputProperty $column $name 'String' 'columns[]' }
                foreach ($name in @('x','y','angle')) { $null = Get-BuildInputProperty $column $name 'Number' 'columns[]' }
            }
        }
        $slabs = [Text.Json.JsonElement]::new()
        if ($root.TryGetProperty('slabs', [ref]$slabs)) {
            foreach ($slab in $slabs.EnumerateArray()) {
                $null = Get-BuildInputProperty $slab 'story' 'String' 'slabs[]'
                $polygon = Get-BuildInputProperty $slab 'polygon' 'Array' 'slabs[]'
                foreach ($point in $polygon.EnumerateArray()) {
                    Assert-Build ($point.ValueKind -eq 'Array' -and $point.GetArrayLength() -eq 2 -and
                        $point[0].ValueKind -eq 'Number' -and $point[1].ValueKind -eq 'Number') 'inputs-schema:slabs[].polygon[]'
                }
            }
        }
        foreach ($source in $sources.EnumerateArray()) {
            $path = (Get-BuildInputProperty $source 'path' 'String' 'sources[]').GetString()
            $expected = (Get-BuildInputProperty $source 'sha256' 'String' 'sources[]').GetString()
            Assert-Build ($expected -match '^[0-9a-f]{64}$') 'inputs-schema:sources[].sha256'
            $sourceFile = Get-BuildInputFile $path $BasePath
            $actual = Get-BuildHash $sourceFile.FullName
            Assert-Build ($actual -ieq $expected) 'inputs-source-digest'
            @{path=$sourceFile.FullName;sha256=$actual}
        }
    } finally { $doc.Dispose() }
}
function Get-BuildInputPath($Session) { Join-Path $script:HomePath "$($Session.id)/inputs.json" }
function Get-BuildInputResult($Session) {
    $record = $Session['inputs']
    if ($null -ne $record) { @{path=$record.path;sha256=$record.sha256;size=$record.size} }
}
function Assert-BuildInputPin($Session) {
    $record = $Session['inputs']
    if ($null -eq $record) { return }
    $path = Get-BuildInputPath $Session
    Assert-Build ($record.path -ceq $path -and (Test-Path -LiteralPath $path -PathType Leaf) -and
        (Get-Item -LiteralPath $path).Length -eq $record.size -and (Get-BuildHash $path) -ceq $record.sha256) 'pin-inputs'
}
function Register-BuildInputs($Session, [string]$Path) {
    Assert-Build (-not $Session.latched -and -not $Session.pending) 'session-latched'
    Assert-BuildPins $Session
    Assert-Build ($Session['supportsInputRecord'] -is [bool] -and $Session.supportsInputRecord) 'host-inputs-unsupported'
    $file = Get-BuildInputFile $Path (Get-Location).ProviderPath
    $bytes = [IO.File]::ReadAllBytes($file.FullName)
    $sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
    if ($null -ne $Session['inputs']) {
        Assert-Build ($sha256 -ceq $Session.inputs.sha256) 'inputs-already-registered'
        return 'INPUTS'
    }
    Assert-Build ($null -eq $Session['completedAtSequence'] -and
        @(Read-BuildLog $Session | Where-Object { $_.kind -ceq 'write' }).Count -eq 0) 'inputs-before-first-write'
    $sources = @(Read-BuildInputSources $bytes $file.DirectoryName)
    $pinnedPath = Get-BuildInputPath $Session
    $tmp = "$pinnedPath.$([guid]::NewGuid().ToString('N')).tmp"
    try {
        [IO.File]::WriteAllBytes($tmp, $bytes)
        [IO.File]::Move($tmp, $pinnedPath, $true)
    } finally { [IO.File]::Delete($tmp) }
    $Session['inputs'] = @{path=$pinnedPath;sha256=$sha256;size=$bytes.LongLength;sources=$sources;registeredAfterSequence=$Session.sequence}
    Save-BuildSession $Session
    return 'INPUTS'
}
function Assert-BuildInputReceipt($Result, $Session) {
    $expected = if ($null -ne $Session['inputs']) { $Session.inputs.sha256 }
    $actual = $Result['inputsSha256']
    Assert-Build ($null -eq $actual -and $null -eq $expected -or $actual -is [string] -and $actual -ceq $expected) 'receipt-inputs-digest'
}
function Get-BuildField($Object, [string]$Path) {
    $value = $Object
    foreach ($key in $Path.Split('.')) {
        Assert-Build ($value -is [System.Collections.IDictionary] -and $value.Contains($key)) "missing-field:$Path"
        $value = $value[$key]
    }
    return ,$value
}
function Test-BuildInteger($Value) { ($Value -is [long] -or $Value -is [int] -or $Value -is [bigint]) -and $Value -ge 0 }
function Test-BuildInt32($Value) { ($Value -is [long] -or $Value -is [int]) -and $Value -ge [int]::MinValue -and $Value -le [int]::MaxValue }
function Assert-BuildZero($Object, [string]$Path, [string]$Predicate) {
    $v = Get-BuildField $Object $Path
    Assert-Build ((Test-BuildInteger $v) -and $v -eq 0) $Predicate
}
function Test-BuildModelPath([string]$Observed, [string]$Expected) {
    if ([string]::IsNullOrWhiteSpace($Observed) -or -not [IO.Path]::IsPathFullyQualified($Observed)) { return $false }
    if (-not [IO.Path]::IsPathFullyQualified($Expected) -or [IO.Path]::GetExtension($Expected) -ine '.edb') { return $false }
    try {
        $a = [IO.Path]::GetFullPath($Observed)
        $b = [IO.Path]::GetFullPath($Expected)
        return $a.Equals($b,[StringComparison]::OrdinalIgnoreCase) -or $a.Equals([IO.Path]::ChangeExtension($b,'.$et'),[StringComparison]::OrdinalIgnoreCase)
    } catch { return $false }
}
# The only OS-process probe. Offline tests replace it, never the target process.
function Get-BuildProcesses {
    $freeGb=(Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1MB
    @(Get-Process | Where-Object { $_.ProcessName -in @('ETABS','cargo','rustc','ScriptHost') } | ForEach-Object {
        @{ name=$_.ProcessName; pid=$_.Id; startTimeUtcTicks=$_.StartTime.ToUniversalTime().Ticks; exePath=$_.MainModule.FileName; freeMemoryGb=$freeGb }
    })
}
# The only ScriptHost boundary. version/check do not attach; run is reached only after a good check.
function Invoke-BuildHost([string]$HostPath, [string]$Verb, [string]$RequestPath, [string]$OutputPrefix) {
    if ($Verb -eq 'version') {
        $output = & $HostPath version
        Assert-Build ($LASTEXITCODE -eq 0) 'host-version'
        return ($output -join "`n" | ConvertFrom-Json -AsHashtable)
    }
    $previous=$env:ETABEXT_SCRIPT_RUN_REQUEST_SHA256
    try {
        $env:ETABEXT_SCRIPT_RUN_REQUEST_SHA256=Get-BuildHash $RequestPath
        & $HostPath $Verb --request $RequestPath 1> "$OutputPrefix.stdout.txt" 2> "$OutputPrefix.stderr.txt"
        return $LASTEXITCODE
    } finally { $env:ETABEXT_SCRIPT_RUN_REQUEST_SHA256=$previous }
}
function Get-BuildPins([string]$HostPath) {
    $pins = @{
        scriptHost = Get-BuildHash $HostPath
        memberPolicy = Get-BuildHash (Join-Path $script:PolicyRoot 'member-policy.v23.json')
        deniedMembers = Get-BuildHash (Join-Path $script:PolicyRoot 'denied-members.v23.json')
        tablePolicy = Get-BuildHash (Join-Path $script:PolicyRoot 'table-policy.v23.json')
        comparisons = Get-BuildHash $script:ComparisonPath
    }
    # Framework-dependent apphosts can be unchanged while their managed payload changes.
    $dll = [IO.Path]::ChangeExtension($HostPath,'.dll')
    $pins.payload = Get-BuildHash $dll
    $api = Join-Path ([IO.Path]::GetDirectoryName($HostPath)) 'EtabExtension.ScriptHost.Api.dll'
    $pins.scriptApi = Get-BuildHash $api
    return $pins
}
function Assert-BuildPins($Session) {
    $now = Get-BuildPins $Session.hostPath
    foreach ($key in @('scriptHost','memberPolicy','deniedMembers','tablePolicy','comparisons','payload')) {
        Assert-Build ($now[$key] -ceq $Session.pins[$key]) "pin-$key"
    }
    if ($Session.pins.Contains('scriptApi')) { Assert-Build ($now.scriptApi -ceq $Session.pins.scriptApi) 'pin-scriptApi' }
    Assert-BuildInputPin $Session
}
function Get-BuildRequired {
    $items = @(Read-BuildJson $script:ComparisonPath)
    Assert-Build ($items.Count -eq 21) 'comparison-list'
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($item in $items) {
        Assert-Build ($item.families -is [array] -and @($item.families | Where-Object { $_ -cnotin $script:FixedFamilies }).Count -eq 0) 'comparison-families'
        Assert-Build ($item.name -is [string] -and $item.name -cmatch '^C-[A-Z-]+$' -and $item.results -is [bool] -and $seen.Add($item.name)) 'comparison-list'
    }
    Assert-Build (@($items | Where-Object results).Count -eq 3) 'comparison-list'
    return $items
}
function Enter-BuildLock {
    $repo=[IO.Path]::GetFullPath((Join-Path $script:RunnerRoot '../..')).TrimEnd('\','/')+[IO.Path]::DirectorySeparatorChar
    $stateDirFull=[IO.Path]::GetFullPath($script:HomePath).TrimEnd('\','/')+[IO.Path]::DirectorySeparatorChar
    Assert-Build (-not $stateDirFull.StartsWith($repo,[StringComparison]::OrdinalIgnoreCase)) 'state-in-checkout'
    [void][IO.Directory]::CreateDirectory($script:HomePath)
    try { return [IO.File]::Open((Join-Path $script:HomePath 'writer.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None) }
    catch { throw 'one-writer' }
}
# A lock refusal must survive without acquiring the writer lock.
function Write-BuildLockRefusal {
    $path=Join-Path $script:HomePath 'lock-refused.latch'
    try { [IO.File]::Open($path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read).Dispose() }
    catch [IO.IOException] { if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw } }
}
function Start-BuildSession([string]$Model, [string]$HostPath, [int]$TestClock = 0, [string]$SessionMode = 'build') {
    Assert-Build ($SessionMode -cin @('build','existing-model')) 'session-mode'
    $processes = @(Get-BuildProcesses)
    Assert-Build (@($processes | Where-Object { $_.name -in @('cargo','rustc','ScriptHost') }).Count -eq 0) 'build-process'
    $etabs = @($processes | Where-Object { $_.name -ieq 'ETABS' })
    Assert-Build ($etabs.Count -eq 1) 'etabs-count'
    Assert-Build ($etabs[0].freeMemoryGb -ge 3) 'free-memory'
    Assert-Build ([IO.Path]::IsPathFullyQualified($Model) -and [IO.Path]::GetExtension($Model) -ieq '.edb' -and (Test-Path -LiteralPath $Model -PathType Leaf)) 'session-model'
    Assert-Build ($TestClock -ge 0 -and $TestClock -lt 600) 'test-clock'
    $hostFull = (Resolve-Path -LiteralPath $HostPath).Path
    $pins = Get-BuildPins $hostFull
    $version = Invoke-BuildHost $hostFull 'version' '' ''
    Assert-Build ($version.contract -ceq 'scripthost.v2' -and $version.memberPolicySha256 -ceq $pins.memberPolicy -and $version.tablePolicySha256 -ceq $pins.tablePolicy -and $version.deniedManifestSha256 -ceq $pins.deniedMembers) 'host-policy'
    $null = Get-BuildRequired
    $target = $etabs[0]
    Assert-Build ($target.pid -gt 0 -and $target.startTimeUtcTicks -gt 0 -and [IO.Path]::IsPathFullyQualified($target.exePath)) 'target-identity'
    $id = [guid]::NewGuid().ToString('N')
    $folder = Join-Path $script:HomePath $id
    [void][IO.Directory]::CreateDirectory($folder)
    $session = @{
        id=$id; mode=$SessionMode; target=@{pid=$target.pid;startTimeUtcTicks=$target.startTimeUtcTicks;exePath=$target.exePath}
        modelPath=[IO.Path]::GetFullPath($Model); hostPath=$hostFull; hostBuildId=$version.hostBuildId
        schema='scripthost.result.v2'; families=$script:FixedFamilies; pins=$pins
        supportsInputRecord=($version['supportsInputRecord'] -is [bool] -and $version.supportsInputRecord)
        units=@{force='kip';length='ft';temperature='F'}; clock=$(if ($TestClock) { $TestClock } else { 600 })
        testSession=($TestClock -gt 0); latched=$false; pending=$false; sequence=0; completedAtSequence=$null
    }
    $journal=Join-Path $folder 'runs.jsonl'
    [IO.File]::WriteAllText($journal,'')
    $session.journalSha256=Get-BuildHash $journal
    Save-BuildJson (Join-Path $folder 'session.json') $session
    Save-BuildJson (Join-Path $script:HomePath 'current.json') @{id=$id}
    return $session
}
function Get-BuildSession {
    $pointer = Read-BuildJson (Join-Path $script:HomePath 'current.json')
    Assert-Build ($pointer.id -cmatch '^[a-f0-9]{32}$') 'session-id'
    $session=Read-BuildJson (Join-Path $script:HomePath "$($pointer.id)/session.json")
    Assert-Build ($session.id -ceq $pointer.id) 'session-id'
    Assert-Build (-not $session.Contains('mode') -or $session['mode'] -cin @('build','existing-model')) 'session-mode'
    $completedAt=$session['completedAtSequence']
    Assert-Build ($null -eq $completedAt -or ((Test-BuildInteger $completedAt) -and $completedAt -gt 0 -and $completedAt -le $session.sequence)) 'session-completion'
    return $session
}
function Save-BuildSession($Session) { Save-BuildJson (Join-Path $script:HomePath "$($Session.id)/session.json") $Session }
function Read-BuildLog($Session, [switch]$VerifyEvidence) {
    $path=Join-Path $script:HomePath "$($Session.id)/runs.jsonl"
    $lines = @(Get-Content -LiteralPath $path | Where-Object { $_.Length -gt 0 })
    $rows = @($lines | ForEach-Object { $_ | ConvertFrom-Json -AsHashtable })
    Assert-Build ($rows.Count -eq $Session.sequence) 'log-sequence'
    for ($i=0; $i -lt $rows.Count; $i++) {
        $row=$rows[$i]
        Assert-Build ((Test-BuildInteger $row.sequence) -and $row.sequence -eq ($i+1)) 'log-sequence'
        if ($row.Contains('analysisRuns')) {
            Assert-Build ((Test-BuildInteger $row.analysisRuns) -and $row.analysisRuns -le $script:AnalysisRunLimit) 'log-analysis'
        }
        if ($row.gate -ceq 'OK' -and $row.kind -ceq 'write') {
            $ran=$row['analysisRuns'] -gt 0
            Assert-Build ($ran -eq ($row['writeMembers'] -ccontains 'cAnalyze.RunAnalysis') -and
                (-not $ran -or $row.unlocked -ceq $false)) 'log-analysis'
        }
    }
    if ($VerifyEvidence) { Assert-BuildLogEvidence $Session $rows $path }
    return $rows
}
function Assert-BuildLogEvidence($Session, $Rows, [string]$Path) {
    $hasJournalPin=$Session.Contains('journalSha256')
    if ($hasJournalPin) {
        Assert-Build ($Session.journalSha256 -ceq (Get-BuildHash $Path)) 'log-evidence-journal'
    }
    $legacyRunIds=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($row in $Rows) {
        $run=$row['runId']
        $receiptPath=if ($run -cmatch '^[a-f0-9]{32}$') { Join-Path $script:HomePath "$($Session.id)/$run/run.result.json" }
        $hasReceipt=$receiptPath -and (Test-Path -LiteralPath $receiptPath -PathType Leaf)
        if ($row.Contains('receiptSha256')) {
            Assert-Build ($hasReceipt -and $row.receiptSha256 -ceq (Get-BuildHash $receiptPath)) 'log-evidence-receipt'
        }
        if ($hasJournalPin) { continue }

        # Earlier sessions have no journal pin. Inspect the receipt independent of the row's classification.
        # A real run can contribute only one row. '-' is a placeholder for pre-run failures.
        if ($receiptPath) { Assert-Build ($legacyRunIds.Add($run)) 'log-evidence-duplicate-run' }
        if (-not $hasReceipt) {
            Assert-Build ($row.gate -cne 'OK' -and $row.gate -cnotin $script:NoChangeVerdicts -and
                $row['analysisRuns'] -in @($null,0)) 'log-evidence-receipt'
            continue
        }
        $receipt=Read-BuildJson $receiptPath
        $analysisRuns=Get-BuildAnalysisRuns $receipt
        Assert-Build ($receipt.runId -ceq $run -and $analysisRuns -eq ($row['analysisRuns'] ?? 0) -and
            ($analysisRuns -eq 0 -or ($row.kind -ceq 'write' -and $row.gate -ceq 'OK' -and
                $receipt.observed.modelIsLocked -is [bool] -and $receipt.observed.modelIsLocked))) 'log-analysis'
        if ($row.gate -ceq 'OK') {
            $locked=$receipt.observed.modelIsLocked
            Assert-Build (($row.kind -ceq 'write' -or ($row.kind -cin @('compare','diag') -and
                $receipt.class -ceq 'readOnly' -and $receipt.observed.calls.write -eq 0)) -and
                (-not $row.Contains('modelWrites') -or $row.modelWrites -eq (Get-BuildModelWrites $receipt)) -and
                (-not $row.Contains('unlocked') -or $row.unlocked -ceq ($locked -is [bool] -and -not $locked))) 'log-evidence-row'
            if ($row.kind -ceq 'compare') {
                $counts=Get-BuildComparisonCounts $receipt $row.name
                Assert-Build ($counts.examined -eq $row.examined -and $counts.different -eq $row.different) 'log-evidence-row'
            }
        }
    }
}
# Validate the closed v2 shape as well as the success facts. PowerShell equality coerces
# operands, so shape checks must precede any reliance on an otherwise unchecked field.
function Assert-BuildShape($Value, $Spec) {
    if ($Spec -is [string]) {
        $valid = switch ($Spec) {
            'text' { $Value -is [string] }
            'bool' { $Value -is [bool] }
            'int' { Test-BuildInteger $Value }
            'int32' { Test-BuildInt32 $Value }
            'nullableInt' { $null -eq $Value -or (Test-BuildInteger $Value) }
            'nullableText' { $null -eq $Value -or $Value -is [string] }
            'nullableBool' { $null -eq $Value -or $Value -is [bool] }
        }
        Assert-Build $valid 'receipt-shape'
        return
    }
    if ($Spec -is [array]) {
        Assert-Build ($Value -is [array]) 'receipt-shape'
        foreach ($entry in $Value) { Assert-BuildShape $entry $Spec[0] }
        return
    }
    Assert-Build ($Value -is [System.Collections.IDictionary] -and $Value.Keys.Count -eq $Spec.Keys.Count) 'receipt-shape'
    foreach ($key in $Spec.Keys) {
        Assert-Build ($Value.Contains($key)) 'receipt-shape'
        Assert-BuildShape $Value[$key] $Spec[$key]
    }
}
function Assert-BuildReceiptShape($Result, $Session, [bool]$IsRefusal = $false) {
    $units=@{force='text';length='text';temperature='text'}
    $spec=@{
        schema='text';runId='text';hostBuildId='text';scriptDigest='text';class='text';uncertainReason='nullableText'
        attached='bool';diagnostics=@(@{line='int';column='int';severity='text';id='text';message='text'})
        denied=@(@{symbol='text';family='text';line='int';column='int'});stdout='text';stdoutTruncated='bool'
        thrown='nullableText'; timedOut='bool'
        observed=@{
            modelFileBefore='text';modelFileAfter='text';unitsBefore=$units;unitsSet=$units;unitsRestored=$units
            dialog='nullableText';modelIsLocked='nullableBool';unitStatuses=@{get='int';set='int';restore='int'}
            calls=@{entered='int';completed='int';threw='int';incomplete='int';refused='int';read='int';write='int';nonZeroStatus='int'}
            tableGuard='nullableText';trace=@{receipts='int';complete='bool';truncated='bool'}
            returnCodes=@(@{member='text';code='int32';count='int';firstLine='int'})
            tableEdits=@(@{key='text';fieldCount='int';applied='bool';readBackObserved='bool'})
            familiesWritten=@(@{family='text';successful='int';failed='int';uncertain='int'})
        }
        claimed=@{claims=@(@{what='text';value='text'});expect=@{matched='int';mismatched=@(@{what='text';value='text'})}}
        timing=@{compileMs='int';attachMs='int';runMs='int';totalMs='int'}
        limits=@{wallClockSec='int';outputChars='int';maxDiagnostics='int';memoryMb='int';maxReceipts='int'}
    }
    if ($Result.Contains('lastLogLine')) { $spec.lastLogLine='text' }
    if ($Result.Contains('inputsSha256')) { $spec.inputsSha256='text' }
    if ($Result['observed'] -is [System.Collections.IDictionary] -and $Result.observed.Contains('nonZeroStatuses')) {
        $spec.observed.nonZeroStatuses=@(@{member='text';key='nullableText';code='int32'})
    }
    if ($Result['limits'] -is [System.Collections.IDictionary] -and $Result.limits.Contains('maxAnalysisRuns')) {
        $spec.limits.maxAnalysisRuns='int'
    }
    if ($IsRefusal) {
        if ($Result.Contains('comFailure')) { $spec.comFailure=@{type='text';hResult='int32';message='text'} }
        if ($Result.observed.Contains('guardRefusal')) { $spec.observed.guardRefusal=@{member='text';reason='text';field='nullableText';row='nullableText';line='int';sequence='int'} }
        if ($null -ne $Result.observed['tableGuard']) {
            $spec.observed.tableGuard=@{key='text';reason='text';field='nullableText';line='int';sequence='int'}
        }
        if ($null -ne $Result['thrown']) {
            $spec.thrown=@{type='text';message='text';line='nullableInt'}
        }
    }
    Assert-BuildShape $Result $spec
    Assert-Build ($Result.attached -and -not $Result.timedOut -and -not $Result.stdoutTruncated -and $null -eq $Result.observed.dialog -and $Result.hostBuildId -ceq $Session.hostBuildId) 'receipt-shape'
}
function Assert-BuildAnalysisLimit($Result, $Context) {
    if ($Context.Contains('maxAnalysisRuns')) {
        $limit=Get-BuildField $Result 'limits.maxAnalysisRuns'
        Assert-Build ((Test-BuildInteger $limit) -and $limit -eq $Context.maxAnalysisRuns) 'receipt-analysis-run-cap'
    }
}
function Assert-BuildGate($Result, $Session, $Context, [bool]$IsCompare, [switch]$AllowNonZeroStatus) {
    Assert-Build ($Context.fresh -is [bool] -and $Context.fresh) 'receipt-fresh'
    Assert-Build ((Get-BuildField $Result 'schema') -ceq $Session.schema) 'receipt-schema'
    Assert-Build ((Get-BuildField $Result 'runId') -ceq $Context.runId) 'receipt-runId'
    Assert-Build ((Get-BuildField $Result 'scriptDigest') -ceq $Context.digest) 'receipt-digest'
    Assert-BuildInputReceipt $Result $Session
    $class = Get-BuildField $Result 'class'
    Assert-Build ($class -cin @('readOnly','mutated')) 'outcome-class'
    Assert-Build (-not $IsCompare -or $class -ceq 'readOnly') 'compare-readOnly'
    Assert-Build ($null -eq (Get-BuildField $Result 'uncertainReason')) 'outcome-uncertainReason'
    Assert-Build ($null -eq (Get-BuildField $Result 'thrown')) 'outcome-thrown'
    $denied = Get-BuildField $Result 'denied'
    Assert-Build ($denied -is [array] -and $denied.Count -eq 0) 'outcome-denied'
    if (-not $AllowNonZeroStatus) { Assert-BuildZero $Result 'observed.calls.nonZeroStatus' 'calls-nonZeroStatus' }
    foreach ($name in @('threw','refused','incomplete')) { Assert-BuildZero $Result "observed.calls.$name" "calls-$name" }
    Assert-Build ((Get-BuildField $Result 'observed.trace.complete') -is [bool] -and $Result.observed.trace.complete) 'trace-complete'
    Assert-Build ((Get-BuildField $Result 'observed.trace.truncated') -is [bool] -and -not $Result.observed.trace.truncated) 'trace-truncated'
    Assert-Build ($null -eq (Get-BuildField $Result 'observed.tableGuard')) 'trace-tableGuard'
    $families = Get-BuildField $Result 'observed.familiesWritten'
    Assert-Build ($families -is [array]) 'family-shape'
    foreach ($family in $families) {
        Assert-BuildZero $family 'failed' 'write-failed'
        Assert-BuildZero $family 'uncertain' 'write-uncertain'
        Assert-Build ((Get-BuildField $family 'family') -cin $Session.families -and (Test-BuildInteger (Get-BuildField $family 'successful'))) 'family-shape'
    }
    $edits = Get-BuildField $Result 'observed.tableEdits'
    Assert-Build ($edits -is [array]) 'table-shape'
    foreach ($edit in $edits) {
        Assert-Build ((Get-BuildField $edit 'applied') -is [bool] -and $edit.applied) 'table-applied'
        Assert-Build ((Get-BuildField $edit 'readBackObserved') -is [bool] -and $edit.readBackObserved) 'table-readBack'
    }
    foreach ($status in @('get','set','restore')) { Assert-BuildZero $Result "observed.unitStatuses.$status" "units-$status" }
    foreach ($unit in @('force','length','temperature')) {
        $before = Get-BuildField $Result "observed.unitsBefore.$unit"
        $after = Get-BuildField $Result "observed.unitsRestored.$unit"
        Assert-Build ($before -is [string] -and $before.Length -gt 0 -and $before -ceq $after) 'units-restored'
    }
    foreach ($path in @('modelFileBefore','modelFileAfter')) { Assert-Build (Test-BuildModelPath (Get-BuildField $Result "observed.$path") $Session.modelPath) "model-$path" }
    Assert-BuildReceiptShape $Result $Session
    Assert-BuildAnalysisLimit $Result $Context
    Assert-BuildPins $Session
}
function Test-BuildNoChangeReadStatus($Result, $Session, $Context, $Check, $ModelHashBefore) {
    try {
        $nonZero = Get-BuildField $Result 'observed.calls.nonZeroStatus'
        if (-not (Test-BuildInteger $nonZero) -or $nonZero -eq 0) { return $false }
        Assert-BuildZero $Result 'observed.calls.write' 'read-status-write'
        Assert-BuildGate $Result $Session $Context $false -AllowNonZeroStatus
        $observed=$Result.observed; $calls=$observed.calls
        Assert-Build ($Result.class -ceq 'readOnly' -and $observed.familiesWritten.Count -eq 0 -and
            $observed.tableEdits.Count -eq 0) 'read-status-read-only'
        Assert-Build ($Result.limits.maxReceipts -eq $Context.maxReceipts -and
            $observed.trace.receipts -eq $calls.entered -and $calls.completed -eq $calls.entered -and
            $calls.read -eq $calls.entered -and $calls.entered -le $Context.maxReceipts -and
            $nonZero -le $calls.read) 'read-status-trace'
        $members=[Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
        foreach ($member in $Check.members) {
            Assert-Build ($members.TryAdd($member.member, $member)) 'read-status-check-member'
        }
        foreach ($name in @('returnCodes','nonZeroStatuses')) {
            if (-not $observed.Contains($name)) { continue }
            $nonZeroRows=0
            foreach ($entry in $observed[$name]) {
                $member=$members[$entry.member]
                Assert-Build ($null -ne $member -and $member.access -ceq 'read' -and
                    $member.returns -ceq 'csiStatus' -and $member.callable) 'read-status-member'
                if ($entry.code -ne 0) { $nonZeroRows++ }
            }
            Assert-Build ($nonZeroRows -eq $nonZero) 'read-status-count'
        }
        Assert-BuildUnchangedModel $Session $observed $ModelHashBefore
        return $true
    } catch { return $false }
}
# A guard trip alone can mask a second host failure in uncertainReason. Require the host's
# independent attestation, then account for every entered write before releasing the session latch.
function Get-BuildNoChangeRefusal($Result, $Session, $Context, $Check, $ModelHashBefore, [bool]$ScriptThrew) {
    try {
        Assert-BuildReceiptShape $Result $Session $true
        Assert-BuildInputReceipt $Result $Session
        Assert-BuildAnalysisLimit $Result $Context
        Assert-Build ($Context.fresh -and $Result.schema -ceq $Session.schema -and $Result.runId -ceq $Context.runId -and
            $Result.scriptDigest -ceq $Context.digest -and $Result.denied.Count -eq 0) 'refusal-binding'
        if ($ScriptThrew) {
            Assert-Build ($Result.class -cin @('readOnly','mutated') -and $null -eq $Result.uncertainReason -and
                $null -ne $Result.thrown -and $null -eq $Result.observed.tableGuard -and
                -not $Result.observed.Contains('guardRefusal')) 'thrown-binding'
        } else {
            Assert-Build ($Result.class -ceq 'uncertain' -and $Result.uncertainReason -ceq 'hostFailure') 'refusal-binding'
            Assert-Build ($null -eq $Result.thrown -or $Result.thrown.type -ceq 'EtabExtension.ScriptHost.Api.EtabsCallRefusedException') 'refusal-thrown'
        }
        Assert-Build ($Result.limits.maxReceipts -eq $Context.maxReceipts) 'refusal-receipt-cap'
        $observed=$Result.observed
        $guard=$observed['guardRefusal']
        $calls=$observed.calls
        $refusedCount=if ($ScriptThrew) { 0 } else { 1 }
        Assert-Build ($observed.trace.complete -and -not $observed.trace.truncated -and
            $observed.trace.receipts -eq $calls.entered -and $calls.completed -eq $calls.entered -and
            $calls.entered -le $Context.maxReceipts -and
            $calls.read -eq ($calls.entered - $calls.write) -and $calls.refused -eq $refusedCount) 'refusal-trace'
        foreach ($name in @('nonZeroStatus','threw','incomplete')) { Assert-BuildZero $calls $name "refusal-calls-$name" }
        $detail=@{reason='thrown';field=$null;row=$null;line=$null}
        if (-not $ScriptThrew) {
            Assert-Build ($guard.line -gt 0 -and $guard.sequence -gt 0 -and $guard.sequence -le ($calls.entered + 1) -and
                -not [string]::IsNullOrWhiteSpace($guard.reason)) 'refusal-guard'
            $writeMembers=@($Check.members | Where-Object access -CEQ 'write')
            $checkedMembers=if ($guard.reason -ceq 'designReadRequiresAnalysis') {
                @($Check.members | Where-Object { $_.access -ceq 'read' -and $_.family -ceq 'design' })
            } else { $writeMembers }
            Assert-Build ($guard.member -cin $checkedMembers.member) 'refusal-member'
            $detail=@{member=$guard.member;reason=$guard.reason;field=$guard.field;row=$guard.row;line=$guard.line;key=$null}
            if ($null -ne $observed.tableGuard) {
                $trip=$observed.tableGuard
                Assert-Build ($guard.member -ceq 'cDatabaseTables.SetTableForEditingArray' -and $guard.reason -ceq 'tableGuard' -and
                    $guard.sequence -eq ($calls.entered + 1) -and $guard.sequence -eq $trip.sequence -and $guard.line -eq $trip.line -and
                    -not [string]::IsNullOrWhiteSpace($trip.reason)) 'refusal-table-guard'
                $detail.reason=$trip.reason; $detail.field=$trip.field; $detail.key=$trip.key
                if ($trip.field -cmatch '^(.+?) \((.+)\)$') {
                    $detail.field=$Matches[1]; $detail.row=$Matches[2]
                }
            } else {
                $targeted=$guard.reason -cin @('namedTargetsRequired','guidReadOnly','analysisRunLimit','designReadRequiresAnalysis')
                Assert-Build (($targeted -and
                    $guard.sequence -eq ($calls.entered + 1)) -or
                    ($guard.member -ceq 'cDatabaseTables.ApplyEditedTables' -and $guard.reason -ceq 'applyWithoutCheckedStages')) 'refusal-member-guard'
            }
        }
        Assert-Build ($observed.tableEdits.Count -eq 0) 'refusal-table-edits'
        $familyWrites=0
        Assert-Build ($observed.familiesWritten.Count -le 1) 'refusal-write-family'
        foreach ($family in $observed.familiesWritten) {
            Assert-Build ($family.family -ceq 'application' -and $family.successful -gt 0 -and
                $family.failed -eq 0 -and $family.uncertain -eq 0) 'refusal-write-family'
            $familyWrites=$family.successful
        }
        $unitWrites=0
        $readStatuses=0
        $statusMembers=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($code in $observed.returnCodes) {
            $site=@($Check.members | Where-Object { $_.member -ceq $code.member -and $_.returns -ceq 'csiStatus' -and $_.callable })
            Assert-Build ($site.Count -eq 1 -and $code.code -eq 0 -and $code.count -gt 0 -and
                $code.firstLine -gt 0 -and $code.member -cne 'cDatabaseTables.ApplyEditedTables' -and
                $statusMembers.Add($code.member)) 'refusal-return-code'
            if ($code.member -ceq 'cSapModel.SetPresentUnits') {
                Assert-Build ($site[0].family -ceq 'application' -and $site[0].access -ceq 'write') 'refusal-unit-write'
                $unitWrites=$code.count
            } else {
                Assert-Build ($site[0].access -ceq 'read') 'refusal-model-write'
                Assert-Build ($code.count -le ($calls.read - $readStatuses)) 'refusal-read-count'
                $readStatuses+=$code.count
            }
        }
        # Data-returning reads have entry receipts but no CSI return-code line.
        if ($readStatuses -ne $calls.read) {
            $nonStatusReads=@($Check.members | Where-Object { $_.access -ceq 'read' -and $_.returns -cne 'csiStatus' -and $_.callable })
            Assert-Build ($nonStatusReads.Count -gt 0) 'refusal-read-count'
        }
        Assert-Build ($calls.write -eq $familyWrites -and $calls.write -eq $unitWrites) 'refusal-write-count'
        foreach ($status in @('get','set','restore')) { Assert-BuildZero $observed "unitStatuses.$status" "units-$status" }
        foreach ($unit in @('force','length','temperature')) {
            Assert-Build ($observed.unitsBefore[$unit].Length -gt 0 -and
                $observed.unitsBefore[$unit] -ceq $observed.unitsRestored[$unit]) 'units-restored'
        }
        foreach ($path in @('modelFileBefore','modelFileAfter')) {
            Assert-Build (Test-BuildModelPath $observed[$path] $Session.modelPath) "model-$path"
        }
        Assert-BuildUnchangedModel $Session $observed $ModelHashBefore
        Assert-BuildPins $Session
        return $detail
    } catch { return $null }
}
function Format-BuildRefusal($Refusal, [int]$Count) {
    $display=foreach ($key in @('reason','field','row')) {
        $value=$Refusal[$key]
        if ([string]::IsNullOrWhiteSpace($value)) { $value='unavailable' }
        $quoted=($value -replace '[\p{C}\p{Zl}\p{Zp}]',' ') | ConvertTo-Json -Compress
        "$key=$quoted"
    }
    "$($display -join ' ') line=$($Refusal.line) count=$Count"
}
function Get-BuildComparisonCounts($Result, [string]$Name) {
    $stdout = Get-BuildField $Result 'stdout'
    Assert-Build ($stdout -is [string]) 'compare-summary'
    $lines = @($stdout.TrimEnd().Split("`n") | Where-Object { $_ -cmatch '^COMPARE ' })
    $pattern = '^COMPARE ' + [regex]::Escape($Name) + ' examined=([0-9]+) different=([0-9]+)\r?$'
    Assert-Build ($lines.Count -eq 1 -and $lines[0] -cmatch $pattern -and $stdout.TrimEnd().EndsWith($lines[0].TrimEnd())) 'compare-summary'
    $examined = [long]$Matches[1]; $different = [long]$Matches[2]
    return @{examined=$examined;different=$different}
}
function Test-BuildCompletion($Session, [array]$Rows, [array]$Required) {
    Assert-Build (-not $Session.latched -and -not $Session.pending) 'session-latched'
    Assert-Build ($Session.testSession -is [bool] -and -not $Session.testSession) 'test-session'
    Assert-BuildPins $Session
    $lastWrite=0; $lastOtherWrite=0; $trailingUnlocks=0; $refusalCount=0
    $lastByFamily=@{}
    for ($i=0; $i -lt $Rows.Count; $i++) {
        $row=$Rows[$i]
        Assert-Build ($row.sequence -eq ($i+1) -and $row.kind -cin @('write','compare','diag')) 'log-sequence'
        if ($null -ne $Session['inputs'] -and $row.sequence -gt $Session.inputs.registeredAfterSequence -and
            ($row.gate -ceq 'OK' -or $row.gate -cin $script:NoChangeVerdicts)) {
            Assert-BuildInputReceipt $row $Session
            Assert-Build ($row.runId -cmatch '^[a-f0-9]{32}$') 'receipt-runId'
            $folder = Join-Path $script:HomePath "$($Session.id)/$($row.runId)"
            foreach ($name in @('check','run')) {
                $receiptPath = Join-Path $folder "$name.result.json"
                Assert-Build (Test-Path -LiteralPath $receiptPath -PathType Leaf) 'receipt-missing'
                $receipt = Read-BuildJson $receiptPath
                Assert-Build ($receipt.runId -ceq $row.runId) 'receipt-runId'
                Assert-BuildInputReceipt $receipt $Session
            }
        }
        if ($row.kind -ceq 'diag') { continue }
        if ($row.kind -ceq 'compare') { Assert-Build ($row.name -cin $Required.name) "unknown-comparison:$($row.name)" }
        else {
            if ($row.gate -cin $script:NoChangeVerdicts) {
                $refusalCount++
                Assert-Build ($refusalCount -le $script:RefusalLimit -and
                    (Test-BuildInteger $row['refusalCount']) -and $row.refusalCount -eq $refusalCount) 'log-refusal-count'
                continue
            }
            Assert-Build ($row.gate -ceq 'OK') 'failed-write'
            if ($row.Contains('modelWrites') -and $row.modelWrites -eq 0) { continue }
            $modelMembers=@()
            if ($row.Contains('writeMembers') -and $row.writeMembers -is [array]) {
                $modelMembers=@($row.writeMembers | Where-Object { $_ -cnotin $script:ViewRefreshMembers })
                if ($modelMembers.Count -eq 0) { continue }
            }
            $lastWrite=$row.sequence
            $families=$row['writeFamilies']
            if ($families -isnot [array] -or $families.Count -eq 0) { $families=@('model') }
            foreach ($family in $families) {
                Assert-Build ($family -cin $script:FixedFamilies) 'log-write-family'
                $lastByFamily[$family]=$row.sequence
            }
            # View refreshes do not affect the results exception for one final model unlock.
            $unlockOnly = $row.Contains('unlocked') -and $row.unlocked -is [bool] -and $row.unlocked -and $modelMembers.Count -eq 1 -and $modelMembers[0] -ceq 'cSapModel.SetModelIsLocked'
            if ($unlockOnly) { $trailingUnlocks++ }
            else { $lastOtherWrite=$row.sequence; $trailingUnlocks=0 }
        }
    }
    foreach ($item in $Required) {
        $attempts = @($Rows | Where-Object { $_.kind -ceq 'compare' -and $_.name -ceq $item.name })
        Assert-Build ($attempts.Count -gt 0) "missing-comparison:$($item.name)"
        $latest = $attempts[-1]
        Assert-Build ($latest.gate -ceq 'OK' -and (Test-BuildInteger $latest.examined) -and $latest.examined -gt 0 -and (Test-BuildInteger $latest.different) -and $latest.different -eq 0) "comparison-failed:$($item.name)"
        Assert-BuildInputReceipt $latest $Session
        $boundary = $lastWrite
        if ($item.results) {
            if ($trailingUnlocks -eq 1) { $boundary=$lastOtherWrite }
        } else {
            $boundary=[int]$lastByFamily['model']
            foreach ($family in @($item.families)+@('application','tables')) {
                $boundary=[Math]::Max($boundary,[int]$lastByFamily[$family])
            }
        }
        Assert-Build ($latest.sequence -gt $boundary) "comparison-stale:$($item.name)"
    }
    return 'COMPLETE'
}
function Format-BuildStatusField([string]$Value, [int]$Limit) {
    $value=$Value -replace '[|\p{C}\p{Zl}\p{Zp}]',' '
    if ($value.Length -gt $Limit) { return $value.Substring(0,$Limit-3)+'...' }
    return $value
}
function Format-BuildFailureDetails($Result) {
    $exception=$null; $scriptException=$null; $lastLog=$null
    $statusDetail=''
    if ($Result -is [System.Collections.IDictionary]) {
        if ($Result['observed'] -is [System.Collections.IDictionary]) {
            $observed=$Result.observed
            $receipts=$observed['nonZeroStatuses']
            $perCall=$receipts -is [array] -and $receipts.Count -gt 0
            if (-not $perCall) { $receipts=$observed['returnCodes'] }
            if ($receipts -is [array]) {
                $displayed=0
                $statuses=@(foreach ($receipt in $receipts) {
                    if ($receipt -isnot [System.Collections.IDictionary] -or $receipt['member'] -isnot [string] -or
                        -not (Test-BuildInt32 $receipt['code']) -or $receipt.code -eq 0) { continue }
                    $parts=@(Format-BuildStatusField $receipt.member 80)
                    if ($receipt['key'] -is [string] -and -not [string]::IsNullOrWhiteSpace($receipt.key)) {
                        $parts+=Format-BuildStatusField $receipt.key 96
                    }
                    $parts+=[string]$receipt.code
                    $parts -join ' | '
                    if (++$displayed -ge 8) { break }
                })
                if ($statuses.Count -gt 0) {
                    $statusDetail=' '+($statuses -join '; ')
                    if ($observed['calls'] -is [System.Collections.IDictionary] -and
                        (Test-BuildInteger $observed.calls['nonZeroStatus']) -and $observed.calls.nonZeroStatus -gt $statuses.Count) {
                        $statusDetail+=" (+$($observed.calls.nonZeroStatus-$statuses.Count) more calls)"
                    }
                }
            }
        }
        if ($Result['thrown'] -is [System.Collections.IDictionary]) {
            $type=[string]$Result.thrown['type']; $message=[string]$Result.thrown['message']
            if ($message.Length -gt 500) { $message=$message.Substring(0,500) }
            $exception=@{type=$type;message=$message}
        }
        if ($Result['comFailure'] -is [System.Collections.IDictionary]) {
            $type=[string]$Result.comFailure['type']; $message=[string]$Result.comFailure['message']
            if ($message.Length -gt 500) { $message=$message.Substring(0,500) }
            if ($null -ne $exception -and ($exception.type -cne $type -or $exception.message -cne $message)) {
                $scriptException=$exception
            }
            $exception=@{type=$type;message=$message}
            $hresult=$Result.comFailure['hResult']
            if (Test-BuildInt32 $hresult) { $exception.hResult='0x{0:X8}' -f [int]$hresult }
        }
        if ($Result['lastLogLine'] -is [string]) { $lastLog=$Result['lastLogLine'] }
        elseif ($Result['stdout'] -is [string] -and $Result.stdout.Length -gt 0) {
            $logText=$Result.stdout -replace '\r?\n$',''
            $lastLog=($logText -split '\r?\n')[-1]
        }
    }
    if ($null -eq $exception -and $null -eq $lastLog) { return $statusDetail }
    if ($statusDetail -and $null -ne $lastLog -and $lastLog.Length -gt 500) { $lastLog=$lastLog.Substring(0,497)+'...' }
    $exceptionJson=ConvertTo-Json -InputObject $exception -Compress -EscapeHandling EscapeNonAscii
    $lastLogJson=ConvertTo-Json -InputObject $lastLog -Compress -EscapeHandling EscapeNonAscii
    $scriptDetail=if ($null -ne $scriptException) {
        ' scriptException='+(ConvertTo-Json -InputObject $scriptException -Compress -EscapeHandling EscapeNonAscii)
    } else { '' }
    return "$statusDetail exception=$exceptionJson$scriptDetail lastLog=$lastLogJson"
}
function Get-BuildModelWriteMembers($Check) {
    $Check.members | Where-Object { $_.access -ceq 'write' -and $_.member -cnotin $script:ViewRefreshMembers } | ForEach-Object member
}
function Get-BuildAnalysisRuns($Receipt) {
    $count=0
    foreach ($entry in (Get-BuildField $Receipt 'observed.returnCodes')) {
        if ($entry.member -ceq 'cAnalyze.RunAnalysis') {
            Assert-Build ((Test-BuildInteger $entry.count) -and $entry.count -gt 0) 'log-analysis'
            $count+=$entry.count
        }
    }
    return $count
}
function Get-BuildModelWrites($Receipt) {
    $writes=$Receipt.observed.calls.write
    foreach ($entry in $Receipt.observed.returnCodes) {
        if ($entry.member -cin $script:ViewRefreshMembers) { $writes-=$entry.count }
    }
    Assert-Build ($writes -ge 0) 'write-count'
    return $writes
}
function Get-BuildLatestWrite($Rows) {
    $Rows | Where-Object {
        if ($_.kind -cne 'write' -or $_.gate -cne 'OK') { return $false }
        if ($_['analysisRuns'] -gt 0) { return $true }
        if ($_.Contains('modelWrites')) { return $_.modelWrites -gt 0 }
        return @($_.writeMembers | Where-Object { $_ -cnotin $script:ViewRefreshMembers }).Count -gt 0
    } | Select-Object -Last 1
}
function Assert-BuildRender($Session, $Binding, [string]$Digest, [long]$Sequence) {
    Assert-Build ($Binding.session -ceq $Session.id -and $Binding.digest -ceq $Digest -and
        $Binding.digest -cmatch '^[a-f0-9]{64}$' -and (Test-BuildInteger $Binding.sequence) -and
        $Binding.sequence -eq $Sequence -and $null -ne $Session['inputs'] -and
        $Binding.inputsSha256 -ceq $Session.inputs.sha256) 'render-identity-changed'
}
function Get-BuildCheckedRun($Session, $Row, [string]$Job, [bool]$IsCompare) {
    $run=$Row.runId
    Assert-Build ($run -cmatch '^[a-f0-9]{32}$') 'locked-write-run'
    $folder=Join-Path $script:HomePath "$($Session.id)/$run"
    $request=Read-BuildJson (Join-Path $folder 'run.request.json')
    $check=Read-BuildJson (Join-Path $folder 'check.result.json')
    $receiptPath=Join-Path $folder 'run.result.json'
    Assert-Build ($Row['receiptSha256'] -ceq (Get-BuildHash $receiptPath)) 'locked-write-receipt-hash'
    $receipt=Read-BuildJson $receiptPath
    $digest=Get-BuildDigest $request.code
    Assert-Build ($request.schema -ceq 'scripthost.request.v1' -and $request.runId -ceq $run -and
        (Test-BuildModelPath $request.expectedModelPath $Session.modelPath) -and
        $request.target.pid -eq $Session.target.pid -and $request.target.startTimeUtcTicks -eq $Session.target.startTimeUtcTicks -and
        $request.target.exePath -ceq $Session.target.exePath) 'locked-write-target'
    Assert-Build ($null -ne $Session['inputs'] -and $request.inputs.sha256 -ceq $Session.inputs.sha256 -and
        $request.inputs.path -ceq $Session.inputs.path) 'locked-write-inputs'
    Assert-BuildInputReceipt $Row $Session
    Assert-BuildInputReceipt $check $Session
    Assert-Build ($check.schema -ceq 'scripthost.check.v1' -and $check.runId -ceq $run -and
        $check.scriptDigest -ceq $digest -and $check.hostBuildId -ceq $Session.hostBuildId -and
        $check.passed -ceq $true -and $check.denied -is [array] -and $check.denied.Count -eq 0 -and
        $check.members -is [array]) 'locked-write-check'
    if ($Job) {
        $binding=Read-BuildJson (Join-Path $folder 'render.json')
        Assert-Build ($binding.job -ceq $Job -and $binding.runId -ceq $run) 'locked-write-job'
        Assert-BuildRender $Session $binding $digest ($Row.sequence-1)
    }
    Assert-BuildGate $receipt $Session @{fresh=$true;runId=$run;digest=$digest;maxAnalysisRuns=$request.limits.maxAnalysisRuns} $IsCompare
    Assert-Build ($receipt.observed.modelIsLocked -ceq $true) 'locked-write-lock'
    $calls=$receipt.observed.calls
    $successful=0
    foreach ($family in $receipt.observed.familiesWritten) { $successful+=$family.successful }
    Assert-Build ($calls.entered -eq ($calls.read+$calls.write) -and $calls.completed -eq $calls.entered -and
        $receipt.observed.trace.receipts -eq $calls.entered -and $successful -eq $calls.write) 'locked-write-call-counts'
    return @{request=$request;check=$check;receipt=$receipt}
}
function Get-BuildScaleRows([string]$Output, [string]$Prefix) {
    $factors=[Collections.Generic.List[object]]::new()
    $next=[Collections.Generic.Dictionary[string,int]]::new([StringComparer]::Ordinal)
    foreach ($line in ($Output -split '\r?\n')) {
        if (-not $line.StartsWith($Prefix,[StringComparison]::Ordinal)) { continue }
        $factor=ConvertFrom-Json -InputObject $line.Substring($Prefix.Length) -NoEnumerate
        Assert-Build ($factor -is [array] -and $factor.Count -eq 9 -and $factor[0] -is [string] -and
            -not [string]::IsNullOrWhiteSpace($factor[0]) -and (Test-BuildInt32 $factor[1]) -and
            ($null -eq $factor[4] -or $factor[4] -is [string])) 'scale-factor-row'
        foreach ($index in @(2,3,5,6,7,8)) { Assert-Build ($factor[$index] -is [string]) 'scale-factor-row' }
        foreach ($index in @(5,6,7)) {
            $number=0.0
            Assert-Build ([double]::TryParse($factor[$index],[Globalization.NumberStyles]::Float,
                [Globalization.CultureInfo]::InvariantCulture,[ref]$number) -and [double]::IsFinite($number)) 'scale-factor-number'
        }
        $case=$factor[0]
        $term=0
        [void]$next.TryGetValue($case,[ref]$term)
        Assert-Build ($factor[1] -eq $term) 'scale-factor-order'
        $next[$case]=$term+1
        $factors.Add($factor)
    }
    Assert-Build ($factors.Count -gt 0) 'scale-factor-missing'
    return ,($factors.ToArray())
}
function Get-BuildScaleDeclaration($Factors) {
    $tuples=foreach ($factor in $Factors) {
        $cells=foreach ($cell in $factor) {
            $literal=ConvertTo-Json -InputObject $cell -Compress
            $literal.Replace([string][char]0x85, '\u0085').
                Replace([string][char]0x2028, '\u2028').Replace([string][char]0x2029, '\u2029')
        }
        '('+($cells -join ', ')+')'
    }
    'var factors = new (string Case, int Term, string Load, string Function, string System, string Angle, string Current, string New, string Axis)[] { '+($tuples -join ', ')+' };'
}
function Get-BuildScalePlan($Session, $Rows, $Solve) {
    Assert-Build ($Solve.kind -ceq 'write' -and $Solve.gate -ceq 'OK' -and $Solve.analysisRuns -eq 1) 'scale-first-solve'
    $job=if ($Solve['catalogueJob'] -ceq 'analyze/scripts/run-cases.cs') { $Solve.catalogueJob } else { '' }
    $evidence=Get-BuildCheckedRun $Session $Solve $job $false
    $compiled=@(Get-BuildModelWriteMembers $evidence.check)
    $solves=@($evidence.receipt.observed.returnCodes | Where-Object member -CEQ 'cAnalyze.RunAnalysis')
    Assert-Build ($evidence.receipt.class -ceq 'mutated' -and $solves.Count -eq 1 -and $solves[0].count -eq 1 -and
        $compiled -ccontains 'cAnalyze.RunAnalysis' -and
        $(if ($job) { @($compiled | Where-Object { $_ -cnotin @('cAnalyze.RunAnalysis','cAnalyze.SetRunCaseFlag') }).Count -eq 0 }
          else { $compiled.Count -eq 1 -and (Get-BuildModelWrites $evidence.receipt) -eq 1 })) 'scale-first-solve'
    $comparison=$Rows | Where-Object { $_.kind -ceq 'compare' -and $_.name -ceq 'C-SCALE' } | Select-Object -Last 1
    Assert-Build ($null -ne $comparison -and $comparison.sequence -gt $Solve.sequence -and
        $comparison.gate -ceq 'FAILED compare-different' -and (Test-BuildInteger $comparison.examined) -and
        (Test-BuildInteger $comparison.different) -and $comparison.different -gt 0 -and
        $comparison.examined -ge $comparison.different) 'scale-comparison-stale'
    $evidence=Get-BuildCheckedRun $Session $comparison 'analyze/scripts/scale.compare.cs' $true
    Assert-Build (@(Get-BuildModelWriteMembers $evidence.check).Count -eq 0 -and
        $evidence.receipt.observed.calls.write -eq 0 -and $evidence.receipt.observed.familiesWritten.Count -eq 0) 'scale-comparison-write'
    $counts=Get-BuildComparisonCounts $evidence.receipt 'C-SCALE'
    Assert-Build ($counts.examined -eq $comparison.examined -and $counts.different -eq $comparison.different) 'scale-comparison-summary'
    return @{comparison=$comparison.runId;factors=(Get-BuildScaleRows $evidence.receipt.stdout 'SCALE-FACTOR ')}
}
function Assert-BuildScaleReadback($Receipt, $Factors) {
    $applied=Get-BuildScaleRows $Receipt.stdout 'APPLIED-SCALE '
    $wanted=ConvertTo-Json -InputObject $Factors -Depth 5 -Compress
    $got=ConvertTo-Json -InputObject $applied -Depth 5 -Compress
    $cases=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($factor in $Factors) { [void]$cases.Add($factor[0]) }
    $writes=$Receipt.observed.familiesWritten
    Assert-Build ($Receipt.class -ceq 'mutated' -and $Receipt.observed.modelIsLocked -ceq $true -and
        (Get-BuildModelWrites $Receipt) -eq $cases.Count -and
        $writes.Count -eq 1 -and $writes[0].family -ceq 'loadCase' -and $writes[0].successful -eq $cases.Count -and
        $wanted -ceq $got -and ($Receipt.stdout.TrimEnd() -split '\r?\n')[-1] -ceq "READBACK C-CASE examined=$($Factors.Count) different=0") 'scale-readback'
}
function Get-BuildLockedWrite($Session, $Rows, $Solves, $Check, $Binding, $Code) {
    $members=@(Get-BuildModelWriteMembers $Check)
    if ($members.Count -eq 0) { return @{phase='protected'} }
    $member=$members[0]
    try {
        Assert-Build ($Solves.Count -eq 1 -and $Solves[0].analysisRuns -eq 1 -and
            $null -eq $Session['finalSolveAttempt']) 'solve-limit'
        $solve=$Solves[0]
        $latest=Get-BuildLatestWrite $Rows
        $attempt=$Session['scaleAttempt']
        if ($null -eq $attempt) {
            Assert-Build ($members.Count -eq 1 -and $member -ceq 'cCaseResponseSpectrum.SetLoads' -and
                $null -ne $Binding -and $Binding.job -ceq 'analyze/scripts/apply-scale.cs') 'scale-binding-required'
            Assert-Build ($null -ne $latest -and $latest.sequence -eq $solve.sequence) 'scale-first-solve-stale'
            $plan=Get-BuildScalePlan $Session $Rows $solve
            $data=[regex]::Matches($Code,'(?m)^[ \t]*// BEGIN DATA[ \t]*\r?\n(?<data>[\s\S]*?)^[ \t]*// END DATA[ \t]*\r?$')
            Assert-Build ($data.Count -eq 1 -and $data[0].Groups['data'].Value.TrimEnd() -ceq
                (Get-BuildScaleDeclaration $plan.factors)) 'scale-render-factors'
            return @{phase='scale';solve=$solve.runId;comparison=$plan.comparison;factors=$plan.factors}
        }

        $member=($members | Where-Object { $_ -cne 'cAnalyze.RunAnalysis' } | Select-Object -First 1) ?? $member
        $catalogue=$null -ne $Binding -and $Binding.job -ceq 'analyze/scripts/run-cases.cs'
        Assert-Build ($members -ccontains 'cAnalyze.RunAnalysis' -and
            @($members | Where-Object { $_ -cne 'cAnalyze.RunAnalysis' -and
                (-not $catalogue -or $_ -cne 'cAnalyze.SetRunCaseFlag') }).Count -eq 0) 'final-solve-only'
        Assert-Build ($attempt.solve -ceq $solve.runId -and $null -ne $latest -and $latest.runId -ceq $attempt.runId) 'scale-consumed'
        $apply=Get-BuildCheckedRun $Session $latest 'analyze/scripts/apply-scale.cs' $false
        $scope=$apply.request.analysisAdmission
        Assert-Build ($scope.phase -ceq 'scale' -and $scope.digest -ceq $apply.check.scriptDigest -and
            $scope.inputsSha256 -ceq $Session.inputs.sha256) 'scale-apply-scope'
        $applyMembers=@(Get-BuildModelWriteMembers $apply.check)
        Assert-Build ($applyMembers.Count -eq 1 -and $applyMembers[0] -ceq 'cCaseResponseSpectrum.SetLoads') 'scale-apply-member'
        $earlier=@($Rows | Where-Object { $_.sequence -lt $latest.sequence })
        $plan=Get-BuildScalePlan $Session $earlier $solve
        Assert-Build ($plan.comparison -ceq $attempt.comparison) 'scale-comparison-changed'
        Assert-BuildScaleReadback $apply.receipt $plan.factors
        return @{phase='finalSolve'}
    } catch { throw "post-analysis-write member=$member reason=$($_.Exception.Message)" }
}

function Get-BuildFinalModelPath([IO.FileStream]$File) {
    if (-not ('EtabExtension.BuildRunner.FinalPath' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace EtabExtension.BuildRunner
{
    public static class FinalPath
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(
            SafeFileHandle handle, StringBuilder path, uint size, uint flags);

        public static string FromHandle(SafeFileHandle handle)
        {
            var path = new StringBuilder(512);
            while (true)
            {
                uint length = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, 0);
                if (length == 0)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                if (length < path.Capacity)
                    return path.ToString();
                path.Capacity = checked((int)length);
            }
        }
    }
}
'@
    }
    [EtabExtension.BuildRunner.FinalPath]::FromHandle($File.SafeFileHandle)
}

function Assert-BuildWriteIdentity($Session) {
    if ($env:ETABEXT_EXPECTED_WRITE_SESSION) {
        Assert-Build ($Session.id -ceq $env:ETABEXT_EXPECTED_WRITE_SESSION) 'write-session-changed'
    }
    if ($Session['mode'] -ceq 'existing-model' -or $env:ETABEXT_EXISTING_MODEL_ROLLBACK_SESSION) {
        Assert-Build ($Session['mode'] -ceq 'existing-model' -and
            $Session.id -ceq $env:ETABEXT_EXISTING_MODEL_ROLLBACK_SESSION) 'rollback-version-required'
        # A junction can change while session.json and the file bytes stay the
        # same. Resolve and hash the file opened by this check under the lock.
        try { $file=[IO.File]::OpenRead($Session.modelPath) }
        catch { throw 'rollback-model-file-unreadable' }
        try {
            try { $finalPath=Get-BuildFinalModelPath $file }
            catch { throw 'rollback-model-path-unreadable' }
            Assert-Build ([StringComparer]::Ordinal.Equals($finalPath, $env:ETABEXT_EXISTING_MODEL_ROLLBACK_PATH)) 'rollback-model-path-mismatch'
            $sha256=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($file)).ToLowerInvariant()
            Assert-Build ($sha256 -ceq $env:ETABEXT_EXISTING_MODEL_ROLLBACK_SHA256) 'rollback-model-hash-mismatch'
        } finally { $file.Dispose() }
    }
}

function Invoke-BuildRun($Session, [string]$Kind, [string]$Name, [string]$ScriptPath, $Binding = $null) {
    Assert-Build (-not $Session.latched -and -not $Session.pending) 'session-latched'
    $rows = @(Read-BuildLog $Session -VerifyEvidence:($Kind -cne 'check'))
    $solves=@($rows | Where-Object { $_.kind -ceq 'write' -and $_.gate -ceq 'OK' -and $_['analysisRuns'] -gt 0 })
    Assert-Build ($solves.Count -gt 0 -or ($null -eq $Session['scaleAttempt'] -and $null -eq $Session['finalSolveAttempt'])) 'log-analysis'
    # A diag run is a read-only compare without a name or counts: it never earns, refreshes or revokes anything.
    $diagRun = $Kind -ceq 'diag'
    $compareRun = $Kind -ceq 'compare' -or $diagRun
    $existingModel = $Session['mode'] -ceq 'existing-model'
    if ($Kind -ceq 'write') { Assert-BuildWriteIdentity $Session }
    $completed = -not $existingModel -and $null -ne $Session['completedAtSequence']
    if ($compareRun -and -not $diagRun) { Assert-Build ($Name -cin (Get-BuildRequired).name) "unknown-comparison:$Name" }
    if ($diagRun) { Assert-Build ([string]::IsNullOrEmpty($Name)) 'diag-name' }
    $runId='-'; $runEntered=$false
    $gate='FAILED host'; $counts=@{examined=$null;different=$null}; $members=@(); $unlocked=$false
    $refusal=$null; $refusalCount=0; $refusalText=$null
    $canReleaseRefusal=-not $compareRun -and -not $completed
    $noChangeVerdict=$null; $runReceipt=$null; $families=@(); $analysisRuns=0
    $modelHashBefore=@{checked=$false;hash=$null}
    $admission=$null; $modelWrites=0; $receiptSha256=$null
    try {
        Assert-BuildPins $Session
        $scriptFile=(Resolve-Path -LiteralPath $ScriptPath).Path
        $byteDigest=$null
        if ($null -eq $Binding) {
            $code=[IO.File]::ReadAllText($scriptFile)
        } else {
            $bytes=[IO.File]::ReadAllBytes($scriptFile)
            $byteDigest=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
            $code=[Text.UTF8Encoding]::new($false,$true).GetString($bytes)
        }
        $runId=[guid]::NewGuid().ToString('N'); $digest=Get-BuildDigest $code
        $folder=Join-Path $script:HomePath "$($Session.id)/$runId"
        [void][IO.Directory]::CreateDirectory($folder)
        $script:AnswerIds.run=$runId; $script:AnswerIds.digest=$digest
        $request=@{
            schema='scripthost.request.v1'; runId=$runId; etabsApiDll=(Join-Path ([IO.Path]::GetDirectoryName($Session.target.exePath)) 'ETABSv1.dll')
            units=$Session.units; writeFamilies=@()
            code=$code; limits=@{wallClockSec=$Session.clock;maxReceipts=200000}; resultPath=(Join-Path $folder 'check.result.json')
        }
        if ($null -ne $Session['inputs']) {
            $request.inputs=@{path=$Session.inputs.path;sha256=$Session.inputs.sha256}
        }
        if (-not $compareRun) {
            $request.writeFamilies=@($Session.families)
            if ($existingModel) {
                $request.analysisAdmission=@{phase='existingModel';digest=$digest;inputsSha256=$(if ($null -ne $Session['inputs']) { $Session.inputs.sha256 })}
                $admission=@{phase='existingModel'}
            }
        }
        $verbs=if ($Kind -ceq 'check') { @('check') } else { @('check','run') }
        foreach ($verb in $verbs) {
            if ($verb -ceq 'run') {
                # Compilation and its pins have passed; only now can a write be armed.
                if (-not $compareRun) {
                    try {
                        $modelHashBefore.hash=Get-BuildModelHash $Session.modelPath
                        $modelHashBefore.checked=$true
                    } catch { } # A failed fingerprint check only prevents the no-change verdict.
                }
                if ($null -eq $admission -and -not $compareRun) {
                    # Every write requires a host that understands admission, including the first solve.
                    $admission=@{phase=$(if ($completed) { 'protected' } else { 'beforeAnalysis' })}
                }
                $request.limits.maxAnalysisRuns=if ($compareRun -or $admission.phase -cin @('protected','scale')) { 0 } else { 1 }
                if ($null -ne $admission) {
                    $request.analysisAdmission=@{phase=$admission.phase;digest=$digest;inputsSha256=$(if ($null -ne $Session['inputs']) { $Session.inputs.sha256 })}
                    if ($admission.phase -ceq 'scale') {
                        $Session['scaleAttempt']=@{runId=$runId;solve=$admission.solve;comparison=$admission.comparison}
                    } elseif ($admission.phase -ceq 'finalSolve') {
                        $Session['finalSolveAttempt']=$runId
                    }
                }
                if ($null -ne $Binding) {
                    $Binding.runId=$runId
                    Save-BuildJson (Join-Path $folder 'render.json') $Binding
                }
                $runEntered=$true
                $Session.pending=$true
                if (-not $compareRun) { $Session.latched=$true }
                Save-BuildSession $Session
                $request.target=$Session.target; $request.expectedModelPath=$Session.modelPath; $request.resultPath=Join-Path $folder 'run.result.json'
            }
            $fresh = -not (Test-Path -LiteralPath $request.resultPath)
            Assert-Build $fresh 'receipt-fresh'
            $requestPath=Join-Path $folder "$verb.request.json"
            Save-BuildJson $requestPath $request
            $context=@{fresh=$fresh;runId=$runId;digest=$digest;maxReceipts=$request.limits.maxReceipts}
            if ($verb -ceq 'run') { $context.maxAnalysisRuns=$request.limits.maxAnalysisRuns }
            if ($Kind -ceq 'write' -and $verb -ceq 'run') { Assert-BuildWriteIdentity $Session }
            $exitCode=Invoke-BuildHost $Session.hostPath $verb $requestPath (Join-Path $folder $verb)
            Assert-Build ($exitCode -eq 0) "host-$verb-exit"
            Assert-Build (Test-Path -LiteralPath $request.resultPath -PathType Leaf) 'receipt-missing'
            $result=Read-BuildJson $request.resultPath
            if ($verb -ceq 'check') {
                Assert-Build ($result.schema -ceq 'scripthost.check.v1' -and $result.runId -ceq $runId -and $result.scriptDigest -ceq $digest -and $result.denied -is [array] -and $result.members -is [array]) 'check-receipt'
                if (-not $existingModel -and $Kind -cne 'check' -and -not $compareRun -and $solves.Count -gt 0) {
                    # A policy-denied unlock never appears in the admitted member list.
                    $unlock='cSapModel.SetModelIsLocked'
                    if (@($result.denied | ForEach-Object { $_.symbol }) -ccontains "ETABSv1.$unlock") {
                        throw "post-analysis-write member=$unlock reason=policy-denied"
                    }
                }
                Assert-Build ($result.passed -ceq $true -and $result.denied.Count -eq 0) 'check-receipt'
                $checkShape=@{
                    schema='text';runId='text';hostBuildId='text';scriptDigest='text';passed='bool'
                    diagnostics=@(@{line='int';column='int';severity='text';id='text';message='text'})
                    denied=@(@{symbol='text';family='text';line='int';column='int'})
                    members=@(@{member='text';family='text';access='text';returns='text';callable='bool'})
                    timing=@{compileMs='int';totalMs='int'}
                }
                if ($result.Contains('inputsSha256')) { $checkShape.inputsSha256='text' }
                Assert-BuildShape $result $checkShape
                Assert-BuildInputReceipt $result $Session
                Assert-Build ($result.hostBuildId -ceq $Session.hostBuildId) 'check-build'
                if ($completed) {
                    foreach ($member in $result.members) {
                        Assert-Build ($member.access -ceq 'read' -or ($member.access -ceq 'write' -and $member.member -cin $script:ViewRefreshMembers)) "complete-write-before-attach:$($member.member)"
                    }
                }
                if ($compareRun) { Assert-Build (@($result.members | Where-Object { $_.access -ceq 'write' }).Count -eq 0) 'compare-write-before-attach' }
                if ($null -ne $Binding) {
                    Assert-Build ($byteDigest -ceq $digest) 'render-identity-changed'
                    try { Assert-BuildRender $Session $Binding $digest $Session.sequence }
                    catch {
                        $write=@(Get-BuildModelWriteMembers $result)
                        if ($solves.Count -gt 0 -and $write.Count -gt 0) {
                            throw "post-analysis-write member=$($write[0]) reason=render-identity-changed"
                        }
                        throw
                    }
                }
                if (-not $existingModel -and $Kind -cne 'check' -and $solves.Count -gt 0) {
                    $admission=Get-BuildLockedWrite $Session $rows $solves $result $Binding $code
                }
                Assert-BuildPins $Session
            } else {
                $runReceipt=$result
                $receiptSha256=Get-BuildHash $request.resultPath
                $guard=if ($result['observed'] -is [System.Collections.IDictionary]) { $result.observed['guardRefusal'] }
                if ($guard -is [System.Collections.IDictionary] -and $guard['reason'] -ceq 'postAnalysisWrite') {
                    $refusedMember=$guard['member']
                    Assert-Build ($refusedMember -cin @(Get-BuildModelWriteMembers $check)) 'refusal-member'
                    throw "post-analysis-write member=$refusedMember reason=postAnalysisWrite"
                }
                if ($canReleaseRefusal -and $result -is [System.Collections.IDictionary] -and
                    $result['observed'] -is [System.Collections.IDictionary] -and ($result.observed.Contains('guardRefusal') -or $null -ne $result['thrown'])) {
                    $scriptThrew=-not $result.observed.Contains('guardRefusal')
                    $refusal=Get-BuildNoChangeRefusal $result $Session $context $check $modelHashBefore $scriptThrew
                    if ($null -ne $refusal) {
                        $noChangeVerdict=if ($scriptThrew) { $script:ThrownVerdict } else { $script:RefusalVerdict }
                    }
                }
                if ($null -eq $noChangeVerdict -and -not $compareRun -and
                    (Test-BuildNoChangeReadStatus $result $Session $context $check $modelHashBefore)) {
                    $noChangeVerdict=$script:ReadStatusVerdict
                    $refusal=@{reason='read-status'}
                }
                if ($null -ne $noChangeVerdict) {
                    $refusalCount=1+@($rows | Where-Object { $_.gate -cin $script:NoChangeVerdicts }).Count
                    $refusalText=if ($noChangeVerdict -ceq $script:RefusalVerdict) {
                        Format-BuildRefusal $refusal $refusalCount
                    } else { "count=$refusalCount" }
                    break
                }
                Assert-BuildGate $result $Session $context $compareRun
                $modelWrites=Get-BuildModelWrites $result
                if ($null -ne $admission -and $admission.phase -ceq 'scale') {
                    Assert-BuildScaleReadback $result $admission.factors
                }
                # CSI status lines identify dispatches. Keep possible data writes only when
                # the receipt reports entered writes not identified by status lines.
                $writeNames=@($check.members | Where-Object { $_.access -ceq 'write' } | ForEach-Object member)
                $members=@($result.observed.returnCodes | Where-Object { $_.member -cin $writeNames } | ForEach-Object member)
                $statusWrites=0
                foreach ($entry in $result.observed.returnCodes) {
                    if ($entry.member -cin $writeNames) { $statusWrites+=$entry.count }
                }
                $dataWrites=@()
                if ($result.observed.calls.write -gt $statusWrites) {
                    $dataWrites=@($check.members | Where-Object { $_.access -ceq 'write' -and $_.returns -cne 'csiStatus' } | ForEach-Object member)
                }
                $members=@(@($members)+@($dataWrites) | Sort-Object -Unique)
                $families=@($result.observed.familiesWritten | Where-Object { $_.successful -gt 0 } | ForEach-Object family)
                if ($result.observed.tableEdits.Count -gt 0) {
                    $policy=Read-BuildJson (Join-Path $script:PolicyRoot 'table-policy.v23.json')
                    $byKey=@{}
                    foreach ($table in $policy.tables) { $byKey[$table.tableKey]=$table.family }
                    $families=@($families | Where-Object { $_ -cne 'tables' })
                    $families+=@($result.observed.tableEdits | ForEach-Object { $byKey[$_.key] ?? 'model' })
                }
                $analysisRuns=Get-BuildAnalysisRuns $result
                Assert-Build ($analysisRuns -le $request.limits.maxAnalysisRuns) 'analysis-run-limit'
                if ($null -ne $admission -and $admission.phase -ceq 'finalSolve') {
                    Assert-Build ($analysisRuns -eq 1 -and $modelWrites -eq 1) 'final-solve-receipt'
                }
                Assert-Build ($analysisRuns -eq 0 -or $result.observed.modelIsLocked -ceq $true) 'analysis-model-lock'
                if ($members -ccontains 'cSapModel.SetModelIsLocked') { $families=@('model') }
                $unlocked=($result.observed.modelIsLocked -is [bool] -and -not $result.observed.modelIsLocked)
                if ($compareRun -and -not $diagRun) {
                    $counts=Get-BuildComparisonCounts $result $Name
                    Assert-Build ($counts.examined -gt 0) 'compare-examined'
                    Assert-Build ($counts.different -eq 0) 'compare-different'
                }
            }
            if ($verb -ceq 'check') { $check=$result }
        }
        $gate=if ($null -ne $refusalText) {
            if ($refusalCount -le $script:RefusalLimit) {
                $noChangeVerdict
            }
            else { "FAILED refusal-limit $refusalText" }
        } elseif ($Kind -ceq 'check') { 'CHECKED' } else { 'OK' }
    } catch { $gate="FAILED $($_.Exception.Message)" }
    # Before completion, a refused comparison is still recorded as the latest attempt.
    if ($Kind -ceq 'check' -or (-not $runEntered -and ($completed -or -not $compareRun -or $diagRun))) { return $gate }
    $Session.sequence++
    $row=@{runId=$runId;sequence=$Session.sequence;kind=$Kind;name=$Name;gate=$gate;examined=$counts.examined;different=$counts.different;writeMembers=@($members);writeFamilies=@($families | Sort-Object -CaseSensitive -Unique);analysisRuns=$analysisRuns;modelWrites=$modelWrites;unlocked=$unlocked}
    if ($null -ne $Binding) { $row.catalogueJob=$Binding.job }
    if ($null -ne $receiptSha256) { $row.receiptSha256=$receiptSha256 }
    if ($runReceipt -is [System.Collections.IDictionary] -and $runReceipt.Contains('inputsSha256')) { $row.inputsSha256=$runReceipt.inputsSha256 }
    if ($null -ne $refusalText) {
        $row.refusal=$refusal
        $row.refusalCount=$refusalCount
    }
    $journal=Join-Path $script:HomePath "$($Session.id)/runs.jsonl"
    [IO.File]::AppendAllText($journal, ($row | ConvertTo-Json -Compress -Depth 10)+[Environment]::NewLine)
    if ($Session.Contains('journalSha256')) { $Session.journalSha256=Get-BuildHash $journal }
    if ($gate -cin $script:NoChangeVerdicts -and $Session['finalSolveAttempt'] -ceq $runId -and
        $runReceipt.observed.calls.write -eq 0) {
        [void]$Session.Remove('finalSolveAttempt')
    }
    $Session.pending=$false
    if ($compareRun -and -not $diagRun -and $gate -cne 'OK') { $Session['completedAtSequence']=$null }
    if (-not $compareRun -and ($gate -ceq 'OK' -or $gate -cin $script:NoChangeVerdicts)) { $Session.latched=$false }
    Save-BuildSession $Session
    if ($gate -ceq $script:ReadStatusVerdict) { return "$gate$(Format-BuildFailureDetails $runReceipt) $refusalText" }
    if ($gate -cin $script:NoChangeVerdicts) { return "$gate $refusalText$(Format-BuildFailureDetails $runReceipt)" }
    if ($gate.StartsWith('FAILED')) { return "$gate$(Format-BuildFailureDetails $runReceipt)" }
    return $gate
}
function Invoke-BuildCommand([string]$Mode, [string]$Name='', [string]$ScriptPath='', [string]$Model='', [string]$HostPath='', [int]$TestClock=0, [string]$SessionMode='build') {
    $script:AnswerIds=@{session='-';run='-';digest='-';inputs=$null}
    try { $lock = Enter-BuildLock }
    catch {
        $lockError=$_
        # IDs are observational even when another command owns the writer lock.
        $session=$null
        try { $session=Get-BuildSession; $script:AnswerIds.session=$session.id } catch { }
        if ($lockError.Exception.Message -ceq 'one-writer' -and $Mode -cin @('Write','Compare') -and
            ($null -eq $session -or $null -eq $session['completedAtSequence'])) { Write-BuildLockRefusal }
        throw $lockError
    }
    try {
        $latchPath=Join-Path $script:HomePath 'lock-refused.latch'
        if ($Mode -ceq 'Start') {
            $session=Start-BuildSession $Model $HostPath $TestClock $SessionMode
            $script:AnswerIds.session=$session.id
            [IO.File]::Delete($latchPath)
            return 'STARTED'
        }
        $session=Get-BuildSession
        $script:AnswerIds.session=$session.id
        Assert-Build (-not (Test-Path -LiteralPath $latchPath)) 'lock-refused.latch'
        if ($Mode -ceq 'Inputs') {
            $verdict=Register-BuildInputs $session $ScriptPath
            $script:AnswerIds.inputs=Get-BuildInputResult $session
            return $verdict
        }
        if ($Mode -ceq 'Complete') {
            $completedAt=$session['completedAtSequence']
            try {
                $rows=@(Read-BuildLog $session -VerifyEvidence)
                $verdict=Test-BuildCompletion $session $rows @(Get-BuildRequired)
            }
            catch {
                if ($null -ne $completedAt) {
                    $session['completedAtSequence']=$null
                    Save-BuildSession $session
                }
                throw
            }
            if ($null -eq $completedAt) {
                $session['completedAtSequence']=$session.sequence
                Save-BuildSession $session
            }
            $script:AnswerIds.inputs=Get-BuildInputResult $session
            return $verdict
        }
        Invoke-BuildRun $session $Mode.ToLowerInvariant() $Name $ScriptPath
    } finally { $lock.Dispose() }
}
# One answer boundary for the CLI and offline tests, including early refusals.
function Invoke-BuildAnswer([string]$Mode, [string]$Name='', [string]$ScriptPath='', [string]$Model='', [string]$HostPath='', [int]$TestClock=0, [string]$SessionMode='build') {
    $script:AnswerIds=@{session='-';run='-';digest='-';inputs=$null}
    try {
        Assert-Build ($Mode -cne 'Library') 'arguments'
        $answer=Invoke-BuildCommand $Mode $Name $ScriptPath $Model $HostPath $TestClock $SessionMode
    } catch { $answer="FAILED $($_.Exception.Message)" }
    if (($answer.StartsWith('FAILED') -or @($script:NoChangeVerdicts | Where-Object { $answer.StartsWith($_+' ') }).Count -gt 0) -and
        -not $answer.Contains(' lastLog=')) { $answer+=' exception=null lastLog=null' }
    Write-Output $answer
    Write-Output "IDS session=$($script:AnswerIds.session) run=$($script:AnswerIds.run) digest=$($script:AnswerIds.digest)"
    if ($null -ne $script:AnswerIds.inputs) { Write-Output ("INPUTS " + ($script:AnswerIds.inputs | ConvertTo-Json -Compress)) }
}
# Keep binding inside the answer boundary so malformed CLI arguments also get IDs.
function Invoke-BuildCli {
    [CmdletBinding(DefaultParameterSetName='Library', PositionalBinding=$false)]
    param(
        [Parameter(Mandatory,ParameterSetName='Start')][switch]$Start,
        [Parameter(Mandatory,ParameterSetName='Start')][string]$ModelPath,
        [Parameter(Mandatory,ParameterSetName='Start')][string]$ScriptHostPath,
        [Parameter(ParameterSetName='Start')][ValidateRange(1,599)][int]$TestClockSec,
        [Parameter(ParameterSetName='Start')][ValidateSet('build','existing-model')][string]$SessionMode='build',
        [Parameter(Mandatory,ParameterSetName='Check')][switch]$Check,
        [Parameter(Mandatory,ParameterSetName='Inputs')][string]$Inputs,
        [Parameter(Mandatory,ParameterSetName='Write')][switch]$Write,
        [Parameter(Mandatory,ParameterSetName='Write')][string]$Label,
        [Parameter(Mandatory,ParameterSetName='Compare')][string]$Compare,
        [Parameter(Mandatory,ParameterSetName='Diag')][switch]$Diag,
        [Parameter(Mandatory,ParameterSetName='Write')]
        [Parameter(Mandatory,ParameterSetName='Compare')]
        [Parameter(Mandatory,ParameterSetName='Diag')]
        [Parameter(Mandatory,ParameterSetName='Check')][string]$Script,
        [Parameter(Mandatory,ParameterSetName='Complete')][switch]$Complete
    )
    $name=if ($Write) { $Label } elseif ($Diag) { '' } else { $Compare }
    $path=if ($PSCmdlet.ParameterSetName -ceq 'Inputs') { $Inputs } else { $Script }
    Invoke-BuildAnswer $PSCmdlet.ParameterSetName $name $path $ModelPath $ScriptHostPath $TestClockSec $SessionMode
}
function Invoke-BuildArguments([object[]]$RawArguments) {
    try {
        $parameters=@{}
        $command=Get-Command Invoke-BuildCli
        for ($i=0; $i -lt $RawArguments.Count; $i++) {
            Assert-Build ($RawArguments[$i] -is [string] -and $RawArguments[$i] -match '^-(?<name>[a-zA-Z]+)(?<colon>:?)$') 'arguments'
            $key=$Matches.name; $colon=$Matches.colon
            Assert-Build ($command.Parameters.ContainsKey($key) -and -not $parameters.ContainsKey($key)) 'arguments'
            if ($command.Parameters[$key].ParameterType -eq [Management.Automation.SwitchParameter] -and -not $colon) {
                $parameters[$key]=$true
            } else {
                $i++
                Assert-Build ($i -lt $RawArguments.Count) 'arguments'
                $parameters[$key]=$RawArguments[$i]
            }
        }
        $modes=@(@('Start','Check','Write','Compare','Diag','Complete','Inputs') | Where-Object { $parameters.ContainsKey($_) })
        Assert-Build ($modes.Count -eq 1) 'arguments'
        $set=@($command.ParameterSets | Where-Object Name -CEQ $modes[0])[0]
        foreach ($parameter in $set.Parameters) {
            if ($parameter.IsMandatory) {
                Assert-Build ($parameters.ContainsKey($parameter.Name) -and -not [string]::IsNullOrWhiteSpace([string]$parameters[$parameter.Name])) 'arguments'
            }
        }
        Invoke-BuildCli @parameters
    } catch {
        Write-Output 'FAILED arguments exception=null lastLog=null'
        Write-Output 'IDS session=- run=- digest=-'
    }
}
$script:AnswerIds=@{session='-';run='-';digest='-'}
if ($MyInvocation.InvocationName -ne '.') {
    $answer=@(Invoke-BuildArguments $args)
    Write-Output $answer
    if ($answer[0].StartsWith('FAILED') -or @($script:NoChangeVerdicts | Where-Object { $answer[0].StartsWith($_+' ') }).Count -gt 0) { exit 1 }
    exit 0
}
