// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

public sealed class WindTablePolicyTests
{
    private const string Wind = "Load Pattern Definitions - Auto Wind - ASCE 7-16";
    private static readonly string[] PatternNames = ["W_10YRS", "W_700YRS"];
    private static readonly string[] DisplayFields =
        "Name|IsAuto|Exposure|TopStory|BotStory|Parapet|UserCp|ASCECase|e1|e2|WindSpeed|ExpType|GrdElevFact|kzt|GustFact|Kd|WidthType|Angle|Story|Diaphragm|Width|Depth|X|Y".Split('|');
    private static readonly string[] EditingFields =
        "Name|IsAuto|Exposure|TopStory|BotStory|Parapet|ParapetHt|UserCp|UserCpw|UserCpl|ASCECase|e1|e2|WindSpeed|ExpType|GrdElevFact|kzt|GustFact|Kd|SolidGross|Set|WidthType|Angle|Story|Diaphragm|Width|Depth|X|Y".Split('|');

    [Theory]
    [InlineData("Story4", "Base")]
    [InlineData("L16", "L12")]
    public void rehearsal_wind_edit_preserves_row_identity(string top, string bottom)
    {
        var run = Run(true, top, bottom);
        Assert.False(run.Instrumented!.Refused, run.Describe());
        Assert.Null(run.Receipts!.TableGuard);
        Assert.Null(run.Thrown);
        Assert.Single(run.Trace.Calls, c => c == "cDatabaseTables.SetTableForEditingArray");
    }

    [Fact]
    public void editing_read_with_display_columns_only_refuses_missing_set_identity()
    {
        var run = Run(false, "L16", "L12");
        Assert.False(run.Instrumented!.Refused, run.Describe());
        Assert.DoesNotContain("cDatabaseTables.SetTableForEditingArray", run.Trace.Calls);
        var trip = Assert.IsType<TableGuardTrip>(run.Receipts!.TableGuard);
        Assert.Equal((TableGuardReason.TrustedReadFailed, "Set"), (trip.Reason, trip.Field));
    }

    [Theory]
    [InlineData("Name", "RENAMED", "Name (Name=W_700YRS)")]
    [InlineData("Name", null, "Name (Name=W_700YRS)")]
    [InlineData("TopStory", "STORY3", "TopStory (Name=W_700YRS)")]
    [InlineData("BotStory", "Base", "BotStory (Name=W_700YRS)")]
    [InlineData("Story", "L16", "Story (Name=W_700YRS)")]
    [InlineData("Diaphragm", null, "Diaphragm (Name=W_700YRS)")]
    public void refused_wind_mutation_names_the_field_and_load_pattern(string field, string? value, string expected)
    {
        var literal = value is null ? "null" : $"\"{value}\"";
        var run = Run(true, "L16", "L12", $$"""
            d[fi.Length + idx["{{field}}"]] = {{literal}};
            for (int j = 0; j < fi.Length; j++) {
                string first = d[j];
                d[j] = d[fi.Length + j];
                d[fi.Length + j] = first;
            }
            """);
        Assert.False(run.Instrumented!.Refused, run.Describe());
        Assert.DoesNotContain("cDatabaseTables.SetTableForEditingArray", run.Trace.Calls);
        var trip = Assert.IsType<TableGuardTrip>(run.Receipts!.TableGuard);
        Assert.Equal((TableGuardReason.RowIdentityChanged, expected), (trip.Reason, trip.Field));
    }

    private static FakeRun Run(bool editingFields, string top, string bottom, string mutation = "") =>
        Instrumented.Run($$"""
            var db = SapModel.DatabaseTables;
            int ver = 0, nr = 0; string[] fi = null, d = null;
            if (db.GetTableForEditingArray("{{Wind}}", "", ref ver, ref fi, ref nr, ref d) != 0) throw new Exception();
            var speed = new Dictionary<string,string> { { "W_700YRS", "98" }, { "W_10YRS", "65" } };
            var idx = new Dictionary<string,int>(); for (int j = 0; j < fi.Length; j++) idx[fi[j]] = j;
            for (int i = 0; i < nr; i++) {
                string name = d[i * fi.Length + idx["Name"]];
                var changes = new Dictionary<string,string> {
                    {"Exposure","Diaphragms"}, {"Parapet","No"},
                    {"UserCp","Yes"}, {"UserCpw","0.8"}, {"UserCpl","0.5"}, {"ASCECase","Create All"},
                    {"e1","0.15"}, {"e2","0.15"}, {"WindSpeed",speed[name]}, {"ExpType","B"},
                    {"GrdElevFact","1"}, {"kzt","1"}, {"GustFact","0.95"}, {"Kd","0.85"} };
                foreach (var change in changes) {
                    if (idx.TryGetValue(change.Key, out int j)) d[i * fi.Length + j] = change.Value;
                }
            }
            {{mutation}}
            if (db.SetTableForEditingArray("{{Wind}}", ref ver, ref fi, nr, ref d) != 0) throw new Exception();
            """, ["tables", "loadPattern"], configure: t =>
        {
            t.TableFields = editingFields ? EditingFields : DisplayFields;
            t.TableRecords = 2;
            t.TableData = PatternNames.SelectMany(name =>
                (editingFields
                    ? $"{name}|No|Diaphragms|{top}|{bottom}|No||No|||Create All|0.15|0.15|85|B|1|1|0.85|0.85||||||||||"
                    : $"{name}|No|Diaphragms|{top}|{bottom}|No|No|Create All|0.15|0.15|85|B|1|1|0.85|0.85||||||||").Split('|')).ToArray();
        });
}
