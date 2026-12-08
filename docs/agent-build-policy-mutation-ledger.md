# Policy row regression ledger

Five member declarations are checked against the ETABS 23.3 Cardex corpus. The two run-flag methods document zero-success status. The area group setter and the two eccentricity methods document only Int32; they are classified as data returns. None has a file, path or program parameter.

## Counted coverage

- Member intent: 6 cases, comprising admission with the owning family and refusal without it for each of 3 writes. Refusals happen during check, before attachment.
- Reads: 2 cases through the run pipeline on the managed fake, with empty write intent and readOnly results.
- Neighbours: 5 refused calls with every request-admissible write family present. Analysis-model creation and result deletion retain their explicit denial; the other three remain unclassified.
- Spectrum: 6 fixtures, comprising an edit of all 7 inputs, row addition, row deletion, Name, SDS and SD1 changes. Existing named tests are preserved.
- Load sets: 5 fixtures, comprising a value edit, row addition, row deletion, set-name and pattern changes. Two existing rows share a set name and differ by pattern. A separate single-field pin checks the committed JSON against the expected probe field key.
- Unlisted tables: 10 cases over 5 keys, each with a display read and a refused edit.

No production guard implementation is changed. Installed-API tests inspect DLL metadata only. No test in this change operates a live ETABS process.

## Mutation experiments

All 11 experiments below were detected by assertion failures. Only policy JSON files were mutated; each was saved in memory and restored byte-for-byte in a finally block, with matching SHA-256 required. Every experiment produced a fresh TRX. Compilation failures did not count as detections.

| Mutation | Test that failed | Restoration |
| --- | --- | --- |
| M01: remove the area group-assignment row | `PolicyCountsTests.the_policy_counts_are_pinned` | Saved bytes restored; SHA-256 matched |
| M02: move the area write to frameObject | `AgentBuildPolicyRowsTests.three_write_members_require_their_own_family` | Saved bytes restored; SHA-256 matched |
| M03: mark the eccentricity read as write | `AgentBuildPolicyRowsTests.two_reads_run_read_only_without_write_intent` | Saved bytes restored; SHA-256 matched |
| M04: admit combo creation | `AgentBuildPolicyRowsTests.five_unreviewed_neighbours_stay_refused` | Saved bytes restored; SHA-256 matched |
| M05: make SDS editable | `ResponseSpectrumTablePolicyTests.allow_a_read_only_field` | Saved bytes restored; SHA-256 matched |
| M06: make SD1 editable | `ResponseSpectrumTablePolicyTests.changing_computed_sd1_is_refused` | Saved bytes restored; SHA-256 matched |
| M07: remove the Ss input | `ResponseSpectrumTablePolicyTests.accepted_existing_rs_ss_s1_siteclass_edit` | Saved bytes restored; SHA-256 matched |
| M08: admit an unreviewed table key | `TableGuardTests.five_unlisted_tables_allow_display_but_refuse_editing` | Saved bytes restored; SHA-256 matched |
| M09: change the expected load-value field | `TableGuardTests.load_set_json_uses_the_expected_probe_field_key` | Saved bytes restored; SHA-256 matched |
| M10: make load-pattern identity editable | `TableGuardTests.five_load_set_fixtures_preserve_rows_and_identity` | Saved bytes restored; SHA-256 matched |
| M11: make load-set name editable | `TableGuardTests.five_load_set_fixtures_preserve_rows_and_identity` | Saved bytes restored; SHA-256 matched |

M02 initially escaped the focused test because it checked admission without directly pinning the row's family. The source was restored and hash-checked, an explicit family assertion was added, and the complete 11-experiment driver was rerun successfully. The count suite also checks every row's family against its interface mapping.

The expected load-value field remains pending the 9 Dec probe. The test constant and committed JSON must change together if the probe reports another key. These synthetic fixtures do not certify a live table shape.
