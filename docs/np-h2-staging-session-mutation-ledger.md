# Host-owned table staging (PR #55 r3)

Every run admitting `tables` attaches to the requested instance, obtains `DatabaseTables`, and
checks `CancelTableEditing` before any other model operation or script call. Cancel clears every
stored table, including unrelated GUI/earlier-run edits. A nonzero return or dispatch exception
stops the run as `uncertain / comFailure` with zero script receipts. The closed host COM surface
now has nine entries: the previous seven plus database navigation and startup cancel.

The host ledger contains only successful checked stages not consumed by apply/cancel. Apply
refuses before dispatch if the ledger is empty, a stage failed/threw/was refused, or a stage is
incomplete. A later successful stage does not erase failure. Apply/cancel empty the ledger on
success, nonzero status or throw. Failed apply/cancel requires successful script cancel before
further apply. Existing scope-refusal latches remain host failures; script cancel is permitted
for cleanup but cannot erase the latch. CSV-string setters remain unadmitted; file setters denied.

## Counted regressions

Eight named tests execute 15 scenarios, with exact setter/apply/cancel/refusal counts:

| Named regression | Scenarios |
| --- | ---: |
| bare apply | 1 |
| apply after a failed stage | 2: nonzero, throw; successful stages surround the failed attempt |
| apply after a refused stage | 1: valid stage, refused identity change, apply, cleanup cancel, apply |
| skip the run-start cancel | 1: unrelated pending table alongside a valid wind edit |
| failed run-start cancel | 2: nonzero and throw; zero script receipts and no running phase |
| valid wind stage then apply | 1 |
| second apply without a new stage | 3: first apply succeeds, returns nonzero, throws |
| cancel consumes stages and only successful cancel restores eligibility | 4: successful/nonzero/throwing cancel; recovery after a failed setter |

Startup ordering includes the necessary helper construction, PID attach and model/database
navigation; cancel is the first actual database/model operation. The seeded pending-table test
also asserts zero unchecked tables reach apply. Host startup calls are outside script receipts.

## Copy / mutate / red / restore

Each experiment copies the production source, mutates a validation decision, checks RAM, runs
the named test with `dotnet test ... -m:1 --no-restore --filter FullyQualifiedName=...`, requires
an assertion failure (not a build failure), restores from the copy in `finally`, and verifies SHA-256.
All eleven experiments were killed; all eleven restore hashes matched.
The first post-mutation incremental test run reused the last mutant assembly because copying back
the original also restored an older timestamp. A forced solution rebuild (`dotnet build
EtabExtension.CLI.slnx -m:1 -t:Rebuild`) invalidates that assembly before the final production run.

| ID | Mutation | Named regression |
| --- | --- | --- |
| R3-M01 | Allow an empty ledger | bare apply |
| R3-M02 | Ignore the failed-stage flag | apply after a failed stage |
| R3-M03 | Do not poison apply after a throwing setter | apply after a failed stage |
| R3-M04 | Bypass apply admission, including the refusal latch | apply after a refused stage |
| R3-M05 | Skip startup cancel for the admitted tables family | skip the run-start cancel |
| R3-M06 | Ignore positive nonzero startup cancel status | failed run-start cancel |
| R3-M07 | Do not record successful checked stages | valid wind stage then apply |
| R3-M08 | Retain consumed ledger entries | second apply without a new stage |
| R3-M09 | Skip ledger consumption on script cancel | cancel consumes stages and only successful cancel restores eligibility |
| R3-M10 | Treat failed cancel as restored eligibility | cancel consumes stages and only successful cancel restores eligibility |
| R3-M11 | Skip ledger consumption after a throwing apply | second apply without a new stage |

Restored production hashes:

- `Receipts.cs`: `7EB0DDBCAA8F07CE58B5028A9B358F8F75C38893284F459E1837CAB4E02A5331`
- `RunPipeline.cs`: `E4B155D70476E3EFA425137C389FFE97A412526FADBBB0CCFB1DE445771D7FA0`

Cardex local CSI documentation checked before implementation: `cDatabaseTables.CancelTableEditing`
clears all tables stored by SetTableForEditing functions; `ApplyEditedTables` imports all such
stored tables. Both return zero on success. Source: `D:\Work\Cardex\.cardex\etabs-api\pages.jsonl`,
symbols on lines 334–335. This verification uses fake execution and installed API metadata;
it does not claim live ETABS certification.
