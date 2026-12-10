# ScriptHost (Code Mode, CM-1)

`ScriptHost.exe` compiles a C# script against the user's installed `ETABSv1.dll`. Before any attach, it
refuses everything outside the reviewed policy. **CM-1a** is the compiler and the policy. **CM-1b** adds the
call-site instrumentation and the host receipts. **CM-1c** adds the `run` verb: the process and dialog probes,
the attach through the 9 host COM members, the STA runner and the classifier. Everything is proved on a fake
ETABS; live certification is the lead's (card §9, A4 / A5).

## Verbs

| Command | Behaviour |
| --- | --- |
| `ScriptHost version` | writes the build id and the policy counts and hashes as one JSON line |
| `ScriptHost check --request <file>` | validates the request; compiles with the closed reference set; walks the resolved symbols; writes a closed `scripthost.check.v1` document to the request's `resultPath` (card amendment CM1-A1.1) |
| `ScriptHost run --request <file>` | §6 steps 1-14: validate; compile, walk and instrument (any refusal is `compileFailed`, nothing attached); probe the target; attach; check the model file, a dialog and the units; run; restore; classify; writes one `scripthost.result.v2` file (exit 0) |

Any other command line is a usage error (exit 64).

`scripthost.check.v1` has nine required fields: `schema`, `runId`, `hostBuildId`, `scriptDigest`, `passed`,
`diagnostics`, `denied`, `members` and `timing`. Unknown fields are refused at every object level.
`passed` means only that steps 1-5 succeeded and step 6 may proceed. It establishes no execution or
mutation outcome, and `members` is policy-walk information, never execution evidence.

The host advertises `supportsInputRecord` in `version`. A check or run request can provide
`inputs: {path, sha256}` to bind the session's `inputs.json`. The host hashes and parses
the same bytes before attachment. On runs it exposes them as the read-only `Input`
global, including typed geometry accessors and `Input.Raw` for the full JSON tree.
The check and run receipts include `inputsSha256` when a record was supplied.

The host advertises `supportsPracticeAnalysisRunId` in `version`. For Practice, the runner can pass
`practiceAnalysisRunId` in a read-only request with a zero analysis budget. The host exposes the
value as the read-only `PracticeAnalysisRunId` global. When a run executes a successful analysis
call, its observed receipt includes `analysisAfterLastWrite`, based on actual call order.

Phase lines go to stdout, one JSON object per line: `started`, `compiled`, `done`, and `rejected`, which
is the LAST line of a bad request.

Exit codes:
- 0: the check document was written, including a failed check;
- 2: bad request, with no result file;
- 3: host failure;
- 64: usage.

## ETABS deny list

ScriptHost admits ETABSv1 2.16.0.0 methods and property reads unless a rule below
denies them. The pinned API has **1,158 admitted member names** (895 reads and
263 writes) and **312 denied member names** across 143 interfaces. The member
inventory records family, access and return behavior. It is generated alongside
the deny manifest. The table inventory records known row identities and
6,087 editable value fields across 443 table keys. The inventory closes 569 keys,
including 62 additional tables covered by the design, tendon and spring rules.

- Scripts cannot open, save, initialize, import or export models, use CSV files
  or Excel, start, attach to, hide, or exit ETABS, or invoke plugins. Use
  `ext` for version saves, version analysis and calculations.
- Scripts cannot create the analysis model, delete or merge results, modify
  undeformed geometry, or change active degrees of freedom, solver options, or
  design response options. Before COMPLETE, the runner allows `RunAnalysis`
  and `SetRunCaseFlag` for spectrum scaling, with at most two analysis runs
  in the build session for that version. Analysis leaves the model locked.
- Scripts cannot change the model lock, merge tolerance, project information,
  tree update state or default function folder. `SetPresentUnits` is allowed
  with application write intent. The host restores the attached session’s
  units. `SetPresentUnits_2` is reserved for the host.
- Scripts cannot run or configure design or detailing, including nested
  code-specific design interfaces, default design combinations, load-case
  design types and frame design procedures. Design queries are available
  after analysis. Analysis result and table output selection and option
  setters remain available for reads that need them. Read the original
  settings first and restore them in a `finally` block.
- Scripts cannot use general move, merge areas into a user mesh, mutate towers,
  mutate object selection, or use selected objects as implicit mutation
  targets. Named object deletes and frame-section deletes are allowed.
  Load-case and grid-system deletes are denied.
- Writes to spring, link, tendon, constraint, generalized-displacement and
  section-cut interfaces listed in the manifest are denied. GUIDs are
  read-only. Frame releases, insertion points, offsets, area openings and
  frame connectivity edits are allowed with their write-family intent.
- Table writes cannot change **Design and Response Recovery Options**,
  **SAPFire Options**, active degrees of freedom, nonlinear-hinge analysis
  model options, cracking analysis options, tolerance preferences, keys
  starting with **Program** or **Project Information**, design preferences,
  overwrites, load-combination data, design optimization or strip connectivity.
  Equivalent tables for the restricted spring, link, tendon, constraint,
  generalized-displacement and section-cut interfaces are also denied.
- Stage table edits with `SetTableForEditingArray`. The host rereads the
  table, checks the complete multiset of row identities and refuses missing
  rows or extra copies of an identity. Supply all existing rows and add
  distinct rows or edit importable values. Group assignments are keyed by group,
  object type and unique name. Load cases, combinations and functions include
  their component selectors, such as load type and name, mode or series coordinate.
  When a live table repeats a key without a distinct selector, carry forward the
  complete importable rows for that key. Use a named typed delete to remove
  an object. GUID and display-only columns are projected out of the staged
  payload. CSV-string staging is denied. Apply must return zero with zero
  fatal errors and error messages. Read each applied table back before the
  runner will accept the write.

### Editable reference exceptions

```json
{
  "Area Assignments - Pier Labels": ["PierName"],
  "Area Assignments - Spandrel Labels": ["SpandName"],
  "Frame Assignments - Pier Labels": ["PierLabel"],
  "Frame Assignments - Spandrel Labels": ["SpandLabel"]
}
```

Each reference above can be reassigned on the row identified by `UniqueName`.
The table-policy generator reads this list by exact table and field key.
For every editable table, it adds importable columns ending in `Name`, `Label`
or the `ID` acronym, as well as known component and ordinal fields such as
`LoadPat`, `Component`, `Point`, `Step` and `Ordinal`, to the existing row key.
An exception keeps a reference editable only when the table's existing identity
rules allow it. GUIDs and other read-only columns still use the read-only projection.

### Write families

| Family | Interfaces |
| --- | --- |
| `story`, `grid` | Story/tower, grid/reference line |
| `material`, `frameSection`, `areaProperty`, `otherProperty` | Material and time dependence, frame and Section Designer, area section, other properties |
| `pointObject`, `frameObject`, `areaObject`, `linkTendonObject` | Corresponding object interfaces |
| `label`, `diaphragm`, `group` | Pier/spandrel labels, diaphragm/constraint, groups |
| `loadPattern`, `loadCase`, `combo`, `function` | Patterns and auto loads, cases, combinations, functions |
| `tables`, `edit`, `options`, `results`, `analysis` | Database tables, edit interfaces, options, results/setup, analysis and elements |
| `application`, `view`, `select`, `design` | Model/application, view and named display/set, selection, design/detailing |
| `model` | Fallback for an unmapped interface or table. A write stales all comparisons. |

[ApiFamilies.cs](Compile/ApiFamilies.cs) contains the interface map. Viewport
refreshes use `application` and do not stale model comparisons. The runner
maps the affected families to comparisons and rechecks the full log at
COMPLETE. Grid Lines retain their grid-line identity fields. New Grid Lines
and uniform load set assignments are checked against live target names.

Regenerate the member policy and deny manifest with
`pwsh tools/gen-scripthost-policy.ps1`. Regenerate the table policy with
`node tools/gen-table-class-policy.cjs <tables.json>` using the pinned
[ETABS 23.3.2 field inventory](../../EtabExtension.ScriptHost.Tests/Fixtures/LiveTableShape/README.md).
The runner pins the executable, managed payload, both member manifests, table
policy and comparison rules by SHA-256.

## Instrumentation (CM-1b, card §6.4 and amendment CM1-A1.2)

`CallRewriter.Instrument` takes a clean compile (steps 1-5 passed) and rewrites every ETABS method call and
property read into a call of one strongly typed static wrapper method per site:

- The wrappers live in their own submission, between the prelude and the user code, in a class named
  `__ShW_<16 random hex digits>`. Each one names the hook `global::EtabExtension.ScriptHost.Api.__Observe`.
- The receiver and the written arguments stay at the original site, in source order. The wrapper takes them in
  WRITTEN order and dispatches by parameter name, so named arguments, omitted defaults and `ref` aliasing are
  kept. Nested calls are rewritten inner first.
- Each wrapper writes the entry receipt just before the dispatch. After it, the wrapper writes `Status` (a
  `csiStatus` member), `Done` (any other class) or `Threw` (then `throw;`, the exception unwrapped).
- The user's line numbers do not move: the trivia of the removed `.Name` and `(` tokens moves onto the inserted
  comma or closing parenthesis.
- After the rewrite the host compiles the chain again and verifies it. No ETABS member is referenced in the user
  submission. Every generated call binds to a method of the generated class in the wrapper submission, one per
  site. Every hook call binds to the Api assembly.

Refusals, all before attach:

| Id | Meaning |
| --- | --- |
| `SH0101` | an unsupported shape: `?.` on an ETABS receiver, a property pattern, an indexer, `out` / `in`, `params`, a generic method, a property write, object creation, a method group, a field or event, a `csiStatus` row whose member does not return `int`, a `tables` write with no run-time guard |
| `SH0102` | the instrumentation failed its own verification (does not compile, a generated name taken by the user, a binding outside the wrappers or the Api) |

`Receipts` is the host's receipt book for one run:

- **Host-owned staging session.** Every run whose `writeFamilies` admits `tables` first attaches,
  obtains `DatabaseTables`, and calls `CancelTableEditing`, before any other model operation or script call.
  This clears pending GUI/earlier-run tables, including unrelated tables alongside a valid wind edit.
  Nonzero status or a dispatch exception stops the run as `uncertain / comFailure` with zero script calls.
  Apply requires at least one successful checked stage in the per-run ledger and no failed, throwing,
  refused or incomplete stage since the last successful cancel. A later valid stage cannot repair a failed
  stage. Apply and cancel consume the ledger even on nonzero/throwing completion; such failures require a
  successful script cancel before further apply. A second apply without a new stage refuses before dispatch.
  Script cancel may clean up after a guard refusal, but never clears the host failure or its existing latch.
  Host startup cancel is excluded from script receipts. CSV-string setters remain unadmitted; file setters
  remain denied.
- **Run-time edit guards.** Generated setter wrappers call `__Observe.EnterChecked` before the entry receipt
  and dispatch. `Receipts` checks the table key, family intent and nonempty field list first; then
  `EditScopeGuard` makes a fresh host `GetTableForEditingArray` read of that same key (empty GroupName).
  Failed reads, fields outside the trusted schema, duplicate columns and malformed row-major data refuse.
  When the trusted read returns headers, it must contain every configured identity field. The policy
  derives required identity from importable fields. A successful zero-row read may have null or empty
  headers and data. If headers are absent, the host uses the policy's importable fields to check the
  proposal. The proposal must supply every required identity field. Definitions and assignments
  preserve the row count and identity multiset. Row and column reordering is allowed.
  A proposal may include read-only columns that the host read returned. Their existing cells must
  match the trusted rows, and the host strips these columns from the setter payload. The Grid Lines
  and Uniform Load Set Assignments policies validate extra rows against the rules above. This check
  finishes **before SetTableForEditingArray stages anything**,
  hence before a later ApplyEditedTables. The baseline read may enter ETABS' interactive editing flow
  without staging an edit. Host validation reads are excluded from script receipts and read-back evidence.
  A table trip records `observed.tableGuard` and latches later ETABS calls except table cancel for cleanup.
  Missing or renamed existing rows and changes to protected fields report `rowIdentityChanged`.
  The `field` value identifies the offending field or malformed argument. Row-level refusals include
  the row key, such as `(Name=...)` or `(UniqueName=...)`, or a row number. New grid-line refusals report
  `unknownGridSystem`, `duplicateGridLineId`, `newRowInvalid` with the offending field,
  or `newRowLimitExceeded`. Equal General endpoints report `newRowInvalid` with `X2`.
  New uniform load set assignment refusals report `unknownAreaObject` or `duplicateAreaAssignment`
  with `UniqueName`, `unknownLoadSet` with `LoadSet`, or `newRowInvalid` with the populated display field.
  Load-scope trips latch identically. Both are host failures even if caught
  by the script; refused setters contribute no write receipt or `familiesWritten` count.
- **ASCE 7-16 wind pressure.** The editable wind fields include `UserCpw` and `UserCpl`.
  ETABS can return both fields blank in the editing array with `UserCp=No`.
  For diaphragm exposure, set `UserCp=Yes` to use the supplied coefficients.
- **Applied and read back.** Every edit attempt is listed. Only an edit whose setter returned 0 (staged) and
  that no successful cancel discarded can become `applied`, through a later `ApplyEditedTables` returning 0;
  this does not prove the imported values. `readBackObserved` needs a later read of the same key that returns 0.
  A setter that returns non-zero or throws is never applied.
- **Trace cap.** `limits.maxReceipts` caps the ENTRY receipts. At the cap the next call is refused,
  `trace.truncated` is set, and the same latch applies.

The original mutation runs are in `docs/cm1b-mutation-ledger.md`; restricted-edit coverage is in
`docs/np-h2-edit-scope-mutation-ledger.md`.

## Result contract v2

The advertised contract is now `scripthost.v2` and run results use `scripthost.result.v2`.
An optional `observed.guardRefusal` records a pre-dispatch table or member policy refusal when
the host saw no independent run failure and no exception followed the original guard exception.
Caught exceptions and attempts that trigger another cage refusal also invalidate this attestation.
Its fields are `member`, `reason`, `field`, `row`, `line` and `sequence`. For table
refusals, use the existing `observed.tableGuard` for the reason and field details. The receipt
continues to report `uncertain` / `hostFailure`. The build runner checks the write counts,
trace, restoration and model file before treating a refusal as safe to retry.
Request and check schemas remain v1. The result change is additive; the version bump lets consumers with
closed v1 deserializers reject the new shape explicitly.

`observed.familiesWritten` contains one entry for each family with an entered script write, sorted in
API-family enum order. Each entry has `family`, `successful`, `failed` and `uncertain` counts:

- Successful: normal completion, with status zero for a CSI-status member.
- Failed: a CSI-status member completed with a nonzero status.
- Uncertain: threw, has no completion at closure, or has no required status.

Reads, declared-but-unused intent, refused calls and the host's own unit setup/restore are excluded.
A family with only failures or uncertain calls is still listed with zero successes. A run that never
attached or only read has an empty array. Counts come from the receipt snapshot under the terminal run
lock; late completions cannot increase success. Successful table calls report call outcomes, not proof
of applied or read-back values; the existing table-edit facts retain those meanings.

## Run pipeline (CM-1c, card §6)

| Step | What the host does | If it fails |
| --- | --- | --- |
| 7 | process probe: the pid is alive with the request's start time and exe path; the API DLL exists beside the exe | `uncertain / targetChanged`, `attached == false`, 0 COM calls |
| 8 | flushes `attaching`, starts the wall clock, then `new Helper()` → `GetObjectProcess(ProgID, pid)` → `SapModel`; when `tables` is admitted, obtains `DatabaseTables` and checks `CancelTableEditing` before any other model operation | `uncertain / comFailure` (a failed dispatch or nonzero startup cancel) or `hostFailure` (anything else) |
| 9 | the open model matches `expectedModelPath` by the model identity rule below | `uncertain / modelFileChanged`, the script does not run |
| 10 | no dialog of the pid is open | `uncertain / dialogBeforeRun` |
| 11 | reads the units, sets the requested ones; both statuses checked | `uncertain / unitsNotSet`, the script does not run |
| 12 | checks the dialog probe and the deadline again, then runs the script with the receipts installed on its flow | a dialog: `uncertain / dialogBeforeRun`; no time left: `uncertain / timeout` |
| 13 | restores the units (status checked), reads the file name and the lock state again | `uncertain / unitsNotRestored` or `modelFileChanged` |

- **Model identity.** Both the before-run (step 9) and after-run (step 13) comparisons accept the same
  full path, ignoring letter case, or its same-folder, same-stem `.$et` sibling, also ignoring letter case.
  ETABS can report `model.$et` after saving `model.edb`, including during `RunAnalysis`. This uses the
  CLI's `SaveModelService.IsLockSiblingOf` rule. A different stem, another folder, a same-stem `.e2k`,
  and a blank answer are refused. `observed.modelFileBefore` and `modelFileAfter` retain the raw paths
  returned by ETABS; accepting a sibling does not rewrite those observations.
- **Threads.** Steps 8-13 run on ONE background STA thread. The calling thread is the watcher.
  - Every 250 ms, and once more when the STA returns, it asks the dialog probe about the pid and checks the
    deadline (`limits.wallClockSec`, steps 8-13).
  - On a dialog, a timeout or a probe failure while the STA still runs, it closes the run (`Compile/RunGate.cs`)
    BEFORE it returns. The STA thread is abandoned, never interrupted, and a COM call already dispatched may
    still finish in ETABS. A kill is not proof.
- **One terminal run state** (CM1-C1 ruling 2, CM1-C2). The watcher, the host dispatch admission in `ComSession`, the
  receipt sink, the pipeline's facts, and the script's log and claims (a host-only `BindRun` hook) share one `RunGate`.
  - Closing it freezes every fact into one immutable snapshot under its lock, and the result is built only from
    that snapshot.
  - After it no host or script ETABS call is admitted, no phase line is written, and no late completion is
    accepted.
  - An abandoned run reports `unitsRestored`, `modelFileAfter` and `modelIsLocked` as null, also when step 13
    had begun.
- **The script's exception** is read once on the STA, under the watcher. Its type is recorded first, then the
  script's own `Message` getter runs.
  - A getter that throws gives a fallback text.
  - A getter that never returns leaves `(not read: …)`.
  - Building the result calls nothing on the exception.
- **COM surface.** `Etabs/ComSession.cs` owns attachment and host dispatch.
  Table validation and the design-read gate use a separate read-only dispatch list.

- **Class** (`Run/Classifier.cs`, first matching row wins): `compileFailed` (before attach only), `uncertain`,
  `mutated` (an entered call with `access: write`), then `readOnly`.
  - An entered call that threw or never completed is `incompleteCall`, also when the script caught the
    exception.
  - A table-guard trip is ALWAYS `hostFailure`, whatever else happened (CM1-M1, CM1-C1 ruling 1).
  - A failed reviewed COM dispatch retains its original exception type, HRESULT and the first 500
    message characters in the optional `comFailure` detail. Any other host exception (a probe, the loader) is
    `hostFailure`.
  - A script's own exception stays in `thrown`.
  - Otherwise, when several uncertain causes hold, the first in `Classifier.ReasonPrecedence` is reported. This
    is a fixed diagnostic priority, not the order in which the causes happened.

## Build

A Release build requires `-p:ScriptHostBuildId=<id>` and fails without it. Debug builds use `0.1.0+gdev`.

`pwsh build-scripthost.ps1 -BuildId <id> [-OutputDir dist/scripthost] [-Runtime win-x64]` (repo root) is the release
build (card §4):

- It publishes Release, framework-dependent (it needs the .NET 10 runtime, D-CM1-4) and not single-file.
- The output folder must be missing or empty. The script deletes nothing.
- It writes `scripthost-files.sha256`: one `name  sha256` line per published file, the manifest excluded.
  - Names are relative, with `/` separators, sorted ordinal.
  - Hashes are lowercase hex.
  - The file uses LF line ends and is UTF-8 without a BOM.
- It runs the published `ScriptHost version` (no ETABS) and checks that it reports the same build id.
- It prints the `scripthost.lock` inputs (card §10) in the shape of `sidecar.lock`: `build-id`, `sha256` (of
  `ScriptHost.exe`), `files-sha256` (of the manifest), `contract`, and the three policy hashes. The lead writes the
  lock in the app repo and adds `version` and `source-commit`.

`BuildScriptTests` (B1-B5) publish once into a temporary folder. The ledger is `docs/cm1d-mutation-ledger.md`.

## Dependencies

| Package | Version | Licence |
| --- | --- | --- |
| Microsoft.CodeAnalysis.CSharp.Scripting | 5.0.0 | MIT |
| Microsoft.CodeAnalysis.Scripting.Common (transitive) | 5.0.0 | MIT |
| Microsoft.CodeAnalysis.CSharp (transitive) | 5.0.0 | MIT |
| Microsoft.CodeAnalysis.Common (transitive) | 5.0.0 | MIT |
| Microsoft.CodeAnalysis.Analyzers (transitive, build-time) | 3.11.0 | MIT |

Nothing of ETABS ships: the API DLL is the user's, and it is read from the path given in the request.
