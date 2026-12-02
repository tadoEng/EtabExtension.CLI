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

- **Runs:** 19.
- **Caught:** 19.
- **Surviving:** 0.
- **Restored byte-exact:** 19 of 19.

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
