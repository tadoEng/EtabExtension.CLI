// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

public sealed class TableClassPolicyTests
{
    private const string Definition = "Material Properties - General";
    private const string Assignment = "Frame Loads Assignments - Distributed";
    private const string Closed = "Point Object Connectivity";
    private const string Setter = "cDatabaseTables.SetTableForEditingArray";
    private const string Apply = "cDatabaseTables.ApplyEditedTables";
    private const string TrustedRead = "cDatabaseTables.GetTableForEditingArray";
    private static readonly string[] DefinitionFields = ["Material", "Type", "GUID", "Grade"];
    private static readonly string[] DefinedRow = ["STEEL", "Steel", "material-guid", "A36"];
    private static readonly string[] AssignmentFields = ["Story", "UniqueName", "LoadPattern", "Dir", "GUID", "ForceA"];
    private static readonly string[] AssignedRow = ["LEVEL1", "42", "LIVE", "Gravity", "load-guid", "5"];

    [Theory]
    [InlineData(TableClass.Definitions, 230, 2697)]
    [InlineData(TableClass.Assignments, 54, 189)]
    [InlineData(TableClass.GridLines, 1, 3)]
    public void inventory_counts_are_pinned_by_class(TableClass tableClass, int keys, int fields)
    {
        var rows = TablePolicy.Committed.Rows.Where(row => row.TableClass == tableClass).ToArray();
        Assert.Equal(keys, rows.Length);
        Assert.Equal(fields, rows.Sum(row => row.Fields.Count));
    }

    [Fact]
    public void closed_inventory_count_is_pinned() => Assert.Equal(727, TablePolicy.Committed.ClosedKeyCount);

    [Fact]
    public void existing_definition_accepts_a_new_value_field()
    {
        var row = Assert.IsType<TablePolicyRow>(TablePolicy.Committed.Find(Definition));
        Assert.Equal(TableClass.Definitions, row.TableClass);
        Assert.Equal(ApiFamily.Material, row.Family);
        Assert.Contains("Grade", row.Fields);
        var run = Run(Definition, "material", DefinitionFields, DefinedRow, ["STEEL", "Steel", "material-guid", "A50"], 1);
        AssertApplied(run);
    }

    [Fact]
    public void existing_assignment_projects_read_only_columns_out_of_the_setter()
    {
        var row = Assert.IsType<TablePolicyRow>(TablePolicy.Committed.Find(Assignment));
        Assert.Equal(TableClass.Assignments, row.TableClass);
        Assert.Contains("Story", row.IdentityFields);
        Assert.Contains("Story", row.ReadOnlyFields);
        var run = Run(Assignment, "frameObject", AssignmentFields, AssignedRow, [.. AssignedRow[..^1], "7"], 1);
        AssertApplied(run);
        var dispatch = Assert.Single(run.Trace.Snapshot().Items, item => item.StartsWith($"call:{Setter}", StringComparison.Ordinal));
        Assert.StartsWith($"call:{Setter}({Assignment},0,[UniqueName;LoadPattern;Dir;GUID;ForceA],1,[42;LIVE;Gravity;load-guid;7])", dispatch, StringComparison.Ordinal);
        Assert.Equal(5, Assert.Single(run.Receipts!.TableEdits).FieldCount);
        Assert.Contains("script arrays: 6/6", run.Log.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "LEVEL2", "Story")]
    [InlineData(1, "43", "UniqueName")]
    [InlineData(2, "DEAD", "LoadPattern")]
    [InlineData(3, "Global X", "Dir")]
    [InlineData(4, "other-guid", "GUID")]
    public void assignment_refusal_reports_the_changed_field_and_object(int column, string value, string field)
    {
        var data = AssignedRow.ToArray();
        data[column] = value;
        var run = Run(Assignment, "frameObject", AssignmentFields, AssignedRow, data, 1);
        AssertRefused(run, TableGuardReason.RowIdentityChanged, $"{field} (UniqueName=42)");
    }

    [Fact]
    public void adding_a_definition_row_is_refused() => AssertRefused(
        Run(Definition, "material", DefinitionFields, DefinedRow, [.. DefinedRow, "NEW", "Steel", "new-guid", "A50"], 2),
        TableGuardReason.RowIdentityChanged, "Material (Material=NEW)");

    [Fact]
    public void removing_an_assignment_row_is_refused() => AssertRefused(
        Run(Assignment, "frameObject", AssignmentFields, AssignedRow, [], 0),
        TableGuardReason.RowIdentityChanged, "UniqueName (UniqueName=42)");

    [Theory]
    [InlineData(Closed)]
    [InlineData("Material Properties - Uninventoried")]
    public void closed_and_uninventoried_keys_are_refused_before_the_trusted_read(string key)
    {
        var run = Run(key, "material", DefinitionFields, DefinedRow, DefinedRow, 1);
        AssertRefused(run, TableGuardReason.UnknownKey, null);
        Assert.DoesNotContain(TrustedRead, run.Trace.Calls);
    }

    private static FakeRun Run(string key, string family, string[] fields, string[] baseline, string[] data, int count) =>
        Instrumented.Run($$"""
            var db = SapModel.DatabaseTables;
            int version = 0;
            string[] f = {{JsonSerializer.Serialize(fields)}}, d = {{JsonSerializer.Serialize(data)}};
            try { db.SetTableForEditingArray(TableData: ref d, NumberRecords: {{count}}, FieldsKeysIncluded: ref f,
                    TableVersion: ref version, TableKey: {{JsonSerializer.Serialize(key)}}); } catch { }
            Log.Info("script arrays: " + f.Length + "/" + d.Length);
            try { int fe = 0, e = 0, w = 0, i = 0; string log = ""; db.ApplyEditedTables(false, ref fe, ref e, ref w, ref i, ref log); } catch { }
            """, ["tables", family], configure: trace =>
            {
                trace.TableFields = fields;
                trace.TableData = baseline;
                trace.TableRecords = 1;
            });

    private static void AssertApplied(FakeRun run)
    {
        Assert.False(run.Instrumented!.Refused, run.Describe());
        Assert.Null(run.Thrown);
        Assert.Null(run.Receipts!.TableGuard);
        Assert.Single(run.Trace.Calls, call => call == TrustedRead);
        Assert.Single(run.Trace.Calls, call => call == Setter);
        Assert.Single(run.Trace.Calls, call => call == Apply);
        Assert.True(Assert.Single(run.Receipts.TableEdits).Applied);
    }

    private static void AssertRefused(FakeRun run, TableGuardReason reason, string? field)
    {
        Assert.False(run.Instrumented!.Refused, run.Describe());
        Assert.Null(run.Thrown);
        Assert.DoesNotContain(Setter, run.Trace.Calls);
        Assert.DoesNotContain(Apply, run.Trace.Calls);
        var trip = Assert.IsType<TableGuardTrip>(run.Receipts!.TableGuard);
        Assert.Equal((reason, field), (trip.Reason, trip.Field));
        Assert.Empty(run.Receipts.TableEdits);
        Assert.Equal(2, run.Receipts.Calls.Refused);
    }
}
