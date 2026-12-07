# ASCE 7-16 existing response-spectrum function edits (NP-H3)

The policy adds `Functions - Response Spectrum - ASCE7-16` to the existing `function`
family. Exactly seven inputs are editable: `Ss`, `S1`, `TL`, `SiteClass`, `Fa`, `Fv`,
`DampRatio`. Counts change from 8 to 9 keys and 45 to 52 editable fields; member-policy
rows remain 163. All other trusted columns remain identity under the #55 multiset guard.

## Schema evidence

Source: live ETABS 23 `GetAllFieldsInTable` probe at
`D:\Work\alpha-live-evidence\briefs\_runs\np0-1208\evidence\table-keys-wind-rs.json`.
SHA-256: `9377D7CC4D2C6DA6F281B6CFE8F9F3A00A20754780BFD7487B30DBCEAD49372C`.
The exact key above returned 0, table version 1, 13 fields:

| Fields | Probe importable | Policy |
| --- | --- | --- |
| Ss, S1, TL, SiteClass, Fa, Fv, DampRatio | true | editable |
| Name, GUID | true | identity only |
| Period, Value, SDS, SD1 | false | identity only, read-only |

This live probe supplies the table schema. The new tests exercise fake-API admission
and staging; they do not certify a live ETABS import or workbook-to-model comparison.
No CSI API call or runtime guard implementation changes.

## Counted regressions and mutations

`ResponseSpectrumTablePolicyTests` has four named tests, one scenario each. Every
scenario checks one trusted read and exact setter/apply/write/refusal counts.
Acceptance requires one setter, one apply, two write receipts, zero refusals and one
applied edit. Each refusal requires zero setters/applies/write receipts, two refusals
(setter and later apply), `rowIdentityChanged`, a scope-failure latch and no table edits.

Each experiment copied the production file, mutated it, checked RAM, ran its named test
with `dotnet test ... -m:1 --no-restore --filter FullyQualifiedName=...`, required one
assertion failure in the TRX (not a build failure), and restored from the copy in `finally`.
All four were caught and all four restore hashes matched. A forced solution rebuild
after restoration removes the possibility of reusing a mutant assembly.

| ID | Production mutation | Named test | Assertion failure |
| --- | --- | --- | --- |
| M01 | Bypass multiset equality for the function family | readmit RS function creation | setters expected 0, actual 1 |
| M02 | Add SDS to this allowlist and repin the mutant field count to 53 | allow a read-only field | setters expected 0, actual 1 |
| M03 | Build identity from allowed fields only | identity by allowed fields only | setters expected 0, actual 1 |
| M04 | Treat every field as identity | accepted existing RS Ss/S1/SiteClass edit | setters expected 1, actual 0 |

M01-M03 respectively add a second function row, change SDS, and rename Name.
M04 edits Ss/S1/SiteClass on the existing row while preserving all six identity columns.
The accepted test also pins the exact seven-field allowlist and `function` ownership.

Restored SHA-256 values:

- `EditScopeGuard.cs`: `8CDE490218BE52D1A87745377A54269D61951DE86230720FAFD39B0EDC924499`
- `table-policy.v23.json`: `675043869284ACBCF1102663AD16D461CD506BA4DF68A6072B8FEC7C2900616E`

Raw mutation TRX/logs, the copy/mutate/red/restore driver, RAM observations and final
gate results are in `D:\Work\alpha-live-evidence\briefs\_runs\codex\np-h3-verification.md`
and its `np-h3-logs` directory.
