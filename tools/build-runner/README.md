# Build runner

Requires PowerShell 7 on Windows and a separately published ScriptHost using the v2 result contract.
This folder does not build or publish the host. The tests substitute both external boundaries and
need neither ETABS nor ScriptHost installed.

## Bind a session

The engineer first opens the working copy in ETABS and saves a baseline version. The runner uses the
fixed state directory LocalApplicationData/EtabExtension/build-sessions, outside the checkout (enforced by the runner):

~~~powershell
pwsh tools/build-runner/build-runner.ps1 -Start -ModelPath 'C:\models\model.edb' -ScriptHostPath 'C:\host\ScriptHost.exe'
pwsh tools/build-runner/build-runner.ps1 -Inputs 'C:\geometry\inputs.json'
pwsh tools/build-runner/build-runner.ps1 -Check -Script 'C:\scripts\build.cs'
pwsh tools/build-runner/build-runner.ps1 -Write -Script 'C:\scripts\build.cs' -Label 'materials'
pwsh tools/build-runner/build-runner.ps1 -Compare C-MATERIAL -Script 'C:\scripts\compare.cs'
pwsh tools/build-runner/build-runner.ps1 -Practice -Script 'C:\scripts\practice-lint.cs'
pwsh tools/build-runner/build-runner.ps1 -Complete
~~~

Start requires exactly one running ETABS and no cargo/rustc/ScriptHost processes, with at least 3 GiB free RAM. It captures the process ID,
start ticks and executable path. The supplied model path must be an existing absolute .edb path;
ScriptHost verifies that it is the open model before and after each script. Start itself makes no
COM connection. The model path and host location are engineer setup inputs, available only at Start.
The state directory is fixed; environment overrides are ignored.

Start also fixes a 600-second run budget, default script units (kip, ft, F), write families, host
build ID, and SHA-256 pins for the executable, managed payload, ScriptHost API assembly, the member, deny and table policy files and comparison
list. The policies beside this source tree must match the embedded policies reported by the
published host's version command. A policy change requires a matching published host and a new session.
The member policy with viewport refresh has SHA-256
`6104cfc28391034795e3e6f7aab8625f11524b7a1a1a729b0d04affb30b5d063`.
The table policy has SHA-256
`c5992eac7ceb6ec6d982b6962c7b5f0f740a2ab22d13e02acdcb6b20ccf8cdbb`.
The required comparison list has SHA-256
`0814caf8724c4e64b21908829056a7948a3dd0f6f034e268b9a14a714d3478ab`.
The member policy includes `cGridSys.GetNameList` so scripts can read an existing grid system's
name before adding its first grid lines. Before completion, scripts may set their needed units.
ScriptHost must restore the original units.

Write requests include `tables` for the table API and the family assigned to each editable table
by the table policy. For example, use `grid` for Grid Lines additions, `material` for material
definitions, `frameObject` for frame load assignments, and `areaObject` for uniform load set
assignments. Start a new session to pick up runner
write-family changes.

The agent must invoke the runner with its shell tool in background mode (for example,
run_in_background), or set the tool timeout above the ScriptHost clock plus 60 seconds
(above 660 seconds for the ordinary 600-second clock). Killing pwsh at the tool timeout
orphans ScriptHost and leaves the session pending and latched. Wait for the background
command to finish before issuing the next runner command.

For a timeout experiment the engineer can add -TestClockSec (1–599) to Start. That permanently
marks the session as a test; completion is refused even if every comparison passes. The ordinary
write/compare parameter sets expose no process, model, families, clock, receipt path or run ID options.

## Register geometry inputs

Before the first write, use `-Inputs <json-path>` or `run_script` with
`{"verb":"inputs","inputsPath":"C:/geometry/inputs.json"}`. Register once per session.
An identical byte-for-byte retry returns the existing record. The runner stores the original
UTF-8 bytes as `inputs.json` with the session receipts and records their SHA-256 and byte count.
It hashes each source file and requires its SHA-256 to match the one declared by the extractor.
Use local source paths, either absolute or relative to the original JSON file.

The root requires a `sources` array of `{path,sha256}` objects and a `units` object with
`length` and `force` strings. Optional arrays are `stories`, `grids`, `columns`, `walls`,
`slabs`, `materials`, and `sections`. A column has `id`, `story`, `x`, `y`, `section`,
and `angle`. A slab has `story` and `polygon` with two-number points. Optional
`loads` and `extra` are objects. Unknown top-level fields and non-finite numbers are refused.

Use the read-only `Input` global in write and comparison scripts. For example,
`Input!.Columns[0].X` reads a coordinate and `Input!.Raw` exposes the JSON tree.
Use `Input.Units` when interpreting recorded values. Scripts still have no file access.
Each check and run receipt carries `inputsSha256`. Completion checks the pinned copy,
the receipt digests, and the comparisons for that record. Comparisons made before
registration must be renewed. Sessions without a registered record can still run existing scripts.

## Execution and receipt checks

An exclusive file handle covers Start, Inputs, Check, Write, Compare, Practice and Complete.
Check compiles with the session pins and write families in its own run folder, writing
check.request.json and check.result.json. It returns CHECKED or FAILED followed by a predicate,
without attaching, adding a log row, or arming a latch. Before completion, a Write or Compare
refused because that lock is held creates a separate lock-refused.latch marker using CreateNew,
without taking the lock. Repeated refusals retain the marker. Write, Compare and Complete
refuse while it exists. A successful new Start clears it.
Every run receives a new UUID, request file and previously absent result path beneath the session directory. The code is read once
and its UTF-8 digest is bound to the request and both receipts. A successful compile check precedes
run; a failed check never reaches run. Host output is captured in separate stdout/stderr files.

A run prints OK only after these checks:

- A fresh result file, exact scripthost.result.v2 schema, matching runId and scriptDigest.
- Class readOnly or mutated; Compare requires readOnly. No uncertainReason, thrown exception or denied members.
- Zero nonZeroStatus, threw, refused and incomplete call counts.
- Complete, untruncated trace and no tableGuard trip.
- Zero failed/uncertain family writes; every table edit applied and observed in a later read.
- Zero get/set/restore unit statuses and identical original/restored units.
- Both observed paths resolve to the bound .edb or its same-directory, same-stem .$et sibling, ignoring case.
- Unchanged host, policy, payload and required-list hashes.
- A complete, correctly typed v2 document, attached host, no dialog, timeout or truncated output, and matching host build.

A failed Write compilation prints FAILED followed by its predicate and exits 1 without latching,
adding a write log row, or advancing the sequence. A successful retry followed by all required
comparisons can reach COMPLETE.
Compilation completes before the write latch is armed. A failed write run latches the session.
An interrupted pending invocation also prevents reuse. Comparisons use an empty JSON writeFamilies
array for both check and run. A check report containing a write member is refused before run,
even if it says passed.

Before completion, a write can return `REFUSED-NO-CHANGE` for an attested
pre-dispatch guard refusal or `NO-CHANGE (thrown)` for a script exception
before any model-family write. Both exit 1. The runner checks the complete
trace and request cap, the bound model paths and content hash, and unit
restoration. A qualifying guard run has one refusal with no later exception.
A qualifying script-throw run has zero refusals. Both require zero apply
calls, table edits and model-family write receipts. The only permitted
entered writes in this proof are successful, accounted-for present-unit
changes whose original units were restored.

The first three qualifying runs share one session counter and preserve earlier
comparisons. The fourth latches the session and returns `FAILED refusal-limit`.
Failed and no-change verdicts report the exception type, the first 500 message
characters and the last script Log line. For COM failures, the detail includes
the HRESULT in hexadecimal. A separate script exception appears as
`scriptException` when a COM failure also occurred. The main fields show
`null` when the run has no exception or has logged no lines.

Every answer begins with the verdict, then
IDS session=<id|-> run=<id|-> digest=<sha256|->. A dash means the identifier is not available;
early refusals have no run folder. Missing or empty -Script prints FAILED arguments and
IDS session=- run=- digest=-, then exits 1. Receipts are bound to the printed run ID and code digest.
Successful registration and COMPLETE with a registered record add an `INPUTS` line containing
JSON with `path`, `sha256`, and `size`. The MCP relay returns these fields as `result.inputs`.
The runner records the run ID, sequence, kind, name, outcome, counts, write members and write families. Successful CSI
write members are identified through run return-code entries intersected with the check report.
Data-returning write members are conservatively retained from the check report, since the result
contract has no per-member execution trace for them. This can refuse the unlock exception but cannot
admit an extra write through it. The observed unlocked state is recorded as well.

A comparison script's final output line must have this exact form (positive examined count, zero differences):

~~~text
COMPARE C-MATERIAL examined=1 different=0
~~~

Counts are agent-reported; they are never inferred from a successful compile or process exit.
Failed comparisons remain in the log, including their counts when the summary parses.

### Practice

Use `-Practice -Script <path>` for advisory reads before the first write and after analysis.
Practice uses the session's pinned target, inputs and host. It admits pure model and result reads from
the pinned member policy and requests zero analysis runs. Changes to display filters, output selection,
object selection, and views are refused before attach. The runner saves both receipts alongside `practice.log`.
Practice leaves the ledger, latch and COMPLETE bytes unchanged. While holding the session lock,
the runner reads its own ledger and passes the latest successful analysis run ID to ScriptHost if
that analysis followed the last model write. ScriptHost exposes it as `PracticeAnalysisRunId`.
Frozen inputs cannot supply this ID. Modal rows must identify the same run and belong to a finished
case. When the runner has no current analysis ID or the modal data lacks matching run evidence,
the modal and first-period checks report `unavailable stale-results`.

Log one line per check as `PRACTICE <check> examined=<n> flagged=<m> <reason>`.
Validated lines follow `OK` and `IDS` in runner output. Any flag count up to the examined count is
advisory. If the read or verification fails, the runner returns
`PRACTICE unavailable examined=0 flagged=0 <reason>` and `IDS` with exit status 0.
The runner supplies `template-units` from the receipt's original force and length units.
It compares them with the pinned `units.force` and `units.length` and the independent
`units.workbook` and `units.drawing` declarations when present. Use ETABS unit names such as
`kip` and `ft` in those declarations. Missing declarations are reported as unavailable.

For ASCE 7-16 `C-ELF` comparisons, read `Load Pattern Definitions - Auto Seismic - ASCE 7-16`
with `cDatabaseTables.GetTableForDisplayArray`. Use a single blank field request to read all display
fields and match rows by `Name`, including the `Seismic (Drift)` patterns. Check the CSI status and
require the fields used by the comparison in `FieldsKeysIncluded`.

## Completion

The runner evaluates every log entry and requires the latest successful result
for all 21 comparisons. The pinned comparison rules map model-write families
to the comparisons they stale. A `model` write stales all comparisons, as do
model-wide application writes. Analysis results require freshness after any
model write, subject to the historical final-unlock exception. Viewport
refreshes do not affect comparison freshness.

After `COMPLETE`, run a `-Write` script containing `SapModel.View.RefreshView(0, false);` to show
the finished model at the default zoom. The runner serializes this call with other ETABS work and
checks its receipt. After completion, scripts may read any members allowed by ScriptHost and call
`cView.RefreshView` or `cView.RefreshWindow`. `-Compare` still requires read-only scripts. The runner
rejects `cSapModel.SetPresentUnits` and every other script write during the compile check, before
ScriptHost attaches to ETABS. Pre-attach refusals leave the verified completion sequence, run log and latch
state intact. Later reads and refreshes preserve the `C-*` evidence used to establish completion.

The agent authors the comparison code and reports its counts. The runner establishes read-only
execution, ordering and coverage of the required names; it does not independently establish that
the comparisons express the engineering requirements correctly.

Failure leaves any already-applied model changes in place. The engineer waits for ETABS to become
idle, closes the project, creates a new working project from the approved template, saves its
baseline and starts a new session. Start retains the old session directory for inspection.
A timed-out COM call may still finish in ETABS; there is no cancellation or rollback claim.

## Offline verification

~~~powershell
pwsh tools/build-runner/build-runner.selftest.ps1
~~~

No Pester dependency. Each group reports a nonzero examined count and documents the mutation it
is intended to catch. A-7 examines 26 answers, including a failed Write compile, successful retry,
all 21 required comparisons (231 examined items), and COMPLETE. It catches a pre-run failure
logged as a failed write, a latch armed before compile, and IDs missing on a failure. It also checks
receipt binding, the log runId, run failure latching/logging, and compile-only behavior. A-8 is one
counted argument contract case with nine missing, empty or valueless -Script variants across
Check, Write and Compare. Fixtures contain synthetic identities and values; the result/check field
names follow host receipts, while the v2 additions follow the current closed contract.
T14 catches removal of a writable member or table policy family from `FixedFamilies`, including
`grid` and `options`, by checking the committed policy files. T15 checks Grid Lines intent in both
runner requests and acceptance of an applied and read-back table edit receipt.
T16 checks that Start rejects a host with the previous table policy hash and accepts the ASCE 7-16
edit receipt with `loadPattern` intent in both runner requests.
T17 checks material definition, frame load assignment, and uniform load set assignment receipts
and their write families in both requests. It also checks that a missing uniform load set assignment
read-back fails the write.
T18 checks the member policy pin, persisted completion, and post-completion reads and refreshes.
It catches removal of the compile-check gate that refuses `SetPresentUnits` alongside `RefreshView`
and verifies that refused attempts leave completion intact.
T19 catches ignoring failed comparisons logged after the saved completion sequence. It verifies
that `-Complete` refuses, revocation persists, and a passing retry restores completion.
T20 through T22 exercise a clean r7 receipt, restored units, the named field of a typed member
refusal, comparison freshness, and a retry after refusal. The mutations cover the second refusal
in r9, caught and uncaught exceptions, inconsistent receipt counts, a prior apply, a truncated trace,
model-family and unaccounted writes, an unrestored unit setting, a changed model file, a missing
attestation, a view refresh, and a fourth qualifying refusal.
Do not store working scripts, model information or live receipts in this repository.
