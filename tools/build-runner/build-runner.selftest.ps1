#Requires -Version 7
$ErrorActionPreference='Stop'
. "$PSScriptRoot/build-runner.ps1"
$script:TestRoot=Join-Path ([IO.Path]::GetTempPath()) ('build-runner-test-'+[guid]::NewGuid().ToString('N'))
$script:HomePath=Join-Path $script:TestRoot 'sessions'
$script:ComparisonPath=Join-Path $script:TestRoot 'required-comparisons.v1.json'
$script:FakeHost=Join-Path $script:TestRoot 'ScriptHost.exe'
$script:FakeModel=Join-Path $script:TestRoot 'model.edb'
$script:ProcessCount=1; $script:Compilers=@(); $script:RunCalls=0; $script:CheckCalls=0
$script:FreeMemoryGb=4; $script:HostProcess=$false
$script:FakeMode='good'; $script:SeenFamilies=@()
$script:AutoSeismicKey='Load Pattern Definitions - Auto Seismic - ASCE 7-16'
$script:Assertions=0
function Check($Condition,[string]$Message) {
    if (-not $Condition) { throw "selftest: $Message" }
    $script:Assertions++
}
function Copy-Value($Value) { $Value | ConvertTo-Json -Depth 40 | ConvertFrom-Json -AsHashtable }
function Expect-Failure([scriptblock]$Action,[string]$Predicate) {
    $caught=$null
    try { $null=& $Action } catch { $caught=$_.Exception.Message }
    Check ($caught -ceq $Predicate) "expected $Predicate, got $caught"
}
$script:RealFinalModelPath=${function:Get-BuildFinalModelPath}
function Get-BuildFinalModelPath([IO.FileStream]$File) {
    $resolved=& $script:RealFinalModelPath $File
    if ($script:FakeMode -ceq 'rollback-junction-after-open') {
        Set-TestRollbackJunction $script:RollbackForeign
        $script:FakeMode='good'
    }
    $resolved
}
function Set-TestRollbackJunction([string]$Target) {
    [IO.Directory]::Delete($script:RollbackJunction)
    $null=New-Item -ItemType Junction -Path $script:RollbackJunction -Target $Target
}
$script:RealModelHash=${function:Get-BuildModelHash}
function Get-BuildModelHash([string]$Path) {
    if ($script:FakeMode -ceq 'read-status-unchecked') { throw 'fixture: model hash unavailable' }
    & $script:RealModelHash $Path
}
function Get-BuildProcesses {
    for ($i=0; $i -lt $script:ProcessCount; $i++) { @{name='ETABS';pid=100+$i;startTimeUtcTicks=123456;exePath=(Join-Path $script:TestRoot 'ETABS.exe');freeMemoryGb=$script:FreeMemoryGb} }
    if ('cargo' -cin $script:Compilers) { @{name='cargo';pid=200} }
    if ($script:HostProcess) { @{name='ScriptHost';pid=201} }
    if ('rustc' -cin $script:Compilers) { @{name='rustc';pid=202} }
}
function Invoke-BuildHost([string]$HostPath,[string]$Verb,[string]$RequestPath,[string]$OutputPrefix) {
    if ($Verb -ceq 'version') {
        $pins=Get-BuildPins $HostPath
        if ($script:FakeMode -ceq 'stale-table-policy') {
            $pins.tablePolicy='a9b12e7db1e69693b5bc56a8d2dcf362aef0fe7c6fe2d68c00477ad91ed94a29'
        }
        if ($script:FakeMode -ceq 'stale-member-policy') {
            $pins.memberPolicy='314d23955096fba5a725b0f77abfb0aba44adf3806a6ce57957e56e38567c75e'
        }
        return @{hostBuildId='fixture-build';contract='scripthost.v2';supportsInputRecord=($script:FakeMode -cne 'legacy-host');memberPolicySha256=$pins.memberPolicy;deniedManifestSha256=$pins.deniedMembers;tablePolicySha256=$pins.tablePolicy}
    }
    $req=Read-BuildJson $RequestPath
    $script:SeenFamilies=@($req.writeFamilies)
    $applicationWrites=@(foreach ($member in @('cView.RefreshView','cView.RefreshWindow','cSapModel.SetPresentUnits')) {
        if ($req.code.Contains('.'+$member.Split('.')[1]+'(')) { $member }
    })
    if ($applicationWrites.Count -gt 0) {
        Check ('application' -cin $req.writeFamilies) "viewport $Verb requires application intent"
    }
    $tableEdit=switch -CaseSensitive ($script:FakeMode) {
        'grid-add' { @{key='Grid Definitions - Grid Lines';fieldCount=11;family='grid'} }
        'auto-seismic-edit' { @{key=$script:AutoSeismicKey;fieldCount=27;family='loadPattern'} }
        'definition-edit' { @{key='Material Properties - General';fieldCount=5;family='material'} }
        'assignment-edit' { @{key='Frame Loads Assignments - Distributed';fieldCount=11;family='frameObject'} }
        { $_ -cin @('uniform-load-set-add','uniform-load-set-no-readback') } {
            @{key='Area Load Assignments - Uniform Load Sets';fieldCount=2;family='areaObject'}
        }
    }
    if ($null -ne $tableEdit) {
        Check ('tables' -cin $req.writeFamilies -and $tableEdit.family -cin $req.writeFamilies) "$($tableEdit.key) $Verb requires tables and $($tableEdit.family)"
        $tableWrites=@('cDatabaseTables.SetTableForEditingArray','cDatabaseTables.ApplyEditedTables')
    }
    $tableRefusal=$script:FakeMode -clike 'refusal-table-*'
    $memberRefusal=$script:FakeMode -cin @('refusal-member','refusal-member-sequence')
    $throws=$script:FakeMode -clike 'script-throw*'
    $readStatus=$script:FakeMode -clike 'read-status*' -or $script:FakeMode -ceq 'locked-final-refusal'
    $typedWrite=switch -CaseSensitive ($script:FakeMode) {
        'releases' { @{member='cFrameObj.SetReleases'; family='frameObject'} }
        'unmapped' { @{member='cFuture.SetValue'; family='model'} }
        'script-throw-after-write' { @{member='cFrameObj.SetReleases'; family='frameObject'} }
    }
    if ($Verb -ceq 'check') {
        $script:CheckCalls++
        $writing=$req.code.Contains('SetModelIsLocked')
        $members=@()
        if ($writing) { $members=@(@{member='cSapModel.SetModelIsLocked';family='analysis';access='write';returns='csiStatus';callable=$true}) }
        if ($null -ne $tableEdit) {
            $members=@($tableWrites | ForEach-Object { @{member=$_;family='tables';access='write';returns='csiStatus';callable=$true} })
        }
        if ($tableRefusal) {
            $members+=@(
                @{member='cDatabaseTables.GetTableForEditingArray';family='tables';access='read';returns='csiStatus';callable=$true}
                @{member='cDatabaseTables.SetTableForEditingArray';family='tables';access='write';returns='csiStatus';callable=$true}
                @{member='cDatabaseTables.ApplyEditedTables';family='tables';access='write';returns='csiStatus';callable=$true}
            )
            if ($script:FakeMode -cne 'refusal-table-missing-read-statuses') {
                $members+=@{member='cSapModel.DatabaseTables';family='application';access='read';returns='data';callable=$true}
            }
            if ($script:FakeMode -ceq 'refusal-table-aggregate-read-status-overflow') {
                $members+=@{member='cDatabaseTables.GetTableForDisplayArray';family='tables';access='read';returns='csiStatus';callable=$true}
            }
        }
        if ($memberRefusal) {
            $members+=@(
                @{member='cFrameObj.Delete';family='frameObject';access='write';returns='csiStatus';callable=$true}
                @{member='cSapModel.FrameObj';family='application';access='read';returns='data';callable=$true}
            )
        }
        if ($throws) {
            $members+=@{member='cStory.GetNameList';family='story';access='read';returns='csiStatus';callable=$true}
        }
        if ($readStatus) {
            $members+=@(
                @{member='cDatabaseTables.GetTableForDisplayArray';family='tables';access='read';returns='csiStatus';callable=$true}
                @{member='cDatabaseTables.GetTableForEditingArray';family='tables';access='read';returns='csiStatus';callable=$true}
            )
            if ($script:FakeMode -cne 'locked-final-refusal' -and $req.code.Contains('.RunAnalysis(')) {
                $members+=@{member='cAnalyze.RunAnalysis';family='analysis';access='write';returns='csiStatus';callable=$true}
            }
            if ($script:FakeMode -ceq 'read-status-trace-write') {
                # Simulate a contradictory receipt pair even if compilation listed Save as a write.
                $members+=@{member='cFile.Save';family='application';access='write';returns='csiStatus';callable=$true}
            }
        }
        if ($null -ne $typedWrite) {
            $members+=@{member=$typedWrite.member;family=$typedWrite.family;access='write';returns='csiStatus';callable=$true}
        }
        $members+=@($applicationWrites | ForEach-Object { @{member=$_;family='application';access='write';returns='csiStatus';callable=$true} })
        if ($req.code.Contains('.GetModelIsLocked(')) {
            $members+=@{member='cSapModel.GetModelIsLocked';family='analysis';access='read';returns='data';callable=$true}
        }
        if ($script:FakeMode -clike 'locked-*') {
            foreach ($item in @(
                @('RunAnalysis','cAnalyze.RunAnalysis','analysis','csiStatus'),
                @('SetRunCaseFlag','cAnalyze.SetRunCaseFlag','analysis','csiStatus'),
                @('SetSection','cFrameObj.SetSection','frameObject','csiStatus'),
                @('SetTableForEditingArray','cDatabaseTables.SetTableForEditingArray','tables','csiStatus'),
                @('SetLoads','cCaseResponseSpectrum.SetLoads','loadCase','data')
            )) {
                if ($req.code.Contains('.'+$item[0]+'(')) {
                    $members+=@{member=$item[1];family=$item[2];access='write';returns=$item[3];callable=$true}
                }
            }
        }
        $denied=@(); $passed=$true
        if ($writing -and $req.writeFamilies.Count -eq 0 -and $script:FakeMode -cne 'passed-write-check') { $denied=@(@{symbol='cSapModel.SetModelIsLocked'});$passed=$false }
        if ($req.code -ceq 'compile error') { $passed=$false }
        Check (-not $req.Contains('target') -and -not $req.Contains('expectedModelPath')) 'compile must not attach'
        if ($script:FakeMode -ceq 'malformed-check') { $passed='True' }
        $result=@{diagnostics=@();timing=@{compileMs=1;totalMs=1};schema='scripthost.check.v1';runId=$req.runId;hostBuildId='fixture-build';scriptDigest=(Get-BuildDigest $req.code);passed=$passed;denied=$denied;members=$members}
    } else {
        $script:RunCalls++
        $result=Read-BuildJson (Join-Path $PSScriptRoot 'fixtures/results/good-readOnly.json')
        $result.runId=$req.runId; $result.scriptDigest=Get-BuildDigest $req.code
        $result.limits.maxAnalysisRuns=$req.limits.maxAnalysisRuns
        $result.observed.modelFileBefore=$req.expectedModelPath; $result.observed.modelFileAfter=$req.expectedModelPath
        $result.stdout=if ($req.code -cmatch '^COMPARE ') { $req.code } elseif ($req.code.StartsWith('DIAG ')) { $req.code.Substring(5) } else { '' }
        if ($null -ne $tableEdit) {
            $result.class='mutated'
            $result.observed.calls=@{entered=3;completed=3;threw=0;incomplete=0;refused=0;read=1;write=2;nonZeroStatus=0}
            $result.observed.trace.receipts=3
            $result.observed.familiesWritten=@(@{family='tables';successful=2;failed=0;uncertain=0})
            $result.observed.returnCodes=@($tableWrites + 'cDatabaseTables.GetTableForDisplayArray' | ForEach-Object { @{member=$_;code=0;count=1;firstLine=1} })
            $result.observed.tableEdits=@(@{key=$tableEdit.key;fieldCount=$tableEdit.fieldCount;applied=$true;readBackObserved=($script:FakeMode -cne 'uniform-load-set-no-readback')})
        } elseif ($applicationWrites.Count -gt 0) {
            $result.class='mutated'
            $result.observed.calls.write=$applicationWrites.Count
            $result.observed.familiesWritten=@(@{family='application';successful=$applicationWrites.Count;failed=0;uncertain=0})
            $result.observed.returnCodes=@($applicationWrites | ForEach-Object { @{member=$_;code=0;count=1;firstLine=1} })
        } elseif ($req.code.Contains('SetModelIsLocked') -or $script:FakeMode -cin @('mutated','failed-write')) {
            $result.class='mutated'
            $result.observed.calls.write=1
            $result.observed.familiesWritten=@(@{family='analysis';successful=1;failed=0;uncertain=0})
            $result.observed.returnCodes=@(@{member='cSapModel.SetModelIsLocked';code=0;count=1;firstLine=1})
        }
        if ($null -ne $typedWrite) {
            $result.class='mutated'
            $result.observed.calls.entered++; $result.observed.calls.completed++; $result.observed.calls.write++
            $result.observed.trace.receipts++
            $result.observed.familiesWritten=@(@{family=$typedWrite.family;successful=1;failed=0;uncertain=0})
            $result.observed.returnCodes+=@{member=$typedWrite.member;code=0;count=1;firstLine=1}
        }
        if ($throws) {
            $result.thrown=@{type='System.InvalidOperationException';message=('X'*500)+'TRUNCATE-ME';line=$null}
            $result.stdout="earlier log`nread auto wind`n"
            $result.lastLogLine='read auto wind'
            $result.limits.maxReceipts=$req.limits.maxReceipts
            if ($script:FakeMode -ceq 'script-throw-bad-restore') { $result.observed.unitsRestored.length='m' }
            if ($script:FakeMode -ceq 'script-throw-truncated') { $result.observed.trace.truncated=$true }
        }
        if ($script:FakeMode -cin @('postflight-com-failure','script-throw-postflight-com-failure')) {
            $result.class='uncertain'; $result.uncertainReason='comFailure'
            $result.observed.modelFileAfter=$null
            $result.lastLogLine='read auto wind'
            $result.comFailure=@{type='System.Runtime.InteropServices.COMException';hResult=-2147417851;message=('R'*500)+'TRUNCATE-ME'}
        }
        if ($script:FakeMode -ceq 'failed-write') { $result.observed.calls.nonZeroStatus=1 }
        if ($readStatus) {
            $o=$result.observed
            $o.calls.read=2; $o.calls.entered=2+$o.calls.write; $o.calls.completed=$o.calls.entered
            $o.calls.nonZeroStatus=2; $o.trace.receipts=$o.calls.entered
            if ($o.calls.write -eq 0) { $o.returnCodes=@() }
            $o.nonZeroStatuses=@(
                @{member='cDatabaseTables.GetTableForDisplayArray';key='Story Definitions';code=7}
                @{member='cDatabaseTables.GetTableForEditingArray';key='Grid Definitions - Grid Lines';code=-3}
            )
            $o.returnCodes+=@($o.nonZeroStatuses | ForEach-Object { @{member=$_.member;code=$_.code;count=1;firstLine=1} })
            $result.lastLogLine='L'*64000
            switch -CaseSensitive ($script:FakeMode) {
                'read-status-write-counter' { $o.calls.write=1 }
                'read-status-return-code-write' {
                    $o.calls.read++; $o.calls.entered++; $o.calls.completed++; $o.trace.receipts++
                    $o.returnCodes+=@{member='cAnalyze.RunAnalysis';code=0;count=1;firstLine=1}
                }
                'read-status-trace-write' { $o.nonZeroStatuses[1].member='cFile.Save' }
                'read-status-unlisted' { $o.returnCodes[1].member='cFile.Save' }
                'read-status-missing-return-code' { $o.returnCodes=@($o.returnCodes[0]) }
                'read-status-missing-per-call-status' { $o.nonZeroStatuses=@($o.nonZeroStatuses[0]) }
                'read-status-changed' { [IO.File]::AppendAllText($req.expectedModelPath,'changed') }
                'read-status-truncated' { $o.trace.truncated=$true }
                'read-status-trace-incomplete' { $o.trace.complete=$false }
                'read-status-call-incomplete' { $o.calls.incomplete=1 }
                'read-status-call-threw' { $o.calls.threw=1 }
                'read-status-script-threw' { $result.thrown=@{type='System.Exception';message='script ended with an exception';line=5} }
                'read-status-table-guard' { $o.tableGuard=@{key='Story Definitions';reason='unknownField';field='ID';line=5;sequence=3} }
            }
        }
        if ($script:FakeMode -clike 'locked-*') {
            $o=$result.observed
            if ($req.code.Contains('.RunAnalysis(')) {
                Check ($req.analysisAdmission.phase -cin @('beforeAnalysis','finalSolve') -and
                    $req.limits.maxAnalysisRuns -eq 1) 'T28 solve requests carry a verified phase and a one-solve cap'
                $o.modelIsLocked=$true
                if ($req.analysisAdmission.phase -ceq 'finalSolve') {
                    $armed=Get-BuildSession
                    Check ($armed.pending -and $armed.latched -and
                        $armed.finalSolveAttempt -ceq $req.runId) 'T31 final solve must be reserved before run'
                }
                if (-not $readStatus) {
                    $code=if ($script:FakeMode -ceq 'locked-final-executed-failure') { 7 } else { 0 }
                    $result.class='mutated'
                    $o.calls.write=1; $o.calls.entered++; $o.calls.completed++; $o.trace.receipts++
                    $o.returnCodes+=@{member='cAnalyze.RunAnalysis';code=$code;count=1;firstLine=1}
                    $o.calls.nonZeroStatus=[int]($code -ne 0)
                    $o.familiesWritten=@(@{family='analysis';successful=[int]($code -eq 0);failed=[int]($code -ne 0);uncertain=0})
                }
            } elseif ($req.code.StartsWith('SCALE-FACTOR ')) {
                $result.stdout=$req.code; $o.modelIsLocked=$true
            } elseif ($req.code.Contains('.SetLoads(')) {
                $armed=Get-BuildSession
                Check ($armed.pending -and $armed.latched -and $armed.scaleAttempt.runId -ceq $req.runId) 'T27 scale must be consumed before run'
                if ($script:FakeMode -ceq 'locked-crash') { return 1 }
                $result.class='mutated'; $o.modelIsLocked=$true
                $o.calls.write=2; $o.calls.entered+=2; $o.calls.completed+=2; $o.trace.receipts+=2
                $o.familiesWritten=@(@{family='loadCase';successful=2;failed=0;uncertain=0})
                $result.stdout=$script:LockedApplyOutput
                if ($script:FakeMode -ceq 'locked-readback-mismatch') { $result.stdout=$result.stdout.Replace('"4"','"9"') }
            }
        }
        if ($tableRefusal -or $memberRefusal) {
            Set-TestRefusalReceipt $result $req $memberRefusal
        }
    }
    if ($req.Contains('inputs')) { $result.inputsSha256=Get-BuildHash $req.inputs.path }
    Save-BuildJson $req.resultPath $result
    if ($Verb -ceq 'check' -and $script:FakeMode -ceq 'rollback-replaced-after-check') {
        [IO.File]::AppendAllText($script:FakeModel,'changed during compilation')
    }
    if ($Verb -ceq 'check' -and $script:FakeMode -ceq 'rollback-junction-after-check') {
        Set-TestRollbackJunction $script:RollbackForeign
    }
    if ($Verb -ceq 'check' -and $req.code -ceq 'compile error') { return 1 }
    return 0
}
function Set-TestRefusalReceipt($Result, $Request, [bool]$IsMember) {
    $mode=$script:FakeMode
    $Result.limits.maxReceipts=$Request.limits.maxReceipts
    $withUnits=$mode -cin @('refusal-table-r9','refusal-table-restored-units')
    $Result.class='uncertain'; $Result.uncertainReason='hostFailure'; $Result.stdout=''
    $Result.thrown=@{
        type='EtabExtension.ScriptHost.Api.EtabsCallRefusedException'
        message=$(switch -CaseSensitive ($mode) {
            'refusal-table-r9' { 'an earlier refusal latched: no further ETABS call is admitted' }
            'refusal-table-restored-units' { 'edit scope guard: TrustedReadFailed: Story' }
            default { 'edit scope guard: UnknownGridSystem' }
        })
        line=$null
    }
    $o=$Result.observed
    $o.modelFileBefore=[IO.Path]::ChangeExtension($Request.expectedModelPath,'.$et')
    $o.modelFileAfter=$o.modelFileBefore
    $o.unitsBefore.length='inch'; $o.unitsRestored.length='inch'
    $o.calls=@{entered=4;completed=4;threw=0;incomplete=0;refused=1;read=4;write=0;nonZeroStatus=0}
    $o.trace=@{receipts=4;complete=$true;truncated=$false}
    $o.returnCodes=@(@{member='cDatabaseTables.GetTableForEditingArray';code=0;count=1;firstLine=5})
    $o.familiesWritten=@()
    $o.tableGuard=@{key='Grid Definitions - Grid Lines';reason='unknownGridSystem';field='Name (Name=G1)';line=16;sequence=5}
    $o.guardRefusal=@{member='cDatabaseTables.SetTableForEditingArray';reason='tableGuard';field=$null;row=$null;line=16;sequence=5}
    if ($withUnits) {
        $o.calls.entered=5; $o.calls.completed=5; $o.calls.write=1
        if ($mode -ceq 'refusal-table-r9') { $o.calls.refused=2 }
        $o.trace.receipts=5
        $o.returnCodes+=@{member='cSapModel.SetPresentUnits';code=0;count=1;firstLine=3}
        $o.familiesWritten=@(@{family='application';successful=1;failed=0;uncertain=0})
        $o.tableGuard=@{key='Area Load Assignments - Uniform Load Sets';reason='trustedReadFailed';field='Story';line=13;sequence=6}
        $o.guardRefusal.line=13; $o.guardRefusal.sequence=6
    }
    if ($IsMember) {
        $Result.thrown=$null
        $o.returnCodes=@()
        $o.tableGuard=$null
        $o.guardRefusal=@{member='cFrameObj.Delete';reason='namedTargetsRequired';field='ItemType';row=$null;line=3;sequence=5}
    }
    switch -CaseSensitive ($mode) {
        'refusal-table-com-failure' {
            $o.tableGuard.reason='trustedReadFailed'; $o.tableGuard.field=$null
            $Result.thrown.message='edit scope guard: trusted read failed'
            $Result.comFailure=@{type='System.Runtime.InteropServices.COMException';hResult=-2147417851;message='trusted read failed'}
        }
        'refusal-table-applied' {
            $o.tableEdits=@(@{key='Grid Definitions - Grid Lines';fieldCount=2;applied=$true;readBackObserved=$true})
            $o.calls.entered=6; $o.calls.completed=6; $o.calls.write=2; $o.trace.receipts=6
            $o.tableGuard.sequence=7; $o.guardRefusal.sequence=7
            $o.familiesWritten=@(@{family='tables';successful=2;failed=0;uncertain=0})
            $o.returnCodes+=@(
                @{member='cDatabaseTables.SetTableForEditingArray';code=0;count=1;firstLine=6}
                @{member='cDatabaseTables.ApplyEditedTables';code=0;count=1;firstLine=7}
            )
        }
        'refusal-table-truncated' { $o.trace.truncated=$true }
        'refusal-table-model-family' {
            $o.calls.read=3; $o.calls.write=1
            $o.familiesWritten=@(@{family='analysis';successful=1;failed=0;uncertain=0})
            $o.returnCodes+=@{member='cSapModel.SetModelIsLocked';code=0;count=1;firstLine=3}
        }
        'refusal-table-exception' { $Result.thrown.type='System.InvalidOperationException' }
        'refusal-table-caught-exception' { $Result.thrown=$null; [void]$o.Remove('guardRefusal') }
        'refusal-table-read-status-overflow' { $o.returnCodes[0].count=5 }
        'refusal-table-aggregate-read-status-overflow' {
            $o.returnCodes+=@{member='cDatabaseTables.GetTableForDisplayArray';code=0;count=4;firstLine=4}
        }
        'refusal-table-duplicate-read-status' { $o.returnCodes+=Copy-Value $o.returnCodes[0] }
        'refusal-table-missing-read-statuses' { $o.returnCodes=@() }
        'refusal-table-completed-count' { $o.calls.completed=3 }
        'refusal-table-trace-count' { $o.trace.receipts=3 }
        'refusal-table-access-count' { $o.calls.read=3 }
        { $_ -cin @('refusal-table-over-receipt-cap','refusal-table-raised-receipt-cap-and-counts') } {
            $overCap=$Request.limits.maxReceipts+1
            $o.calls.entered=$overCap; $o.calls.completed=$overCap; $o.calls.read=$overCap
            $o.trace.receipts=$overCap
            $o.tableGuard.sequence=$overCap+1; $o.guardRefusal.sequence=$overCap+1
            if ($mode -ceq 'refusal-table-raised-receipt-cap-and-counts') { $Result.limits.maxReceipts=$overCap }
        }
        'refusal-table-mismatched-receipt-cap' { $Result.limits.maxReceipts=$Request.limits.maxReceipts+1 }
        'refusal-member-sequence' { $o.guardRefusal.sequence=4 }
        'refusal-table-unrestored' { $o.unitsRestored.length='ft' }
        'refusal-table-changed-file' { [IO.File]::AppendAllText($Request.expectedModelPath,'changed') }
        'refusal-table-no-attestation' { [void]$o.Remove('guardRefusal') }
        'refusal-table-unaccounted-write' { $o.calls.read=3; $o.calls.write=1 }
        'refusal-table-refresh' {
            $o.calls.read=3; $o.calls.write=1
            $o.familiesWritten=@(@{family='application';successful=1;failed=0;uncertain=0})
            $o.returnCodes+=@{member='cView.RefreshView';code=0;count=1;firstLine=3}
        }
    }
}

function Invoke-TestLockedJob([string]$Kind,[string]$Name,[string]$Code,[string]$Job='', [scriptblock]$ChangeBinding=$null) {
    [IO.File]::WriteAllText($scriptFile,$Code)
    if (-not $Job) { return Invoke-BuildCommand $Kind $Name $scriptFile }
    $lock=Enter-BuildLock
    try {
        $state=Get-BuildSession
        $binding=@{job=$Job;digest=(Get-BuildDigest $Code);session=$state.id;inputsSha256=$state.inputs.sha256;sequence=$state.sequence}
        if ($null -ne $ChangeBinding) { & $ChangeBinding $binding }
        return Invoke-BuildRun $state $Kind.ToLowerInvariant() $Name $scriptFile $binding
    } finally { $lock.Dispose() }
}
function New-TestLockedSession([switch]$CatalogueSolve) {
    $script:FakeMode='locked-fixture'
    $null=Invoke-BuildCommand 'Start' '' '' $script:FakeModel $script:FakeHost
    Check ((Invoke-BuildCommand 'Inputs' '' $inputPath) -ceq 'INPUTS') 'locked fixture registers input'
    $job=if ($CatalogueSolve) { 'analyze/scripts/run-cases.cs' } else { '' }
    $fixtureSolve=if ($CatalogueSolve) { $dormantFlag+$solveCode } else { $solveCode }
    $verdict=Invoke-TestLockedJob 'Write' 'first solve' $fixtureSolve $job
    Check ($verdict -ceq 'OK') "locked fixture first solve: $verdict"
}
function Assert-TestLockedRefusal([scriptblock]$Action,[string]$Member,[string]$Mutation) {
    $calls=$script:RunCalls
    $answer=& $Action
    Check ($answer.StartsWith("FAILED post-analysis-write member=$Member reason=") -and $script:RunCalls -eq $calls) "$Mutation - $answer"
}

function New-TestSession { Start-BuildSession $script:FakeModel $script:FakeHost }
function Read-LogFixture([string]$Name) { @(Get-Content -LiteralPath (Join-Path $PSScriptRoot "fixtures/logs/$Name.jsonl") | ForEach-Object { $_ | ConvertFrom-Json -AsHashtable }) }
try {
    # Mutation T14: remove a writable policy family (for example grid or options) from FixedFamilies.
    $memberPolicy=Read-BuildJson (Join-Path $script:PolicyRoot 'member-policy.v23.json')
    $tablePolicy=Read-BuildJson (Join-Path $script:PolicyRoot 'table-policy.v23.json')
    $memberWrites=@($memberPolicy.rows | Where-Object access -CEQ 'write')
    Check ($memberWrites.Count -gt 0 -and $tablePolicy.tables.Count -gt 0) 'T14 expected writable member and table policy rows'
    $policyFamilies=@(@($memberWrites.family) + @($tablePolicy.tables.family) | Sort-Object -CaseSensitive -Unique)
    $missingFamilies=@($policyFamilies | Where-Object { $_ -cnotin $script:FixedFamilies })
    Check ($script:FixedFamilies.Count -eq $policyFamilies.Count) 'T14 fixed families must match the writable families and model fallback'
    Check ($missingFamilies.Count -eq 0) "T14 writable policy families missing from FixedFamilies: $($missingFamilies -join ', ')"
    "T14 policy write families: examined=$($policyFamilies.Count); all present in FixedFamilies"

    $committedPolicyRoot=$script:PolicyRoot
    $script:PolicyRoot=Join-Path $script:TestRoot 'policy'
    [void][IO.Directory]::CreateDirectory($script:PolicyRoot)
    [void][IO.Directory]::CreateDirectory($script:HomePath)
    $fakeApi=Join-Path $script:TestRoot 'EtabExtension.ScriptHost.Api.dll'
    foreach ($file in @($script:FakeHost,[IO.Path]::ChangeExtension($script:FakeHost,'.dll'),$script:FakeModel,$fakeApi)) { [IO.File]::WriteAllText($file,'fixture') }
    foreach ($file in @('member-policy.v23.json','denied-members.v23.json','table-policy.v23.json')) {
        Copy-Item -LiteralPath (Join-Path $committedPolicyRoot $file) -Destination $script:PolicyRoot
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'required-comparisons.v1.json') -Destination $script:ComparisonPath
    $scriptFile=Join-Path $script:TestRoot 'script.cs'
    $required=@(Get-BuildRequired)
    # T32 mutation: skip journal evidence verification in Complete.
    $null=New-TestSession
    foreach ($item in $required) {
        $different=if ($item.name -ceq 'C-SCALE') { 1 } else { 0 }
        [IO.File]::WriteAllText($scriptFile,"COMPARE $($item.name) examined=1 different=$different")
        $answer=@(Invoke-BuildArguments @('-Compare',$item.name,'-Script',$scriptFile))
        $expected=if ($different) { 'FAILED compare-different *' } else { 'OK' }
        Check ($answer[0] -clike $expected) "T32 fixture comparison $($item.name): $($answer[0])"
    }
    Expect-Failure { Invoke-BuildCommand 'Complete' } 'comparison-failed:C-SCALE'
    $state=Get-BuildSession
    $rows=@(Read-BuildLog $state -VerifyEvidence)
    $scaleRows=@($rows | Where-Object name -CEQ 'C-SCALE')
    Check ($rows.Count -eq 21 -and $scaleRows.Count -eq 1 -and $scaleRows[0].different -eq 1) 'T32 one failed C-SCALE among 21 verified comparisons'
    $scaleRows[0].gate='OK'
    $scaleRows[0].different=0
    $journal=Join-Path $script:HomePath "$($state.id)/runs.jsonl"
    [IO.File]::WriteAllLines($journal,@($rows | ForEach-Object { $_ | ConvertTo-Json -Compress -Depth 10 }))
    $answer=@(Invoke-BuildArguments @('-Complete'))
    Check ($answer[0] -ceq 'FAILED log-evidence-journal exception=null lastLog=null' -and
        $null -eq (Get-BuildSession).completedAtSequence) "T32 tampered C-SCALE journal: $($answer[0])"
    [void]$state.Remove('journalSha256')
    Save-BuildSession $state
    $answer=@(Invoke-BuildArguments @('-Complete'))
    Check ($answer[0] -ceq 'FAILED log-evidence-row exception=null lastLog=null' -and
        $null -eq (Get-BuildSession).completedAtSequence) "T32 C-SCALE receipt contradicts legacy row: $($answer[0])"
    'T32 altered C-SCALE row refused by Complete with or without a journal pin'

    # A-7 mutations: refuse a mode-less BUILD; log a pre-run failure; latch before compile; omit failure IDs.
    function Assert-AnswerIds($Answer, $Session, [string]$Code) {
        Check ($Answer.Count -eq 2) 'A-7 every answer must have exactly two lines'
        Check ($Answer[1] -cmatch '^IDS session=([a-f0-9]{32}) run=([a-f0-9]{32}) digest=([a-f0-9]{64})$') 'A-7 IDS line'
        $ids=@{session=$Matches[1];run=$Matches[2];digest=$Matches[3]}
        Check ($ids.session -ceq $Session.id -and $ids.digest -ceq (Get-BuildDigest $Code)) 'A-7 IDs bind session and code'
        $receipt=Read-BuildJson (Join-Path $script:HomePath "$($ids.session)/$($ids.run)/check.result.json")
        Check ($receipt.runId -ceq $ids.run -and $receipt.scriptDigest -ceq $ids.digest) 'A-7 IDs bind check receipt'
        return $ids
    }
    $session=New-TestSession
    [void]$session.Remove('mode')
    Save-BuildSession $session
    $examined=0; $script:RunCalls=0
    [IO.File]::WriteAllText($scriptFile,'compile error')
    $answer=@(Invoke-BuildArguments @('-Write','-Label','compile failure','-Script',$scriptFile))
    $ids=Assert-AnswerIds $answer $session 'compile error'
    $state=Get-BuildSession; $rows=@(Read-BuildLog $state)
    Check ($state.sequence -eq 0 -and $rows.Count -eq 0) 'A-7 pre-run failure must not log or advance sequence'
    Check ($answer[0].StartsWith('FAILED host-check-exit ') -and -not $state.latched -and -not $state.pending -and $script:RunCalls -eq 0) 'A-7 compile failure must not latch or attach'
    $examined++
    $code='SapModel.FrameObj.SetReleases();'
    [IO.File]::WriteAllText($scriptFile,$code)
    $script:FakeMode='releases'
    $answer=@(Invoke-BuildArguments @('-Write','-Label','good','-Script',$scriptFile))
    $script:FakeMode='good'
    $ids=Assert-AnswerIds $answer $session $code
    $state=Get-BuildSession; $rows=@(Read-BuildLog $state)
    Check ($answer[0] -ceq 'OK' -and -not $state.latched -and $script:RunCalls -eq 1 -and $state.sequence -eq 1 -and $rows.Count -eq 1 -and $rows[0].sequence -eq 1 -and $rows[0].runId -ceq $ids.run) 'A-7 good write after compile failure'
    $examined++
    Check ($required.Count -eq 21) 'A-7 required comparison count'
    $compareExamined=0
    foreach ($item in $required) {
        $compareExamined++
        $compareCode="COMPARE $($item.name) examined=$compareExamined different=0"
        [IO.File]::WriteAllText($scriptFile,$compareCode)
        $answer=@(Invoke-BuildArguments @('-Compare',$item.name,'-Script',$scriptFile))
        $ids=Assert-AnswerIds $answer $session $compareCode
        $state=Get-BuildSession; $rows=@(Read-BuildLog $state)
        Check ($answer[0] -ceq 'OK' -and $rows[-1].runId -ceq $ids.run -and $rows[-1].examined -eq $compareExamined -and $rows[-1].different -eq 0) "A-7 required comparison $($item.name)"
        $examined++
    }
    $answer=@(Invoke-BuildArguments @('-Complete'))
    $state=Get-BuildSession; $rows=@(Read-BuildLog $state)
    Check ($answer.Count -eq 2 -and $answer[0] -ceq 'COMPLETE' -and $answer[1] -ceq "IDS session=$($session.id) run=- digest=-") 'A-7 compile failure retry must reach COMPLETE'
    Check ($state.sequence -eq 22 -and $rows.Count -eq 22 -and $script:RunCalls -eq 22 -and ($rows | Where-Object kind -CEQ 'compare' | Measure-Object examined -Sum).Sum -eq 231) 'A-7 completed sequence and comparison examined counts'
    Check (-not $state.Contains('mode')) 'A-7 fixtures keep the completed BUILD mode-less'
    $examined++
    $code='SapModel.View.RefreshView(0, false);'
    [IO.File]::WriteAllText($scriptFile,$code)
    $script:FakeMode='failed-write'
    $answer=@(Invoke-BuildArguments @('-Write','-Label','run failure','-Script',$scriptFile))
    $ids=Assert-AnswerIds $answer $session $code
    $state=Get-BuildSession; $rows=@(Read-BuildLog $state)
    Check ($answer[0].StartsWith('FAILED calls-nonZeroStatus ') -and $state.latched -and -not $state.pending -and $state.sequence -eq 23 -and $rows.Count -eq 23 -and $answer[0].StartsWith($rows[-1].gate + ' ') -and $rows[-1].runId -ceq $ids.run) 'A-7 run failure must latch'
    $examined++
    $script:FakeMode='good'; $session=New-TestSession; $script:RunCalls=0
    $answer=@(Invoke-BuildArguments @('-Check','-Script',$scriptFile))
    $ids=Assert-AnswerIds $answer $session $code
    $state=Get-BuildSession; $rows=@(Read-BuildLog $state)
    $checkFolder=Join-Path $script:HomePath "$($ids.session)/$($ids.run)"
    $request=Read-BuildJson (Join-Path $checkFolder 'check.request.json')
    Check ($answer[0] -ceq 'CHECKED' -and $rows.Count -eq 0 -and $state.sequence -eq 0 -and -not $state.latched -and -not $state.pending -and $script:RunCalls -eq 0) 'A-7 check alone must not log, latch or attach'
    Check (-not (Test-Path (Join-Path $checkFolder 'run.request.json')) -and -not (Test-Path (Join-Path $checkFolder 'run.result.json'))) 'A-7 compile-only artifacts'
    Check (($request.writeFamilies -join ',') -ceq ($session.families -join ',') -and $request.units.force -ceq $session.units.force -and $request.limits.wallClockSec -eq $session.clock) 'A-7 pinned compile families and settings'
    $examined++
    Check ($examined -eq 26) 'A-7 examined count'
    'A-7 latch order and ids: examined=26; compile failure no log/sequence, retry + 21 comparisons COMPLETE (comparison items=231), run failure latched/logged, check no log; IDS=26/26'
    # Check refusals must not create the lock marker; early refusals have no run ids.
    $handle=Enter-BuildLock
    try { $answer=@(Invoke-BuildAnswer 'Check' '' $scriptFile) } finally { $handle.Dispose() }
    Check ($answer.Count -eq 2 -and $answer[0].StartsWith('FAILED one-writer ') -and $answer[1] -ceq "IDS session=$($session.id) run=- digest=-" -and -not (Test-Path (Join-Path $script:HomePath 'lock-refused.latch'))) 'check lock refusal must not latch'
    [IO.File]::WriteAllText($scriptFile,'compile error')
    $answer=@(Invoke-BuildAnswer 'Check' '' $scriptFile)
    $ids=Assert-AnswerIds $answer $session 'compile error'
    Check ($answer[0].StartsWith('FAILED host-check-exit ') -and @(Read-BuildLog (Get-BuildSession)).Count -eq 0 -and -not (Get-BuildSession).latched) 'failed Check no log or latch'
    $session.pins.payload='changed'; Save-BuildSession $session
    $answer=@(Invoke-BuildAnswer 'Check' '' $scriptFile)
    Check ($answer.Count -eq 2 -and $answer[0].StartsWith('FAILED pin-payload ') -and $answer[1] -ceq "IDS session=$($session.id) run=- digest=-") 'Check must enforce session pins'
    'T13 check refusals: examined=3; lock no marker, compile failure no log/latch, changed pin refused; IDS=3/3'
    # Mutation: re-read BUILD_RUNNER_HOME instead of using the single fixed home.
    $savedOverride=$env:BUILD_RUNNER_HOME
    try {
        $env:BUILD_RUNNER_HOME=Join-Path $script:TestRoot 'ignored-override'
        $probe=[powershell]::Create()
        try {
            $homeProbe=@($probe.AddScript('. $args[0]; $script:HomePath').AddArgument((Join-Path $PSScriptRoot 'build-runner.ps1')).Invoke())
            Check ($probe.Streams.Error.Count -eq 0 -and $homeProbe.Count -eq 1) 'isolated home probe'
        } finally { $probe.Dispose() }
        Check ($homeProbe[0] -ceq (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'EtabExtension/build-sessions')) 'environment home override admitted'
    } finally { $env:BUILD_RUNNER_HOME=$savedOverride }
    'T0 fixed home: examined=1; environment override ignored'
    $session=New-TestSession
    $session.modelPath='C:\fixture\model.edb'
    $context=@{fresh=$true;runId='fixture-run';digest=('0'*64)}
    # Mutation: remove any individual gate predicate (each fixture names its own failure).
    $bad=@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'fixtures/results') -Filter 'bad-*.json')
    Check ($bad.Count -eq 33) 'gate predicate fixture count must stay 33'
    foreach ($file in $bad) {
        $fixture=Read-BuildJson $file.FullName
        $candidate=Copy-Value $session
        if ($fixture.pin) { $candidate.pins[$fixture.pin]='changed' }
        Expect-Failure { Assert-BuildGate $fixture.receipt $candidate $fixture.context $fixture.compare } $fixture.predicate
    }
    $good=@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'fixtures/results') -Filter 'good-*.json')
    Check ($good.Count -eq 3) 'good fixture count'
    foreach ($file in $good) { Assert-BuildGate (Read-BuildJson $file.FullName) $session $context $false }
    "T1 gate: examined=$($bad.Count) bad + $($good.Count) good; 33 named failures, 3 OK"
    # Mutation: allow every path ending in .$et.
    $paths=@('C:\fixture\model.$et','C:\elsewhere\model.$et','C:\fixture\another.$et','C:\fixture\model.e2k')
    $passed=0
    foreach ($path in $paths) { if (Test-BuildModelPath $path $session.modelPath) { $passed++ } }
    Check ($paths.Count -eq 4 -and $passed -eq 1) 'path boundary'
    'T2 path: examined=4; 1 pass, 3 refused'
    # Mutation: expose a pass-through parameter. Exercise the raw CLI wrapper and inner binder.
    # Even an admitted argument may only reach state beneath this test root.
    $argumentRunner=Join-Path $script:TestRoot 'argument-runner.ps1'
    $argumentSource=[IO.File]::ReadAllText((Join-Path $PSScriptRoot 'build-runner.ps1'))
    $argumentSource=$argumentSource -replace '(?m)^\$script:HomePath = .*$', ('$script:HomePath = '+"'"+(Join-Path $script:TestRoot 'argument-sessions').Replace("'","''")+"'")
    [IO.File]::WriteAllText($argumentRunner,$argumentSource)
    $arguments=@('Pid','ModelPath','Families','Clock','ResultPath','RunId')
    foreach ($arg in $arguments) {
        $params=@{Write=$true;Script='fixture.cs';Label='fixture'}; $params[$arg]='fixture'
        $answer=@(& $argumentRunner @params)
        Check ($LASTEXITCODE -eq 1 -and $answer.Count -eq 2 -and $answer[0].StartsWith('FAILED arguments ') -and $answer[1] -ceq 'IDS session=- run=- digest=-') "argument $arg admitted"
    }
    Check ($arguments.Count -eq 6) 'argument count'
    'T3 arguments: examined=6; all refused by argument boundary'
    # One contract case: missing, empty and valueless Script all use the two-line boundary.
    $variants=0
    foreach ($mode in @(@('-Check'),@('-Write','-Label','fixture'),@('-Compare','C-STORY'))) {
        foreach ($scriptArgs in @(@(),@('-Script',''),@('-Script'))) {
            $variants++
            $cliArgs=@($mode)+@($scriptArgs)
            $answer=@(& $argumentRunner @cliArgs)
            Check ($LASTEXITCODE -eq 1 -and $answer.Count -eq 2 -and $answer[0].StartsWith('FAILED arguments ') -and $answer[1] -ceq 'IDS session=- run=- digest=-') "A-8 missing/empty Script: $($cliArgs -join ' ')"
        }
    }
    Check ($variants -eq 9 -and -not (Test-Path -LiteralPath (Join-Path $script:TestRoot 'argument-sessions'))) 'A-8 nine variants must not touch session state'
    'A-8 Script arguments: examined=1; missing/empty/valueless Script refused in Check/Write/Compare (variants=9); exit=1; IDS=-/-/-'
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
    try {
        foreach ($compilers in @(@('cargo'),@('rustc'),@('cargo','rustc'))) {
            $script:Compilers=$compilers
            $label=$compilers -join '+'
            try { $admitted=New-TestSession } catch { throw "selftest: Start with ${label}: $($_.Exception.Message)" }
            Check ($admitted.target.pid -eq 100) "Start with $label must bind the ETABS process"
        }
    } finally { $script:Compilers=@() }
    $script:FreeMemoryGb=2
    try { Expect-Failure { New-TestSession } 'free-memory' } finally { $script:FreeMemoryGb=4 }
    'T4 session: examined=8; 4 admitted (no compiler, cargo, rustc, both); 4 refused (ScriptHost: build-process, zero/two ETABS: etabs-count, low memory: free-memory)'
    # Mutation: remove the exclusive file lock or clear a failed-write latch.
    $handle=Enter-BuildLock
    try { Expect-Failure { Invoke-BuildCommand 'Complete' } 'one-writer' } finally { $handle.Dispose() }
    $session=New-TestSession
    $scriptFile=Join-Path $script:TestRoot 'script.cs'
    [IO.File]::WriteAllText($scriptFile,'SapModel.SetModelIsLocked(false);')
    $script:FakeMode='failed-write'
    $failure=Invoke-BuildCommand 'Write' 'fixture' $scriptFile
    Check ($failure -ceq 'FAILED calls-nonZeroStatus') 'failed write should latch'
    Expect-Failure { Invoke-BuildCommand 'Write' 'again' $scriptFile } 'session-latched'
    Expect-Failure { Invoke-BuildCommand 'Complete' } 'session-latched'
    $script:FakeMode='good'
    'T5 one writer: examined=1 lock + 1 latched write + 1 latched completion; all refused'
    # Mutation: drop post-write ordering, or derive required names from the log.
    $session=New-TestSession
    $required=@(Get-BuildRequired)
    Check ($required.Count -eq 21) 'required count'
    $completionCases=@(
        @('omitted','missing-comparison:C-GROUP'),@('skipped-final','comparison-stale:C-STORY'),
        @('zero-examined','comparison-failed:C-STORY'),@('different','comparison-failed:C-STORY'),
        @('unknown','unknown-comparison:C-UNKNOWN'),@('second-write','comparison-stale:C-MASS')
    )
    foreach ($case in $completionCases) { Expect-Failure { Test-BuildCompletion $session (Read-LogFixture $case[0]) $required } $case[1] }
    $session.testSession=$true
    Expect-Failure { Test-BuildCompletion $session (Read-LogFixture 'good') $required } 'test-session'
    $session.testSession=$false
    $comparisonSaved=[IO.File]::ReadAllText($script:ComparisonPath)
    try {
        [IO.File]::AppendAllText($script:ComparisonPath,[Environment]::NewLine)
        Expect-Failure { Test-BuildCompletion $session (Read-LogFixture 'good') $required } 'pin-comparisons'
    } finally { [IO.File]::WriteAllText($script:ComparisonPath,$comparisonSaved) }
    Check ((Test-BuildCompletion $session (Read-LogFixture 'good') $required) -ceq 'COMPLETE') 'good completion'
    Check ($completionCases.Count+3 -eq 9) 'completion case count'
    'T6 completion: examined=9; 8 refused, 1 COMPLETE'
    # Mutation: accept any earlier pass instead of the highest-sequence attempt.
    # The manual model change is intentionally absent from the runner log.
    $stale=@(Read-LogFixture 'stale-success')
    Check ($stale.Count -eq 22 -and @($stale | Where-Object kind -CEQ 'compare').Count -eq 22) 'stale-success compare count'
    Expect-Failure { Test-BuildCompletion $session $stale $required } 'comparison-failed:C-STORY'
    'T6b stale success: examined=1 sequence; compare lines=22; refused C-STORY'
    # Mutation: omit the lock-refusal marker after all comparisons already pass.
    $null=Invoke-BuildCommand 'Start' '' '' $script:FakeModel $script:FakeHost
    foreach ($item in $required) {
        [IO.File]::WriteAllText($scriptFile,"COMPARE $($item.name) examined=1 different=0")
        Check ((Invoke-BuildCommand 'Compare' $item.name $scriptFile) -ceq 'OK') "lock sequence compare $($item.name)"
    }
    $state=Get-BuildSession
    Check ((Test-BuildCompletion $state @(Read-BuildLog $state) $required) -ceq 'COMPLETE') 'lock sequence is ready for completion'
    [IO.File]::WriteAllText($scriptFile,'COMPARE C-STORY examined=1 different=0')
    $handle=Enter-BuildLock
    try {
        Expect-Failure { Invoke-BuildCommand 'Compare' 'C-STORY' $scriptFile } 'one-writer'
        Expect-Failure { Invoke-BuildCommand 'Compare' 'C-STORY' $scriptFile } 'one-writer'
        Expect-Failure { Invoke-BuildCommand 'Write' 'refused' $scriptFile } 'one-writer'
    } finally { $handle.Dispose() }
    Expect-Failure { Invoke-BuildCommand 'Complete' } 'lock-refused.latch'
    Expect-Failure { Invoke-BuildCommand 'Write' 'again' $scriptFile } 'lock-refused.latch'
    Expect-Failure { Invoke-BuildCommand 'Compare' 'C-STORY' $scriptFile } 'lock-refused.latch'
    $null=Invoke-BuildCommand 'Start' '' '' $script:FakeModel $script:FakeHost
    Check (-not (Test-Path -LiteralPath (Join-Path $script:HomePath 'lock-refused.latch'))) 'Start must clear refusal latch'
    Expect-Failure { Invoke-BuildCommand 'Complete' } 'missing-comparison:C-MATERIAL'
    'T6c lock refusal: examined=1 sequence; all 21 pass, C-STORY lock-refused, Complete refused lock-refused.latch; only Start clears'
    # Mutation: send write families with a comparison or accept a mutated comparison result.
    [IO.File]::WriteAllText($scriptFile,'SapModel.SetModelIsLocked(false);')
    $session=New-TestSession; $script:RunCalls=0; $script:CheckCalls=0
    $result=Invoke-BuildCommand 'Compare' 'C-STORY' $scriptFile
    Check ($result -ceq 'FAILED check-receipt' -and $script:RunCalls -eq 0 -and $script:CheckCalls -eq 1 -and $script:SeenFamilies.Count -eq 0) "comparison write must fail before run/attach: $result; runs=$script:RunCalls checks=$script:CheckCalls families=$($script:SeenFamilies.Count)"
    # A passing check with a listed write reaches the independent pre-attach guard.
    $script:FakeMode='passed-write-check'; $script:RunCalls=0
    $result=Invoke-BuildCommand 'Compare' 'C-STORY' $scriptFile
    Check ($result -ceq 'FAILED compare-write-before-attach' -and $script:RunCalls -eq 0) "passed write check attached: $result"
    [IO.File]::WriteAllText($scriptFile,"COMPARE C-STORY examined=1 different=0`n")
    $script:FakeMode='mutated'
    $result=Invoke-BuildCommand 'Compare' 'C-STORY' $scriptFile
    Check ($result.StartsWith('FAILED compare-readOnly') -and $script:SeenFamilies.Count -eq 0) 'mutated comparison'
    $script:FakeMode='good'
    'T7 comparator writes: examined=3; denied check + passed write check refused before attach + mutated receipt refusal'
    $sessionForShape=Copy-Value $session
    $sessionForShape.modelPath='C:\fixture\model.edb'
    # Additional integration: request binding, logging the actual counts, test clock and pins.
    $session=New-TestSession
    $result=Invoke-BuildCommand 'Compare' 'C-STORY' $scriptFile
    Check ($result -ceq 'OK') "read-only compare: $result"
    $session=Get-BuildSession; $rows=@(Read-BuildLog $session)
    Check ($rows.Count -eq 1 -and $rows[0].examined -eq 1 -and $rows[0].different -eq 0) 'comparison counts logged'
    [IO.File]::WriteAllText($scriptFile,"COMPARE C-STORY examined=1 different=1`n")
    Check ((Invoke-BuildCommand 'Compare' 'C-STORY' $scriptFile).StartsWith('FAILED compare-different')) 'mismatch fails'
    $rows=@(Read-BuildLog (Get-BuildSession))
    Check ($rows[-1].different -eq 1 -and $rows[-1].examined -eq 1) 'failed counts retained'
    $session=Start-BuildSession $script:FakeModel $script:FakeHost 1
    Check ($session.testSession -and $session.clock -eq 1) 'test clock'
    'T8 integration: examined=3; good compare, mismatch log, test clock'
    # Mutation: coerce malformed JSON values, or accept an absent required field.
    $shapeSeed=Read-BuildJson (Join-Path $PSScriptRoot 'fixtures/results/good-mutated.json')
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
            try { Assert-BuildGate $receipt $sessionForShape $context $false } catch { $caught=$true }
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
    Expect-Failure { Test-BuildCompletion $session $locked $required } 'comparison-stale:C-MASS'
    # Exercise completion through the same persisted session/log route as the CLI.
    $session.sequence=$locked.Count
    $logPath=Join-Path $script:HomePath "$($session.id)/runs.jsonl"
    [IO.File]::WriteAllLines($logPath,@((Read-LogFixture 'good') | ForEach-Object { $_ | ConvertTo-Json -Compress -Depth 10 }))
    $session.journalSha256=Get-BuildHash $logPath
    Save-BuildSession $session
    Check ((Invoke-BuildCommand 'Complete') -ceq 'COMPLETE') 'persisted completion'
    'T10 unlock and persistence: examined=2; locked model refused, persisted good log COMPLETE'
    # T18 mutation: drop the post-COMPLETE write-member gate and let SetPresentUnits run alongside RefreshView.
    $script:FakeMode='stale-member-policy'
    Expect-Failure { New-TestSession } 'host-policy'
    $script:FakeMode='good'
    Check ($session.pins.memberPolicy -ceq (Get-BuildHash (Join-Path $committedPolicyRoot 'member-policy.v23.json'))) 'T18 member policy hash'
    Check ($session.pins.comparisons -ceq (Get-BuildHash (Join-Path $PSScriptRoot 'required-comparisons.v1.json'))) 'T18 required comparisons hash'
    $state=Get-BuildSession
    $completedAt=$state.completedAtSequence
    Check ($completedAt -eq $state.sequence -and $completedAt -eq $locked.Count) 'T18 COMPLETE must persist its verified sequence'
    $refreshScript=Join-Path $script:TestRoot 'refresh.cs'
    foreach ($method in @('RefreshView','RefreshWindow')) {
        $code=if ($method -ceq 'RefreshView') { 'SapModel.View.RefreshView(0, false);' } else { 'SapModel.View.RefreshWindow(0);' }
        [IO.File]::WriteAllText($refreshScript,$code)
        Check ((Invoke-BuildCommand 'Write' $method $refreshScript) -ceq 'OK') "T18 $method is allowed after COMPLETE"
        $state=Get-BuildSession; $rows=@(Read-BuildLog $state)
        Check ($rows[-1].writeMembers.Count -eq 1 -and $rows[-1].writeMembers[0] -ceq "cView.$method") "T18 $method receipt"
        Check ((Invoke-BuildCommand 'Complete') -ceq 'COMPLETE') "T18 $method must not stale C-*"
    }
    $rows[22].writeMembers+= 'cView.RefreshView'
    Check ((Test-BuildCompletion $state $rows $required) -ceq 'COMPLETE') 'T18 refresh alongside unlock preserves the results exception'
    [IO.File]::WriteAllText($refreshScript,'SapModel.GetModelIsLocked(); SapModel.View.RefreshView(0, false); SapModel.View.RefreshWindow(0);')
    Check ((Invoke-BuildCommand 'Write' 'both refreshes and a read' $refreshScript) -ceq 'OK') 'T18 both refreshes and reads are allowed together'
    [IO.File]::WriteAllText($refreshScript,'SapModel.GetModelIsLocked();')
    Check ((Invoke-BuildCommand 'Write' 'read only' $refreshScript) -ceq 'OK') 'T18 an empty write-member set is allowed'
    $state=Get-BuildSession
    $logBefore=[IO.File]::ReadAllText($logPath)
    $runsBefore=$script:RunCalls
    $refusals=@(
        @{mode='Write';name='mixed';code='SapModel.SetPresentUnits(eUnits.kip_ft_F); SapModel.View.RefreshView(0, false);';verdict='FAILED complete-write-before-attach:cSapModel.SetPresentUnits'}
        @{mode='Write';name='other family';code='SapModel.SetModelIsLocked(false);';verdict='FAILED complete-write-before-attach:cSapModel.SetModelIsLocked'}
        @{mode='Check';name='';code='SapModel.SetPresentUnits(eUnits.kip_ft_F);';verdict='FAILED complete-write-before-attach:cSapModel.SetPresentUnits'}
        @{mode='Compare';name='C-STORY';code='compile error';verdict='FAILED host-check-exit'}
    )
    foreach ($attempt in $refusals) {
        [IO.File]::WriteAllText($refreshScript,$attempt.code)
        $answer=@(Invoke-BuildAnswer $attempt.mode $attempt.name $refreshScript)
        $ids=Assert-AnswerIds $answer $session $attempt.code
        Check ($answer[0].StartsWith($attempt.verdict + ' ')) "T18 expected $($attempt.verdict), got $($answer[0])"
        Check (-not (Test-Path (Join-Path $script:HomePath "$($ids.session)/$($ids.run)/run.request.json"))) 'T18 refusal must precede the run request'
    }
    $handle=Enter-BuildLock
    try { Expect-Failure { Invoke-BuildCommand 'Write' 'contended' $refreshScript } 'one-writer' } finally { $handle.Dispose() }
    $after=Get-BuildSession
    Check ($script:RunCalls -eq $runsBefore -and $after.sequence -eq $state.sequence -and
        $after.completedAtSequence -eq $completedAt -and -not $after.pending -and -not $after.latched -and
        [IO.File]::ReadAllText($logPath) -ceq $logBefore -and
        -not (Test-Path -LiteralPath (Join-Path $script:HomePath 'lock-refused.latch'))) 'T18 refusals must leave COMPLETE and its log intact'
    Check ((Invoke-BuildCommand 'Complete') -ceq 'COMPLETE') 'T18 session is still COMPLETE after refusals'
    'T18 persisted completion: examined=11; old host refused, four read/refresh runs accepted, mixed unlock exempt, five post-COMPLETE attempts refused without run or latch'
    # T19 mutation: ignore failed comparisons logged after the saved COMPLETE sequence.
    [IO.File]::WriteAllText($scriptFile,'COMPARE C-STORY examined=1 different=1')
    $answer=@(Invoke-BuildArguments @('-Compare','C-STORY','-Script',$scriptFile))
    $state=Get-BuildSession; $rows=@(Read-BuildLog $state)
    Check ($answer[0].StartsWith('FAILED compare-different') -and $answer[0].StartsWith($rows[-1].gate + ' ') -and
        $rows[-1].different -eq 1 -and $rows[-1].sequence -gt $completedAt) 'T19 post-COMPLETE failed comparison must be logged'
    $afterFailedCompare=$state.completedAtSequence
    # Recreate a session saved by the old runner, which kept the completion marker.
    $state.completedAtSequence=$completedAt
    Save-BuildSession $state
    $answer=@(Invoke-BuildArguments @('-Complete'))
    Check ($answer[0].StartsWith('FAILED comparison-failed:C-STORY ')) 'T19 post-COMPLETE failed compare must make -Complete refuse'
    $state=Get-BuildSession
    Check ($null -eq $state.completedAtSequence -and $null -eq $afterFailedCompare -and
        $state.sequence -eq $rows.Count -and -not $state.pending -and -not $state.latched) 'T19 failed compare and -Complete must persist revocation without latching'
    Expect-Failure { Invoke-BuildCommand 'Complete' } 'comparison-failed:C-STORY'
    [IO.File]::WriteAllText($scriptFile,'COMPARE C-STORY examined=1 different=0')
    Check ((Invoke-BuildCommand 'Compare' 'C-STORY' $scriptFile) -ceq 'OK') 'T19 rerun failed comparison'
    Check ((Invoke-BuildCommand 'Complete') -ceq 'COMPLETE') 'T19 passing retry must restore COMPLETE'
    $state=Get-BuildSession
    Check ($state.completedAtSequence -eq $state.sequence -and $state.sequence -gt $rows.Count) 'T19 restored completion must persist the new verified sequence'
    'T19 latest comparison: examined=1 post-COMPLETE mismatch; refusal and revocation persisted, passing retry restored COMPLETE'
    # T24 mutations: a diag row credits, refreshes or revokes a comparison; diag arms write families;
    # diag output is dropped from the receipt; a crash with pending=true does not block the next run.
    $state=Get-BuildSession; $completedAt=$state.completedAtSequence; $seqBefore=$state.sequence; $examined=0
    [IO.File]::WriteAllText($scriptFile,'DIAG {"keys":["A","B"]}')
    $answer=@(Invoke-BuildArguments @('-Diag','-Script',$scriptFile))
    $state=Get-BuildSession; $rows=@(Read-BuildLog $state)
    $receipt=Read-BuildJson (Join-Path $script:HomePath "$($state.id)/$($rows[-1].runId)/run.result.json")
    Check ($answer[0] -ceq 'OK' -and $receipt.stdout -ceq '{"keys":["A","B"]}' -and $rows[-1].kind -ceq 'diag' -and
        $state.sequence -eq $seqBefore+1 -and $state.completedAtSequence -eq $completedAt -and
        -not $state.latched -and -not $state.pending -and @($script:SeenFamilies).Count -eq 0) "T24 diag OK keeps completion: $($answer[0])"; $examined++
    Check ((Invoke-BuildCommand 'Complete') -ceq 'COMPLETE') 'T24 a diag row after COMPLETE keeps every comparison fresh'; $examined++
    $runsBefore=$script:RunCalls
    [IO.File]::WriteAllText($scriptFile,'SapModel.SetModelIsLocked(false);')
    $answer=@(Invoke-BuildArguments @('-Diag','-Script',$scriptFile))
    $after=Get-BuildSession
    Check ($answer[0].StartsWith('FAILED ') -and $script:RunCalls -eq $runsBefore -and -not $after.latched -and
        $after.sequence -eq $state.sequence -and $after.completedAtSequence -eq $completedAt) "T24 diag with a write member never attaches: $($answer[0])"; $examined++
    Expect-Failure { Invoke-BuildCommand 'Diag' 'C-STORY' $scriptFile } 'diag-name'; $examined++
    $session=New-TestSession
    [IO.File]::WriteAllText($scriptFile,'DIAG {}')
    Check ((Invoke-BuildCommand 'Diag' '' $scriptFile) -ceq 'OK') 'T24 diag on a fresh session'; $examined++
    $required=@(Get-BuildRequired)
    Expect-Failure { Invoke-BuildCommand 'Complete' } "missing-comparison:$($required[0].name)"; $examined++
    $request=Read-BuildJson (Join-Path $script:HomePath "$($session.id)/$((@(Read-BuildLog (Get-BuildSession)))[-1].runId)/run.request.json")
    Check ($request.limits.maxAnalysisRuns -eq 0 -and @($request.writeFamilies).Count -eq 0) 'T24 diag has no solve budget and no write families'; $examined++
    # A forged diag row that names a comparison and passes must not stand in for it.
    $state=Get-BuildSession
    $forged=@(for ($i=0; $i -lt $required.Count; $i++) {
        @{sequence=$i+1;kind='compare';name=$required[$i].name;gate='OK';examined=1;different=0}
    })
    $story=[Array]::FindIndex([object[]]$forged,[Predicate[object]]{ param($r) $r.name -ceq 'C-STORY' })
    $forged[$story]=@{sequence=$story+1;kind='diag';name='C-STORY';gate='OK';examined=1;different=0}
    Expect-Failure { Test-BuildCompletion $state $forged $required } 'missing-comparison:C-STORY'; $examined++
    $handle=Enter-BuildLock
    try { Expect-Failure { Invoke-BuildCommand 'Diag' '' $scriptFile } 'one-writer' } finally { $handle.Dispose() }
    Check (-not (Test-Path -LiteralPath (Join-Path $script:HomePath 'lock-refused.latch'))) 'T24 diag contention leaves no refusal latch'; $examined++
    $state=Get-BuildSession; $state.pending=$true; Save-BuildSession $state
    [IO.File]::WriteAllText($scriptFile,'COMPARE C-STORY examined=1 different=0')
    foreach ($mode in @('Write','Compare','Diag')) {
        $name=switch ($mode) { 'Write' { 'after crash' } 'Compare' { 'C-STORY' } default { '' } }
        $answer=@(Invoke-BuildAnswer $mode $name $scriptFile)
        Check ($answer[0].StartsWith('FAILED session-latched ')) "T24 $mode after a crash with pending=true must be refused: $($answer[0])"; $examined++
    }
    Check ($examined -eq 12) "T24 examined $examined"
    'T24 diag: examined=12; zero solve budget, forged diag row never credits, contention without latch, no credit, no refresh, no revocation, stdout kept in the receipt, never attaches a write, crash with pending blocks Write/Compare/Diag'
    # Mutation: accept a string as the check's Boolean success flag, then attach.
    $session=New-TestSession; $script:FakeMode='malformed-check'; $script:RunCalls=0
    $result=Invoke-BuildCommand 'Compare' 'C-STORY' $scriptFile
    Check ($result -ceq 'FAILED receipt-shape' -and $script:RunCalls -eq 0) "malformed check attached: $result"
    $script:FakeMode='good'
    'T11 check shape: examined=1; malformed success flag refused before run'
    # Mutation: leave a successful write latched, or omit its executed write member.
    $session=New-TestSession
    [IO.File]::WriteAllText($scriptFile,'SapModel.SetModelIsLocked(false);')
    Check ((Invoke-BuildCommand 'Write' 'unlock' $scriptFile) -ceq 'OK') 'good write'
    $session=Get-BuildSession; $rows=@(Read-BuildLog $session)
    Check (-not $session.latched -and -not $session.pending -and $rows.Count -eq 1 -and $rows[0].unlocked -and $rows[0].writeMembers.Count -eq 1 -and $rows[0].writeMembers[0] -ceq 'cSapModel.SetModelIsLocked') 'unlock receipt log'
    'T12 successful write: examined=1; unlatched with executed unlock member logged'
    # Mutation T15: drop grid from the write intent sent to check or run.
    $session=New-TestSession
    $script:FakeMode='grid-add'
    $code='// Synthetic Grid Lines add and read-back'
    [IO.File]::WriteAllText($scriptFile,$code)
    $answer=@(Invoke-BuildArguments @('-Write','-Label','grid add','-Script',$scriptFile))
    $ids=Assert-AnswerIds $answer $session $code
    $state=Get-BuildSession; $rows=@(Read-BuildLog $state)
    Check ($answer[0] -ceq 'OK' -and -not $state.latched -and -not $state.pending -and $rows.Count -eq 1 -and $rows[0].runId -ceq $ids.run -and $rows[0].writeMembers.Count -eq 2) "T15 Grid Lines write: $($answer[0])"
    'T15 Grid Lines write: examined=1; check and run carry grid intent, applied/read-back receipt accepted'
    # T16 mutations: accept the previous table policy at Start, or omit a table's family from write intent.
    $script:FakeMode='stale-table-policy'
    Expect-Failure { New-TestSession } 'host-policy'
    $script:FakeMode='auto-seismic-edit'
    $session=New-TestSession
    Check ($session.pins.tablePolicy -ceq (Get-BuildHash (Join-Path $committedPolicyRoot 'table-policy.v23.json'))) 'T16 table policy hash'
    $code='// Synthetic ASCE 7-16 seismic drift row edit and read-back'
    [IO.File]::WriteAllText($scriptFile,$code)
    $answer=@(Invoke-BuildArguments @('-Write','-Label','auto seismic edit','-Script',$scriptFile))
    $ids=Assert-AnswerIds $answer $session $code
    $state=Get-BuildSession; $rows=@(Read-BuildLog $state)
    Check ($answer[0] -ceq 'OK' -and -not $state.latched -and -not $state.pending -and $rows.Count -eq 1 -and $rows[0].runId -ceq $ids.run -and $rows[0].writeMembers.Count -eq 2) "T16 ASCE 7-16 write: $($answer[0])"
    'T16 ASCE 7-16 drift: examined=2; stale host refused, check and run carry loadPattern intent with applied/read-back receipt'
    foreach ($mode in @('definition-edit','assignment-edit','uniform-load-set-add')) {
        $script:FakeMode=$mode
        $session=New-TestSession
        $code="// Synthetic $mode and read-back"
        [IO.File]::WriteAllText($scriptFile,$code)
        $answer=@(Invoke-BuildArguments @('-Write','-Label',$mode,'-Script',$scriptFile))
        $ids=Assert-AnswerIds $answer $session $code
        $state=Get-BuildSession; $rows=@(Read-BuildLog $state)
        Check ($answer[0] -ceq 'OK' -and -not $state.latched -and -not $state.pending -and $rows.Count -eq 1 -and $rows[0].runId -ceq $ids.run -and $rows[0].writeMembers.Count -eq 2) "T17 ${mode}: $($answer[0])"
    }
    # Mutation: accept a uniform load set assignment receipt without read-back.
    $script:FakeMode='uniform-load-set-no-readback'
    $session=New-TestSession
    $answer=@(Invoke-BuildArguments @('-Write','-Label','uniform load set missing read-back','-Script',$scriptFile))
    Check ($answer[0].StartsWith('FAILED table-readBack ')) "T17 missing read-back: $($answer[0])"
    'T17 table classes: examined=4; intent and applied/read-back receipts required'
    # T20 mutations: latch a clean r7 receipt, skip counting restored units or erase the refusal details.
    $script:FakeMode='good'
    $session=New-TestSession
    foreach ($item in $required) {
        [IO.File]::WriteAllText($scriptFile,"COMPARE $($item.name) examined=1 different=0")
        Check ((Invoke-BuildCommand 'Compare' $item.name $scriptFile) -ceq 'OK') "T20 compare $($item.name)"
    }
    $cleanCases=@(
        @{mode='refusal-table-r7';code='// Grid Lines';reason='unknownGridSystem';field='Name';row='Name=G1'}
        @{mode='refusal-table-restored-units';code='SapModel.SetPresentUnits(eUnits.kip_ft_F);';reason='trustedReadFailed';field='Story';row='unavailable'}
        @{mode='refusal-member';code='// Delete selected objects';reason='namedTargetsRequired';field='ItemType';row='unavailable'}
    )
    $count=0
    foreach ($case in $cleanCases) {
        $script:FakeMode=$case.mode
        [IO.File]::WriteAllText($scriptFile,$case.code)
        $answer=@(Invoke-BuildArguments @('-Write','-Label',$case.mode,'-Script',$scriptFile))
        $ids=Assert-AnswerIds $answer $session $case.code
        $state=Get-BuildSession; $rows=@(Read-BuildLog $state)
        $count++
        $row=$rows[-1]
        $prefix='REFUSED-NO-CHANGE reason="{0}" field="{1}" row="{2}"' -f $case.reason,$case.field,$case.row
        Check ($answer[0].StartsWith($prefix) -and $answer[0].Contains(" count=$count exception=") -and
            $row.runId -ceq $ids.run -and $row.gate -ceq 'REFUSED-NO-CHANGE' -and $row.refusalCount -eq $count -and
            $row.refusal.reason -ceq $case.reason -and $row.refusal.field -ceq $case.field -and
            -not $state.latched -and -not $state.pending) "T20 clean $($case.mode): $($answer[0])"
    }
    Check ((Invoke-BuildCommand 'Complete') -ceq 'COMPLETE') 'T20 clean refusals must preserve all earlier comparisons'

    # T21 mutations: forgive an apply, truncated trace, model write, unaccounted write,
    # caught or uncaught exception, inconsistent counts, failed unit restore, un-restorable application write or changed file.
    foreach ($case in @(
        @{mode='applied';code='// Apply'},@{mode='truncated';code='// Truncated'},
        @{mode='model-family';code='SapModel.SetModelIsLocked(false);'},
        @{mode='exception';code='// Throw'},@{mode='unrestored';code='// Units'},
        @{mode='caught-exception';code='// Catch an exception after the guard'},
        @{mode='r9';code='SapModel.SetPresentUnits(eUnits.kip_ft_F); // Later cage refusal'},
        @{mode='read-status-overflow';code='// Five read statuses for four reads'},
        @{mode='aggregate-read-status-overflow';code='// Aggregate read statuses exceed reads'},
        @{mode='duplicate-read-status';code='// Duplicate status line within the read count'},
        @{mode='missing-read-statuses';code='// Only status reads are possible'},
        @{mode='completed-count';code='// Fewer completions than entries'},
        @{mode='trace-count';code='// Fewer trace receipts than entries'},
        @{mode='access-count';code='// Read plus write counts differ from entries'},
        @{mode='over-receipt-cap';code='// More entries than the requested trace cap'},
        @{mode='raised-receipt-cap-and-counts';code='// Raised receipt cap masks too many entries'},
        @{mode='mismatched-receipt-cap';code='// Receipt cap differs even though counts fit'},
        @{mode='member-sequence';receipt='refusal-member-sequence';code='// Claimed dispatch after a latched selected-object refusal'},
        @{mode='changed-file';code='// File'},@{mode='no-attestation';code='// Legacy receipt'},
        @{mode='unaccounted-write';code='// Unknown write'},
        @{mode='refresh';code='SapModel.View.RefreshView(0, false);'}
    )) {
        $session=New-TestSession
        $script:FakeMode=$case['receipt'] ?? "refusal-table-$($case.mode)"
        [IO.File]::WriteAllText($scriptFile,$case.code)
        $answer=@(Invoke-BuildArguments @('-Write','-Label',$case.mode,'-Script',$scriptFile))
        $state=Get-BuildSession; $rows=@(Read-BuildLog $state)
        Check ($answer[0].StartsWith('FAILED outcome-class ') -and $state.latched -and -not $state.pending -and
            $rows.Count -eq 1 -and $answer[0].StartsWith($rows[0].gate + ' ')) "T21 $($case.mode) must latch: $($answer[0])"
        Expect-Failure { Invoke-BuildCommand 'Write' 'retry' $scriptFile } 'session-latched'
    }

    # T22 mutation: allow a fourth refusal or reset the persisted tally after a successful write.
    $session=New-TestSession
    for ($count=1; $count -le 4; $count++) {
        $script:FakeMode='refusal-table-r7'
        [IO.File]::WriteAllText($scriptFile,'// Refused Grid Lines')
        $answer=@(Invoke-BuildArguments @('-Write','-Label','guard','-Script',$scriptFile))
        $state=Get-BuildSession; $rows=@(Read-BuildLog $state)
        Check ($rows[-1].refusalCount -eq $count -and -not $state.pending) "T22 logged count $count"
        if ($count -lt 4) {
            Check ($answer[0].StartsWith('REFUSED-NO-CHANGE ') -and -not $state.latched) "T22 clean refusal $count"
            $script:FakeMode='good'
            [IO.File]::WriteAllText($scriptFile,'SapModel.SetModelIsLocked(false);')
            Check ((Invoke-BuildCommand 'Write' 'corrected' $scriptFile) -ceq 'OK') "T22 next write after refusal $count"
        } else {
            Check ($answer[0].StartsWith('FAILED refusal-limit ') -and $state.latched) 'T22 fourth refusal must latch'
            Expect-Failure { Invoke-BuildCommand 'Write' 'retry' $scriptFile } 'session-latched'
        }
    }
    # Mutations: skip family invalidation for a newly admitted setter, or treat an unmapped write as a read.
    $required=@(Get-BuildRequired)
    foreach ($case in @(@{mode='releases';stale='C-ASSIGNMENT';family='frameObject'},@{mode='unmapped';stale='C-MATERIAL';family='model'})) {
        $session=New-TestSession
        $script:FakeMode=$case.mode
        [IO.File]::WriteAllText($scriptFile,'// typed write fixture')
        Check ((Invoke-BuildCommand 'Write' 'family mutation' $scriptFile) -ceq 'OK') "write fixture $($case.mode)"
        $write=@(Read-BuildLog (Get-BuildSession))[-1]
        Check ($write.writeFamilies.Count -eq 1 -and $write.writeFamilies[0] -ceq $case.family) "write family $($case.mode)"
        $rows=@(foreach ($comparison in $required) {
            if ($case.mode -ceq 'unmapped' -or $comparison.name -ceq 'C-ASSIGNMENT') {
                @{kind='compare';name=$comparison.name;gate='OK';examined=1;different=0}
            }
        })
        if ($case.mode -ceq 'releases') {
            $before=@('C-MATERIAL','C-ASSIGNMENT')
            $rows=@($before | ForEach-Object { @{kind='compare';name=$_;gate='OK';examined=1;different=0} }) + @($write) +
                @($required | Where-Object { $_.name -cnotin $before } | ForEach-Object { @{kind='compare';name=$_.name;gate='OK';examined=1;different=0} })
        } else { $rows+=,$write }
        for ($index=0; $index -lt $rows.Count; $index++) { $rows[$index].sequence=$index+1 }
        Expect-Failure { Test-BuildCompletion $session $rows $required } "comparison-stale:$($case.stale)"
        if ($case.mode -ceq 'unmapped') {
            foreach ($comparison in $required) {
                $pair=@(
                    @{kind='compare';name=$comparison.name;gate='OK';examined=1;different=0;sequence=1}
                    @{kind='write';gate='OK';sequence=2;writeMembers=$write.writeMembers;writeFamilies=$write.writeFamilies}
                )
                Expect-Failure { Test-BuildCompletion $session $pair @($comparison) } "comparison-stale:$($comparison.name)"
            }
        }
    }

    # r10 replay: a script exception after a read can be released only with the full no-change proof.
    $session=New-TestSession
    [IO.File]::WriteAllText($scriptFile,'// read, then throw from script')
    for ($count=1; $count -le 4; $count++) {
        $script:FakeMode=if ($count -eq 2) { 'refusal-table-r7' } else { 'script-throw' }
        $answer=Invoke-BuildCommand 'Write' 'r10' $scriptFile
        $session=Get-BuildSession
        $row=@(Read-BuildLog $session)[-1]
        Check ($row['refusalCount'] -eq $count) "r10 shares the refusal counter at $count ($answer)"
        if ($count -ne 2) {
            Check ($answer.Contains('System.InvalidOperationException') -and $answer.Contains(('X'*500)) -and
                -not $answer.Contains('TRUNCATE-ME') -and $answer.Contains('lastLog="read auto wind"')) "r10 diagnostic $count"
        }
        if ($count -lt 4) {
            $expected=if ($count -eq 2) { 'REFUSED-NO-CHANGE ' } else { 'NO-CHANGE (thrown) ' }
            Check ($answer.StartsWith($expected) -and -not $session.latched -and -not $session.pending) "r10 release $count"
        } else {
            Check ($answer.StartsWith('FAILED refusal-limit ') -and $session.latched) 'r10 fourth refusal latches'
        }
    }
    foreach ($mode in @('script-throw-after-write','script-throw-bad-restore','script-throw-truncated')) {
        $session=New-TestSession
        $script:FakeMode=$mode
        $answer=Invoke-BuildCommand 'Write' 'unsafe throw' $scriptFile
        $session=Get-BuildSession
        Check ($answer.StartsWith('FAILED ') -and $answer.Contains('System.InvalidOperationException') -and
            $answer.Contains('lastLog="read auto wind"') -and $session.latched) "r10 proof rejected for $mode"
    }
    # Mutations: require a script throw to report a COM exception, prefer a script
    # throw over a postflight COM fault, drop HRESULT, or pass the unbounded message.
    foreach ($mode in @('postflight-com-failure','script-throw-postflight-com-failure')) {
        $session=New-TestSession
        $script:FakeMode=$mode
        $answer=Invoke-BuildCommand 'Write' 'postflight fault' $scriptFile
        $session=Get-BuildSession
        Check ($answer.StartsWith('FAILED outcome-class ') -and $answer.Contains('System.Runtime.InteropServices.COMException') -and
            $answer.Contains('"hResult":"0x80010105"') -and $answer.Contains(('R'*500)) -and
            -not $answer.Contains('TRUNCATE-ME') -and $answer.Contains('lastLog="read auto wind"') -and $session.latched) "postflight details for $mode ($answer)"
        Check ($answer.Contains('scriptException=') -eq ($mode -clike 'script-throw-*')) "independent script exception for $mode"
    }
    # Mutation: validate a signed HRESULT as a nonnegative receipt count.
    $session=New-TestSession
    $script:FakeMode='refusal-table-com-failure'
    $answer=Invoke-BuildCommand 'Write' 'trusted read fault' $scriptFile
    $session=Get-BuildSession
    Check ($answer.StartsWith('REFUSED-NO-CHANGE ') -and $answer.Contains('"hResult":"0x80010105"') -and
        $answer.Contains('System.Runtime.InteropServices.COMException') -and -not $session.latched) "trusted read details ($answer)"
    'T23 family freshness and r10 throw proof passed'
    'T20-T22 guard refusals: clean r7, restored units and selected-object field stay fresh; later exceptions and inconsistent receipts latch; fourth clean refusal latches'

    # r15(a) mutations: latch a clean read-status run, credit it as a write, or reset/split the refusal tally.
    $session=New-TestSession
    $script:FakeMode='good'
    [IO.File]::WriteAllText($scriptFile,'COMPARE C-STORY examined=1 different=0')
    Check ((Invoke-BuildCommand 'Compare' 'C-STORY' $scriptFile) -ceq 'OK') 'r15 comparison before read-status run'
    [IO.File]::WriteAllText($scriptFile,'if (false) SapModel.Analyze.RunAnalysis(); // two table reads')
    $script:FakeMode='read-status'
    $answer=@(Invoke-BuildAnswer 'Write' 'two failed reads' $scriptFile)
    $session=Get-BuildSession
    $rows=@(Read-BuildLog $session)
    $statuses='cDatabaseTables.GetTableForDisplayArray | Story Definitions | 7; cDatabaseTables.GetTableForEditingArray | Grid Definitions - Grid Lines | -3'
    Check ($answer[0].StartsWith("NO-CHANGE read-status $statuses") -and $answer[0].Contains('count=1') -and
        -not $session.latched -and -not $session.pending -and $rows[-1].gate -ceq 'NO-CHANGE read-status' -and
        $rows[-1].refusalCount -eq 1 -and $rows[-1].writeMembers.Count -eq 0 -and
        $rows[-1].writeFamilies.Count -eq 0) "r15 harmless reads: $($answer[0])"
    $requiredStory=@(Get-BuildRequired | Where-Object name -CEQ 'C-STORY')
    Check ((Test-BuildCompletion $session $rows $requiredStory) -ceq 'COMPLETE') 'r15 read-status run must preserve earlier comparison'
    $script:FakeMode='good'
    [IO.File]::WriteAllText($scriptFile,'SapModel.SetModelIsLocked(false);')
    Check ((Invoke-BuildCommand 'Write' 'real write after reads' $scriptFile) -ceq 'OK') 'r15 next write must be allowed'
    [IO.File]::WriteAllText($scriptFile,'// two table reads')
    foreach ($count in 2..4) {
        $script:FakeMode=if ($count -eq 2) { 'script-throw' } else { 'read-status' }
        $answer=Invoke-BuildCommand 'Write' 'shared limit' $scriptFile
        $session=Get-BuildSession
        $row=@(Read-BuildLog $session)[-1]
        Check ($row.refusalCount -eq $count -and $session.latched -eq ($count -eq 4)) "r15 shared refusal limit $count"
    }
    Check ($answer.StartsWith('FAILED refusal-limit count=4')) 'r15 fourth refusal must fail'

    # r15(b,c,d) mutations: forgive a dispatched write, accept a missing status row, accept changed/unavailable
    # hashes or invalid completion evidence, or bury the failing members and keys behind the script log.
    $latchedModes=@('read-status-write','read-status-write-counter','read-status-return-code-write',
            'read-status-trace-write','read-status-unlisted','read-status-missing-return-code','read-status-missing-per-call-status',
            'read-status-changed','read-status-unchecked','read-status-truncated',
            'read-status-trace-incomplete','read-status-call-incomplete','read-status-call-threw',
            'read-status-script-threw','read-status-table-guard')
    foreach ($mode in $latchedModes) {
        $session=New-TestSession
        $script:FakeMode=$mode
        $code=switch -CaseSensitive ($mode) {
            'read-status-write' { 'SapModel.SetModelIsLocked(false); // two table reads' }
            'read-status-return-code-write' { 'if (false) SapModel.Analyze.RunAnalysis(); // two table reads' }
            default { '// two table reads' }
        }
        [IO.File]::WriteAllText($scriptFile,$code)
        try { $answer=Invoke-BuildCommand 'Write' $mode $scriptFile }
        finally { [IO.File]::WriteAllText($script:FakeModel,'fixture') }
        $session=Get-BuildSession
        $row=@(Read-BuildLog $session)[-1]
        $expectedStatuses=switch -CaseSensitive ($mode) {
            'read-status-trace-write' { $statuses.Replace('cDatabaseTables.GetTableForEditingArray','cFile.Save') }
            'read-status-missing-per-call-status' { 'cDatabaseTables.GetTableForDisplayArray | Story Definitions | 7 (+1 more calls)' }
            default { $statuses }
        }
        Check ($row.gate.StartsWith('FAILED ') -and $answer.StartsWith("$($row.gate) $expectedStatuses exception=") -and
            $answer.Contains('lastLog=') -and $answer.Length -lt 1500 -and
            $session.latched -and -not $session.pending) "r15 $mode must fail and latch with statuses first: $answer"
        Expect-Failure { Invoke-BuildCommand 'Write' 'retry' $scriptFile } 'session-latched'
    }
    # Mutation: omit counts beyond the display cap, emit unbounded keys or drop legacy host statuses.
    $many=@(foreach ($i in 1..10) { @{member="member$i";key=('K'*200);code=$i} })
    $details=Format-BuildFailureDetails @{observed=@{nonZeroStatuses=$many;calls=@{nonZeroStatus=10}}}
    Check ($details.StartsWith(" member1 | $('K'*93)... | 1") -and $details.Contains('member8 |') -and
        -not $details.Contains('member9 |') -and $details.EndsWith('(+2 more calls)')) 'r15 bounded status details'
    $details=Format-BuildFailureDetails @{observed=@{returnCodes=@(@{member='legacy.member';code=7;count=1})}}
    Check ($details -ceq ' legacy.member | 7') 'r15 legacy status details'
    "r15 read status: 1 harmless run, 1 successful retry, 3 shared-limit runs, $($latchedModes.Count) latched failures, 2 diagnostic controls"
    # Mutations: replace an existing pin, accept invalid geometry, trust source SHA instead of hashing,
    # run without the pin, skip persisted receipt binding at completion, or allow late registration.
    $script:FakeMode='good'
    $null=Invoke-BuildCommand 'Start' '' '' $script:FakeModel $script:FakeHost
    $inputPath=Join-Path $script:TestRoot 'geometry.json'
    $sources=@(foreach ($name in @('workbook.xlsx','plan.3dm','template.EDB')) {
        $path=Join-Path $script:TestRoot $name
        [IO.File]::WriteAllText($path,$name)
        @{path=$name;sha256=(Get-BuildHash $path)}
    })
    $input=@{sources=$sources;units=@{length='ft';force='kip'};stories=@();grids=@();
        columns=@(@{id='C1';story='L1';x=12.5;y=4;section='R1';angle=0});walls=@();
        slabs=@(@{story='L1';polygon=@(@(1,2),@(3,4),@(5,6))});materials=@();sections=@();loads=@{};extra=@{}}
    $invalid=@(
        @('{}','inputs-schema:$.sources'),
        @('{"sources":[],"units":{"length":"ft"}}','inputs-schema:units.force'),
        @('{"sources":[],"units":{"length":"ft","force":"kip"},"wrong":[]}','inputs-schema:unknown-top-level-key'),
        @('{"sources":[],"units":{"length":"ft","force":"kip"},"extra":{"number":1e500}}','inputs-schema:$.extra.number:finite'),
        @('{"sources":[],"units":{"length":"ft","force":"kip"},"grids":{}}','inputs-schema:$.grids'),
        @('{"sources":[],"units":{"length":"ft","force":"kip"},"columns":[{"id":"C1"}]}','inputs-schema:columns[].story'),
        @('{"sources":[],"units":{"length":"ft","force":"kip"},"slabs":[{"story":"L1","polygon":[[0]]}]}','inputs-schema:slabs[].polygon[]'),
        @('{"sources":[],"units":{"length":"ft","force":"kip"},"units":{"length":"m","force":"kN"}}','inputs-schema:$:duplicate')
    )
    foreach ($case in $invalid) {
        [IO.File]::WriteAllText($inputPath,$case[0])
        Expect-Failure { Invoke-BuildCommand 'Inputs' '' $inputPath } $case[1]
    }
    $badSources=Copy-Value $input
    $badSources.sources[0].sha256='0'*64
    Save-BuildJson $inputPath $badSources
    Expect-Failure { Invoke-BuildCommand 'Inputs' '' $inputPath } 'inputs-source-digest'
    Save-BuildJson $inputPath $input
    $originalBytes=[IO.File]::ReadAllBytes($inputPath)
    $registered=@(Invoke-BuildArguments @('-Inputs',$inputPath))
    Check ($registered.Count -eq 3 -and $registered[0] -ceq 'INPUTS') "registration verdict ($registered)"
    $state=Get-BuildSession
    $digest=Get-BuildHash $inputPath
    Check ($state.inputs.sha256 -ceq $digest -and $state.inputs.size -eq $originalBytes.Length -and
        (Get-BuildHash $state.inputs.path) -ceq $digest) 'record digest, byte count and exact copy'
    Check ($state.inputs.sources.Count -eq 3) 'all three source digests recorded'
    foreach ($source in $state.inputs.sources) {
        Check ([IO.Path]::IsPathFullyQualified($source.path) -and $source.sha256 -ceq (Get-BuildHash $source.path)) 'verified source path and digest'
    }
    Check (((Invoke-BuildArguments @('-Inputs',$inputPath))[0]) -ceq 'INPUTS') 'same bytes are idempotent'
    [IO.File]::AppendAllText($inputPath,' ')
    Expect-Failure { Invoke-BuildCommand 'Inputs' '' $inputPath } 'inputs-already-registered'
    [IO.File]::WriteAllBytes($inputPath,$originalBytes)
    Check ((Invoke-BuildCommand 'Write' 'input-backed write' $scriptFile) -ceq 'OK') 'write uses registered input'
    foreach ($item in $required) {
        [IO.File]::WriteAllText($scriptFile,"COMPARE $($item.name) examined=1 different=0")
        Check ((Invoke-BuildCommand 'Compare' $item.name $scriptFile) -ceq 'OK') "input-backed comparison $($item.name)"
    }
    $completion=@(Invoke-BuildArguments @('-Complete'))
    Check ($completion.Count -eq 3 -and $completion[0] -ceq 'COMPLETE' -and $completion[2].StartsWith('INPUTS ')) "input completion verdict ($completion)"
    $handover=$completion[2].Substring(7) | ConvertFrom-Json -AsHashtable
    Check ($handover.sha256 -ceq $digest -and $handover.path -ceq $state.inputs.path) 'input handover projection'
    $state=Get-BuildSession
    $rows=@(Read-BuildLog $state)
    Check ($rows.Count -eq 22 -and @($rows | Where-Object { $_.inputsSha256 -ceq $digest }).Count -eq 22) 'all write and comparison rows bind the input digest'
    $runFolder=Join-Path $script:HomePath "$($state.id)/$($rows[0].runId)"
    foreach ($filename in @('check.result.json','run.result.json')) {
        $receiptPath=Join-Path $runFolder $filename
        $receipt=Read-BuildJson $receiptPath
        Check ($receipt.inputsSha256 -ceq $digest) "$filename carries the digest"
        $receiptBytes=[IO.File]::ReadAllBytes($receiptPath)
        $receipt.inputsSha256='0'*64
        Save-BuildJson $receiptPath $receipt
        $predicate=if ($filename -ceq 'run.result.json') { 'log-evidence-receipt' } else { 'receipt-inputs-digest' }
        Expect-Failure { Invoke-BuildCommand 'Complete' } $predicate
        [IO.File]::WriteAllBytes($receiptPath,$receiptBytes)
    }
    [IO.File]::AppendAllText($state.inputs.path,' ')
    Expect-Failure { Invoke-BuildCommand 'Complete' } 'pin-inputs'
    [IO.File]::WriteAllBytes($state.inputs.path,$originalBytes)
    Check ((Invoke-BuildCommand 'Complete') -ceq 'COMPLETE') 'restored pin and receipts complete'
    $null=Invoke-BuildCommand 'Start' '' '' $script:FakeModel $script:FakeHost
    Check ((Invoke-BuildCommand 'Write' 'legacy write' $scriptFile) -ceq 'OK') 'legacy write still works'
    Expect-Failure { Invoke-BuildCommand 'Inputs' '' $inputPath } 'inputs-before-first-write'
    $script:FakeMode='legacy-host'
    $null=Invoke-BuildCommand 'Start' '' '' $script:FakeModel $script:FakeHost
    Expect-Failure { Invoke-BuildCommand 'Inputs' '' $inputPath } 'host-inputs-unsupported'
    Check ((Invoke-BuildCommand 'Write' 'legacy host write' $scriptFile) -ceq 'OK') 'legacy host can run without inputs'
    'Input record: 8 schema refusals, 3 source hashes verified, 22 bound runs and completion refuses either receipt digest mismatch'

    $solveCode='SapModel.Analyze.RunAnalysis();'
    $dormantFlag='if (false) SapModel.Analyze.SetRunCaseFlag("RSA-X", true);'
    $setter='SapModel.FrameObj.SetSection("F1", "S1");'
    $scaleMember='cCaseResponseSpectrum.SetLoads'
    $scaleJob='analyze/scripts/apply-scale.cs'
    $runJob='analyze/scripts/run-cases.cs'
    $compareJob='analyze/scripts/scale.compare.cs'
    $rowsText=@(
        '["RSA-X",0,"U1","SPEC","Global","0","1","2","X"]',
        '["RSA-Y",0,"U2","SPEC",null,"0","2","4","Y"]'
    )
    $decl='var factors = new (string Case, int Term, string Load, string Function, string System, string Angle, string Current, string New, string Axis)[] { ("RSA-X", 0, "U1", "SPEC", "Global", "0", "1", "2", "X"), ("RSA-Y", 0, "U2", "SPEC", null, "0", "2", "4", "Y") };'
    $scaleCode="// BEGIN DATA`n$decl`n// END DATA`nSapModel.LoadCases.ResponseSpectrum.SetLoads();"
    $mismatch=(($rowsText | ForEach-Object { "SCALE-FACTOR $_" }) -join "`n") + "`nCOMPARE C-SCALE examined=4 different=2"
    $script:LockedApplyOutput=(($rowsText | ForEach-Object { "APPLIED-SCALE $_" }) -join "`n") + "`nREADBACK C-CASE examined=2 different=0"

    # T25 mutation: trust a later live unlock over the journal, or skip checking an inline model write.
    New-TestLockedSession
    $state=Get-BuildSession
    $before=$script:RunCalls
    Check ((Invoke-TestLockedJob 'Write' 'live unlocked read' 'SapModel.GetModelIsLocked();') -ceq 'OK') 'T25 unlocked live observation'
    $unlocked=@(Read-BuildLog (Get-BuildSession))[-1]
    Check $unlocked.unlocked 'T25 fixture observed live unlocked'
    foreach ($case in @(
        @($setter,'cFrameObj.SetSection'),
        @('SapModel.SetModelIsLocked(false);','cSapModel.SetModelIsLocked'),
        @('SapModel.DatabaseTables.SetTableForEditingArray();','cDatabaseTables.SetTableForEditingArray'),
        @($scaleCode,$scaleMember)
    )) {
        Assert-TestLockedRefusal { Invoke-TestLockedJob 'Write' 'inline' $case[0] } $case[1] 'T25 inline post-solve setter dispatch'
    }
    Check ((Invoke-TestLockedJob 'Check' '' $setter) -ceq 'CHECKED' -and $script:RunCalls -eq ($before+1)) 'T25 Check remains observational'
    'T25 journal survives live unlock and blocks inline setter, unlock, table edit and raw scale before attach'

    # Mutations: skip the rollback gate or remove the mode check around the post-solve guard.
    $started=@(Invoke-BuildArguments @('-Start','-ModelPath',$script:FakeModel,'-ScriptHostPath',$script:FakeHost,'-SessionMode','existing-model'))
    $state=Get-BuildSession
    Check ($started[0] -ceq 'STARTED' -and $state.mode -ceq 'existing-model') 'explicit existing-model session start'
    $rollbackNames=@('ETABEXT_EXPECTED_WRITE_SESSION','ETABEXT_EXISTING_MODEL_ROLLBACK_SESSION',
        'ETABEXT_EXISTING_MODEL_ROLLBACK_PATH','ETABEXT_EXISTING_MODEL_ROLLBACK_SHA256')
    $previousRollback=@{}
    foreach ($envName in $rollbackNames) {
        $previousRollback[$envName]=[Environment]::GetEnvironmentVariable($envName)
        [Environment]::SetEnvironmentVariable($envName,$null)
    }
    try {
        $env:ETABEXT_EXISTING_MODEL_ROLLBACK_SESSION=$null
        $calls=$script:RunCalls
        Expect-Failure { Invoke-TestLockedJob 'Write' 'before save' $setter } 'rollback-version-required'
        Check ($script:RunCalls -eq $calls) 'rollback refusal never attaches'

        New-TestLockedSession
        $state=Get-BuildSession
        $state.completedAtSequence=$state.sequence
        Save-BuildSession $state
        $calls=$script:RunCalls
        $answer=Invoke-TestLockedJob 'Write' 'build after completion' $setter
        Check ($answer.StartsWith('FAILED complete-write-before-attach:') -and $script:RunCalls -eq $calls) 'completed build still refuses repair'

        # Seed the same verified prior-solve journal into the existing-model test lane.
        $state.mode='existing-model'
        Save-BuildSession $state
        $env:ETABEXT_EXISTING_MODEL_ROLLBACK_SESSION='0'*32
        Expect-Failure { Invoke-TestLockedJob 'Write' 'foreign save' $setter } 'rollback-version-required'
        Check ($script:RunCalls -eq $calls) 'another session cannot arm the write'
        $env:ETABEXT_EXISTING_MODEL_ROLLBACK_SESSION=$state.id

        # Mutations: treat missing mode as existing-model or ignore the session,
        # path or content binding. The foreign EDB has the same bytes.
        $oldMode=$state.mode
        $state.mode=$null
        Save-BuildSession $state
        Expect-Failure { Invoke-TestLockedJob 'Write' 'invalid mode' $setter } 'session-mode'
        [void]$state.Remove('mode')
        Save-BuildSession $state
        Expect-Failure { Invoke-TestLockedJob 'Write' 'missing mode' $setter } 'rollback-version-required'
        $env:ETABEXT_EXISTING_MODEL_ROLLBACK_SESSION=$null
        $state.completedAtSequence=$null
        Save-BuildSession $state
        foreach ($repair in @($setter, 'SapModel.SetModelIsLocked(false);')) {
            $answer=Invoke-TestLockedJob 'Write' 'legacy repair after solve' $repair
            Check ($answer.StartsWith('FAILED post-analysis-write') -and $script:RunCalls -eq $calls) 'mode-less BUILD rejects repair and unlock after solve'
            $state=Get-BuildSession
            if ($state.latched) { $state.latched=$false; Save-BuildSession $state }
        }
        $env:ETABEXT_EXISTING_MODEL_ROLLBACK_SESSION=$state.id
        $state.mode=$oldMode
        Save-BuildSession $state
        $env:ETABEXT_EXPECTED_WRITE_SESSION='0'*32
        Expect-Failure { Invoke-TestLockedJob 'Write' 'different session' $setter } 'write-session-changed'
        $env:ETABEXT_EXPECTED_WRITE_SESSION=$state.id
        $foreign=Join-Path $script:TestRoot 'foreign.edb'
        [IO.File]::Copy($state.modelPath,$foreign,$true)
        $env:ETABEXT_EXISTING_MODEL_ROLLBACK_PATH='\\?\'+$foreign
        $env:ETABEXT_EXISTING_MODEL_ROLLBACK_SHA256=Get-BuildHash $foreign
        Expect-Failure { Invoke-TestLockedJob 'Write' 'foreign model' $setter } 'rollback-model-path-mismatch'
        $env:ETABEXT_EXISTING_MODEL_ROLLBACK_PATH='\\?\'+$state.modelPath
        $env:ETABEXT_EXISTING_MODEL_ROLLBACK_SHA256='0'*64
        Expect-Failure { Invoke-TestLockedJob 'Write' 'foreign bytes' $setter } 'rollback-model-hash-mismatch'
        Check ($script:RunCalls -eq $calls) 'identity refusals never attach'
        $env:ETABEXT_EXISTING_MODEL_ROLLBACK_SHA256=Get-BuildHash $state.modelPath
        $answer=Invoke-TestLockedJob 'Write' 'repair after solve' $setter
        Check ($answer -ceq 'OK' -and $script:RunCalls -eq ($calls+1)) "saved existing-model repair dispatches: $answer"
        $last=@(Read-BuildLog (Get-BuildSession))[-1]
        $request=Read-BuildJson (Join-Path $script:HomePath "$($state.id)/$($last.runId)/run.request.json")
        Check ($request.analysisAdmission.phase -ceq 'existingModel' -and $request.limits.maxAnalysisRuns -eq 1) 'repair uses the existing-model host scope'
        # Mutation: check the rollback only before compiling the script.
        $modelBytes=[IO.File]::ReadAllBytes($state.modelPath)
        $script:FakeMode='rollback-replaced-after-check'
        try {
            $answer=Invoke-TestLockedJob 'Write' 'replaced before attach' $setter
            Check ($answer.StartsWith('FAILED rollback-model-hash-mismatch') -and
                $script:RunCalls -eq ($calls+1)) 'model replaced during compile never attaches'
        } finally {
            $script:FakeMode='good'
            [IO.File]::WriteAllBytes($state.modelPath,$modelBytes)
        }

        # Mutations: compare the literal input path, skip either identity check,
        # or open the name again for SHA-256. The compile-barrier case retargets
        # the junction to identical bytes. The open-handle case uses other bytes.
        foreach ($when in @('before-check','after-check','after-open')) {
            $env:ETABEXT_EXPECTED_WRITE_SESSION=$null
            $env:ETABEXT_EXISTING_MODEL_ROLLBACK_SESSION=$null
            New-TestLockedSession
            $state=Get-BuildSession
            $state.mode='existing-model'
            $original=Join-Path $script:TestRoot "rollback-original-$when"
            $script:RollbackForeign=Join-Path $script:TestRoot "rollback-foreign-$when"
            $script:RollbackJunction=Join-Path $script:TestRoot "rollback-alias-$when"
            [void][IO.Directory]::CreateDirectory($original)
            [void][IO.Directory]::CreateDirectory($script:RollbackForeign)
            foreach ($target in @($original,$script:RollbackForeign)) {
                [IO.File]::Copy($script:FakeModel,(Join-Path $target 'model.edb'))
            }
            if ($when -ceq 'after-open') {
                [IO.File]::AppendAllText((Join-Path $script:RollbackForeign 'model.edb'),'other bytes')
            }
            $state.modelPath=Join-Path $script:RollbackJunction 'model.edb'
            Save-BuildSession $state
            $first=if ($when -ceq 'before-check') { $script:RollbackForeign } else { $original }
            $null=New-Item -ItemType Junction -Path $script:RollbackJunction -Target $first
            $env:ETABEXT_EXPECTED_WRITE_SESSION=$state.id
            $env:ETABEXT_EXISTING_MODEL_ROLLBACK_SESSION=$state.id
            $env:ETABEXT_EXISTING_MODEL_ROLLBACK_PATH='\\?\'+(Join-Path $original 'model.edb')
            $env:ETABEXT_EXISTING_MODEL_ROLLBACK_SHA256=Get-BuildHash $state.modelPath
            $calls=$script:RunCalls
            $checks=$script:CheckCalls
            try {
                if ($when -ceq 'before-check') {
                    Expect-Failure { Invoke-TestLockedJob 'Write' 'junction retargeted' $setter } 'rollback-model-path-mismatch'
                    Check ($script:CheckCalls -eq $checks) 'retarget before compile never checks'
                } else {
                    $script:FakeMode=if ($when -ceq 'after-open') { 'rollback-junction-after-open' } else { 'rollback-junction-after-check' }
                    $answer=Invoke-TestLockedJob 'Write' 'junction retargeted after compile' $setter
                    Check ($answer.StartsWith('FAILED rollback-model-path-mismatch') -and
                        $script:CheckCalls -eq ($checks+1)) "retarget $when fails at the second check: $answer"
                }
                Check ($script:RunCalls -eq $calls) 'retargeted junction never attaches'
            } finally {
                $script:FakeMode='good'
                [IO.Directory]::Delete($script:RollbackJunction)
            }
        }
    } finally {
        foreach ($envName in $rollbackNames) {
            [Environment]::SetEnvironmentVariable($envName,$previousRollback[$envName])
        }
    }

    # T30 mutation: fail open when an OK solve row is relabeled diag.
    foreach ($legacy in @($false,$true)) {
        New-TestLockedSession
        Check ((Invoke-TestLockedJob 'Diag' '' 'SapModel.GetModelIsLocked();') -ceq 'OK') 'T30 later unlocked observation'
        $state=Get-BuildSession; $rows=@(Read-BuildLog $state)
        Check ($rows[0].gate -ceq 'OK' -and $rows[0].kind -ceq 'write' -and $rows[0].analysisRuns -eq 1 -and
            $rows[1].unlocked) 'T30 fixture has a successful solve followed by an unlocked observation'
        $journal=Join-Path $script:HomePath "$($state.id)/runs.jsonl"
        if ($legacy) {
            [void]$state.Remove('journalSha256')
            Save-BuildSession $state
        }
        $journalBytes=[IO.File]::ReadAllBytes($journal)
        Check (@(Read-BuildLog $state -VerifyEvidence).Count -eq 2) 'T30 intact journal and receipts can replay'
        $rows[0].kind='diag'
        [IO.File]::WriteAllLines($journal,@($rows | ForEach-Object { $_ | ConvertTo-Json -Compress -Depth 10 }))
        $calls=$script:RunCalls
        $predicate=if ($legacy) { 'log-analysis' } else { 'log-evidence-journal' }
        foreach ($code in @($setter,$solveCode,'SapModel.View.RefreshView();')) {
            Expect-Failure { Invoke-TestLockedJob 'Write' 'tampered journal' $code } $predicate
        }
        Check ($script:RunCalls -eq $calls) 'T30 tampered solve evidence must never attach a write'
        if (-not $legacy) {
            [IO.File]::WriteAllBytes($journal,$journalBytes)
            $receiptPath=Join-Path $script:HomePath "$($state.id)/$($rows[0].runId)/run.result.json"
            $receipt=Read-BuildJson $receiptPath
            $receipt.observed.modelIsLocked=$false
            Save-BuildJson $receiptPath $receipt
            Expect-Failure { Invoke-TestLockedJob 'Write' 'receipt mismatch' $setter } 'log-evidence-receipt'
            Check ($script:RunCalls -eq $calls) 'T30 altered receipt must never attach a write'
        }
    }
    'T30 altered solve row and contradictory receipt refused before run, including legacy journal replay'

    # T33 mutation: allow a receipt id to appear twice in legacy replay.
    New-TestLockedSession
    Check ((Invoke-TestLockedJob 'Diag' '' 'SapModel.GetModelIsLocked();') -ceq 'OK') 'T33 later unlocked DIAG'
    $state=Get-BuildSession
    [void]$state.Remove('journalSha256')
    Save-BuildSession $state
    $rows=@(Read-BuildLog $state -VerifyEvidence)
    Check ($rows.Count -eq 2 -and $rows[0].analysisRuns -eq 1 -and $rows[1].kind -ceq 'diag' -and
        $rows[1].unlocked -and $rows[0].runId -cne $rows[1].runId) 'T33 verified solve followed by distinct unlocked DIAG'
    $rows[0]=Copy-Value $rows[1]
    $rows[0].sequence=1
    $journal=Join-Path $script:HomePath "$($state.id)/runs.jsonl"
    [IO.File]::WriteAllLines($journal,@($rows | ForEach-Object { $_ | ConvertTo-Json -Compress -Depth 10 }))
    $calls=$script:RunCalls
    Expect-Failure { Invoke-TestLockedJob 'Write' 'replaced legacy solve' $setter } 'log-evidence-duplicate-run'
    Check ($script:RunCalls -eq $calls) 'T33 duplicate DIAG must never reopen writes'
    'T33 legacy replay refused a solve row replaced by the later unlocked DIAG receipt'

    # T26 mutations: accept label, changed render/input/sequence, wrong session, superseded or unbound comparison, or forged factors.
    New-TestLockedSession -CatalogueSolve
    Check ((Invoke-TestLockedJob 'Compare' 'C-SCALE' $mismatch).StartsWith('FAILED compare-different ')) 'T26 inline compare mismatch fixture'
    Assert-TestLockedRefusal { Invoke-TestLockedJob 'Write' 'scale' $scaleCode $scaleJob } $scaleMember 'T26 accept unbound comparison'
    Check ((Invoke-TestLockedJob 'Compare' 'C-SCALE' $mismatch $compareJob).StartsWith('FAILED compare-different ')) 'T26 authentic compare mismatch'
    Assert-TestLockedRefusal { Invoke-TestLockedJob 'Write' $scaleJob $scaleCode } $scaleMember 'T26 label as authority'
    foreach ($key in @('digest','inputsSha256','session','sequence')) {
        Assert-TestLockedRefusal {
            Invoke-TestLockedJob 'Write' 'scale' $scaleCode $scaleJob { param($binding) $binding[$key]='0' }
        } $scaleMember "T26 changed binding $key"
    }
    Assert-TestLockedRefusal {
        Invoke-TestLockedJob 'Write' 'scale' ($scaleCode.Replace('"4"','"9"')) $scaleJob
    } $scaleMember 'T26 plan mismatches render'
    Check ((Invoke-TestLockedJob 'Compare' 'C-SCALE' 'COMPARE C-SCALE examined=3 different=0' $compareJob) -ceq 'OK') 'T26 newer comparison succeeds'
    Assert-TestLockedRefusal { Invoke-TestLockedJob 'Write' 'scale' $scaleCode $scaleJob } $scaleMember 'T26 stale C-SCALE'
    'T26 authentic comparison and exact render required; changed code/input SHA, sequence, session, stale or fabricated evidence refused'

    # T27 mutations: count cases as executions, allow replay after apply/crash, or grant a solve without matching read-back.
    New-TestLockedSession
    $null=Invoke-TestLockedJob 'Compare' 'C-SCALE' $mismatch $compareJob
    $answer=Invoke-TestLockedJob 'Write' 'scale' $scaleCode $scaleJob
    Check ($answer -ceq 'OK') "T27 genuine multi-case apply: $answer"
    Assert-TestLockedRefusal { Invoke-TestLockedJob 'Write' 'scale again' $scaleCode $scaleJob } $scaleMember 'T27 replay after success'
    foreach ($failure in @('locked-crash','locked-readback-mismatch')) {
        New-TestLockedSession
        $null=Invoke-TestLockedJob 'Compare' 'C-SCALE' $mismatch $compareJob
        $script:FakeMode=$failure
        $answer=Invoke-TestLockedJob 'Write' 'scale' $scaleCode $scaleJob
        $state=Get-BuildSession
        Check ($answer.StartsWith('FAILED') -and $state.latched -and $null -ne $state['scaleAttempt']) "T27 $failure consumed before host and kept latch: $answer"
        $calls=$script:RunCalls
        Expect-Failure { Invoke-TestLockedJob 'Write' 'scale retry' $scaleCode $scaleJob } 'session-latched'
        Expect-Failure { Invoke-TestLockedJob 'Write' 'final solve' $solveCode } 'session-latched'
        Check ($script:RunCalls -eq $calls) "T27 $failure dispatched a retry"
    }
    'T27 multi-case success, consumed startup/crash, matching locked read-back required and no replay'

    # T28 mutations: admit an extra solve without scale, remove the verified rerun exception, or allow a third solve.
    New-TestLockedSession -CatalogueSolve
    Assert-TestLockedRefusal { Invoke-TestLockedJob 'Write' 'unearned solve' $solveCode } 'cAnalyze.RunAnalysis' 'T28 second solve without apply'
    $null=Invoke-TestLockedJob 'Compare' 'C-SCALE' $mismatch $compareJob
    $answer=Invoke-TestLockedJob 'Write' 'scale' $scaleCode $scaleJob
    Check ($answer -ceq 'OK') "T28 scale control: $answer"
    Assert-TestLockedRefusal { Invoke-TestLockedJob 'Write' 'fake rerun' ($dormantFlag+$solveCode) } 'cAnalyze.SetRunCaseFlag' 'T28 dormant setter without bound rerun'
    $answer=Invoke-TestLockedJob 'Write' 'catalogue rerun' ($dormantFlag+$solveCode) $runJob
    Check ($answer -ceq 'OK') "T28 bound catalogue dormant setter: $answer"
    Assert-TestLockedRefusal { Invoke-TestLockedJob 'Write' 'third solve' $solveCode $runJob } 'cAnalyze.RunAnalysis' 'T28 third solve'
    'T28 second solve needs apply, bound dormant setter accepted, third solve refused'

    # T31 mutation: consume finalSolveAttempt on a proven zero-write final-solve refusal.
    New-TestLockedSession
    $null=Invoke-TestLockedJob 'Compare' 'C-SCALE' $mismatch $compareJob
    Check ((Invoke-TestLockedJob 'Write' 'scale for retry' $scaleCode $scaleJob) -ceq 'OK') 'T31 scale control'
    $script:FakeMode='locked-final-refusal'
    $rerun=$dormantFlag+$solveCode
    $answer=Invoke-TestLockedJob 'Write' 'zero-write final solve refusal' $rerun $runJob
    $state=Get-BuildSession
    Check ($answer.StartsWith('NO-CHANGE read-status') -and -not $state.latched -and
        $null -eq $state['finalSolveAttempt']) "T31 consume on refusal - $answer"
    $script:FakeMode='locked-fixture'
    $answer=Invoke-TestLockedJob 'Write' 'final solve retry' $rerun $runJob
    $state=Get-BuildSession; $row=@(Read-BuildLog $state)[-1]
    Check ($answer -ceq 'OK' -and $row.analysisRuns -eq 1 -and
        $state.finalSolveAttempt -ceq $row.runId) "T31 one retry admitted and consumed: $answer"
    Assert-TestLockedRefusal { Invoke-TestLockedJob 'Write' 'extra retry' $solveCode } 'cAnalyze.RunAnalysis' 'T31 additional retry'

    New-TestLockedSession
    $null=Invoke-TestLockedJob 'Compare' 'C-SCALE' $mismatch $compareJob
    Check ((Invoke-TestLockedJob 'Write' 'scale for failed final solve' $scaleCode $scaleJob) -ceq 'OK') 'T31 failure control'
    $script:FakeMode='locked-final-executed-failure'
    $answer=Invoke-TestLockedJob 'Write' 'executed final solve failure' $rerun $runJob
    $state=Get-BuildSession
    Check ($answer.StartsWith('FAILED calls-nonZeroStatus') -and $state.latched -and
        $null -ne $state['finalSolveAttempt']) "T31 executed final solve remains consumed: $answer"
    Expect-Failure { Invoke-TestLockedJob 'Write' 'failed final solve retry' $rerun $runJob } 'session-latched'
    'T31 proven zero-write refusal permits one successful retry; an executed failure stays consumed'

    # T29 mutations: preserve old C-CASE after analysis, disturb Results or DIAG credit, or clear a nonzero write latch.
    $script:FakeMode='locked-fixture'
    $session=New-TestSession
    $required=@(Get-BuildRequired)
    foreach ($item in $required) {
        $null=Invoke-TestLockedJob 'Compare' $item.name "COMPARE $($item.name) examined=1 different=0"
    }
    $answer=Invoke-TestLockedJob 'Write' 'first solve' $solveCode
    Check ($answer -ceq 'OK') "T29 solve control: $answer"
    foreach ($item in ($required | Where-Object { $_.results })) {
        $null=Invoke-TestLockedJob 'Compare' $item.name "COMPARE $($item.name) examined=1 different=0"
    }
    Expect-Failure { Invoke-BuildCommand 'Complete' } 'comparison-stale:C-CASE'
    $null=Invoke-TestLockedJob 'Compare' 'C-CASE' 'COMPARE C-CASE examined=1 different=0'
    Check ((Invoke-TestLockedJob 'Diag' '' 'DIAG COMPARE C-CASE examined=1 different=1') -ceq 'OK') 'T29 DIAG after solve'
    Check ((Invoke-BuildCommand 'Complete') -ceq 'COMPLETE') 'T29 refreshed Results and C-CASE survive DIAG'
    Check ((Invoke-TestLockedJob 'Write' 'refresh' 'SapModel.View.RefreshView();') -ceq 'OK') 'T29 view refresh remains available after COMPLETE'
    Check ((Invoke-BuildCommand 'Complete') -ceq 'COMPLETE') 'T29 view refresh preserves completion'
    $script:FakeMode='read-status'
    $answer=Invoke-TestLockedJob 'Write' 'failed read plus view write' 'SapModel.View.RefreshView();'
    Check ($answer.StartsWith('FAILED calls-nonZeroStatus') -and (Get-BuildSession).latched) "T29 failed status after executed view write keeps latch: $answer"
    'T29 C-CASE invalidation, Results/DIAG/COMPLETE credit and nonzero write latch'

    "PASS: offline self-test; assertions=$script:Assertions; ETABS starts=0; live attaches=0; real ScriptHost calls=0"
} catch {
    Write-Output "FAIL $($_.Exception.Message)"
    Write-Output $_.ScriptStackTrace
    exit 1
} finally {
    # Delete only the verified, unique test folder under the OS temporary directory.
    $resolved=[IO.Path]::GetFullPath($script:TestRoot)
    $temporary=[IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\','/')+[IO.Path]::DirectorySeparatorChar
    if ($resolved.StartsWith($temporary,[StringComparison]::OrdinalIgnoreCase) -and
        [IO.Path]::GetFileName($resolved).StartsWith('build-runner-test-') -and
        (Test-Path -LiteralPath $resolved -PathType Container)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
