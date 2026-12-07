# NP-H4: ETABS lock sibling model identity

ETABS 23 can report `model.$et` after saving `model.edb`. ScriptHost now accepts
that same-folder, same-stem sibling at both model identity checks, using the
case-insensitive rule from CLI `SaveModelService.IsLockSiblingOf` (also used by
`SaveAndExit`). ScriptHost has no reference to the CLI project, so the small rule
is copied with a source comment. The raw before/after observations are retained.

## Counted regressions

`ModelIdentityTests` contains seven named regressions and 11 fake-ETABS scenarios.
Each negative fixture runs once before the script and once after it. Before-run
refusal asserts zero entered calls, no script dispatch/log/running phase and no
unit setup. After-run refusal asserts the script ran and reports `modelFileChanged`.
Successful cases assert both raw observations and the script's entered calls.

| Named regression | Scenarios | Mutation |
| --- | ---: | --- |
| `drop_the_et_sibling_rule_before_run` | 1 | M01: use strict path equality before the run |
| `drop_the_et_sibling_rule_after_run` | 1 | M02: use strict path equality after the run |
| `accept_any_et_with_a_different_stem` | 2 | M03: accept any `.$et` |
| `accept_any_extension_including_e2k` | 2 | M04: omit the sibling extension check |
| `accept_any_et_in_another_folder` | 2 | M05: compare only names without their folders |
| `accept_a_blank_model_answer` | 2 | M06: accept a blank answer |
| `compare_the_same_path_case_sensitively` | 1 | M07: make exact-path equality case-sensitive |

The before-run sibling fixture uses different letter case for the full path and
`.$ET` extension, then reports the expected `.edb` after the run. The after-run
fixture starts on `.edb` and ends on `.$et`. The case-only control exercises both
comparisons in one run.

## Copy / mutate / red / restore

All seven mutants compiled and failed their named regression assertions (exit 1).
Each experiment copied production source, mutated it, checked RAM, ran the named
test with `dotnet test ... -m:1 -nr:false -p:UseSharedCompilation=false --no-restore
--filter FullyQualifiedName~ModelIdentityTests.<name>`, restored from the copy in
`finally`, refreshed the source timestamp, and verified SHA-256. All seven restores
matched `17217AE5E8D1029A6BB7C2B28FE476C318CD3710BB4C674557E26E3E8A802E01`.
The complete solution was rebuilt with `-m:1 -t:Rebuild` after mutation testing to
invalidate mutant assemblies. All 11 focused scenarios passed before mutations.

Final production validation (RAM checked before each test run):

- `dotnet build EtabExtension.CLI.slnx -m:1 -nr:false -p:UseSharedCompilation=false -t:Rebuild`: exit 0, zero errors (410 warnings).
- `dotnet test EtabExtension.ScriptHost.Tests\EtabExtension.ScriptHost.Tests.csproj -m:1 -nr:false -p:UseSharedCompilation=false --no-restore`: 95 passed, zero failed/skipped.
- `dotnet test EtabExtension.CLI.Tests\EtabExtension.CLI.Tests.csproj -m:1 -nr:false -p:UseSharedCompilation=false --no-restore`: 947 passed, zero failed/skipped.

The run-specific verification record and individual logs are under
`D:\Work\alpha-live-evidence\briefs\_runs\codex\np-h4-verification.md` and
`np-h4-logs`. These tests use fake ETABS; no live ETABS certification is claimed.
