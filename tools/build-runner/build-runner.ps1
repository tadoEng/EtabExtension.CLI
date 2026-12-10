#Requires -Version 7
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
$script:NoChangeVerdicts = @($script:RefusalVerdict,$script:ThrownVerdict)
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
    & $HostPath $Verb --request $RequestPath 1> "$OutputPrefix.stdout.txt" 2> "$OutputPrefix.stderr.txt"
    return $LASTEXITCODE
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
function Start-BuildSession([string]$Model, [string]$HostPath, [int]$TestClock = 0) {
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
        id=$id; target=@{pid=$target.pid;startTimeUtcTicks=$target.startTimeUtcTicks;exePath=$target.exePath}
        modelPath=[IO.Path]::GetFullPath($Model); hostPath=$hostFull; hostBuildId=$version.hostBuildId
        schema='scripthost.result.v2'; families=$script:FixedFamilies; pins=$pins
        supportsInputRecord=($version['supportsInputRecord'] -is [bool] -and $version.supportsInputRecord)
        supportsPracticeAnalysisRunId=($version['supportsPracticeAnalysisRunId'] -is [bool] -and $version.supportsPracticeAnalysisRunId)
        units=@{force='kip';length='ft';temperature='F'}; clock=$(if ($TestClock) { $TestClock } else { 600 })
        testSession=($TestClock -gt 0); latched=$false; pending=$false; sequence=0; completedAtSequence=$null
    }
    Save-BuildJson (Join-Path $folder 'session.json') $session
    [IO.File]::WriteAllText((Join-Path $folder 'runs.jsonl'),'')
    Save-BuildJson (Join-Path $script:HomePath 'current.json') @{id=$id}
    return $session
}
function Get-BuildSession {
    $pointer = Read-BuildJson (Join-Path $script:HomePath 'current.json')
    Assert-Build ($pointer.id -cmatch '^[a-f0-9]{32}$') 'session-id'
    $session=Read-BuildJson (Join-Path $script:HomePath "$($pointer.id)/session.json")
    $completedAt=$session['completedAtSequence']
    Assert-Build ($null -eq $completedAt -or ((Test-BuildInteger $completedAt) -and $completedAt -gt 0 -and $completedAt -le $session.sequence)) 'session-completion'
    return $session
}
function Save-BuildSession($Session) { Save-BuildJson (Join-Path $script:HomePath "$($Session.id)/session.json") $Session }
function Read-BuildLog($Session) {
    $lines = @(Get-Content -LiteralPath (Join-Path $script:HomePath "$($Session.id)/runs.jsonl") | Where-Object { $_.Length -gt 0 })
    $rows = @($lines | ForEach-Object { $_ | ConvertFrom-Json -AsHashtable })
    Assert-Build ($rows.Count -eq $Session.sequence) 'log-sequence'
    for ($i=0; $i -lt $rows.Count; $i++) { Assert-Build ($rows[$i].sequence -eq ($i+1)) 'log-sequence' }
    return $rows
}
function Get-BuildPracticeAnalysisRunId([array]$Rows) {
    for ($i=$Rows.Count-1; $i -ge 0; $i--) {
        $row=$Rows[$i]
        if ($row.kind -cne 'write' -or $row.gate -cin $script:NoChangeVerdicts) { continue }
        if ($row.gate -cne 'OK' -or $row['writeMembers'] -isnot [array]) { return }
        $modelMembers=@($row.writeMembers | Where-Object { $_ -cnotin $script:ViewRefreshMembers })
        if ($modelMembers.Count -eq 0) { continue }

        # Older receipts only prove order when the analysis call is the sole model write.
        $analysisIsLast=if ($row.Contains('analysisAfterLastWrite')) {
            $row.analysisAfterLastWrite -is [bool] -and $row.analysisAfterLastWrite
        } else { $modelMembers.Count -eq 1 }
        if ($analysisIsLast -and $modelMembers -ccontains 'cAnalyze.RunAnalysis' -and
            (Test-BuildInteger $row['analysisRuns']) -and $row.analysisRuns -gt 0 -and
            $row.runId -cmatch '^[a-f0-9]{32}$') { return $row.runId }
        return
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
            returnCodes=@(@{member='text';code='int';count='int';firstLine='int'})
            tableEdits=@(@{key='text';fieldCount='int';applied='bool';readBackObserved='bool'})
            familiesWritten=@(@{family='text';successful='int';failed='int';uncertain='int'})
        }
        claimed=@{claims=@(@{what='text';value='text'});expect=@{matched='int';mismatched=@(@{what='text';value='text'})}}
        timing=@{compileMs='int';attachMs='int';runMs='int';totalMs='int'}
        limits=@{wallClockSec='int';outputChars='int';maxDiagnostics='int';memoryMb='int';maxReceipts='int'}
    }
    if ($Result.Contains('lastLogLine')) { $spec.lastLogLine='text' }
    if ($Result.Contains('inputsSha256')) { $spec.inputsSha256='text' }
    if ($Result['observed'] -is [System.Collections.IDictionary] -and $Result.observed.Contains('analysisAfterLastWrite')) {
        $spec.observed.analysisAfterLastWrite='bool'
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
function Assert-BuildGate($Result, $Session, $Context, [bool]$ReadOnly) {
    Assert-Build ($Context.fresh -is [bool] -and $Context.fresh) 'receipt-fresh'
    Assert-Build ((Get-BuildField $Result 'schema') -ceq $Session.schema) 'receipt-schema'
    Assert-Build ((Get-BuildField $Result 'runId') -ceq $Context.runId) 'receipt-runId'
    Assert-Build ((Get-BuildField $Result 'scriptDigest') -ceq $Context.digest) 'receipt-digest'
    Assert-BuildInputReceipt $Result $Session
    $class = Get-BuildField $Result 'class'
    Assert-Build ($class -cin @('readOnly','mutated')) 'outcome-class'
    Assert-Build (-not $ReadOnly -or $class -ceq 'readOnly') 'compare-readOnly'
    Assert-Build ($null -eq (Get-BuildField $Result 'uncertainReason')) 'outcome-uncertainReason'
    Assert-Build ($null -eq (Get-BuildField $Result 'thrown')) 'outcome-thrown'
    $denied = Get-BuildField $Result 'denied'
    Assert-Build ($denied -is [array] -and $denied.Count -eq 0) 'outcome-denied'
    foreach ($name in @('nonZeroStatus','threw','refused','incomplete')) { Assert-BuildZero $Result "observed.calls.$name" "calls-$name" }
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
        Assert-Build ($null -ne $observed.modelIsLocked -and $ModelHashBefore.checked -and $null -ne $ModelHashBefore.hash -and
            $ModelHashBefore.hash -ceq (Get-BuildModelHash $Session.modelPath)) 'refusal-model-file'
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
        Assert-Build ($row.sequence -eq ($i+1) -and $row.kind -cin @('write','compare')) 'log-sequence'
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
        if ($row.kind -ceq 'compare') { Assert-Build ($row.name -cin $Required.name) "unknown-comparison:$($row.name)" }
        else {
            if ($row.gate -cin $script:NoChangeVerdicts) {
                $refusalCount++
                Assert-Build ($refusalCount -le $script:RefusalLimit -and
                    (Test-BuildInteger $row['refusalCount']) -and $row.refusalCount -eq $refusalCount) 'log-refusal-count'
                continue
            }
            Assert-Build ($row.gate -ceq 'OK') 'failed-write'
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
function Format-BuildFailureDetails($Result) {
    $exception=$null; $scriptException=$null; $lastLog=$null
    if ($Result -is [System.Collections.IDictionary]) {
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
    if ($null -eq $exception -and $null -eq $lastLog) { return '' }
    $exceptionJson=ConvertTo-Json -InputObject $exception -Compress -EscapeHandling EscapeNonAscii
    $lastLogJson=ConvertTo-Json -InputObject $lastLog -Compress -EscapeHandling EscapeNonAscii
    $scriptDetail=if ($null -ne $scriptException) {
        ' scriptException='+(ConvertTo-Json -InputObject $scriptException -Compress -EscapeHandling EscapeNonAscii)
    } else { '' }
    return " exception=$exceptionJson$scriptDetail lastLog=$lastLogJson"
}
function Format-BuildPracticeUnavailable([string]$Reason) {
    return "PRACTICE unavailable examined=0 flagged=0 $($Reason -replace '[\p{C}\p{Zl}\p{Zp}]+',' ')"
}
function Get-BuildPracticeUnits($Session, $Result) {
    if ($null -eq $Session['inputs']) {
        return 'PRACTICE template-units examined=0 flagged=0 unavailable: no pinned unit declarations'
    }
    $bytes=[IO.File]::ReadAllBytes($Session.inputs.path)
    $digest=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
    Assert-Build ($digest -ceq $Session.inputs.sha256) 'pin-inputs'
    $units=([Text.Encoding]::UTF8.GetString($bytes).TrimStart([char]0xFEFF) | ConvertFrom-Json -AsHashtable).units
    $before=$Result.observed.unitsBefore
    $examined=0
    $missing=[Collections.Generic.List[string]]::new()
    $differences=@(foreach ($dimension in @('force','length')) {
        foreach ($source in @('inputs','workbook','drawing')) {
            $declaration=if ($source -ceq 'inputs') { $units } else { $units[$source] }
            if ($declaration -isnot [System.Collections.IDictionary] -or $declaration[$dimension] -isnot [string] -or
                [string]::IsNullOrWhiteSpace($declaration[$dimension])) {
                $missing.Add("$source $dimension")
                continue
            }
            $examined++
            if ($before[$dimension] -ine $declaration[$dimension].Trim()) {
                "$dimension template=$($before[$dimension]) $source=$($declaration[$dimension])"
            }
        }
    })
    $reason=if ($differences.Count) { $differences -join ', ' } else { 'template and available pinned units agree' }
    if ($missing.Count) { $reason += '; unavailable: ' + ($missing -join ', ') }
    $reason=$reason -replace '[\p{C}\p{Zl}\p{Zp}]+',' '
    return "PRACTICE template-units examined=$examined flagged=$($differences.Count) $reason"
}
function Get-BuildPracticeLines($Result) {
    $seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $lines=@(foreach ($line in ($Result.stdout -split '\r?\n')) {
        if ($line -cnotmatch '^PRACTICE\b') { continue }
        Assert-Build ($line -cmatch '^PRACTICE (?<check>[A-Za-z][A-Za-z0-9_-]*) examined=(?<examined>0|[1-9][0-9]*) flagged=(?<flagged>0|[1-9][0-9]*) (?<reason>[^\p{Cc}\p{Zl}\p{Zp}]+)\z') 'practice-output'
        $check=$Matches.check; $examined=0L; $flagged=0L
        Assert-Build ([long]::TryParse($Matches.examined,[ref]$examined) -and [long]::TryParse($Matches.flagged,[ref]$flagged) -and
            $flagged -le $examined -and ($check -ine 'unavailable' -or $examined -eq 0) -and
            -not [string]::IsNullOrWhiteSpace($Matches.reason) -and $check -ine 'template-units' -and $seen.Add($check)) 'practice-output'
        $line
    })
    Assert-Build ($lines.Count -gt 0) 'practice-output'
    return $lines
}
function Assert-BuildPracticeMembers($Members) {
    $policy=Read-BuildJson (Join-Path $script:PolicyRoot 'member-policy.v23.json')
    $byMember=[Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    foreach ($row in $policy.rows) { $byMember.Add($row.member,$row) }
    foreach ($member in $Members) {
        $name=$member.member
        $row=$null
        # ScriptHost's read class also covers display/output setters. Admit queries,
        # property getters and result providers from the pinned model-data policy.
        Assert-Build ($byMember.TryGetValue($name,[ref]$row) -and $row.effect -ceq 'modelData' -and
            $row.access -ceq 'read' -and $name -cnotlike 'cDatabaseTables.GetTableForEditing*' -and
            ($row.returns -ceq 'data' -or $name -cmatch '\.(Get|Count|IsSpringCoupled$|Verify(Passed|Sections)$)' -or
                $name -cmatch '^c(AnalysisResults|DesignForces)\.')) "practice-effect-before-attach:$name"
    }
}
function Assert-BuildPracticeGate($Result, $Session, $Context) {
    # Uncertain receipts can have missing postflight fields. Preserve the host's reason.
    if ($Result -is [System.Collections.IDictionary]) {
        $reason=$Result['uncertainReason']
        if ($reason -is [string] -and $reason -cmatch '^[a-zA-Z]+\z') { throw "host-$reason" }
    }
    Assert-BuildGate $Result $Session $Context $true
    foreach ($unit in @('force','length','temperature')) {
        Assert-Build ($Result.observed.unitsSet[$unit] -ceq $Session.units[$unit]) 'practice-units-set'
    }
    Assert-BuildZero $Result 'observed.calls.write' 'practice-write'
    Assert-Build ($Result.observed.familiesWritten.Count -eq 0 -and $Result.observed.tableEdits.Count -eq 0) 'practice-write'
    Assert-Build (@($Result.observed.returnCodes | Where-Object { $_.member -ceq 'cAnalyze.RunAnalysis' }).Count -eq 0) 'analysis-run-limit'
}
function Invoke-BuildRun($Session, [string]$Kind, [string]$Name, [string]$ScriptPath) {
    Assert-Build (-not $Session.latched -and -not $Session.pending) 'session-latched'
    $practiceRun = $Kind -ceq 'practice'
    $rows = @(Read-BuildLog $Session)
    $compareRun = $Kind -ceq 'compare'
    $readOnlyRun = $compareRun -or $practiceRun
    $completed = $null -ne $Session['completedAtSequence']
    if ($compareRun) { Assert-Build ($Name -cin (Get-BuildRequired).name) "unknown-comparison:$Name" }
    $runId='-'; $runEntered=$false
    $gate='FAILED host'; $counts=@{examined=$null;different=$null}; $members=@(); $unlocked=$false
    $refusal=$null; $refusalCount=0; $refusalText=$null
    $canReleaseRefusal=-not $readOnlyRun -and -not $completed
    $scriptThrew=$false; $runReceipt=$null; $families=@(); $analysisRuns=0
    $modelHashBefore=@{checked=$false;hash=$null}
    try {
        Assert-BuildPins $Session
        $code = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $ScriptPath).Path)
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
        if ($practiceRun) {
            $request.limits.maxAnalysisRuns=0
            if ($Session['supportsPracticeAnalysisRunId'] -ceq $true) {
                $analysisRunId=Get-BuildPracticeAnalysisRunId $rows
                if ($null -ne $analysisRunId) { $request.practiceAnalysisRunId=$analysisRunId }
            }
        }
        if (-not $readOnlyRun) { $request.writeFamilies=@($Session.families) }
        $verbs=if ($Kind -ceq 'check') { @('check') } else { @('check','run') }
        foreach ($verb in $verbs) {
            if ($verb -ceq 'run') {
                # Compilation and its pins have passed; only now can a write be armed.
                if ($canReleaseRefusal) {
                    try {
                        $modelHashBefore.hash=Get-BuildModelHash $Session.modelPath
                        $modelHashBefore.checked=$true
                    } catch { } # A failed fingerprint check only prevents the no-change verdict.
                }
                if (-not $practiceRun) {
                    $alreadyRun=0
                    foreach ($row in $rows) { $alreadyRun += [int]$row['analysisRuns'] }
                    $request.limits.maxAnalysisRuns=[Math]::Max(0,$script:AnalysisRunLimit-$alreadyRun)
                    $runEntered=$true
                    $Session.pending=$true
                    if (-not $compareRun) { $Session.latched=$true }
                    Save-BuildSession $Session
                }
                $request.target=$Session.target; $request.expectedModelPath=$Session.modelPath; $request.resultPath=Join-Path $folder 'run.result.json'
            }
            $fresh = -not (Test-Path -LiteralPath $request.resultPath)
            Assert-Build $fresh 'receipt-fresh'
            $requestPath=Join-Path $folder "$verb.request.json"
            Save-BuildJson $requestPath $request
            $context=@{fresh=$fresh;runId=$runId;digest=$digest;maxReceipts=$request.limits.maxReceipts}
            if ($verb -ceq 'run') { $context.maxAnalysisRuns=$request.limits.maxAnalysisRuns }
            $exitCode=Invoke-BuildHost $Session.hostPath $verb $requestPath (Join-Path $folder $verb)
            Assert-Build ($exitCode -eq 0) "host-$verb-exit"
            Assert-Build (Test-Path -LiteralPath $request.resultPath -PathType Leaf) 'receipt-missing'
            $result=Read-BuildJson $request.resultPath
            if ($verb -ceq 'check') {
                Assert-Build ($result.schema -ceq 'scripthost.check.v1' -and $result.runId -ceq $runId -and $result.scriptDigest -ceq $digest -and $result.passed -ceq $true -and $result.denied -is [array] -and $result.denied.Count -eq 0 -and $result.members -is [array]) 'check-receipt'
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
                if ($completed -and -not $practiceRun) {
                    foreach ($member in $result.members) {
                        Assert-Build ($member.access -ceq 'read' -or ($member.access -ceq 'write' -and $member.member -cin $script:ViewRefreshMembers)) "complete-write-before-attach:$($member.member)"
                    }
                }
                if ($readOnlyRun) {
                    Assert-Build (@($result.members | Where-Object { $_.access -cne 'read' }).Count -eq 0) "$Kind-write-before-attach"
                }
                Assert-BuildPins $Session
                if ($practiceRun) { Assert-BuildPracticeMembers $result.members }
            } elseif ($practiceRun) {
                Assert-BuildPracticeGate $result $Session $context
                $lines=@(Get-BuildPracticeLines $result)
                $lines+=Get-BuildPracticeUnits $Session $result
                [IO.File]::WriteAllLines((Join-Path $folder 'practice.log'),[string[]]$lines)
                $script:AnswerIds.practice=$lines
                return 'OK'
            } else {
                $runReceipt=$result
                if ($canReleaseRefusal -and $result -is [System.Collections.IDictionary] -and
                    $result['observed'] -is [System.Collections.IDictionary] -and ($result.observed.Contains('guardRefusal') -or $null -ne $result['thrown'])) {
                    $scriptThrew=-not $result.observed.Contains('guardRefusal')
                    $refusal=Get-BuildNoChangeRefusal $result $Session $context $check $modelHashBefore $scriptThrew
                    if ($null -ne $refusal) {
                        $refusalCount=1+@($rows | Where-Object { $_.gate -cin $script:NoChangeVerdicts }).Count
                        $refusalText=if ($scriptThrew) { "count=$refusalCount" } else { Format-BuildRefusal $refusal $refusalCount }
                        break
                    }
                }
                Assert-BuildGate $result $Session $context $compareRun
                # Return-code entries include only executed CSI status members; the check list is
                # used conservatively for data-returning writes, which have no return-code entry.
                $writeNames=@($check.members | Where-Object { $_.access -ceq 'write' } | ForEach-Object member)
                $members=@($result.observed.returnCodes | Where-Object { $_.member -cin $writeNames } | ForEach-Object member)
                $dataWrites=@($check.members | Where-Object { $_.access -ceq 'write' -and $_.returns -cne 'csiStatus' } | ForEach-Object member)
                $members=@(@($members)+@($dataWrites) | Sort-Object -Unique)
                $families=@($result.observed.familiesWritten | Where-Object { $_.successful -gt 0 } | ForEach-Object family)
                if ($result.observed.tableEdits.Count -gt 0) {
                    $policy=Read-BuildJson (Join-Path $script:PolicyRoot 'table-policy.v23.json')
                    $byKey=@{}
                    foreach ($table in $policy.tables) { $byKey[$table.tableKey]=$table.family }
                    $families=@($families | Where-Object { $_ -cne 'tables' })
                    $families+=@($result.observed.tableEdits | ForEach-Object { $byKey[$_.key] ?? 'model' })
                }
                $analysisRuns=0
                foreach ($entry in $result.observed.returnCodes) {
                    if ($entry.member -ceq 'cAnalyze.RunAnalysis') { $analysisRuns += $entry.count }
                }
                Assert-Build ($analysisRuns -le $request.limits.maxAnalysisRuns) 'analysis-run-limit'
                Assert-Build ($analysisRuns -eq 0 -or $result.observed.modelIsLocked -ceq $true) 'analysis-model-lock'
                if ($members -ccontains 'cSapModel.SetModelIsLocked') { $families=@('model') }
                $unlocked=($result.observed.modelIsLocked -is [bool] -and -not $result.observed.modelIsLocked)
                if ($compareRun) {
                    $counts=Get-BuildComparisonCounts $result $Name
                    Assert-Build ($counts.examined -gt 0) 'compare-examined'
                    Assert-Build ($counts.different -eq 0) 'compare-different'
                }
            }
            if ($verb -ceq 'check') { $check=$result }
        }
        $gate=if ($null -ne $refusalText) {
            if ($refusalCount -le $script:RefusalLimit) {
                if ($scriptThrew) { $script:ThrownVerdict } else { $script:RefusalVerdict }
            }
            else { "FAILED refusal-limit $refusalText" }
        } elseif ($Kind -ceq 'check') { 'CHECKED' } else { 'OK' }
    } catch {
        if ($practiceRun) {
            $unavailable=Format-BuildPracticeUnavailable $_.Exception.Message
            if ($runId -cne '-') { [IO.File]::WriteAllLines((Join-Path $folder 'practice.log'),[string[]]@($unavailable)) }
            return $unavailable
        }
        $gate="FAILED $($_.Exception.Message)"
    }
    # Before completion, a refused comparison is still recorded as the latest attempt.
    if ($Kind -ceq 'check' -or (-not $runEntered -and ($completed -or -not $compareRun))) { return $gate }
    $Session.sequence++
    $row=@{runId=$runId;sequence=$Session.sequence;kind=$Kind;name=$Name;gate=$gate;examined=$counts.examined;different=$counts.different;writeMembers=@($members);writeFamilies=@($families | Sort-Object -CaseSensitive -Unique);analysisRuns=$analysisRuns;unlocked=$unlocked}
    if ($runReceipt -is [System.Collections.IDictionary] -and $runReceipt.Contains('inputsSha256')) { $row.inputsSha256=$runReceipt.inputsSha256 }
    if ($gate -ceq 'OK' -and $analysisRuns -gt 0 -and $runReceipt.observed.Contains('analysisAfterLastWrite')) {
        $row.analysisAfterLastWrite=$runReceipt.observed.analysisAfterLastWrite
    }
    if ($null -ne $refusalText) {
        $row.refusal=$refusal
        $row.refusalCount=$refusalCount
    }
    [IO.File]::AppendAllText((Join-Path $script:HomePath "$($Session.id)/runs.jsonl"), ($row | ConvertTo-Json -Compress -Depth 10)+[Environment]::NewLine)
    $Session.pending=$false
    if ($compareRun -and $gate -cne 'OK') { $Session['completedAtSequence']=$null }
    if (-not $compareRun -and ($gate -ceq 'OK' -or $gate -cin $script:NoChangeVerdicts)) { $Session.latched=$false }
    Save-BuildSession $Session
    if ($gate -cin $script:NoChangeVerdicts) { return "$gate $refusalText$(Format-BuildFailureDetails $runReceipt)" }
    if ($gate.StartsWith('FAILED')) { return "$gate$(Format-BuildFailureDetails $runReceipt)" }
    return $gate
}
function Invoke-BuildCommand([string]$Mode, [string]$Name='', [string]$ScriptPath='', [string]$Model='', [string]$HostPath='', [int]$TestClock=0) {
    $script:AnswerIds=@{session='-';run='-';digest='-';inputs=$null;practice=@()}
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
            $session=Start-BuildSession $Model $HostPath $TestClock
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
            $rows=@(Read-BuildLog $session)
            $completedAt=$session['completedAtSequence']
            try { $verdict=Test-BuildCompletion $session $rows @(Get-BuildRequired) }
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
function Invoke-BuildAnswer([string]$Mode, [string]$Name='', [string]$ScriptPath='', [string]$Model='', [string]$HostPath='', [int]$TestClock=0) {
    $script:AnswerIds=@{session='-';run='-';digest='-';inputs=$null;practice=@()}
    try {
        Assert-Build ($Mode -cne 'Library') 'arguments'
        $answer=Invoke-BuildCommand $Mode $Name $ScriptPath $Model $HostPath $TestClock
    } catch {
        $answer=if ($Mode -ceq 'Practice') { Format-BuildPracticeUnavailable $_.Exception.Message } else { "FAILED $($_.Exception.Message)" }
    }
    if (($answer.StartsWith('FAILED') -or $answer.StartsWith($script:ThrownVerdict) -or $answer.StartsWith($script:RefusalVerdict)) -and
        -not $answer.Contains(' lastLog=')) { $answer+=' exception=null lastLog=null' }
    Write-Output $answer
    Write-Output "IDS session=$($script:AnswerIds.session) run=$($script:AnswerIds.run) digest=$($script:AnswerIds.digest)"
    if ($null -ne $script:AnswerIds.inputs) { Write-Output ("INPUTS " + ($script:AnswerIds.inputs | ConvertTo-Json -Compress)) }
    if ($script:AnswerIds.practice.Count -gt 0) { Write-Output $script:AnswerIds.practice }
}
# Keep binding inside the answer boundary so malformed CLI arguments also get IDs.
function Invoke-BuildCli {
    [CmdletBinding(DefaultParameterSetName='Library', PositionalBinding=$false)]
    param(
        [Parameter(Mandatory,ParameterSetName='Start')][switch]$Start,
        [Parameter(Mandatory,ParameterSetName='Start')][string]$ModelPath,
        [Parameter(Mandatory,ParameterSetName='Start')][string]$ScriptHostPath,
        [Parameter(ParameterSetName='Start')][ValidateRange(1,599)][int]$TestClockSec,
        [Parameter(Mandatory,ParameterSetName='Check')][switch]$Check,
        [Parameter(Mandatory,ParameterSetName='Inputs')][string]$Inputs,
        [Parameter(Mandatory,ParameterSetName='Write')][switch]$Write,
        [Parameter(Mandatory,ParameterSetName='Write')][string]$Label,
        [Parameter(Mandatory,ParameterSetName='Compare')][string]$Compare,
        [Parameter(Mandatory,ParameterSetName='Practice')][switch]$Practice,
        [Parameter(Mandatory,ParameterSetName='Write')]
        [Parameter(Mandatory,ParameterSetName='Compare')]
        [Parameter(Mandatory,ParameterSetName='Practice')]
        [Parameter(Mandatory,ParameterSetName='Check')][string]$Script,
        [Parameter(Mandatory,ParameterSetName='Complete')][switch]$Complete
    )
    $name=if ($Write) { $Label } else { $Compare }
    $path=if ($PSCmdlet.ParameterSetName -ceq 'Inputs') { $Inputs } else { $Script }
    Invoke-BuildAnswer $PSCmdlet.ParameterSetName $name $path $ModelPath $ScriptHostPath $TestClockSec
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
        $modes=@(@('Start','Check','Write','Compare','Complete','Inputs','Practice') | Where-Object { $parameters.ContainsKey($_) })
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
    if ($answer[0].StartsWith('FAILED') -or $answer[0].StartsWith($script:RefusalVerdict+' ') -or $answer[0].StartsWith($script:ThrownVerdict+' ')) { exit 1 }
    exit 0
}
