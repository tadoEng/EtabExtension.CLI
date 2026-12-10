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

Phase lines go to stdout, one JSON object per line: `started`, `compiled`, `done`, and `rejected`, which
is the LAST line of a bad request.

Exit codes:
- 0: the check document was written, including a failed check;
- 2: bad request, with no result file;
- 3: host failure;
- 64: usage.

## Policy files (`Policy/`, embedded)

| File | Contents | Made by |
| --- | --- | --- |
| `denied-members.v23.json` | 7 ETABS deny families, 251 members | GENERATED: `pwsh tools/gen-scripthost-policy.ps1` |
| `member-policy.v23.json` | 171 reviewed rows (59 writes, 112 reads) | hand-reviewed against Cardex `etabs-api-23.3` |
| `table-policy.v23.json` | 278 editable table keys and 2,619 editable fields | generated from the ETABS 23.3.2 CRSI template inventory |

The additional 12 read-only rows were reviewed by exact Cardex page title. Four pages
(`cAreaObj.GetDesignOrientation`, `cAreaObj.GetProperty`, `cFrameObj.GetDesignOrientation`,
`cPropMaterial.GetTypeOAPI`) document only an `Int32` return, without zero-is-success semantics.
Their return class is `data`; the other eight explicitly document a CSI status.

The additional 26 build and read-back rows were reviewed by exact Cardex page title. They add
9 writes and 17 reads: areaObject (5), frameObject (3), frameSection (4), pointObject (2), grid (3),
label (3), loadPattern (3), and application (3). Counts return data; the other new methods explicitly
document zero-success status returns. New navigation properties return data.

Those 26 build-member additions use their interfaces' existing families. The application family accepts
write intent for the reviewed SetPresentUnits row. SetPresentUnits_2 remains host-only, as do model file,
lifecycle and unreviewed analysis operations. Existing load-code reads are reused.

Six creation/deletion rows are excluded: `cLoadPatterns.Add`, `cLoadPatterns.Delete`,
`cCaseModalEigen.SetCase`, `cCaseStaticLinear.SetCase`, `cCombo.Add`, and `cLoadCases.Delete`.
Matching write intent does not admit them. That exclusion reduced the policy to 154 rows before check-analysis support.

Every count is pinned by `PolicyCountsTests`. The installed-API test (`InstalledApiTests`) regenerates the
manifest and checks every row against the real DLL. That test is SKIPPED (which is not passed) when the
DLL is absent; set `SCRIPTHOST_ETABS_API_DLL` to point at another copy.

Check-analysis support adds 10 rows and removes the previously unwritable `cAnalyze.SetActiveDOF`
row, giving **154 -> 163 rows**. The existing linear-static `GetLoads` / `SetLoads` rows are reused.
`analysis` is now a writable family for `cAnalyze.RunAnalysis` and `cSapModel.SetModelIsLocked`.
The latter has an exact member-family override; all other `cSapModel` members keep `application`.
The walker, instrumentation, metadata validation and write receipts share that ownership rule.
`RunAnalysis` keeps effect `analysis`, with one exact reviewed callable exception to the normal
`modelData` rule. Other analysis effects remain refused. The historical `etabsModelLock` deny-family
name remains in the contract and generated manifest (now empty); it has no active offender.

The new `results` reads are `BaseReact`, `Setup` and the two output-selection methods
`DeselectAllCasesAndCombosForOutput` / `SetCaseSelectedForOutput`; `cSapModel.Results` is application
navigation. Output selection changes the result query's selection, rather than model definitions,
so these methods are reviewed as `modelData` / `read`, with documented CSI status returns.
They require no write intent and do not enter `familiesWritten`; `results` remains never writable.
`GetModelIsLocked` is an application `modelData` / `read` with return class `data` (Boolean).

Five additional model-data members cover area group assignment, spectrum eccentricity and run flags.
Area group assignment uses `cAreaObj.SetGroupAssign` in `areaObject`; spectrum eccentricity
uses `cCaseResponseSpectrum.SetEccentricity` / `GetEccentricity` in `loadCase`;
case run flags use `cAnalyze.SetRunCaseFlag` / `GetRunCaseFlag` in `analysis`.
Only the run-flag documentation explicitly defines zero-success status, so those two rows use
`csiStatus`. The other three document only Int32 and use `data`. No file, path or program
parameter occurs in these five signatures. Unreviewed neighbouring members remain refused.

### View refresh

`cView.RefreshView(Window, Zoom)` and `cView.RefreshWindow(Window)` are reviewed with the
`viewOnly` effect and require `application` write intent. Scripts reach them through the
`cSapModel.View` navigation property. `SapModel.View.RefreshView(0, false)` refreshes all
windows and restores the default zoom. `Zoom: true` preserves the current zoom.

Both calls are recorded as `application` writes in the v2 receipt so the runner checks their
return codes. Cardex documents zero as success for `RefreshView`. Its `RefreshWindow` page
specifies `Int32`, so the policy conservatively checks for zero there as well. These calls preserve
the build runner's comparisons. After the runner persists completion, it checks the script's named
members before attaching to ETABS and allows reads and these two writes.

### Table classes

Display reads do not consult the editable-table key map. Unlisted tables can be read with
empty write intent; editing an unlisted table is still refused as `unknownKey`.

| Class | Inventory tables | Editable fields |
| --- | ---: | ---: |
| Definitions | 228 | 2,495 |
| Assignments | 48 | 121 |
| Grid Lines | 1 | 3 |
| Uniform Load Set Assignments | 1 | 0 |
| Closed | 734 | 0 |
| Total | 1,012 | 2,619 |

Definitions cover the specified property, load, function, mass source, analysis, and label/group
families. Assignments cover existing frame, area, and joint object or load assignments. Geometry and
connectivity, stories, design, Section Designer, hinge and spring tables, link tables, results, and
program settings are closed. The map admits exact keys whose inventory import type is 2 or 3 and
records the exact closed inventory keys as well. Each admitted entry records its class, required write
family, editable value keys, identity keys, and read-only
keys. The [generated policy](Policy/table-policy.v23.json) lists every identity field per table.
Identity includes GUIDs, row names, object identifiers, row selectors, and references to named
objects, including `BasePattern` on notional loads and `TopStory` and `BotStory` on seismic and wind
patterns. Multi-row definitions and loads also retain selectors such as curve abscissas and load stations.

The review of all 230 definition and 54 assignment tables from the prior policy added identity
checks for these references wherever they occur outside the listed assignment targets.

- Loads, functions and points (`BasePattern`, `BotStory`, `GenDispl`, `JointTemp`, `MassSource`,
  `RefTH`, `RSFunc`, `TgtRS`, `TopStory`, `UserPoint1`, `UserPoint2`, `UserPoint3`).
- Sections and panel zones (`BottomChord`, `BottomRootISection`, `ColumnDropPanelSlabProperty`,
  `EmbedISect`, `GenPanelZone`, `ISection`, `StartProp`, `Struts`, `TopChord`, `TopRootISection`).
- Materials and reinforcement (`BarSizeConf`, `BarSizeCorn`, `BarSizeLong`, `BotBarSize`, `BPMaterial`,
  `EncaseMat`, `FillMat`, `Material`, `RebarMatC`, `RebarMatL`, `TopBarSize`, `TPMaterial`).

The following exact table and field exceptions permit changing the target of an existing assignment.

| Table | Editable target fields |
| --- | --- |
| Area Assignments - Diaphragms | `Diaphragm` |
| Area Assignments - Material Overwrites | `Material` |
| Area Assignments - Pier Labels | `PierName` |
| Area Assignments - Section Properties | `SectProp` |
| Area Assignments - Spandrel Labels | `SpandName` |
| Frame Assignments - Material Overwrites | `Material` |
| Frame Assignments - Pier Labels | `PierLabel` |
| Frame Assignments - Section Properties | `AutoSelect`, `SectProp` |
| Frame Assignments - Spandrel Labels | `SpandLabel` |
| Joint Assignments - Diaphragms | `Diaphragm` |
| Joint Assignments - Panel Zone | `PanelZone` |

`Area Assignments - Slab Rib Locations` is Closed. `Frame Assignments - Releases and Partial
Fixity` admits the 12 end-release flags and locks the corresponding 12 spring stiffness fields.
Assignment lengths, coordinates, offsets and stiffness values are identity fields. The generator
uses inventory units, field keys and exact table-specific keys for unitless geometry and stiffness.
An assignment table with no editable fields is Closed.

| Table | Editable assignment values relevant to the geometry and stiffness rules |
| --- | --- |
| Area Assignments - Edge Releases | `RInShear`, `RDirForce`, `ROutShear`, `RBending`, `RTwisting` |
| Area Assignments - Insertion Point | `CardinalPt`, `Transform` |
| Frame Assignments - Insertion Point | `CardinalPt`, `Mirror2`, `Mirror3`, `NoTransform` |
| Frame Loads Assignments - Distributed | `ForceA`, `ForceB`, `MomentA`, `MomentB`. These load intensities share units with spring stiffness fields. |

Analysis Options admit model settings for active degrees of freedom, floor and wall meshing, and
cracking. Design and Response Recovery Options and SAPFire Options are Closed.

Regenerate the policy with `node tools/gen-table-class-policy.cjs <tables.json>` using the read-only
`GetAvailableTables` and `GetAllFieldsInTable` inventory. The file stores the inventory SHA-256.
Review the generated exact keys and the field lists before updating the runner pin.

`Grid Definitions - Grid Lines` uses `addOnly` and requires `grid` alongside `tables` in
`writeFamilies`. Existing rows keep their full identity multiset and may
change only `Ordinate`, `BubbleLoc`, and `Visible`. A single edit may add up to 200 rows. Each new row
must name a grid system returned by a fresh host `cGridSys.GetNameList` call and use a nonempty ID
unique within that system across existing and new rows. The host can add the first lines to a system
whose Grid Lines table is empty. `X (Cartesian)` and `Y (Cartesian)` require a finite `Ordinate`.
`General (Cartesian)` requires an empty `Ordinate` and finite `X1`, `Y1`, `X2`, `Y2` with distinct endpoints.
New rows require `BubbleLoc` of `Start`, `End`, `Both`, or `None` and `Visible` of `Yes` or `No`.
`Grid Definitions - General` remains outside the editable-table map.

`Load Pattern Definitions - Auto Seismic - ASCE 7-16` uses `loadPattern` alongside `tables` in
`writeFamilies`. Existing rows can change `EccRatio`, `OverEcc`, `PeriodType`,
`CtAndX`, `UserT`, `Ss`, `S1`, `TL`, `SiteClass`, `Fa`, `Fv`, `R`, `Omega`, `Cd`, and `I`.
The guard preserves the row count and the identity fields `Name`, `IsAuto`, all six direction
flags, `TopStory`, `BotStory`, `OverStory`, and `OverDiaph`. The computed `SDS` and `SD1` are read-only.
Use the table for `Seismic (Drift)` patterns to preserve their load pattern type.

`Area Load Assignments - Uniform Load Sets` uses `addOnly` and requires `areaObject` alongside
`tables` in `writeFamilies`. Preserve every existing row, including its `LoadSet`. Each new row
requires a `UniqueName` from a fresh host `cAreaObj.GetNameList` call and a `LoadSet` from the
`Name` column of a fresh host `Shell Uniform Load Sets` editing read. An area can receive one set.
ETABS 23.3.2 returns `UniqueName` and `LoadSet` in the editing array. If an ETABS version also
returns `Story` or `Label`, those display columns may be supplied unchanged for existing rows and
blank for new rows. The host strips supplied display columns before staging. After applying, read
back `Area Load Assignments - Uniform Load Sets` through the normal table API.

`Shell Uniform Load Sets` permits `LoadValue` edits on existing template rows in `areaObject`.
Set names and load patterns remain row identity.

Response-spectrum `GetLoads` / `SetLoads` use the existing `loadCase` family. Their exact Cardex pages
only document `Int32`, so return class is `data`; no zero-is-success meaning is inferred. The static-linear
counterparts explicitly document zero-success status and remain `csiStatus`.
Both setters pass a host guard before their entry receipt and dispatch. The host freshly reads
`LoadCases.GetTypeOAPI` and the matching `GetLoads`, requires an existing LinearStatic or ResponseSpectrum
case respectively, equal `NumberLoads`, well-formed arrays, and exact ordered equality of every non-`SF`
entry (static: LoadType/LoadName; spectrum: LoadName/Func/CSys/Ang). Only SF values may differ.
Any nonzero trusted-read return, exception, missing output or wrong case type refuses the setter and
latches later calls. These conservative checks do not reclassify the script-visible RS return class.
No case creation or deletion is admitted. The ASCE 7-16 response-spectrum function table permits
editing the template's existing function rows as described below.

`Functions - Response Spectrum - ASCE7-16` (no space before `7-16`) uses the existing `function` family.
Its editable fields are exactly `Ss`, `S1`, `TL`, `SiteClass`, `Fa`, `Fv`, and `DampRatio`.
In ASCE 7-16, ETABS computes SDS and SD1 from Ss, S1 and the site class. `Name` and `GUID` form
the importable row identity. If ETABS returns `Period`, `Value`, `SDS`, or `SD1` in the editing
array, the guard verifies any supplied values against the trusted read and strips them before staging.
Function creation, deletion and renaming are refused. This adds one key and seven editable fields
(8 -> 9 keys, 45 -> 52 fields). The schema source is the live ETABS 23 `GetAllFieldsInTable` probe,
`table-keys-wind-rs.json` (table version 1, 13 fields), recorded in
`docs/np-h3-rs-asce716-mutation-ledger.md`.

`RunAnalysis` makes **ETABS save the model at its current path**. This is ETABS behaviour, not a
ScriptHost file write. A model path must already exist; script file-save operations remain refused.
The host does not create a scratch copy for this call.

There is no separate per-call deadline. `limits.wallClockSec` defaults to **300 seconds**, accepts
1 through 600 seconds and covers attach, script execution (including the entire synchronous
`RunAnalysis`) and final host checks. An analysis of around one minute fits the default budget,
provided the other work also completes within it. The watcher checks every 250 ms and on completion;
a visible dialog can end the wait sooner. On expiry it closes the run and returns `uncertain / timeout`,
leaving an entered incomplete write uncertain in `familiesWritten`. It abandons the STA without
interrupting a dispatched COM call; ETABS may still finish and save. Late completions cannot change
the frozen result and later script calls are refused. Deadline code is unchanged; this is code review
and fake-API coverage, not a live duration or dialog certification.

A member without a reviewed row is refused as `etabsUnclassified`. A row without an access or a return
class is refused the same way.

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
- **COM surface.** `Etabs/ComSession.cs` is the only file that touches COM. The lifecycle pipeline retains
  the 9 entries in `SymbolPolicy.HostComMembers` (the original seven plus database navigation and startup cancel). Edit validation has a separate, closed, read-only list of
  9 members: `cSapModel.LoadCases`, `cLoadCases.GetTypeOAPI`, both case `GetLoads` calls,
  `cDatabaseTables.GetTableForEditingArray`, `cSapModel.GridSys`, `cGridSys.GetNameList`,
  `cSapModel.AreaObj`, and `cAreaObj.GetNameList`.
  Each read checks the terminal gate outside its lock, so a
  blocked read cannot block timeout closure. A late read cannot admit a setter or update the frozen result.
  Names outside these lists are refused; validation cannot dispatch a write.
- **Dialog probe.** The probe reads visible top-level `#32770` windows of the pid, with
  `InternalGetWindowText`, which sends the window no message. It has no input, focus or close call.
- **Class** (`Run/Classifier.cs`, first matching row wins): `compileFailed` (before attach only), `uncertain`,
  `mutated` (an entered call with `access: write`), then `readOnly`.
  - An entered call that threw or never completed is `incompleteCall`, also when the script caught the
    exception.
  - A table-guard trip is ALWAYS `hostFailure`, whatever else happened (CM1-M1, CM1-C1 ruling 1).
  - Only a failed reviewed COM dispatch is `comFailure`. Any other host exception (a probe, the loader) is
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
