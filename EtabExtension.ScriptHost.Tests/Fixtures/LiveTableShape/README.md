# ETABS 23.3.2 editing-table shapes

`etabs-23.3.2-table-fields.jsonl` projects the live `GetAvailableTables` and
`GetAllFieldsInTable` capture in `briefs/_runs/table-inventory/tables.json`
(SHA-256 `9c5f36df0ab40d6b98cfa4816e78f54aee7007cdd551a89906e8ef0863f594d4`).
Each line is a JSON array containing the table key and its ordered field list.
Each field is a pair of its key and importable flag. The tests filter out
non-importable columns without sorting to construct the editing-array header.
The tests use synthetic rows and the production host guard hooks with a managed
ETABS fake. The zero-row reads return null or empty arrays. The setter receives
the live editable columns with zero rows or a valid first row for Grid Lines
and uniform load set assignments.

To regenerate from the capture, run this filter with `jq -c` and save the
output as UTF-8 JSON Lines.

```jq
.[] | [.table, [.fields[] | [.key, .importable]]]
```
