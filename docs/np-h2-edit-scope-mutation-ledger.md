# Restricted edit guards

Both case SetLoads wrappers and SetTableForEditingArray call the host's EnterChecked hook before
an entry receipt or setter dispatch. A refusal latches the run. The host uses independent, fresh
reads; script-provided read results never supply the validation baseline.

## Regression counts

- Case loads: 24 executions across both setters, including 6 changed non-SF columns, missing and
  wrong-type cases, failed type/load reads, throwing reads, changed NumberLoads, malformed arrays,
  and two accepted SF-only edits. Every refusal asserts zero setter dispatches and zero writes,
  the exact trusted-read count, and two refused calls (the setter and a later caught call).
- Table edits: six named cases. Addition, deletion, duplicate multiplicity, non-allowed field change
  and failed trusted read each assert one trusted read, zero staging/apply dispatches, zero writes
  and two refusals. The allowed-field control asserts one read, one setter and one apply. It reorders
  rows and columns. Duplicate multiplicity keeps the row count and distinct identity set unchanged.
- Policy: nine identity fields are no longer editable, leaving 45 editable fields across eight keys.
- Pipeline: two caught-refusal cases remain hostFailure, with zero writes; three delayed trusted-read
  cases time out and cannot dispatch setters after returning late.
- COM audit: five exact trusted-read names are pinned; a write name is refused. The host surface has
  nine members after r3 adds database navigation and startup cancel. All host COM dispatch remains in ComSession.cs.

## Copy / mutate / red / restore

Each experiment copies the production source, changes one validation decision, runs its named test
with a RAM check and -m:1, requires an assertion failure, then restores the original copy and verifies
its SHA-256. These 16 mutants were killed:

| Mutation | Named regression |
| --- | --- |
| Bypass existing-case/type check | readmit missing case |
| Bypass existing-case/type check | readmit wrong case type |
| Ignore failed type read | ignore failed trusted case-type read |
| Ignore nonzero load read | ignore failed trusted load read |
| Admit after throwing read | ignore throwing trusted load read |
| Ignore NumberLoads change | readmit NumberLoads change |
| Ignore non-SF equality | readmit non-SF load entry change |
| Compare SF as immutable | accepted factor-only edit |
| Bypass row multiset check | readmit table row addition |
| Bypass row multiset check | readmit table row deletion |
| Compare distinct identities without multiplicity | duplicate row |
| Drop identity columns | change a non-allowed field |
| Treat allowed fields as identity | accepted allowed-field edit |
| Ignore nonzero table read | failed trusted table read |
| Lose the refusal host fact | caught edit-scope refusal remains hostFailure |
| Admit after terminal closure | late trusted read cannot dispatch a setter |

The table baseline is read immediately before staging, not at ApplyEditedTables. At run start, the
host cancels all pre-existing pending tables; failed cancellation refuses the run before script execution.
Within the run, multiple checked stages can coexist. Apply requires a nonempty unconsumed ledger and
no unsuccessful stage since successful cancel. Apply/cancel consume that ledger even on failure.
Guard refusals remain latched; script cancel is allowed for cleanup without erasing the host failure.
CSV-string and file setters remain outside admission. R3 regressions and mutations are recorded in
`np-h2-staging-session-mutation-ledger.md`.
This is fake-API and installed-metadata verification; it does not claim live ETABS certification.
