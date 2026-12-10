// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

public sealed class AutoSeismicTablePolicyTests
{
    private const string Table = "Load Pattern Definitions - Auto Seismic - ASCE 7-16";
    private const string Drift = "ELF_X_Drift";
    private static readonly string[] Fields =
        "Name|IsAuto|XDir|XDirPlusE|XDirMinusE|YDir|YDirPlusE|YDirMinusE|EccRatio|TopStory|BotStory|OverStory|OverDiaph|OverEcc|PeriodType|CtAndX|UserT|Ss|S1|TL|SiteClass|Fa|Fv|SDS|SD1|R|Omega|Cd|I".Split('|');
    private static readonly string[] Existing =
        $"{Drift}|Yes|Yes|No|No|No|No|No|0.05|Story4|Base||||Program Calculated|0|0.5|1.0|0.4|8|D|1.1|1.5|0.73|0.4|8|3|5.5|1".Split('|');
    private static readonly Dictionary<string, string> Edits = new()
    {
        ["EccRatio"] = "0.03", ["OverEcc"] = "0.30",
        ["PeriodType"] = "User Defined", ["CtAndX"] = "1", ["UserT"] = "0.8",
        ["Ss"] = "1.2", ["S1"] = "0.5", ["TL"] = "9", ["SiteClass"] = "C", ["Fa"] = "1.2", ["Fv"] = "1.6",
        ["R"] = "6", ["Omega"] = "2.5", ["Cd"] = "5", ["I"] = "1.25",
    };

    [Fact]
    public void allows_importable_values_on_an_existing_drift_row()
    {
        var policy = Assert.IsType<TablePolicyRow>(TablePolicy.Committed.Find(Table));
        Assert.Equal(ApiFamily.LoadPattern, policy.Family);
        Assert.Equal(TableRowPolicy.ExistingRowsOnly, policy.RowPolicy);
        Assert.Equal(Edits.Keys.ToArray(), policy.Fields);
        Assert.Equal(29, Fields.Length);
        Assert.Equal(Fields.Length, Existing.Length);

        var changes = string.Join("\n", Edits.Select(edit => ChangeCell(edit.Key, edit.Value)));
        var run = Run(changes);
        Assert.False(run.Instrumented!.Refused, run.Describe());
        Assert.Null(run.Thrown);
        Assert.Null(run.Receipts!.TableGuard);
        Assert.Equal(2, run.Receipts.Calls.Write);
        var edit = Assert.Single(run.Receipts.TableEdits);
        Assert.Equal(Table, edit.Key);
        Assert.Equal(27, edit.FieldCount);
        Assert.True(edit.Applied);
        Assert.True(edit.ReadBackObserved);
    }

    // Each case catches admitting the named identity field to the editable allowlist.
    [Theory]
    [InlineData("Name", "RENAMED")]
    [InlineData("IsAuto", "No")]
    [InlineData("XDir", "No")]
    [InlineData("XDirPlusE", "Yes")]
    [InlineData("XDirMinusE", "Yes")]
    [InlineData("YDir", "Yes")]
    [InlineData("YDirPlusE", "Yes")]
    [InlineData("YDirMinusE", "Yes")]
    [InlineData("TopStory", "L16")]
    [InlineData("BotStory", "L1")]
    [InlineData("OverStory", "L1")]
    [InlineData("OverDiaph", "D1")]
    [InlineData("SDS", "0.99")]
    [InlineData("SD1", "0.99")]
    public void refuses_mutation_of_guarded_field(string field, string value) =>
        AssertRefused(Run(ChangeCell(field, value)), field);

    [Fact]
    public void refuses_adding_a_drift_row() => AssertRefused(Run("""
        var added = new string[d.Length * 2];
        for (int i = 0; i < d.Length; i++) { added[i] = d[i]; added[i + d.Length] = d[i]; }
        added[d.Length] = "ELF_Y_Drift";
        d = added;
        """, count: 2), "Name", "ELF_Y_Drift");

    [Fact]
    public void refuses_deleting_an_existing_drift_row() =>
        AssertRefused(Run("d = new string[0];", count: 0), "Name");

    [Fact]
    public void c_elf_can_read_drift_rows_with_empty_write_intent()
    {
        var run = Instrumented.Run($$"""
            string[] keys = { "" }, fields = null, data = null;
            int version = 0, rows = 0;
            if (SapModel.DatabaseTables.GetTableForDisplayArray("{{Table}}", ref keys, "", ref version, ref fields, ref rows, ref data) != 0)
                throw new Exception("ASCE 7-16 table read failed");
            int name = Array.IndexOf(fields, "Name"), top = Array.IndexOf(fields, "TopStory");
            if (name < 0 || top < 0 || rows != 2 || data.Length != rows * fields.Length)
                throw new Exception("unexpected ASCE 7-16 display table shape");
            for (int i = 0; i < rows; i++) Log.Info(data[i * fields.Length + name] + "/" + data[i * fields.Length + top]);
            """, [], configure: trace =>
        {
            string[] yDrift = [.. Existing];
            yDrift[0] = "ELF_Y_Drift";
            yDrift[2] = "No";
            yDrift[5] = "Yes";
            trace.TableFields = Fields;
            trace.TableRecords = 2;
            trace.TableData = [.. Existing, .. yDrift];
        });
        Assert.False(run.Instrumented!.Refused, run.Describe());
        Assert.Null(run.Thrown);
        Assert.Contains("ELF_X_Drift/Story4", run.Log.Text, StringComparison.Ordinal);
        Assert.Contains("ELF_Y_Drift/Story4", run.Log.Text, StringComparison.Ordinal);
        Assert.Equal(0, run.Receipts!.Calls.Write);
    }

    private static string ChangeCell(string field, string value)
    {
        var index = Array.IndexOf(Fields, field);
        Assert.InRange(index, 0, Fields.Length - 1);
        Assert.NotEqual(Existing[index], value);
        return $"d[{index}] = {JsonSerializer.Serialize(value)};";
    }

    private static FakeRun Run(string change, int count = 1) => Instrumented.Run($$"""
        var db = SapModel.DatabaseTables;
        int v = 0; string[] f = {{JsonSerializer.Serialize(Fields)}}, d = {{JsonSerializer.Serialize(Existing)}};
        {{change}}
        try {
            if (db.SetTableForEditingArray("{{Table}}", ref v, ref f, {{count}}, ref d) != 0) throw new Exception("stage failed");
        } catch { }
        try {
            int fatal = 0, errors = 0, warnings = 0, info = 0; string log = "";
            if (db.ApplyEditedTables(false, ref fatal, ref errors, ref warnings, ref info, ref log) != 0 || fatal != 0 || errors != 0)
                throw new Exception("apply failed");
        } catch { }
        if ({{count}} == 1) {
            try {
                string[] keys = { "" }; int rows = 0;
                if (db.GetTableForDisplayArray("{{Table}}", ref keys, "", ref v, ref f, ref rows, ref d) != 0)
                    throw new Exception("read failed");
            } catch { }
        }
        """, ["tables", "loadPattern"], configure: t =>
        {
            t.TableFields = Fields;
            t.TableData = Existing;
        });

    private static void AssertRefused(FakeRun run, string field, string name = Drift)
    {
        Assert.False(run.Instrumented!.Refused, run.Describe());
        Assert.Null(run.Thrown);
        Assert.DoesNotContain("cDatabaseTables.SetTableForEditingArray", run.Trace.Calls);
        Assert.DoesNotContain("cDatabaseTables.ApplyEditedTables", run.Trace.Calls);
        var receipt = run.Receipts!;
        Assert.True(receipt.ScopeGuardFailed);
        Assert.Empty(receipt.TableEdits);
        var trip = Assert.IsType<TableGuardTrip>(receipt.TableGuard);
        Assert.Equal((TableGuardReason.RowIdentityChanged, $"{field} (Name={name})"), (trip.Reason, trip.Field));
    }
}
