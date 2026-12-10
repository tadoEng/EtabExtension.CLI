// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;
using Microsoft.CodeAnalysis.CSharp;

namespace EtabExtension.ScriptHost.Tests;

public sealed class GridLineRowPolicyTests
{
    private const string GridLines = "Grid Definitions - Grid Lines";
    private static readonly string[] Fields = ["Name", "LineType", "ID", "Ordinate", "Angle", "X1", "Y1", "X2", "Y2", "BubbleLoc", "Visible"];
    private static readonly string[] ExistingX = Axis("A", "X (Cartesian)");
    private static readonly string[] ExistingY = Axis("1", "Y (Cartesian)");
    private static readonly string[][] Existing = [ExistingX, ExistingY, Change(ExistingX, "Name", "SECOND")];

    [Fact]
    public void only_the_reviewed_tables_admit_row_additions()
    {
        var tables = TablePolicy.Committed;
        var addOnlyKeys = tables.Rows.Where(r => r.RowPolicy == TableRowPolicy.AddOnly)
            .Select(r => r.TableKey).Order(StringComparer.Ordinal);
        Assert.Equal(["Area Load Assignments - Uniform Load Sets", GridLines], addOnlyKeys);
        var grid = Assert.IsType<TablePolicyRow>(tables.Find(GridLines));
        Assert.Equal("cGridSys.GetNameList", grid.GridSystemSource);
        Assert.Null(tables.Find("Grid Definitions - General"));
    }

    [Fact]
    public void admit_one_general_line_with_reordered_rows_and_columns_and_existing_value_edits() =>
        Admitted(Stage([General("D"), Existing[2], ExistingY, Axis("A", "X (Cartesian)", "16", "Both", "No")],
            reverseColumns: true));

    [Fact]
    public void admit_x_and_y_ordinate_lines_and_scope_id_uniqueness_to_each_system() =>
        Admitted(Stage([.. Existing, Axis("2", "X (Cartesian)", "-3.5"),
            Change(Axis("1", "Y (Cartesian)", "2.5e2"), "Name", "SECOND")]));

    // Mutations: derive system membership from the empty baseline, or require populated COM arrays for zero rows.
    [Theory]
    [InlineData("live headers")]
    [InlineData("null arrays")]
    [InlineData("empty arrays")]
    public void add_nine_xy_lines_to_an_empty_grid_lines_table_for_an_existing_system(string response)
    {
        string[][] rows =
        [
            Axis("1", "X (Cartesian)", "0"), Axis("2", "X (Cartesian)", "22"), Axis("3", "X (Cartesian)", "44"),
            Axis("4", "X (Cartesian)", "66"), Axis("5", "X (Cartesian)", "88"),
            Axis("A", "Y (Cartesian)", "0"), Axis("B", "Y (Cartesian)", "19"),
            Axis("C", "Y (Cartesian)", "39.5"), Axis("D", "Y (Cartesian)", "58.5"),
        ];
        var run = Stage(rows.Select(row => Change(row, "Name", "G1")).ToArray(), before: [],
            configure: t =>
            {
                t.GridSystemNames = ["G1"];
                if (response == "null arrays") (t.TableFields, t.TableData) = (null, null);
                if (response == "empty arrays") t.TableFields = [];
            });

        Admitted(run);
        Assert.Equal(["cSapModel.get_DatabaseTables", "cDatabaseTables.GetTableForEditingArray",
            "cSapModel.get_GridSys", "cGridSys.GetNameList", "cDatabaseTables.SetTableForEditingArray",
            "cDatabaseTables.ApplyEditedTables"], run.Trace.Calls);
        Assert.DoesNotContain(run.Receipts!.ReturnCodes, r => r.Member == "cGridSys.GetNameList");
    }

    [Fact]
    public void refuse_removing_an_existing_grid_line() =>
        Refused(Stage([ExistingX, Existing[2]]), TableGuardReason.RowIdentityChanged, "ID (Name=GRID, ID=1)");

    [Fact]
    public void refuse_renaming_an_existing_id_even_when_the_edit_adds_rows() =>
        Refused(Stage([Change(ExistingX, "ID", "B"), ExistingY, Existing[2], General("D")]),
            TableGuardReason.RowIdentityChanged, "ID (Name=GRID, ID=A)");

    [Theory]
    [InlineData(0xFFFD, 0xD800)]
    [InlineData(0xD800, 0xFFFD)]
    public void refuse_replacing_a_grid_line_id_with_a_json_key_collision(int before, int after) =>
        Refused(Stage([Change(ExistingX, "ID", ((char)after).ToString()), General("D")],
            before: [Change(ExistingX, "ID", ((char)before).ToString())]),
            TableGuardReason.RowIdentityChanged, $"ID (Name=GRID, ID={(char)before})");

    [Theory]
    [InlineData(0xFFFD, 0xD800)]
    [InlineData(0xD800, 0xFFFD)]
    public void refuse_replacing_a_fixed_table_identity_with_a_json_key_collision(int before, int after) =>
        Refused(Stage([[((char)after).ToString(), "PATTERN", "2", "guid"]],
            before: [[((char)before).ToString(), "PATTERN", "1", "guid"]], fields: ["Name", "LoadPattern", "LoadValue", "GUID"],
            key: "Shell Uniform Load Sets", family: "areaObject"), TableGuardReason.RowIdentityChanged, $"Name (Name={(char)before})");

    // Mutation: remove one copy of GRID/A and add unrelated lines GRID/D and GRID/E.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void removing_one_copy_of_grid_a_while_adding_d_and_e_reports_grid_a(bool generalLines)
    {
        var newD = generalLines ? General("D") : Axis("D", "X (Cartesian)");
        var newE = generalLines ? General("E") : Axis("E", "X (Cartesian)");
        Refused(Stage([.. Existing, newD, newE], before: [.. Existing, Change(ExistingX, "Ordinate", "9")]),
            TableGuardReason.RowIdentityChanged, "ID (Name=GRID, ID=A)");
    }

    [Fact]
    public void changing_one_copy_of_a_duplicate_identity_reports_id_after_an_exact_match() =>
        Refused(Stage([ExistingY, ExistingX, Change(ExistingX, "ID", "B"), Existing[2]],
            before: [.. Existing, Change(ExistingX, "Ordinate", "9")], reverseColumns: true),
            TableGuardReason.RowIdentityChanged, "ID (Name=GRID, ID=A)");

    [Fact]
    public void refuse_reusing_an_existing_id_in_the_same_system_across_line_types() =>
        Refused(Stage([.. Existing, General("A")]), TableGuardReason.DuplicateGridLineId, "ID (Name=GRID)");

    [Fact]
    public void refuse_duplicate_ids_among_new_rows_in_the_same_system() =>
        Refused(Stage([.. Existing, General("D"), Axis("D", "Y (Cartesian)")]), TableGuardReason.DuplicateGridLineId, "ID (Name=GRID)");

    // Mutation: add names from existing Grid Lines to the host's system list.
    [Fact]
    public void refuse_adding_a_line_to_an_unknown_grid_system_even_if_the_baseline_has_lines_for_it() =>
        Refused(Stage([ExistingX, General("D")], before: [ExistingX], configure: t => t.GridSystemNames = ["SECOND"]),
            TableGuardReason.UnknownGridSystem, "Name (Name=GRID)");

    // Mutation: use a prior script read or add names from the script's proposal to the trusted set.
    [Fact]
    public void refuse_a_name_added_by_the_script_to_its_own_grid_system_list()
    {
        var run = Stage([Change(General("D"), "Name", "UNKNOWN")], before: [], setup: """
            int n = 0; string[] names = [];
            SapModel.GridSys.GetNameList(ref n, ref names);
            names[0] = "UNKNOWN";
            """);

        Refused(run, TableGuardReason.UnknownGridSystem, "Name (Name=UNKNOWN)");
        Assert.Equal(2, run.Trace.Calls.Count(call => call == "cGridSys.GetNameList"));
    }

    [Theory]
    [InlineData(1, "GRID")]
    [InlineData(0, "")]
    public void refuse_grid_line_additions_when_the_trusted_system_read_fails(int status, string name) =>
        Refused(Stage([General("D")], before: [], configure: t =>
        {
            t.GridSystemReadStatus = status;
            t.GridSystemNames = [name];
        }), TableGuardReason.TrustedReadFailed);

    [Fact]
    public void refuse_a_zero_length_line_with_differently_formatted_endpoints() =>
        Refused(Stage([.. Existing, Change(General("D"), "X2", "-0.0")]), TableGuardReason.NewRowInvalid, "X2 (Name=GRID)");

    [Fact]
    public void refuse_a_general_line_with_nonnumeric_x1() =>
        Refused(Stage([.. Existing, Change(General("D"), "X1", "not a number")]), TableGuardReason.NewRowInvalid, "X1 (Name=GRID)");

    [Theory]
    [InlineData("LineType", "R (Cylindrical)")]
    [InlineData("ID", "")]
    [InlineData("Ordinate", "1")]
    [InlineData("Y1", "NaN")]
    [InlineData("Y2", "Infinity")]
    [InlineData("BubbleLoc", "Middle")]
    [InlineData("Visible", "True")]
    public void refuse_invalid_new_general_line_fields(string field, string value) =>
        Refused(Stage([.. Existing, Change(General("D"), field, value)]), TableGuardReason.NewRowInvalid, $"{field} (Name=GRID)");

    [Theory]
    [InlineData("X (Cartesian)", "")]
    [InlineData("Y (Cartesian)", "1e999")]
    public void refuse_axis_lines_with_missing_or_nonfinite_ordinates(string lineType, string ordinate) =>
        Refused(Stage([.. Existing, Axis("2", lineType, ordinate)]), TableGuardReason.NewRowInvalid, "Ordinate (Name=GRID)");

    [Theory]
    [InlineData(200, true)]
    [InlineData(201, false)]
    public void cap_new_grid_lines_at_200_per_edit(int additions, bool accepted)
    {
        var run = Stage([.. Existing, .. Enumerable.Range(0, additions).Select(i => General($"G{i}"))]);
        if (accepted)
            Admitted(run);
        else
            Refused(run, TableGuardReason.NewRowLimitExceeded);
    }

    [Fact]
    public void refuse_adding_a_row_to_a_non_grid_table() =>
        Refused(Stage([["SET", "PATTERN", "2", "guid"], ["SET", "NEW", "3", "new-guid"]],
            before: [["SET", "PATTERN", "1", "guid"]], fields: ["Name", "LoadPattern", "LoadValue", "GUID"],
            key: "Shell Uniform Load Sets", family: "areaObject"), TableGuardReason.RowIdentityChanged, "Name (Name=SET)");

    private static string[] General(string id) => ["GRID", "General (Cartesian)", id, "", "", "0", "0", "10", "0", "None", "No"];

    private static string[] Axis(string id, string lineType, string ordinate = "3", string bubble = "Start", string visible = "Yes") =>
        ["GRID", lineType, id, ordinate, "", "", "", "", "", bubble, visible];

    private static string[] Change(string[] row, string field, string value)
    {
        var changed = row.ToArray();
        changed[Array.IndexOf(Fields, field)] = value;
        return changed;
    }

    private static FakeRun Stage(string[][] after, string[][]? before = null, string[]? fields = null,
        string key = GridLines, string family = "grid", bool reverseColumns = false, string setup = "", Action<Trace>? configure = null)
    {
        before ??= Existing;
        fields ??= Fields;
        var editFields = reverseColumns ? fields.Reverse().ToArray() : fields;
        var editData = after.SelectMany(row => reverseColumns ? row.Reverse() : row).ToArray();
        return Instrumented.Run($$"""
            {{setup}}
            var db = SapModel.DatabaseTables;
            int v = 1; string[] f = [{{StringLiterals(editFields)}}], d = [{{StringLiterals(editData)}}];
            try { db.SetTableForEditingArray("{{key}}", ref v, ref f, {{after.Length}}, ref d); } catch { }
            try { int fe = 0, e = 0, w = 0, i = 0; string log = ""; db.ApplyEditedTables(false, ref fe, ref e, ref w, ref i, ref log); } catch { }
            """, ["tables", family], configure: t =>
            {
                t.TableFields = fields;
                t.TableData = before.SelectMany(row => row).ToArray();
                t.TableRecords = before.Length;
                t.GridSystemNames = ["GRID", "SECOND"];
                configure?.Invoke(t);
            });
    }

    private static string StringLiterals(string[] values) =>
        string.Join(", ", values.Select(value => SymbolDisplay.FormatLiteral(value, quote: true)));

    private static void Admitted(FakeRun run)
    {
        Assert.False(run.Instrumented!.Refused, run.Describe());
        Assert.Null(run.Thrown);
        Assert.Null(run.Receipts!.TableGuard);
        Assert.True(Assert.Single(run.Receipts.TableEdits).Applied);
    }

    private static void Refused(FakeRun run, TableGuardReason reason, string? field = null)
    {
        Assert.False(run.Instrumented!.Refused, run.Describe());
        Assert.Null(run.Thrown);
        Assert.DoesNotContain("cDatabaseTables.SetTableForEditingArray", run.Trace.Calls);
        Assert.DoesNotContain("cDatabaseTables.ApplyEditedTables", run.Trace.Calls);
        Assert.Equal((reason, field), (run.Receipts!.TableGuard!.Reason, run.Receipts.TableGuard.Field));
        Assert.True(run.Receipts.ScopeGuardFailed);
        Assert.Empty(run.Receipts.TableEdits);
        Assert.Equal(2, run.Receipts.Calls.Refused);
    }
}
