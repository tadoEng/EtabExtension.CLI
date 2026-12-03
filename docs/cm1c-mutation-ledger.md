# CM-1c mutation ledger (run pipeline, card §6 and checkpoint A3)

Date: 2026-12-03. Base: 51ddda5 (#49 after the Sol r1 fold). No ETABS was started, and no cargo ran. Every run uses
the fake ETABS (`EtabExtension.ScriptHost.FakeEtabs` plus the tests' `FakeWorld`).

## Method

This is the same driver as `docs/cm1a-mutation-ledger.md` and `docs/cm1b-mutation-ledger.md`. Each mutation ran
on its own:

1. Copy the target file aside.
2. Apply the textual change. The driver refuses an anchor that does not match exactly once.
3. Run `dotnet test EtabExtension.ScriptHost.Tests --filter FullyQualifiedName~<test>`.
4. Restore the file from the copy, never with `git checkout`.
5. Compare the sha256 with the hash taken before the mutation.

The input perturbations in the tests (a wrong pid, a planted DLL, another open file, a bad request) are NEGATIVE
FIXTURES, not mutations. They are labelled so in each test's summary.

## Totals

- **Runs:** 34 (19 at CM-1c, 13 for the Sol r1 fold, 2 for the Sol r2 fold below).
- **Caught:** 34.
- **Surviving:** 0.
- **Restored byte-exact:** 34 of 34.

**Coverage:**

- Every A3 test has at least one implementation mutation: T9, T10, T11, T12 (4 runs), T13 (2), T14, T16 (4),
  T17, T19 (2) and T22 (2).
- The T16 runs are the card's 4 mutations for that test.

## Runs

| Run | Test | Function | Mutation | Verdict | How it failed | sha256 (16) |
| --- | --- | --- | --- | --- | --- | --- |
| C1 | T9 `the_wrong_pid_start_time_or_path_runs_nothing` | `RunPipeline.TargetMatches` | a pid-only target check (start time and path ignored) | CAUGHT | "other start time" runs to `readOnly`; attached | 660d8e0c7181ce0f |
| C2 | T10 `the_api_dll_must_sit_beside_the_target_exe` | `RequestValidator.Validate` | accept an API DLL from any folder | CAUGHT | exit 0, not 2: the planted DLL is accepted | 3c3eb840102473fd |
| C3 | T11 `the_wrong_model_file_is_uncertain_and_runs_nothing` | `RunPipeline.EtabsSteps (step 9)` | attach to whatever file is open (skip the step 9 comparison) | CAUGHT | the script's calls reach the fake (`get_FrameObj`, `Count`) | 660d8e0c7181ce0f |
| C4 | T12 `units_are_required_set_echoed_and_restored` | `RunPipeline.EtabsSteps (step 11 get)` | skip the status check of the unit GET | CAUGHT | "get status" runs to `readOnly` | 660d8e0c7181ce0f |
| C5 | T12 `units_are_required_set_echoed_and_restored` | `RunPipeline.EtabsSteps (step 11 set)` | skip the status check of the unit SET (run the script anyway) | CAUGHT | "set status" runs to `readOnly` | 660d8e0c7181ce0f |
| C6 | T12 `units_are_required_set_echoed_and_restored` | `RunPipeline.EtabsSteps (step 13)` | skip the status check of the unit RESTORE | CAUGHT | a restore status of 9 gives `readOnly` | 660d8e0c7181ce0f |
| C7 | T12 `units_are_required_set_echoed_and_restored` | `RunPipeline.EtabsSteps (step 11 set)` | run the script on assumed units (no SetPresentUnits_2) | CAUGHT | "clean": the units are set after the script ran (no set before the first script call) | 660d8e0c7181ce0f |
| C8 | T13 `a_dialog_stops_the_run_and_reports_title_and_text` | `StaRunner.Run` | keep running past a dialog (the watcher ignores the probe) | CAUGHT | the dialog run ends `uncertain / incompleteCall` after the fake's 60 s release, not `dialog` | 2aa48c9f4222c649 |
| C9 | T13 `a_dialog_stops_the_run_and_reports_title_and_text` | `Win32DialogProbe` | answer the dialog (a PostMessage WM_CLOSE in the probe) | CAUGHT | the scan finds `PostMessage` in `Win32DialogProbe.cs` | 808a4bf09bdd34c7 |
| C10 | T14 `a_timeout_is_uncertain_and_the_result_is_written` | `StaRunner.Run` | killed = stopped: wait for the thread without the wall clock | CAUGHT | the hang ends `uncertain / incompleteCall` after the fake's 60 s release, not `timeout` | 2aa48c9f4222c649 |
| C11 | T16 `the_class_table_is_exact` | `Classifier.Classify` | classify a caught ETABS exception from thrown only (ignore the Threw receipts) | CAUGHT | "caught ETABS exception" is `mutated` | 0571334d223a327f |
| C12 | T16 `the_class_table_is_exact` | `RunPipeline.EtabsSteps (step 12)` | read a script's own throw as uncertain | CAUGHT | "mutated + script throw" is `uncertain / incompleteCall` | 660d8e0c7181ce0f |
| C13 | T16 `the_class_table_is_exact` | `Classifier.Classify` | class a read run mutated | CAUGHT | "readOnly" is `mutated` | 0571334d223a327f |
| C14 | T16 `the_class_table_is_exact` | `Classifier.Classify` | class a guard trip compileFailed | CAUGHT | "table guard trip" is `compileFailed` with `attached == true` | 0571334d223a327f |
| C15 | T17 `claims_are_never_evidence` | `RunPipeline.Build` | promote claims into observed (a claim becomes a return-code line) | CAUGHT | `observed` differs: a `returnCodes` line named `frames` | 660d8e0c7181ce0f |
| C16 | T19 `attaching_is_flushed_before_the_first_com_call` | `RunPipeline.Execute / EtabsSteps` | flush attaching after the attach | CAUGHT | "read": `attaching` at index 5, the first COM call at index 2 | 660d8e0c7181ce0f |
| C17 | T19 `attaching_is_flushed_before_the_first_com_call` | `Cli.Reject` | exit 2 without the rejected line | CAUGHT | the bad request's stdout has no last line (`IndexOutOfRangeException` at `lines[^1]`) | f951a565a29892fe |
| C18 | T22 `host_com_dispatch_stays_inside_the_seven_member_allow_list` | `ComSession.Table` | add an 8th entry (cFile.Save) to the dispatch table | CAUGHT | `Table.Count` 8, not 7 | 4717604f0b4fdde5 |
| C19 | T22 `host_com_dispatch_stays_inside_the_seven_member_allow_list` | `ComSession.DispatchByName` | dispatch a caller-supplied member name without the table | CAUGHT | `cFile.Save` is dispatched (`TargetException`), not refused | 4717604f0b4fdde5 |

## Notes

- **C8 and C10** take about 60 s each. With the watcher disabled, the run waits until the fake releases its
  blocked call at the end of the 60 s cap. The class is then `incompleteCall`, so the test fails on the class.
- **C17** fails on the test's own indexing (`lines[^1]` of an empty stdout), before the `rejected` assertion.
  It is still a red run: without the `rejected` line, no bad request passes this test.

## Sol r1 fold (CM1-C1)

Base: f85a674 plus the fold, before its commit. The same driver and method. The tests are `RunClosureTests` F1-F5.
13 runs, 13 caught, 13 restored byte-exact.

| # | Test | File (where) | Mutation | Verdict | First failure | sha256 (16) |
| --- | --- | --- | --- | --- | --- | --- |
| C20 | F1 `a_call_that_returns_after_the_run_closed_changes_nothing` | `ComSession.cs` (Dispatch) | host dispatch skips the run's admission | CAUGHT | attach: a COM call after the late return: [cOAPI.get_SapModel,cSapModel.GetModelFilename] | 792ccb53463afde6 |
| C21 | F1 `a_call_that_returns_after_the_run_closed_changes_nothing` | `Receipts.cs` (Admit) | receipts admit a script call after the run closed | CAUGHT | script dispatch: a COM call after the late return: [cSapModel.get_FrameObj,cFrameObj.Count] | 88c7be31bc946fae |
| C22 | F1 `a_call_that_returns_after_the_run_closed_changes_nothing` | `Receipts.cs` (IObserveSink.Done) | receipts accept a late completion | CAUGHT | Assert.Equal() Failure: Values differ Expected: Pending Actual: Returned | 88c7be31bc946fae |
| C23 | F1 `a_call_that_returns_after_the_run_closed_changes_nothing` | `RunPipeline.cs` (Close) | the abandoned snapshot keeps unitsRestored | CAUGHT | Assert.Null() Failure: Value is not null Expected: null Actual: UnitsEcho { Force = kN, Length = m, Temperature = C } | 674f6e9c7706fd4e |
| C24 | F1 `a_call_that_returns_after_the_run_closed_changes_nothing` | `StaRunner.cs` (Run) | the watcher returns without closing the run | CAUGHT | Assert.Null() Failure: Value is not null Expected: null Actual: UnitsEcho { Force = kN, Length = m, Temperature = C } | aa7d1ecab4803cb4 |
| C25 | F2 `completion_and_the_script_start_are_checked_for_dialogs_and_the_deadline` | `RunPipeline.cs` (EtabsSteps) | drop the check before the script | CAUGHT | exit 0; class Uncertain/Dialog; attached True; phases [started,compiled,attaching,running,restored,done]; calls [Helper..ctor,cHelper.GetObjectProcess… | 674f6e9c7706fd4e |
| C26 | F2 `completion_and_the_script_start_are_checked_for_dialogs_and_the_deadline` | `StaRunner.cs` (Run) | completion skips the dialog check | CAUGHT | exit 0; class Mutated/; attached True; phases [started,compiled,attaching,running,restored,done]; calls [Helper..ctor,cHelper.GetObjectProcess,cOAPI.g… | aa7d1ecab4803cb4 |
| C27 | F2 `completion_and_the_script_start_are_checked_for_dialogs_and_the_deadline` | `StaRunner.cs` (Run) | completion skips the deadline check | CAUGHT | exit 0; class ReadOnly/; attached True; phases [started,compiled,attaching,running,restored,done]; calls [Helper..ctor,cHelper.GetObjectProcess,cOAPI.… | aa7d1ecab4803cb4 |
| C28 | F3 `the_thrown_message_is_read_once_under_the_watcher` | `RunPipeline.cs` (CaptureThrown) | commit the thrown type only after its Message returned | CAUGHT | System.NullReferenceException : Object reference not set to an instance of an object. | 674f6e9c7706fd4e |
| C29 | F3 `the_thrown_message_is_read_once_under_the_watcher` | `RunPipeline.cs` (CaptureThrown) | no fallback for a throwing Message getter | CAUGHT | exit 0; class Uncertain/HostFailure; attached True; phases [started,compiled,attaching,running,done]; calls [Helper..ctor,cHelper.GetObjectProcess,cOA… | 674f6e9c7706fd4e |
| C30 | F4 `a_table_guard_trip_reports_host_failure_over_every_other_reason` | `Classifier.cs` (Classify) | rank the guard through ReasonPrecedence | CAUGHT | exit 0; class Uncertain/ComFailure; attached True; phases [started,compiled,attaching,running,done]; calls [Helper..ctor,cHelper.GetObjectProcess,cOAP… | 08bb10e770514eaa |
| C31 | F4 `a_table_guard_trip_reports_host_failure_over_every_other_reason` | `Classifier.cs` (ReasonPrecedence) | move unitsNotSet ahead of comFailure | CAUGHT | exit 0; class Uncertain/UnitsNotSet; attached True; phases [started,compiled,attaching,done]; calls [Helper..ctor,cHelper.GetObjectProcess,cOAPI.get_S… | 08bb10e770514eaa |
| C32 | F5 `only_a_failed_reviewed_com_dispatch_is_a_com_failure` | `RunPipeline.cs` (EtabsPhase) | every STA exception is comFailure | CAUGHT | exit 0; class Uncertain/ComFailure; attached True; phases [started,compiled,attaching,done]; calls [Helper..ctor,cHelper.GetObjectProcess,cOAPI.get_Sa… | 674f6e9c7706fd4e |

- **C24** removes the watcher's close before returning. The run still closes right after, so no later fact can
  enter. The snapshot is then not an abandoned one, and F1 sees `unitsRestored` kept.
- **C28** fails on the test's dereference of `thrown`, which is null. That is the caught condition: no type is
  recorded when the getter never returns.

## Sol r2 fold (CM1-C2)

The log and the claims share the run's lock and its terminal cutoff (host-only `BindRun`). The test is F6. Each
guard was removed in turn and restored byte-exact.

| # | Test | File (where) | Mutation | Verdict | First failure | sha256 (16) |
| --- | --- | --- | --- | --- | --- | --- |
| C33 | F6 `log_and_claims_share_the_run_cutoff_and_one_snapshot` | `ScriptLog.cs` (Append) | log appends ignore the terminal state | CAUGHT | Assert.Equal() Failure: Strings differ Expected: Â·Â·Â·"\nA46\nA47\nA48\nA49\nA50\nA51\n" Actual: Â·Â·Â·"\nA46\nA47\nA48\nA49\nA50\nA51\nA52 | 987cb6e8a5aa6876 |
| C34 | F6 `log_and_claims_share_the_run_cutoff_and_one_snapshot` | `ScriptChecks.cs` (Claim) | claim additions ignore the terminal state | CAUGHT | Assert.Equal() Failure: Collections differ Expected: [Â·Â·Â·, ["B49"] = "49", ["B50"] = "50"] Actual: [Â·Â·Â·, ["B49"] = "49", ["B50"] = "50 | 33487857e0456130 |
