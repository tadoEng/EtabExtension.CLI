# ScriptHost (Code Mode, CM-1)

`ScriptHost.exe` compiles a C# script against the user's installed `ETABSv1.dll`. Before any attach, it
refuses everything outside the reviewed policy. **CM-1a** is the compiler and the policy. **CM-1b** adds the
call-site instrumentation and the host receipts (library only, proved on a managed fake). There is still no
attach and no `run` verb: that is CM-1c.

## Verbs

| Command | CM-1a behaviour |
| --- | --- |
| `ScriptHost version` | writes the build id and the policy counts and hashes as one JSON line |
| `ScriptHost check --request <file>` | validates the request; compiles with the closed reference set; walks the resolved symbols; writes a closed `scripthost.check.v1` document to the request's `resultPath` (card amendment CM1-A1.1) |
| `ScriptHost run --request <file>` | exit 64, "not available" (CM-1b/c) |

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
| `denied-members.v23.json` | 7 ETABS deny families, 254 members | GENERATED: `pwsh tools/gen-scripthost-policy.ps1` |
| `member-policy.v23.json` | 122 reviewed rows (effect, access, return class), all `modelData` | hand-reviewed against Cardex `etabs-api-23.3` |
| `table-policy.v23.json` | 8 table keys, 54 fields, each key mapped to one build family | hand-reviewed; neutral ETABS table keys only |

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

## Build

A Release build requires `-p:ScriptHostBuildId=<id>` and fails without it. Debug builds use `0.1.0+gdev`.

## Dependencies

| Package | Version | Licence |
| --- | --- | --- |
| Microsoft.CodeAnalysis.CSharp.Scripting | 5.0.0 | MIT |
| Microsoft.CodeAnalysis.Scripting.Common (transitive) | 5.0.0 | MIT |
| Microsoft.CodeAnalysis.CSharp (transitive) | 5.0.0 | MIT |
| Microsoft.CodeAnalysis.Common (transitive) | 5.0.0 | MIT |
| Microsoft.CodeAnalysis.Analyzers (transitive, build-time) | 3.11.0 | MIT |

Nothing of ETABS ships: the API DLL is the user's, and it is read from the path given in the request.
