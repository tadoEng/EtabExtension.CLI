# ScriptHost (Code Mode, CM-1)

`ScriptHost.exe` compiles a C# script against the user's installed `ETABSv1.dll`. Before any attach, it
refuses everything outside the reviewed policy. **CM-1a** is the compiler and the policy. **CM-1b** adds the
call-site instrumentation and the host receipts. **CM-1c** adds the `run` verb: the process and dialog probes,
the attach through the 7 host COM members, the STA runner and the classifier. Everything is proved on a fake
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
| `denied-members.v23.json` | 7 ETABS deny families, 253 members | GENERATED: `pwsh tools/gen-scripthost-policy.ps1` |
| `member-policy.v23.json` | 154 reviewed rows (effect, access, return class), all `modelData` | hand-reviewed against Cardex `etabs-api-23.3` |
| `table-policy.v23.json` | 8 table keys, 54 fields, each key mapped to one build family | hand-reviewed; neutral ETABS table keys only |

The additional 12 read-only rows were reviewed by exact Cardex page title. Four pages
(`cAreaObj.GetDesignOrientation`, `cAreaObj.GetProperty`, `cFrameObj.GetDesignOrientation`,
`cPropMaterial.GetTypeOAPI`) document only an `Int32` return, without zero-is-success semantics.
Their return class is `data`; the other eight explicitly document a CSI status.

The additional 26 build and read-back rows were reviewed by exact Cardex page title. They add
9 writes and 17 reads: areaObject (5), frameObject (3), frameSection (4), pointObject (2), grid (3),
label (3), loadPattern (3), and application (3). Counts return data; the other new methods explicitly
document zero-success status returns. New navigation properties return data.

All writes use the interface's existing family; no family was added. The application family now accepts
write intent for the reviewed SetPresentUnits row. SetPresentUnits_2 remains host-only, as do model file,
lock, lifecycle and analysis operations. Existing load-code reads are reused. No table policy changed.

Six creation/deletion rows are excluded: `cLoadPatterns.Add`, `cLoadPatterns.Delete`,
`cCaseModalEigen.SetCase`, `cCaseStaticLinear.SetCase`, `cCombo.Add`, and `cLoadCases.Delete`.
Matching write intent does not admit them. The reviewed policy now contains 154 rows.

Every count is pinned by `PolicyCountsTests`. The installed-API test (`InstalledApiTests`) regenerates the
manifest and checks every row against the real DLL. That test is SKIPPED (which is not passed) when the
DLL is absent; set `SCRIPTHOST_ETABS_API_DLL` to point at another copy.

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

- **Run-time table guard.** `SetTableForEditingArray` passes the ACTUAL key and fields through the table policy
  before the call. The order of the checks is key, family in `writeFamilies`, then fields. A trip refuses the
  call, records `observed.tableGuard`, and latches: every later ETABS call of the run is refused and counted in
  `calls.refused`.
- **Applied and read back.** Every edit attempt is listed. Only an edit whose setter returned 0 (staged) and
  that no successful cancel discarded can become `applied`, through a later `ApplyEditedTables` returning 0;
  this does not prove the imported values. `readBackObserved` needs a later read of the same key that returns 0.
  A setter that returns non-zero or throws is never applied.
- **Trace cap.** `limits.maxReceipts` caps the ENTRY receipts. At the cap the next call is refused,
  `trace.truncated` is set, and the same latch applies.

The mutation runs are in `docs/cm1b-mutation-ledger.md`.

## Result contract v2

The advertised contract is now `scripthost.v2` and run results use `scripthost.result.v2`.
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
| 8 | flushes `attaching`, starts the wall clock, then `new Helper()` → `GetObjectProcess(ProgID, pid)` → `SapModel` | `uncertain / comFailure` (a failed dispatch) or `hostFailure` (anything else) |
| 9 | the open model is `expectedModelPath` (full path, letter case ignored) | `uncertain / modelFileChanged`, the script does not run |
| 10 | no dialog of the pid is open | `uncertain / dialogBeforeRun` |
| 11 | reads the units, sets the requested ones; both statuses checked | `uncertain / unitsNotSet`, the script does not run |
| 12 | checks the dialog probe and the deadline again, then runs the script with the receipts installed on its flow | a dialog: `uncertain / dialogBeforeRun`; no time left: `uncertain / timeout` |
| 13 | restores the units (status checked), reads the file name and the lock state again | `uncertain / unitsNotRestored` or `modelFileChanged` |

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
- **COM surface.** `Etabs/ComSession.cs` is the only file that touches COM. It dispatches through one table of
  the 7 members in `SymbolPolicy.HostComMembers`, and a name outside the table is refused.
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
