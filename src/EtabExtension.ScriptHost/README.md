# ScriptHost (Code Mode, CM-1)

`ScriptHost.exe` compiles a C# script against the user's installed `ETABSv1.dll`. Before any attach, it
refuses everything outside the reviewed policy. This slice is **CM-1a: compiler and policy only**. It has no
attach, no run and no instrumentation; those are CM-1b and CM-1c.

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
