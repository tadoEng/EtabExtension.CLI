// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

public sealed class UniformLoadSetAssignmentTests
{
    private const string AssignmentKey = "Area Load Assignments - Uniform Load Sets";
    private const string DefinitionKey = "Shell Uniform Load Sets";
    private const string GetNames = "cAreaObj.GetNameList";
    private const string GetTable = "cDatabaseTables.GetTableForEditingArray";
    private const string Setter = "cDatabaseTables.SetTableForEditingArray";
    private const string Apply = "cDatabaseTables.ApplyEditedTables";
    private static readonly string[] Fields = ["Story", "Label", "UniqueName", "LoadSet"];
    private static readonly string[] EditingFields = ["UniqueName", "LoadSet"];
    private static readonly string[] Existing = ["LEVEL1", "S1", "41", "DEFAULT"];

    // Mutation: keep this table in Assignments, weaken its identity, or disable adding a row.
    [Fact]
    public void new_row_for_an_existing_area_and_load_set_is_accepted_after_fresh_host_reads()
    {
        var policy = Assert.IsType<TablePolicyRow>(TablePolicy.Committed.Find(AssignmentKey));
        Assert.Equal(TableClass.UniformLoadSetAssignments, policy.TableClass);
        Assert.Equal(TableRowPolicy.AddOnly, policy.RowPolicy);
        Assert.Equal(ApiFamily.AreaObject, policy.Family);
        Assert.Equal(EditingFields, policy.IdentityFields);
        Assert.Equal(["Story", "Label"], policy.ReadOnlyFields);
        Assert.Empty(policy.Fields);

        // Reorder rows and columns. ETABS receives only the importable columns.
        var run = Stage(["OFFICE", "", "42", "", "DEFAULT", "S1", "41", "LEVEL1"],
            proposedFields: ["LoadSet", "Label", "UniqueName", "Story"], readBackKey: AssignmentKey);
        Assert.Null(run.Thrown);
        Assert.Null(run.Receipts!.TableGuard);
        Assert.Equal(["cSapModel.get_DatabaseTables", GetTable, "cSapModel.get_AreaObj", GetNames, GetTable, Setter, Apply,
            "cDatabaseTables.GetTableForDisplayArray"], run.Trace.Calls);
        Assert.Contains(run.Trace.Items, item => item.StartsWith($"call:{GetTable}({DefinitionKey},", StringComparison.Ordinal));
        Assert.Contains(run.Trace.Items, item => item.StartsWith(
            $"call:{Setter}({AssignmentKey},0,[LoadSet;UniqueName],2,[OFFICE;42;DEFAULT;41])", StringComparison.Ordinal));
        var receipt = Assert.Single(run.Receipts.TableEdits);
        Assert.Equal(2, receipt.FieldCount);
        Assert.True(receipt.Applied);
        Assert.True(receipt.ReadBackObserved);
        Assert.DoesNotContain(run.Receipts.ReturnCodes, line => line.Member is GetNames or GetTable);
    }

    // Mutation: accept a name that was absent from the area list or accept a load pattern as a set name.
    [Theory]
    [InlineData("99", "OFFICE", TableGuardReason.UnknownAreaObject, "UniqueName (UniqueName=99)")]
    [InlineData("42", "LIVE", TableGuardReason.UnknownLoadSet, "LoadSet (UniqueName=42)")]
    public void unknown_area_or_load_set_is_refused(string area, string set, TableGuardReason reason, string field) =>
        Refused(Stage([.. Existing, "", "", area, set]), reason, field);

    // Mutation: reuse data from the script-visible name/definition reads as the trusted source.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void names_forged_in_script_read_buffers_are_refused(bool forgeArea)
    {
        var setup = forgeArea ? """
            int n = 0; string[] names = null;
            SapModel.AreaObj.GetNameList(ref n, ref names);
            names[1] = "FORGED";
            """ : $$"""
            int v0 = 0, n = 0; string[] f0 = null, names = null;
            db.GetTableForEditingArray("{{DefinitionKey}}", "", ref v0, ref f0, ref n, ref names);
            names[0] = "FORGED";
            """;
        var run = Stage([.. Existing, "", "", forgeArea ? "FORGED" : "42", forgeArea ? "OFFICE" : "FORGED"],
            setup: setup);
        Refused(run, forgeArea ? TableGuardReason.UnknownAreaObject : TableGuardReason.UnknownLoadSet,
            forgeArea ? "UniqueName (UniqueName=FORGED)" : "LoadSet (UniqueName=42)");
        var member = forgeArea ? GetNames : GetTable;
        var target = forgeArea ? $"call:{member}(" : $"call:{member}({DefinitionKey},";
        Assert.Equal(2, run.Trace.Items.Count(item => item.StartsWith(target, StringComparison.Ordinal)));
    }

    // Mutation: skip checking supplied display fields or permit replacing existing rows when adding.
    [Theory]
    [InlineData(0, "LEVEL2", "Story")]
    [InlineData(1, "S2", "Label")]
    [InlineData(2, "42", "UniqueName")]
    [InlineData(3, "OFFICE", "LoadSet")]
    public void changing_an_existing_assignment_is_refused(int column, string value, string field)
    {
        string[] changed = [.. Existing];
        changed[column] = value;
        Refused(Stage([.. changed, "", "", "43", "OFFICE"]), TableGuardReason.RowIdentityChanged, $"{field} (UniqueName=41)");
    }

    [Fact]
    public void deleting_an_existing_assignment_is_refused() =>
        Refused(Stage([]), TableGuardReason.RowIdentityChanged, "UniqueName (UniqueName=41)");

    [Theory]
    [InlineData("null arrays", TestDisplayName = "Mutation: reject null header and data arrays for zero rows")]
    [InlineData("empty arrays", TestDisplayName = "Mutation: reject empty header and data arrays for zero rows")]
    [InlineData("live headers and null data", TestDisplayName = "Mutation: require a data array for zero rows")]
    [InlineData("live headers and empty data", TestDisplayName = "Mutation: require Story and Label for the first assignment")]
    [InlineData("live headers and existing rows", TestDisplayName = "Mutation: require Story and Label when rows already exist")]
    public void assignments_stage_and_apply_with_live_editing_columns(string response)
    {
        var hasRows = response == "live headers and existing rows";
        string[] proposed = hasRows ? ["41", "DEFAULT", "42", "OFFICE"] : ["42", "OFFICE"];
        var run = Stage(proposed, proposedFields: EditingFields, configure: trace =>
        {
            trace.TableRecords = hasRows ? 1 : 0;
            (string[]? Fields, string[]? Data) baseline = response switch
            {
                "null arrays" => (null, null),
                "empty arrays" => ([], []),
                "live headers and null data" => (EditingFields, null),
                "live headers and empty data" => (EditingFields, []),
                _ => (EditingFields, ["41", "DEFAULT"]),
            };
            (trace.TableFields, trace.TableData) = baseline;
        });
        Assert.Null(run.Thrown);
        Assert.Null(run.Receipts!.TableGuard);
        var edit = Assert.Single(run.Receipts.TableEdits);
        Assert.Equal(2, edit.FieldCount);
        Assert.True(edit.Applied);
        Assert.Contains(run.Trace.Items, item => item.StartsWith(
            $"call:{Setter}({AssignmentKey},0,[UniqueName;LoadSet],{proposed.Length / 2},[{string.Join(';', proposed)}])", StringComparison.Ordinal));
    }

    // Mutation: treat a positive record count with missing data or headers as a trusted empty table.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void missing_arrays_for_positive_record_count_are_refused(bool missingHeaders) =>
        Refused(Stage(["42", "OFFICE"], proposedFields: EditingFields, configure: trace =>
        {
            trace.TableFields = missingHeaders ? null : EditingFields;
            trace.TableData = missingHeaders ? ["41", "DEFAULT"] : null;
        }), TableGuardReason.TrustedReadFailed, null);

    // Mutation: accept non-importable proposal fields when a zero-row host read provides no headers.
    [Fact]
    public void headerless_empty_read_cannot_admit_a_display_column() =>
        Refused(Stage(["", "42", "OFFICE"], proposedFields: ["Story", .. EditingFields], configure: trace =>
        {
            trace.TableRecords = 0;
            trace.TableFields = null;
            trace.TableData = null;
        }), TableGuardReason.UnknownField, "Story");

    // Mutation: drop either importable field from the identity used for existing assignments.
    [Theory]
    [InlineData("43", "DEFAULT", "UniqueName")]
    [InlineData("41", "OFFICE", "LoadSet")]
    public void existing_rows_keep_their_importable_identity(string area, string loadSet, string field) =>
        Refused(Stage([area, loadSet, "42", "OFFICE"], proposedFields: EditingFields, configure: trace =>
        {
            trace.TableFields = EditingFields;
            trace.TableData = ["41", "DEFAULT"];
        }), TableGuardReason.RowIdentityChanged, $"{field} (UniqueName=41)");

    // Mutation: check uniqueness only against baseline rows, only within the batch, or by area/set pair.
    [Theory]
    [InlineData("41", "DEFAULT")]
    [InlineData("41", "OFFICE")]
    [InlineData("42", "OFFICE")]
    public void duplicate_area_is_refused_across_existing_and_new_rows(string area, string set) =>
        Refused(Stage([.. Existing, "", "", "42", "DEFAULT", "", "", area, set]),
            TableGuardReason.DuplicateAreaAssignment, $"UniqueName (UniqueName={area})");

    [Theory]
    [InlineData("STORY", "", "Story")]
    [InlineData("", "LABEL", "Label")]
    public void setting_a_read_only_column_on_a_new_row_is_refused(string story, string label, string field) =>
        Refused(Stage([.. Existing, story, label, "42", "OFFICE"]), TableGuardReason.NewRowInvalid, $"{field} (UniqueName=42)");

    [Fact]
    public void read_only_columns_accept_nulls_and_empty_strings_and_can_be_omitted()
    {
        var withBlanks = Stage(["", null!, "41", "DEFAULT", null!, "", "42", "OFFICE"],
            baseline: [null!, "", "41", "DEFAULT"]);
        var omitted = Stage(["42", "OFFICE"], baseline: [], proposedFields: ["UniqueName", "LoadSet"]);
        foreach (var run in new[] { withBlanks, omitted })
        {
            Assert.Null(run.Thrown);
            Assert.Null(run.Receipts!.TableGuard);
            Assert.True(Assert.Single(run.Receipts.TableEdits).Applied);
        }
    }

    // Mutation: treat a fresh host validation read or a read of another key as assignment read-back.
    [Theory]
    [InlineData(null)]
    [InlineData(DefinitionKey)]
    public void assignment_requires_its_own_post_apply_read_back(string? readBackKey)
    {
        var run = Stage([.. Existing, "", "", "42", "OFFICE"], readBackKey: readBackKey);
        var receipt = Assert.Single(run.Receipts!.TableEdits);
        Assert.True(receipt.Applied);
        Assert.False(receipt.ReadBackObserved);
    }

    [Theory]
    [InlineData(true, "UniqueName")]
    [InlineData(false, "LoadSet")]
    public void failed_host_source_read_refuses_the_named_field(bool areaRead, string field)
    {
        var run = Stage([.. Existing, "", "", "42", "OFFICE"], configure: trace =>
        {
            if (areaRead) trace.AreaNameReadStatus = 1;
            else trace.LoadSetDefinitions = (["Name"], 1, ["OFFICE"], 1);
        });
        Refused(run, TableGuardReason.TrustedReadFailed, field);
    }

    // Mutation: allow a new assignment when the trusted definition table has no set names.
    [Fact]
    public void an_empty_definition_table_supplies_no_valid_load_set() =>
        Refused(Stage(["42", "OFFICE"], baseline: [], proposedFields: EditingFields,
            configure: trace =>
            {
                trace.TableFields = EditingFields;
                trace.LoadSetDefinitions = (null, 0, null, 0);
            }),
            TableGuardReason.UnknownLoadSet, "LoadSet (UniqueName=42)");

    private static FakeRun Stage(string[] proposed, string[]? baseline = null, string[]? proposedFields = null,
        string setup = "", string? readBackKey = null, Action<Trace>? configure = null)
    {
        baseline ??= Existing;
        proposedFields ??= Fields;
        var readBack = readBackKey is null ? "" : $$"""
            string[] keys = [""], readFields = null, readRows = null;
            int readVersion = 0, readCount = 0;
            db.GetTableForDisplayArray("{{readBackKey}}", ref keys, "", ref readVersion, ref readFields, ref readCount, ref readRows);
            """;
        return Instrumented.Run($$"""
            var db = SapModel.DatabaseTables;
            {{setup}}
            int v = 0;
            string[] f = {{JsonSerializer.Serialize(proposedFields)}}, d = {{JsonSerializer.Serialize(proposed)}};
            try { db.SetTableForEditingArray("{{AssignmentKey}}", ref v, ref f, {{proposed.Length / proposedFields.Length}}, ref d); } catch { }
            try { int fe = 0, e = 0, w = 0, i = 0; string log = ""; db.ApplyEditedTables(false, ref fe, ref e, ref w, ref i, ref log); } catch { }
            {{readBack}}
            """, ["tables", "areaObject"], configure: trace =>
            {
                trace.TableFields = Fields;
                trace.TableData = baseline;
                trace.TableRecords = baseline.Length / Fields.Length;
                trace.AreaNames = ["41", "42", "43"];
                trace.LoadSetDefinitions = (["Name", "LoadPattern", "LoadValue", "GUID"], 3,
                    ["DEFAULT", "DEAD", "1", "guid-1", "OFFICE", "DEAD", "2", "guid-2", "OFFICE", "LIVE", "3", "guid-3"], 0);
                configure?.Invoke(trace);
            });
    }

    private static void Refused(FakeRun run, TableGuardReason reason, string? field)
    {
        Assert.False(run.Instrumented!.Refused, run.Describe());
        Assert.Null(run.Thrown);
        Assert.DoesNotContain(Setter, run.Trace.Calls);
        Assert.DoesNotContain(Apply, run.Trace.Calls);
        var trip = Assert.IsType<TableGuardTrip>(run.Receipts!.TableGuard);
        Assert.Equal((reason, field), (trip.Reason, trip.Field));
        Assert.True(run.Receipts.ScopeGuardFailed);
        Assert.Empty(run.Receipts.TableEdits);
    }
}
