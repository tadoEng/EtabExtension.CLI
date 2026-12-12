# CARD · Locked-write admission · 12 Dec · Astra

**Repo** `EtabExtension.CLI` · `feat/locked-write` @ `c3c6741`  
**Authority** `cards/stack-signoff-1212.md:5–6` · Decision 5  
**Target** Reviewed and offline-green before 15 Dec.

## 1. Invariant

After the first analysis, refuse every model mutation except **one receipt-bound `apply-scale.cs` execution**, followed by at most one final analysis. No unlock, definition repair, flag change, table edit or raw scale setter. Preserve read-only Results checks, view refreshes, DIAG and COMPLETE restrictions.

## Alpha.4 trust boundary

For alpha.4, the agent reaches ETABS only through MCP `run_script`.
The flight kit must deny direct invocation of ScriptHost.exe and both runners.
A direct caller shares their OS identity and could read any key they hold.
Issue #1000 tracks a broker that holds the key under a separate OS identity.

## 2. Existing behaviour

Paths below use `R` = `tools/build-runner/build-runner.ps1` and `H` = `src/EtabExtension.ScriptHost`.

- `R:742–749,818–825,844–850` counts solves from the journal, checks the resulting lock and records executed writes. It has no universal post-analysis write gate.
- `R:761–780` already checks compiled members before attachment for COMPLETE and comparisons.
- `H/Compile/MemberPolicy.cs:41–71` classifies symbol access and effects. RSA `SetLoads` returns **Data**, so status receipts alone cannot identify it.
- `H/Compile/Receipts.cs:394–424` admits individual calls and enforces the solve ceiling, but permits subsequent setters. Existing tests demonstrate this at `EtabExtension.ScriptHost.Tests/CheckAnalysisPolicyTests.cs:138–157`.

## 3. Admission contract

**Detect using both journal and live lock.** Under the existing writer lock, replay the sequence-validated journal (`R:296–301`). One successful recorded analysis permanently closes ordinary writes for that session. Independently, ScriptHost treats an already-locked model as protected. An unlocked observation cannot erase journal history. Missing, malformed or contradictory evidence grants no exception.

**Runner.** After validated compilation and before arming `run`, inspect every compiled write member, including inline scripts. Use the existing access policy, excluding only the two view-refresh members (`R:9`). Reject unauthorized writes before attachment. Keep standalone Check observational.

**ScriptHost.** Carry the runner’s verified phase and exception scope into the run request. Validate them against the actual compiled digest and input pin. At `Receipts.Admit`, enforce the same restriction before issuing a ticket. Close ordinary writes immediately upon admitting `RunAnalysis`, including within the same script. A caught exception cannot reopen admission. Check the live lock before model mutation, including startup table cancellation (`H/Run/RunPipeline.cs:167–173`).

| Phase | Permitted model operations |
|---|---|
| Before analysis, unlocked | Existing policy, maximum one solve in this invocation |
| First solve completed | Verified scale application only |
| Scale applied successfully | One final `RunAnalysis` only |
| Final solve completed | None |

The catalogue `run-cases.cs` contains `SetRunCaseFlag` before `RunAnalysis` (`analyze/scripts/run-cases.cs:82–93`). Permit its verified rerun to compile with that dormant setter. Refuse any actual flag dispatch after analysis.

## 4. Sole scale exemption

Match MCP `base-fixes-rust@0ae928ed0`, `crates/ext-mcp/src/build_jobs.rs:202–225,357–424,495–554`.

- Require exactly one successful solve, still the latest effective write. Accept a sole-member raw solve or the receipt-bound catalogue solve.
- Require the latest subsequent C-SCALE attempt to be `FAILED compare-different`, positive examined and different counts, matching terminal summary, clean locked read-only receipt, zero writes and valid ordered `SCALE-FACTOR` rows.
- Bind session, target, solve run, comparison run, journal sequence, catalogue job, SHA-256 of exact rendered UTF-8 code and SHA-256 of registered input bytes. Recheck request, check and run receipt identities. Permit only `cCaseResponseSpectrum.SetLoads` from the exact approved render.
- **Required interface delta:** MCP supplies a private runner-verifiable render binding for the apply and catalogue rerun. Current arguments carry script and label only (`build_session.rs:422–449`). No caller-supplied digest, filename, label or printed marker establishes authority. Missing binding fails closed.
- Consume the exemption before dispatch under the writer lock. One execution may update multiple authorized cases. Require locked, successful, matching `APPLIED-SCALE` read-back before granting the final solve. Failure, crash or ambiguity cannot authorize replay.

## 5. Refusal and accounting

Return `FAILED post-analysis-write member=<member> reason=<reason>` with existing IDS and nonzero exit. Host guard reason `postAnalysisWrite`. **Zero forbidden dispatches.** Runner rejection never enters `run`. Same-script rejection occurs before the offending CSI call, retaining earlier executed receipts.

Keep the two-solve ceiling and `analysisRunLimit` backstop. Preserve pending, uncertainty and nonzero-status latching. Only the existing proven zero-write `NO-CHANGE read-status` path may recover, with its shared three-refusal allowance (`R:390,419–449,791–801,834–855`). Never forgive an executed mutation.

**Manifest** — Add `"analysis"` immediately after `"function"` in `tools/build-runner/required-comparisons.v1.json:135`, matching MCP #1021.

## 6. Acceptance tests · offline, mutation-pinned

| Test | Mutation caught |
|---|---|
| Runner T25 | Trust live unlock over journal, or admit inline setters, unlock, table edits or raw `SetLoads` after solve. |
| Runner T26 | Accept forged label, changed code/input SHA, stale comparison, wrong session, fabricated factors or missing binding. |
| Runner T27 | Reject genuine multi-case apply, allow replay after success/crash, or grant final solve without verified read-back. |
| Runner T28 | Allow a second solve without apply, a third solve, or reject the bound catalogue rerun’s dormant setter. |
| Runner T29 | Preserve C-CASE credit after analysis, disturb Results/DIAG credit, or release a nonzero-status write latch. |
| Host · LockedAdmission | Ignore live lock or protected journal phase, including direct requests and table staging. |
| Host · SameScript | Dispatch solve → setter, unlock, table apply or second solve, including caught-refusal bypass. |
| Host · ScaleScope | Admit wrong digest, extra setter or replay, or count authorized cases as separate executions. |
| Host · ReadRegression | Block Results/output selection or view refresh, execute changed rerun flags, or lose refusal receipts. |

**Exit gate** — Runner self-tests including unchanged T24, ScriptHost tests and solution build green. Demonstrate each named mutation fails its test. No live ETABS required.
## r2 — binding changes (lead, from Sol design review r1; freeze cut)
1. **Binding = the existing private wrapper (no new API).** MCP's `guarded-build-runner.ps1` (base-fixes-rust `crates/ext-mcp/src/guarded-build-runner.ps1:6`, called from `build_session.rs:1515`) already checks session, input SHA and journal sequence under the writer lock. Extend it to carry the trusted catalogue job id and the expected render SHA-256; the runner verifies the actual script bytes against it BEFORE arming. Apply is bound to the first solve and the latest authentic, locked, zero-write C-SCALE mismatch with its ordered factor rows. Script shell, label or caller digest grant nothing. Replaces §4 "Required interface delta".
2. **Both gates** as Sol P1-2: runner journal replay rejects compiled writes before attach unless they fit the phase; ScriptHost checks target + live lock before startup table cancellation (also on the caught-refusal path), closes ordinary writes when RunAnalysis is admitted, persists scale consumption before dispatch, grants the final solve only after matching locked read-back. The bound run-cases rerun compiles with its dormant flag setter; an actual flag dispatch fails.
3. **Accounting (P2):** `writeMembers` lists compiled members and cannot prove `SetLoads` executed — evidence of execution is the receipt, not the member list. Keep all three existing no-change verdicts and their shared cap. Add `analysis` to C-CASE in BOTH manifests (CLI `required-comparisons.v1.json`; MCP `build_session.rs:75` already done on #1021).
4. **Item 6 (save handoff):** already closed on #1024 r2 (`e5e20c790`): the film path consumes the engineer's Save version ref; the B2 flight rehearses it.
5. **Freeze cut:** in = targeted offline tests for forged/stale evidence, same-script and direct-host refusal, crash/replay, the final-solve gate, Results/DIAG/COMPLETE regressions (T25-T29 + the four host tests). After the freeze = a generic binding API, restart recovery, broader mutation permutations.
Status: design accepted by lead (Sol r1 points folded); code review decides the rest.
