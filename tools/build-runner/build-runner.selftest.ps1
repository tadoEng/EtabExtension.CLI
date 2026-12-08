#Requires -Version 7
$ErrorActionPreference='Stop'
. "$PSScriptRoot/film-runner.ps1"
$script:TestRoot=Join-Path ([IO.Path]::GetTempPath()) ('film-runner-test-'+[guid]::NewGuid().ToString('N'))
$script:HomePath=Join-Path $script:TestRoot 'sessions'
$script:PolicyRoot=Join-Path $script:TestRoot 'policy'
$script:ComparisonPath=Join-Path $script:TestRoot 'required-comparisons.v1.json'
$script:FakeHost=Join-Path $script:TestRoot 'ScriptHost.exe'
$script:FakeModel=Join-Path $script:TestRoot 'model.edb'
$script:ProcessCount=1; $script:BuildProcess=$false; $script:RunCalls=0; $script:CheckCalls=0
$script:FreeMemoryGb=4; $script:HostProcess=$false
$script:FakeMode='good'; $script:SeenFamilies=@()
function Check($Condition,[string]$Message) { if (-not $Condition) { throw "selftest: $Message" } }
function Copy-Value($Value) { $Value | ConvertTo-Json -Depth 40 | ConvertFrom-Json -AsHashtable }
function Expect-Failure([scriptblock]$Action,[string]$Predicate) {
    $caught=$null
    try { $null=& $Action } catch { $caught=$_.Exception.Message }
    Check ($caught -ceq $Predicate) "expected $Predicate, got $caught"
}
function Get-FilmProcesses {
    for ($i=0; $i -lt $script:ProcessCount; $i++) { @{name='ETABS';pid=100+$i;startTimeUtcTicks=123456;exePath=(Join-Path $script:TestRoot 'ETABS.exe');freeMemoryGb=$script:FreeMemoryGb} }
    if ($script:BuildProcess) { @{name='cargo';pid=200} }
    if ($script:HostProcess) { @{name='ScriptHost';pid=201} }
}
function Invoke-FilmHost([string]$HostPath,[string]$Verb,[string]$RequestPath,[string]$OutputPrefix) {
    if ($Verb -ceq 'version') {
        $pins=Get-FilmPins $HostPath
        return @{hostBuildId='fixture-build';contract='scripthost.v2';memberPolicySha256=$pins.memberPolicy;tablePolicySha256=$pins.tablePolicy}
    }
    $req=Read-FilmJson $RequestPath
    $script:SeenFamilies=@($req.writeFamilies)
    if ($Verb -ceq 'check') {
        $script:CheckCalls++
        $writing=$req.code.Contains('SetModelIsLocked')
        $members=@()
        if ($writing) { $members=@(@{member='cSapModel.SetModelIsLocked';family='analysis';access='write';returns='csiStatus';callable=$true}) }
        $denied=@(); $passed=$true
        if ($writing -and $req.writeFamilies.Count -eq 0 -and $script:FakeMode -cne 'passed-write-check') { $denied=@(@{symbol='cSapModel.SetModelIsLocked'});$passed=$false }
        if ($script:FakeMode -ceq 'malformed-check') { $passed='True' }
        Save-FilmJson $req.resultPath @{diagnostics=@();timing=@{compileMs=1;totalMs=1};schema='scripthost.check.v1';runId=$req.runId;hostBuildId='fixture-build';scriptDigest=(Get-FilmDigest $req.code);passed=$passed;denied=$denied;members=$members}
    } else {
        $script:RunCalls++
        $result=Read-FilmJson (Join-Path $PSScriptRoot 'fixtures/results/good-readOnly.json')
        $result.runId=$req.runId; $result.scriptDigest=Get-FilmDigest $req.code
        $result.observed.modelFileBefore=$req.expectedModelPath; $result.observed.modelFileAfter=$req.expectedModelPath
        $result.stdout=$req.code
        if ($req.writeFamilies.Count -gt 0 -or $script:FakeMode -ceq 'mutated') {
            $result.class='mutated'
            $result.observed.calls.write=1
            $result.observed.familiesWritten=@(@{family='analysis';successful=1;failed=0;uncertain=0})
            $result.observed.returnCodes=@(@{member='cSapModel.SetModelIsLocked';code=0;count=1;firstLine=1})
        }
        if ($script:FakeMode -ceq 'failed-write') { $result.observed.calls.nonZeroStatus=1 }
        Save-FilmJson $req.resultPath $result
    }
    return 0
}
function New-TestSession { Start-FilmSession $script:FakeModel $script:FakeHost }
function Read-LogFixture([string]$Name) { @(Get-Content -LiteralPath (Join-Path $PSScriptRoot "fixtures/logs/$Name.jsonl") | ForEach-Object { $_ | ConvertFrom-Json -AsHashtable }) }
try {
    [void][IO.Directory]::CreateDirectory($script:PolicyRoot)
    [void][IO.Directory]::CreateDirectory($script:HomePath)
    foreach ($file in @($script:FakeHost,[IO.Path]::ChangeExtension($script:FakeHost,'.dll'),$script:FakeModel)) { [IO.File]::WriteAllText($file,'fixture') }
    foreach ($file in @('member-policy.v23.json','table-policy.v23.json')) { [IO.File]::WriteAllText((Join-Path $script:PolicyRoot $file),'{}') }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'required-comparisons.v1.json') -Destination $script:ComparisonPath
    # Mutation: re-read FILM_RUNNER_HOME instead of using the single fixed home.
    $savedOverride=$env:FILM_RUNNER_HOME
    try {
        $env:FILM_RUNNER_HOME=Join-Path $script:TestRoot 'ignored-override'
        $probe=[powershell]::Create()
        try {
            $homeProbe=@($probe.AddScript('. $args[0]; $script:HomePath').AddArgument((Join-Path $PSScriptRoot 'film-runner.ps1')).Invoke())
            Check ($probe.Streams.Error.Count -eq 0 -and $homeProbe.Count -eq 1) 'isolated home probe'
        } finally { $probe.Dispose() }
        Check ($homeProbe[0] -ceq (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'film-runner')) 'environment home override admitted'
    } finally { $env:FILM_RUNNER_HOME=$savedOverride }
    'T0 fixed home: examined=1; environment override ignored'
    $session=New-TestSession
    $session.modelPath='C:\fixture\model.edb'
    $context=@{fresh=$true;runId='fixture-run';digest=('0'*64)}
    # Mutation: remove any individual gate predicate (each fixture names its own failure).
    $bad=@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'fixtures/results') -Filter 'bad-*.json')
    Check ($bad.Count -eq 33) 'gate predicate fixture count must stay 33'
    foreach ($file in $bad) {
        $fixture=Read-FilmJson $file.FullName
        $candidate=Copy-Value $session
        if ($fixture.pin) { $candidate.pins[$fixture.pin]='changed' }
        Expect-Failure { Assert-FilmGate $fixture.receipt $candidate $fixture.context $fixture.compare } $fixture.predicate
    }
    $good=@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'fixtures/results') -Filter 'good-*.json')
    Check ($good.Count -eq 3) 'good fixture count'
    foreach ($file in $good) { Assert-FilmGate (Read-FilmJson $file.FullName) $session $context $false }
    "T1 gate: examined=$($bad.Count) bad + $($good.Count) good; 33 named failures, 3 OK"
    # Mutation: allow every path ending in .$et.
    $paths=@('C:\fixture\model.$et','C:\elsewhere\model.$et','C:\fixture\another.$et','C:\fixture\model.e2k')
    $passed=0
    foreach ($path in $paths) { if (Test-FilmModelPath $path $session.modelPath) { $passed++ } }
    Check ($paths.Count -eq 4 -and $passed -eq 1) 'path boundary'
    'T2 path: examined=4; 1 pass, 3 refused'
    # Mutation: expose a pass-through parameter. Use the PowerShell binder, without starting a process.
    # Even an admitted argument may only reach state beneath this test root.
    $argumentRunner=Join-Path $script:TestRoot 'argument-runner.ps1'
    $argumentSource=[IO.File]::ReadAllText((Join-Path $PSScriptRoot 'film-runner.ps1'))
    $argumentSource=$argumentSource -replace '(?m)^\$script:HomePath = .*$', ('$script:HomePath = '+"'"+(Join-Path $script:TestRoot 'argument-sessions').Replace("'","''")+"'")
    [IO.File]::WriteAllText($argumentRunner,$argumentSource)
    $arguments=@('Pid','ModelPath','Families','Clock','ResultPath','RunId')
    foreach ($arg in $arguments) {
        $params=@{Write=$true;Script='fixture.cs';Label='fixture'}; $params[$arg]='fixture'
        $refused=$false
        try { & $argumentRunner @params } catch [System.Management.Automation.ParameterBindingException] { $refused=$true }
        Check $refused "argument $arg admitted"
    }
    Check ($arguments.Count -eq 6) 'argument count'
    'T3 arguments: examined=6; all refused by parameter binding'
    # Mutation: select the first ETABS process, ignoring the count.
    $started=0
    foreach ($number in @(0,1,2)) {
        $script:ProcessCount=$number
        if ($number -eq 1) { $null=New-TestSession; $started++ } else { Expect-Failure { New-TestSession } 'etabs-count' }
    }
    Check ($started -eq 1) 'session process count'
    $script:ProcessCount=1
    $script:HostProcess=$true
    try { Expect-Failure { New-TestSession } 'build-process' } finally { $script:HostProcess=$false }
    'T4 session: examined=4; only one ETABS with no ScriptHost admitted'
    # Mutation: remove the exclusive file lock or clear a failed-write latch.
    $handle=Enter-FilmLock
    try { Expect-Failure { Invoke-FilmCommand 'Complete' } 'one-writer' } finally { $handle.Dispose() }
    $session=New-TestSession
    $scriptFile=Join-Path $script:TestRoot 'script.cs'
    [IO.File]::WriteAllText($scriptFile,'SapModel.SetModelIsLocked(false);')
    $script:FakeMode='failed-write'
    $failure=Invoke-FilmCommand 'Write' 'fixture' $scriptFile
    Check ($failure -ceq 'FAILED calls-nonZeroStatus') 'failed write should latch'
    Expect-Failure { Invoke-FilmCommand 'Write' 'again' $scriptFile } 'session-latched'
    Expect-Failure { Invoke-FilmCommand 'Complete' } 'session-latched'
    $script:FakeMode='good'
    'T5 one writer: examined=1 lock + 1 latched write + 1 latched completion; all refused'
    # Mutation: drop post-write ordering, or derive required names from the log.
    $session=New-TestSession
    $required=@(Get-FilmRequired)
    Check ($required.Count -eq 21) 'required count'
    $completionCases=@(
        @('omitted','missing-comparison:C-GROUP'),@('skipped-final','comparison-stale:C-STORY'),
        @('zero-examined','comparison-failed:C-STORY'),@('different','comparison-failed:C-STORY'),
        @('unknown','unknown-comparison:C-UNKNOWN'),@('second-write','comparison-stale:C-MASS')
    )
    foreach ($case in $completionCases) { Expect-Failure { Test-FilmCompletion $session (Read-LogFixture $case[0]) $required } $case[1] }
    $session.testSession=$true
    Expect-Failure { Test-FilmCompletion $session (Read-LogFixture 'good') $required } 'test-session'
    $session.testSession=$false
    $comparisonSaved=[IO.File]::ReadAllText($script:ComparisonPath)
    try {
        [IO.File]::AppendAllText($script:ComparisonPath,[Environment]::NewLine)
        Expect-Failure { Test-FilmCompletion $session (Read-LogFixture 'good') $required } 'pin-comparisons'
    } finally { [IO.File]::WriteAllText($script:ComparisonPath,$comparisonSaved) }
    Check ((Test-FilmCompletion $session (Read-LogFixture 'good') $required) -ceq 'COMPLETE') 'good completion'
    Check ($completionCases.Count+3 -eq 9) 'completion case count'
    'T6 completion: examined=9; 8 refused, 1 COMPLETE'
    # Mutation: accept any earlier pass instead of the highest-sequence attempt.
    # The manual model change is intentionally absent from the runner log.
    $stale=@(Read-LogFixture 'stale-success')
    Check ($stale.Count -eq 22 -and @($stale | Where-Object kind -CEQ 'compare').Count -eq 22) 'stale-success compare count'
    Expect-Failure { Test-FilmCompletion $session $stale $required } 'comparison-failed:C-STORY'
    'T6b stale success: examined=1 sequence; compare lines=22; refused C-STORY'
    # Mutation: omit the lock-refusal marker after all comparisons already pass.
    $null=Invoke-FilmCommand 'Start' '' '' $script:FakeModel $script:FakeHost
    foreach ($item in $required) {
        [IO.File]::WriteAllText($scriptFile,"COMPARE $($item.name) examined=1 different=0")
        Check ((Invoke-FilmCommand 'Compare' $item.name $scriptFile) -ceq 'OK') "lock sequence compare $($item.name)"
    }
    Check ((Invoke-FilmCommand 'Complete') -ceq 'COMPLETE') 'lock sequence initial completion'
    [IO.File]::WriteAllText($scriptFile,'COMPARE C-STORY examined=1 different=0')
    $handle=Enter-FilmLock
    try {
        Expect-Failure { Invoke-FilmCommand 'Compare' 'C-STORY' $scriptFile } 'one-writer'
        Expect-Failure { Invoke-FilmCommand 'Compare' 'C-STORY' $scriptFile } 'one-writer'
        Expect-Failure { Invoke-FilmCommand 'Write' 'refused' $scriptFile } 'one-writer'
    } finally { $handle.Dispose() }
    Expect-Failure { Invoke-FilmCommand 'Complete' } 'lock-refused.latch'
    Expect-Failure { Invoke-FilmCommand 'Write' 'again' $scriptFile } 'lock-refused.latch'
    Expect-Failure { Invoke-FilmCommand 'Compare' 'C-STORY' $scriptFile } 'lock-refused.latch'
    $null=Invoke-FilmCommand 'Start' '' '' $script:FakeModel $script:FakeHost
    Check (-not (Test-Path -LiteralPath (Join-Path $script:HomePath 'lock-refused.latch'))) 'Start must clear refusal latch'
    Expect-Failure { Invoke-FilmCommand 'Complete' } 'missing-comparison:C-MATERIAL'
    'T6c lock refusal: examined=1 sequence; all 21 pass, C-STORY lock-refused, Complete refused lock-refused.latch; only Start clears'
    # Mutation: send write families with a comparison or accept a mutated comparison result.
    [IO.File]::WriteAllText($scriptFile,'SapModel.SetModelIsLocked(false);')
    $session=New-TestSession; $script:RunCalls=0; $script:CheckCalls=0
    $result=Invoke-FilmCommand 'Compare' 'C-STORY' $scriptFile
    Check ($result -ceq 'FAILED check-receipt' -and $script:RunCalls -eq 0 -and $script:CheckCalls -eq 1 -and $script:SeenFamilies.Count -eq 0) "comparison write must fail before run/attach: $result; runs=$script:RunCalls checks=$script:CheckCalls families=$($script:SeenFamilies.Count)"
    # A passing check with a listed write reaches the independent pre-attach guard.
    $script:FakeMode='passed-write-check'; $script:RunCalls=0
    $result=Invoke-FilmCommand 'Compare' 'C-STORY' $scriptFile
    Check ($result -ceq 'FAILED compare-write-before-attach' -and $script:RunCalls -eq 0) "passed write check attached: $result"
    [IO.File]::WriteAllText($scriptFile,"COMPARE C-STORY examined=1 different=0`n")
    $script:FakeMode='mutated'
    $result=Invoke-FilmCommand 'Compare' 'C-STORY' $scriptFile
    Check ($result -ceq 'FAILED compare-readOnly' -and $script:SeenFamilies.Count -eq 0) 'mutated comparison'
    $script:FakeMode='good'
    'T7 comparator writes: examined=3; denied check + passed write check refused before attach + mutated receipt refusal'
    $sessionForShape=Copy-Value $session
    $sessionForShape.modelPath='C:\fixture\model.edb'
    # Additional integration: request binding, logging the actual counts, test clock and pins.
    $session=New-TestSession
    $result=Invoke-FilmCommand 'Compare' 'C-STORY' $scriptFile
    Check ($result -ceq 'OK') "read-only compare: $result"
    $session=Get-FilmSession; $rows=@(Read-FilmLog $session)
    Check ($rows.Count -eq 1 -and $rows[0].examined -eq 1 -and $rows[0].different -eq 0) 'comparison counts logged'
    [IO.File]::WriteAllText($scriptFile,"COMPARE C-STORY examined=1 different=1`n")
    Check ((Invoke-FilmCommand 'Compare' 'C-STORY' $scriptFile) -ceq 'FAILED compare-different') 'mismatch fails'
    $rows=@(Read-FilmLog (Get-FilmSession))
    Check ($rows[-1].different -eq 1 -and $rows[-1].examined -eq 1) 'failed counts retained'
    $script:BuildProcess=$true
    Expect-Failure { New-TestSession } 'build-process'
    $script:BuildProcess=$false
    $session=Start-FilmSession $script:FakeModel $script:FakeHost 1
    Check ($session.testSession -and $session.clock -eq 1) 'test clock'
    $script:FreeMemoryGb=2
    Expect-Failure { New-TestSession } 'free-memory'
    $script:FreeMemoryGb=4
    'T8 integration: examined=5; good compare, mismatch log, build-process refusal, test clock, free-memory refusal'
    # Mutation: coerce malformed JSON values, or accept an absent required field.
    $shapeSeed=Read-FilmJson (Join-Path $PSScriptRoot 'fixtures/results/good-mutated.json')
    function Get-RequiredPaths($Object,[string[]]$Prefix=@()) {
        if ($Object -is [System.Collections.IDictionary]) {
            foreach ($key in $Object.Keys) {
                $path=@($Prefix)+@($key)
                ,$path
                Get-RequiredPaths $Object[$key] $path
            }
        } elseif ($Object -is [array] -and $Object.Count -gt 0) { Get-RequiredPaths $Object[0] (@($Prefix)+@('0')) }
    }
    $paths=@(Get-RequiredPaths $shapeSeed)
    $missing=0; $malformed=0
    foreach ($path in $paths) {
        foreach ($mode in @('missing','malformed')) {
            $receipt=Copy-Value $shapeSeed
            $parent=$receipt
            for ($index=0; $index -lt $path.Count-1; $index++) {
                if ($parent -is [array]) { $parent=$parent[[int]$path[$index]] } else { $parent=$parent[$path[$index]] }
            }
            $leaf=$path[-1]
            if ($mode -ceq 'missing') { $parent.Remove($leaf) } else { $parent[$leaf]=@{invalid=$true} }
            $caught=$false
            try { Assert-FilmGate $receipt $sessionForShape $context $false } catch { $caught=$true }
            Check $caught "$mode field $($path -join '.') admitted"
            if ($mode -ceq 'missing') { $missing++ } else { $malformed++ }
        }
    }
    Check ($paths.Count -eq 79 -and $missing -eq $paths.Count -and $malformed -eq $paths.Count) 'shape sweep counts'
    "T9 receipt shape: examined=$missing missing + $malformed malformed fields; all refused"
    # Mutation: treat a lock call that leaves the model locked as the final unlock.
    $session=New-TestSession
    $locked=Read-LogFixture 'good'
    $locked[22].unlocked=$false
    Expect-Failure { Test-FilmCompletion $session $locked $required } 'comparison-stale:C-MASS'
    # Exercise completion through the same persisted session/log route as the CLI.
    $session.sequence=$locked.Count
    Save-FilmSession $session
    $logPath=Join-Path $script:HomePath "$($session.id)/runs.jsonl"
    [IO.File]::WriteAllLines($logPath,@((Read-LogFixture 'good') | ForEach-Object { $_ | ConvertTo-Json -Compress -Depth 10 }))
    Check ((Invoke-FilmCommand 'Complete') -ceq 'COMPLETE') 'persisted completion'
    'T10 unlock and persistence: examined=2; locked model refused, persisted good log COMPLETE'
    # Mutation: accept a string as the check's Boolean success flag, then attach.
    $session=New-TestSession; $script:FakeMode='malformed-check'; $script:RunCalls=0
    $result=Invoke-FilmCommand 'Compare' 'C-STORY' $scriptFile
    Check ($result -ceq 'FAILED receipt-shape' -and $script:RunCalls -eq 0) "malformed check attached: $result"
    $script:FakeMode='good'
    'T11 check shape: examined=1; malformed success flag refused before run'
    # Mutation: leave a successful write latched, or omit its executed write member.
    $session=New-TestSession
    [IO.File]::WriteAllText($scriptFile,'SapModel.SetModelIsLocked(false);')
    Check ((Invoke-FilmCommand 'Write' 'unlock' $scriptFile) -ceq 'OK') 'good write'
    $session=Get-FilmSession; $rows=@(Read-FilmLog $session)
    Check (-not $session.latched -and -not $session.pending -and $rows.Count -eq 1 -and $rows[0].unlocked -and $rows[0].writeMembers.Count -eq 1 -and $rows[0].writeMembers[0] -ceq 'cSapModel.SetModelIsLocked') 'unlock receipt log'
    'T12 successful write: examined=1; unlatched with executed unlock member logged'
    'PASS: offline self-test; ETABS starts=0; live attaches=0; real ScriptHost calls=0'
} catch {
    Write-Output "FAIL $($_.Exception.Message)"
    Write-Output $_.ScriptStackTrace
    exit 1
} finally {
    # Delete only the verified, unique test folder under the OS temporary directory.
    $resolved=[IO.Path]::GetFullPath($script:TestRoot)
    $temporary=[IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\','/')+[IO.Path]::DirectorySeparatorChar
    if ($resolved.StartsWith($temporary,[StringComparison]::OrdinalIgnoreCase) -and [IO.Path]::GetFileName($resolved).StartsWith('film-runner-test-')) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
