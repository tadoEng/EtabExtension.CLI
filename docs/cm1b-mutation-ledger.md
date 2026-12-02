# CM-1b mutation ledger (instrumentation, card §6.4 and amendment CM1-A1.2)

Date: 2026-12-03. Base: cb10ed0. No ETABS was started, and no cargo ran. The script names only public ETABS API
member names and neutral table keys.

## Method

This is the same driver as the CM-1a ledger (`docs/cm1a-mutation-ledger.md`). Each mutation ran on its own:

1. Copy the target file aside.
2. Apply the textual change. The driver refuses an anchor that does not match exactly once.
3. Run `dotnet test EtabExtension.ScriptHost.Tests --filter FullyQualifiedName~<test>`.
4. Restore the file from the copy, never with `git checkout`.
5. Compare the sha256 with the hash taken before the mutation.

After the last run, the full suite ran green on the restored tree:

```
Passed!  - Failed:     0, Passed:    19, Skipped:     0, Total:    19, Duration: 6 s - EtabExtension.ScriptHost.Tests.dll (net10.0)
```

## Totals

- **Runs:** 20.
- **Caught:** 20.
- **Surviving:** 0.
- **Restored byte-exact:** 20 of 20.

**The card's runs:**

- T15, including the A0 corpus: B1-B8.
- T25 and the guard coverage: B9-B13.
- T8 after the rewrite: B14, B15.
- Refusal of unsupported shapes: B16.
- Generated names (A1.2): B17, B18.
- **Extra:** B19 covers the adjacent walker fix (see the PR body).

## Runs

| Run | Test | Function | Mutation | Verdict | How it failed | sha256 (16) |
| --- | --- | --- | --- | --- | --- | --- |
| B1 | `every_etabs_call_has_an_entry` | `CallRewriter.EtabsReferences` | leave property sites uninstrumented | CAUGHT | base: the `get_FrameObj` read reaches the fake with no entry receipt before it | 744121dc11daeae8 |
| B1-a0 | `the_twelve_a0_call_shapes` | `CallRewriter.EtabsReferences` | leave property sites uninstrumented (A0 corpus) | CAUGHT | shape 0: the `get_FrameObj` read has no entry receipt | 744121dc11daeae8 |
| B2 | `the_twelve_a0_call_shapes` | `CallRewriter.AppendWrapper` | dispatch positionally in written order instead of by parameter name | CAUGHT | shape 3: the fake sees `AddByCoord(..., cs, prop, Global)` instead of `(..., prop, , cs)` | 744121dc11daeae8 |
| B3 | `every_etabs_call_has_an_entry` | `CallRewriter.SiteRewriter.VisitInvocationExpression` | instrument only the outermost call (inner sites of an instrumented call left as written) | CAUGHT | base: refused as SH0102, because the inner `FrameObj` reads are still dispatched outside a wrapper | 744121dc11daeae8 |
| B4 | `every_etabs_call_has_an_entry` | `CallRewriter.AppendWrapper` | classify the completion by Int32 instead of the policy return class | CAUGHT | (b): `Count` (an int data return) is recorded with a status code | 744121dc11daeae8 |
| B5 | `every_etabs_call_has_an_entry` | `CallRewriter.AppendWrapper` | write the entry receipt only after the call returned | CAUGHT | base: the call reaches the fake before its entry receipt | 744121dc11daeae8 |
| B6 | `every_etabs_call_has_an_entry` | `CallRewriter.AppendWrapper` | drop the exception receipt (catch rethrows without Threw) | CAUGHT | (c): the throwing call's outcome is `Pending`, not `Threw` | 744121dc11daeae8 |
| B7 | `every_etabs_call_has_an_entry` | `Receipts.Admit` | no cap: every call admitted past maxReceipts | CAUGHT | (d): the return value is `7 7 7 7`, not `7 7 -1 -1`; calls 4 and 5 reach the fake | c8b0b9592062dfc4 |
| B8 | `every_etabs_call_has_an_entry` | `Receipts.Admit` | refuse at the cap but keep trace.complete = true (truncated never set) | CAUGHT | (d): `trace.truncated` is false | c8b0b9592062dfc4 |
| B9 | `a_table_edit_passes_the_key_and_field_policy` | `Receipts.EnterTableEdit` | bypass the table guard | CAUGHT | negative 1: `SetTableForEditingArray` reaches the fake | c8b0b9592062dfc4 |
| B10 | `a_table_edit_passes_the_key_and_field_policy` | `Receipts.Guard` | check the key and skip the fields | CAUGHT | negative 3 (unknown field): the edit reaches the fake | c8b0b9592062dfc4 |
| B11 | `a_table_edit_passes_the_key_and_field_policy` | `Receipts.RefuseIfLatched` | drop the latch | CAUGHT | negative 1: the later `cStory.GetNameList` reaches the fake | c8b0b9592062dfc4 |
| B12 | `a_table_edit_passes_the_key_and_field_policy` | `Receipts.EnterTableEdit` | clear the receipts when the guard trips | CAUGHT | (a): the story write's receipt is gone | c8b0b9592062dfc4 |
| B13 | `every_table_write_member_has_a_run_time_guard` | `CallRewriter.TableMembers` | remove SetTableForEditingArray from the guarded table members | CAUGHT | `TableMembers.Count` is 4, not the pinned 5 | 744121dc11daeae8 |
| B14 | `diagnostics_use_the_users_line_numbers` | `CallRewriter.SiteRewriter.VisitInvocationExpression` | drop the moved trivia of a rewritten call (the line break after '(' is lost) | CAUGHT | post-rewrite errors at lines [2, 4], not [3, 5] | 744121dc11daeae8 |
| B15 | `diagnostics_use_the_users_line_numbers` | `CallRewriter.SiteRewriter.VisitMemberAccessExpression` | drop the moved trivia of a rewritten property read (the comment and line break after the name are lost) | CAUGHT | post-rewrite errors at lines [3, 4], not [3, 5] | 744121dc11daeae8 |
| B16 | `an_unsupported_etabs_call_shape` | `CallRewriter.Instrument` | skip an unsupported site silently instead of refusing it (SH0101 not raised) | CAUGHT | no SH0101: the skipped site makes the rewritten script fail to compile, so it is refused as SH0102 instead | 744121dc11daeae8 |
| B17 | `generated_names_resist_user_names` | `CallRewriter.HookType` | emit an unqualified hook name | CAUGHT | the wrapper submission does not compile: CS0103, the name `__Observe` does not exist | 744121dc11daeae8 |
| B18 | `generated_names_resist_user_names` | `CallRewriter.Verify (b)` | drop the wrapper binding check | CAUGHT | the squatted class is not refused: the run completes with 0 calls at the fake and no refusal | 744121dc11daeae8 |
| B19 | `an_array_local_inside_a_block_is_not_an_offender` | `SymbolWalker.Run` | drop the omitted-array-size exclusion | CAUGHT | `string[] a` in a block is denied as `Other:?` | 494a2a79b7eac1c8 |

## Notes

- **B16** is caught by the second line of defence, not the first. When an unsupported site is skipped silently,
  the rewritten script does not compile or still dispatches outside a wrapper. Verification after the rewrite
  then refuses it as SH0102. The test asserts SH0101 at the user's line, so the run fails. Either way the script
  never runs, so no ETABS dispatch is left unobserved.
- **B17:** the wrapper submission does not import the Api namespace, so an unqualified hook does not compile.
  The `global::` qualification is required. A user class named `__Observe` cannot capture the hook in any case,
  because it lives in a later submission (test case 1).
- **B18:** the squatted wrapper class in the test has the right method signatures, so it compiles. Only the
  binding check (Verify (b)) refuses it.

## Sol r1 fold (CM1-B1)

Sol r1 on #49 found one P2: a failed table staging could later become `applied`. It also asked for a control on
ruling 6 (the null receiver). Six more runs used the same method:

| Run | Test | Function | Mutation | Verdict | How it failed | sha256 (16) |
| --- | --- | --- | --- | --- | --- | --- |
| B20 | `a_failed_table_staging_is_never_applied` | `Receipts.Completed (TableApply)` | apply every non-cancelled edit (drop the staged filter) | CAUGHT | the non-zero setter's edit is listed as applied and read back | 884dbd3a2d5bfaf2 |
| B21 | `a_failed_table_staging_is_never_applied` | `Receipts.Completed (TableEdit)` | stage an edit whatever its setter returned | CAUGHT | the non-zero setter's edit is listed as applied and read back | 884dbd3a2d5bfaf2 |
| B22 | `a_failed_table_staging_is_never_applied` | `Receipts.Threw` | stage an edit whose setter threw | CAUGHT | the throwing setter's edit is listed as applied and read back | 884dbd3a2d5bfaf2 |
| B23 | `a_failed_table_staging_is_never_applied` | `Receipts.Completed (TableCancel)` | a successful cancel discards nothing | CAUGHT | the cancelled edit is listed as applied and read back | 884dbd3a2d5bfaf2 |
| B24 | `a_null_receiver_is_entered_then_threw` | `CallRewriter.AppendWrapper` | test the receiver for null before the entry receipt | CAUGHT | no entry receipt for the null-receiver call (`Assert.Single` on an empty list) | 744121dc11daeae8 |
| B25 | `a_null_receiver_is_entered_then_threw` | `CallRewriter.AppendWrapper` | wrap the exception instead of rethrowing it | CAUGHT | the script catches `wrapped`, not the original NullReferenceException message | 744121dc11daeae8 |

After the fold, the full suite ran green on the restored tree: 21 passed, 0 failed.

**Totals:** 26 runs, 26 caught, 0 surviving, 26 of 26 restored byte-exact.
