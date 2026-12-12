// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using EtabExtension.ScriptHost.Compile;

namespace EtabExtension.ScriptHost.Tests;

public sealed class ResponseSpectrumTablePolicyTests
{
    private const string Table = "Functions - Response Spectrum - ASCE7-16";
    private static readonly string[] Editable = ["Ss", "S1", "TL", "SiteClass", "Fa", "Fv", "DampRatio"];

    // Live ETABS 23 probe: table-keys-wind-rs.json, table version 1, all 13 fields.
    private static readonly string[] Fields =
        ["Name", "Period", "Value", "Ss", "S1", "TL", "SiteClass", "Fa", "Fv", "SDS", "SD1", "DampRatio", "GUID"];
    private static readonly string[] Existing =
        ["DBE", "0", "0.5", "1.0", "0.4", "8", "D", "1.1", "1.5", "0.73", "0.4", "0.05", "existing-guid"];

    private static FakeRun Run(string change = "", int count = 1, string[]? fields = null, string[]? existing = null)
    {
        fields ??= Fields;
        existing ??= Existing;
        return Instrumented.Run($$"""
            var db = SapModel.DatabaseTables;
            int v = 1; string[] f = {{JsonSerializer.Serialize(fields)}}, d = {{JsonSerializer.Serialize(existing)}};
            {{change}}
            try { db.SetTableForEditingArray("{{Table}}", ref v, ref f, {{count}}, ref d); } catch { }
            try { int fe = 0, e = 0, w = 0, i = 0; string log = ""; db.ApplyEditedTables(false, ref fe, ref e, ref w, ref i, ref log); } catch { }
            """, ["tables", "function"], configure: t =>
            {
                t.TableFields = fields;
                t.TableData = existing;
                t.TableRecords = 1;
            });
    }

    private static void Counts(FakeRun run, bool accepted)
    {
        Assert.False(run.Instrumented!.Refused, run.Describe());
        Assert.Null(run.Thrown);
        Assert.Equal(1, run.Trace.Calls.Count(c => c == "cDatabaseTables.GetTableForEditingArray"));
        Assert.Equal(accepted ? 1 : 0, run.Trace.Calls.Count(c => c == "cDatabaseTables.SetTableForEditingArray"));
        Assert.Equal(accepted ? 1 : 0, run.Trace.Calls.Count(c => c == "cDatabaseTables.ApplyEditedTables"));
        Assert.Equal(accepted ? 2 : 0, run.Receipts!.Calls.Write);
        Assert.Equal(accepted ? 0 : 2, run.Receipts.Calls.Refused);
        if (accepted)
        {
            Assert.Null(run.Receipts.TableGuard);
            Assert.True(Assert.Single(run.Receipts.TableEdits).Applied);
        }
        else
        {
            Assert.Equal(TableGuardReason.RowIdentityChanged, run.Receipts.TableGuard!.Reason);
            Assert.True(run.Receipts.ScopeGuardFailed);
            Assert.Empty(run.Receipts.TableEdits);
        }
    }

    [Fact(DisplayName = "accepted existing RS Ss/S1/SiteClass edit")]
    public void accepted_existing_rs_ss_s1_siteclass_edit()
    {
        var row = TablePolicy.Committed.Find(Table);
        Assert.NotNull(row);
        Assert.Equal(ApiFamily.Function, row.Family);
        Assert.Equal(Editable, row.Fields);
        Assert.Equal(13, Fields.Length);
        Assert.Equal(6, Fields.Count(f => !row.Fields.Contains(f, StringComparer.Ordinal)));
        Counts(Run("d[3] = \"1.2\"; d[4] = \"0.5\"; d[5] = \"9\"; d[6] = \"C\"; d[7] = \"1.2\"; d[8] = \"1.6\"; d[11] = \"0.06\";"), accepted: true); // 1 scenario
    }

    [Fact(DisplayName = "readmit RS function creation")]
    public void readmit_rs_function_creation() => Counts(Run("""
        var added = new string[26];
        for (int i = 0; i < 13; i++) { added[i] = d[i]; added[i + 13] = d[i]; }
        added[13] = "NEW_RS"; added[25] = "new-guid"; d = added;
        """, count: 2), accepted: false); // 1 scenario

    // Mutation: use a computed Period column as required identity for an editing read.
    [Fact]
    public void live_spectrum_headers_admit_an_edit_without_computed_columns() =>
        Counts(Run("""d[1] = "1.2";""", fields: ["Name", .. Editable, "GUID"],
            existing: ["DBE", "1.0", "0.4", "8", "D", "1.1", "1.5", "0.05", "existing-guid"]), accepted: true);

    [Fact(DisplayName = "allow a read-only field")]
    public void allow_a_read_only_field() => Counts(Run("d[9] = \"0.99\";"), accepted: false); // SDS, 1 scenario

    [Fact(DisplayName = "identity by allowed fields only")]
    public void identity_by_allowed_fields_only() => Counts(Run("d[0] = \"RENAMED\";"), accepted: false); // Name, 1 scenario
    // Mutation: drop row-count preservation.
    [Fact]
    public void deleting_an_existing_function_is_refused() =>
        Counts(Run("d = new string[0];", count: 0), accepted: false);

    // Mutation: make computed SD1 editable.
    [Fact]
    public void changing_computed_sd1_is_refused() =>
        Counts(Run("""d[10] = "0.99";"""), accepted: false);

    // Six fixtures: one accepted seven-field edit, five refused row/identity changes.
    [Fact]
    public void six_spectrum_fixtures_are_counted()
    {
        Action[] fixtures = [accepted_existing_rs_ss_s1_siteclass_edit, readmit_rs_function_creation,
            allow_a_read_only_field, identity_by_allowed_fields_only,
            deleting_an_existing_function_is_refused, changing_computed_sd1_is_refused];
        var examined = 0;
        foreach (var fixture in fixtures) { fixture(); examined++; }
        Assert.Equal(6, examined);
    }
}
