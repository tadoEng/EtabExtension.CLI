// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EtabExtension.ScriptHost.Tests;

public sealed class EditScopeGuardTests
{
    internal static string Loads(bool rs, string name = "", int count = 1, string change = "", bool probeLatch = true)
    {
        name = name.Length == 0 ? rs ? "EXISTING_RS" : "EXISTING" : name;
        var declarations = rs
            ? "string[] l = { \"U1\" }, f = { \"DBE\" }, c = { \"Global\" }; double[] s = { 4.5 }, a = { 0 };"
            : "string[] t = { \"Load\" }, l = { \"EXISTING_PATTERN\" }; double[] s = { 4.5 };";
        var call = rs
            ? $"SapModel.LoadCases.ResponseSpectrum.SetLoads(\"{name}\", {count}, ref l, ref f, ref s, ref c, ref a);"
            : $"SapModel.LoadCases.StaticLinear.SetLoads(\"{name}\", {count}, ref t, ref l, ref s);";
        var probe = probeLatch ? " try { SapModel.GetModelIsLocked(); } catch { }" : "";
        return declarations + change + "try { " + call + " } catch { }" + probe;
    }

    private static void Refused(FakeRun run, string setter, int reads)
    {
        Assert.False(run.Instrumented!.Refused, run.Describe());
        Assert.Equal(0, run.Trace.Calls.Count(c => c == setter));
        Assert.Equal(reads, run.Trace.Calls.Count(c => c == setter.Replace(".SetLoads", ".GetLoads", StringComparison.Ordinal)));
        Assert.Equal(0, run.Receipts!.Calls.Write);
        Assert.Equal(2, run.Receipts.Calls.Refused); // setter plus the later, caught call: latch is host-owned
        Assert.True(run.Receipts.ScopeGuardFailed);
    }

    private static void Both(string name, int count, string change, Action<Trace>? setup, int reads, string? field = null)
    {
        var examined = 0;
        foreach (var rs in new[] { false, true })
        {
            var run = Instrumented.Run(Loads(rs, name, count, change), ["loadCase"], configure: setup);
            Refused(run, rs ? "cCaseResponseSpectrum.SetLoads" : "cCaseStaticLinear.SetLoads", reads);
            Assert.Equal(1, run.Trace.Calls.Count(c => c == "cLoadCases.GetTypeOAPI"));
            var refusal = Assert.IsType<GuardRefusal>(run.Receipts!.Snapshot().GuardRefusal);
            Assert.Equal(field, refusal.Field);
            Assert.Equal(name.Length == 0 ? rs ? "EXISTING_RS" : "EXISTING" : name, refusal.Row);
            examined++;
        }
        Assert.Equal(2, examined);
    }

    [Fact(DisplayName = "readmit missing case")]
    public void readmit_missing_case() => Both("MISSING", 1, "", null, 0);

    [Fact(DisplayName = "readmit wrong case type")]
    public void readmit_wrong_case_type() => Both("WRONG", 1, "", null, 0);

    [Fact(DisplayName = "ignore failed trusted case-type read")]
    public void failed_type_read() => Both("", 1, "", t => t.CaseTypeStatus = 7, 0);

    [Fact(DisplayName = "ignore failed trusted load read")]
    public void failed_load_read() => Both("", 1, "", t => t.LoadsReadStatus = 7, 1);

    [Fact(DisplayName = "ignore throwing trusted load read")]
    public void throwing_load_read() => Both("", 1, "", t => t.ThrowOnLoadsRead = true, 1);

    [Fact(DisplayName = "refuse NumberLoads change and report NumberLoads as the field")]
    public void readmit_number_loads_change() => Both("", 2, "", null, 1, "NumberLoads");

    [Theory]
    [InlineData(false, "t[0] = \"Accel\";", "LoadType")]
    [InlineData(false, "l[0] = \"OTHER\";", "LoadName")]
    [InlineData(true, "l[0] = \"U2\";", "LoadName")]
    [InlineData(true, "f[0] = \"OTHER\";", "Func")]
    [InlineData(true, "c[0] = \"LOCAL\";", "CSys")]
    [InlineData(true, "a[0] = 90;", "Ang")]
    public void refuse_non_sf_change_and_report_the_changed_field(bool rs, string change, string field)
    {
        var run = Instrumented.Run(Loads(rs, change: change), ["loadCase"]);
        Refused(run, rs ? "cCaseResponseSpectrum.SetLoads" : "cCaseStaticLinear.SetLoads", 1);
        var refusal = Assert.IsType<GuardRefusal>(run.Receipts!.Snapshot().GuardRefusal);
        Assert.Equal(field, refusal.Field);
        Assert.Equal(rs ? "EXISTING_RS" : "EXISTING", refusal.Row);
    }

    [Fact(DisplayName = "readmit malformed load arrays")]
    public void malformed_load_arrays()
    {
        var examined = 0;
        foreach (var change in new[] { "s = null;", "s = new double[2];" })
        {
            Both("", 1, change, null, 1, "SF");
            examined += 2;
        }
        Assert.Equal(4, examined);
    }

    [Fact(DisplayName = "readmit mutable table row keys")]
    public void readmit_mutable_table_row_keys()
    {
        var keys = new (string Table, string[] Fields)[]
        {
            ("Grid Definitions - Grid Lines", ["Name", "LineType", "ID"]),
            ("Area Assignments - Wall Auto Mesh Options", ["UniqueName"]),
            ("Functions - Response Spectrum - User Defined", ["Name", "Period"]),
            ("Load Pattern Definitions - Auto Seismic - User Coefficient", ["Name"]),
            (Wind, ["Name"]),
            ("P-Delta Option Definition", ["LoadPattern"]),
        };
        var examined = 0;
        foreach (var (table, fields) in keys)
        foreach (var field in fields)
        {
            Assert.DoesNotContain(field, TablePolicy.Committed.Find(table)!.Fields);
            examined++;
        }
        Assert.Equal(9, examined);
    }

    [Fact(DisplayName = "accepted factor-only edit")]
    public void accepted_factor_only_edit()
    {
        var examined = 0;
        foreach (var rs in new[] { false, true })
        {
            var run = Instrumented.Run(Loads(rs), ["loadCase"]);
            Assert.Null(run.Thrown);
            Assert.False(run.Receipts!.ScopeGuardFailed);
            Assert.Equal(1, run.Trace.Calls.Count(c => c.EndsWith(".SetLoads", StringComparison.Ordinal)));
            Assert.Equal(1, run.Trace.Calls.Count(c => c.EndsWith(".GetLoads", StringComparison.Ordinal)));
            Assert.Equal(1, run.Receipts.Calls.Write);
            Assert.Equal(0, run.Receipts.Calls.Refused);
            examined++;
        }
        Assert.Equal(2, examined);
    }

    private const string Wind = "Load Pattern Definitions - Auto Wind - ASCE 7-16";
    private static readonly string[] WindValueFields = ["Name", "WindSpeed", "ExpType"];
    private static readonly string[] WindIdentityFields = ["IsAuto", "TopStory", "BotStory", "Set", "Story", "Diaphragm"];
    private static readonly string[] WindIdentityValues = ["No", "L2", "Base", "", "", ""];

    private static string[] CompleteWindRows(string[] data) => data.Chunk(WindValueFields.Length)
        .SelectMany(row => row.Concat(WindIdentityValues)).ToArray();

    private static FakeRun Table(string[] data, int count = 2, int readStatus = 0, bool repeated = false, string[]? fields = null) => Instrumented.Run($$"""
        var db = SapModel.DatabaseTables;
        int v = 0;
        string[] f = {{JsonSerializer.Serialize<string[]>([.. (fields ?? WindValueFields), .. WindIdentityFields])}};
        string[] d = {{JsonSerializer.Serialize(CompleteWindRows(data))}};
        try { db.SetTableForEditingArray("{{Wind}}", ref v, ref f, {{count}}, ref d); } catch { }
        try { int fe = 0, e = 0, w = 0, i = 0; string log = ""; db.ApplyEditedTables(false, ref fe, ref e, ref w, ref i, ref log); } catch { }
        """, ["tables", "loadPattern"], configure: t =>
        {
            t.TableFields = [.. WindValueFields, .. WindIdentityFields];
            t.TableData = CompleteWindRows(repeated ? ["A", "100", "C", "A", "150", "C", "B", "200", "D"] : ["A", "100", "C", "B", "200", "D"]);
            t.TableRecords = repeated ? 3 : 2;
            t.TableReadStatus = readStatus;
        });

    private static void TableRefused(FakeRun run, TableGuardReason reason)
    {
        Assert.False(run.Instrumented!.Refused, run.Describe());
        Assert.Equal(1, run.Trace.Calls.Count(c => c == "cDatabaseTables.GetTableForEditingArray"));
        Assert.Equal(0, run.Trace.Calls.Count(c => c == "cDatabaseTables.SetTableForEditingArray"));
        Assert.Equal(0, run.Trace.Calls.Count(c => c == "cDatabaseTables.ApplyEditedTables"));
        Assert.Equal(reason, run.Receipts!.TableGuard!.Reason);
        Assert.Equal(0, run.Receipts.Calls.Write);
        Assert.Equal(2, run.Receipts.Calls.Refused);
        Assert.Empty(run.Receipts.TableEdits);
    }

    [Fact(DisplayName = "readmit table row addition")]
    public void readmit_table_row_addition() => TableRefused(Table(["A", "110", "C", "B", "210", "D", "C", "300", "B"], 3), TableGuardReason.RowIdentityChanged);

    [Fact(DisplayName = "readmit table row deletion")]
    public void readmit_table_row_deletion() => TableRefused(Table(["A", "110", "C"], 1), TableGuardReason.RowIdentityChanged);

    [Fact(DisplayName = "duplicate row")]
    public void duplicate_row() => TableRefused(Table(["A", "110", "C", "B", "210", "D", "B", "220", "D"], 3, repeated: true), TableGuardReason.RowIdentityChanged);

    [Fact(DisplayName = "change a non-allowed field")]
    public void change_a_non_allowed_field() => TableRefused(Table(["RENAMED", "110", "C", "B", "210", "D"]), TableGuardReason.RowIdentityChanged);

    [Fact(DisplayName = "failed trusted table read")]
    public void failed_trusted_table_read() => TableRefused(Table(["A", "110", "C", "B", "210", "D"], readStatus: 7), TableGuardReason.TrustedReadFailed);

    [Fact(DisplayName = "accepted allowed-field edit")]
    public void accepted_allowed_field_edit()
    {
        // Reorder rows and columns: identity is a multiset, never positional or a set of distinct values.
        var run = Table(["D", "210", "B", "C", "110", "A"], fields: ["ExpType", "WindSpeed", "Name"]);
        Assert.Null(run.Thrown);
        Assert.Null(run.Receipts!.TableGuard);
        Assert.Equal(1, run.Trace.Calls.Count(c => c == "cDatabaseTables.GetTableForEditingArray"));
        Assert.Equal(1, run.Trace.Calls.Count(c => c == "cDatabaseTables.SetTableForEditingArray"));
        Assert.Equal(1, run.Trace.Calls.Count(c => c == "cDatabaseTables.ApplyEditedTables"));
        Assert.Equal(2, run.Receipts.Calls.Write);
        Assert.Equal(0, run.Receipts.Calls.Refused);
        Assert.True(Assert.Single(run.Receipts.TableEdits).Applied);
    }
}

[Collection(FakeEtabsGroup.Name)]
public sealed class EditScopePipelineTests
{
    private const string TableSetup = """
        int v = 0; string[] fields = { "Name", "Ordinate" }, data = { "CHANGED", "X" };
        """;
    private const string TableSetter = """
        SapModel.DatabaseTables.SetTableForEditingArray("Grid Definitions - Grid Lines", ref v, ref fields, 1, ref data);
        """;
    private const string TableCode = TableSetup + "\ntry { " + TableSetter + " } catch { }";

    [Fact(DisplayName = "caught edit-scope refusal remains hostFailure")]
    public void caught_scope_refusal_remains_host_failure()
    {
        var examined = 0;
        foreach (var table in new[] { false, true })
        {
            using var h = new RunHarness();
            var typed = EditScopeGuardTests.Loads(false, count: 2, probeLatch: false);
            var run = h.Run(table ? TableCode : typed, table ? ["tables", "grid"] : ["loadCase"]);
            Assert.Equal((RunClass.Uncertain, (UncertainReason?)UncertainReason.HostFailure), run.Class);
            Assert.Equal(0, run.Result!.Observed.Calls.Write);
            Assert.Equal(1, run.Result.Observed.Calls.Refused);
            Assert.Empty(run.Result.Observed.FamiliesWritten);
            Assert.Null(run.Result.Thrown);
            var refusal = Assert.IsType<GuardRefusal>(run.Result.Observed.GuardRefusal);
            Assert.Equal(table ? "cDatabaseTables.SetTableForEditingArray" : "cCaseStaticLinear.SetLoads", refusal.Member);
            Assert.Equal(table ? "tableGuard" : "NumberLoads changed", refusal.Reason);
            Assert.Equal(table ? null : "NumberLoads", refusal.Field);
            Assert.Equal(table ? null : "EXISTING", refusal.Row);
            Assert.Equal(run.Result.Observed.Calls.Entered + 1, refusal.Sequence);
            examined++;
        }
        Assert.Equal(2, examined);
    }

    // Mutations: let a later script exception or a restore failure hide behind the guard's hostFailure.
    [Theory]
    [InlineData("uncaught original guard", "", false, true, "EtabExtension.ScriptHost.Api.EtabsCallRefusedException")]
    [InlineData("caught script exception after guard", "try { throw new System.InvalidOperationException(\"after guard\"); } catch { }", true, false, null)]
    [InlineData("uncaught script exception after guard", "throw new System.InvalidOperationException(\"after guard\");", true, false, "System.InvalidOperationException")]
    [InlineData("caught cage refusal after guard", "try { SapModel.GetModelIsLocked(); } catch { }", true, false, null)]
    [InlineData("uncaught cage refusal after guard", "SapModel.GetModelIsLocked();", true, false, "EtabExtension.ScriptHost.Api.EtabsCallRefusedException")]
    [InlineData("host restoration throws", "", true, false, null)]
    public void guard_attestation_requires_no_later_exception(string scenario, string afterGuard, bool catchGuard,
        bool attested, string? thrownType)
    {
        using var h = new RunHarness();
        if (scenario == "host restoration throws")
            h.World.SetThrowsAt = 2;
        var code = catchGuard
            ? TableCode + "\n" + afterGuard
            : TableSetup + "\n" + TableSetter;
        var run = h.Run(code, "tables", "grid");

        Assert.Equal((RunClass.Uncertain, (UncertainReason?)UncertainReason.HostFailure), run.Class);
        Assert.NotNull(run.Result!.Observed.TableGuard);
        Assert.Equal(attested, run.Result.Observed.GuardRefusal is not null);
        Assert.Equal(thrownType, run.Result.Thrown?.Type);
    }

    [Fact(DisplayName = "throw the original guard exception again and catch it")]
    public void caught_rethrow_of_original_guard_prevents_attestation()
    {
        using var h = new RunHarness();
        var code = TableSetup + "\ntry { " + TableSetter +
            " } catch (System.Exception error) { try { throw error; } catch { } }";
        var run = h.Run(code, "tables", "grid");

        Assert.NotNull(run.Result!.Observed.TableGuard);
        Assert.Null(run.Result.Thrown);
        Assert.Null(run.Result.Observed.GuardRefusal);
    }

    [Fact(DisplayName = "late trusted read cannot dispatch a setter")]
    public void late_trusted_read_cannot_dispatch_a_setter()
    {
        var examined = 0;
        foreach (var member in new[] { "cLoadCases.GetTypeOAPI", "cCaseStaticLinear.GetLoads", "cDatabaseTables.GetTableForEditingArray" })
        {
            using var h = new RunHarness();
            var table = member.StartsWith("cDatabaseTables", StringComparison.Ordinal);
            h.World.LateCall = (member, 1);
            var req = h.Request(table ? TableCode : EditScopeGuardTests.Loads(false), table ? ["tables", "grid"] : ["loadCase"]);
            req["limits"] = new JsonObject { ["wallClockSec"] = 1 };
            var run = h.Run(req);
            Assert.Equal((RunClass.Uncertain, (UncertainReason?)UncertainReason.Timeout), run.Class);
            Assert.True(h.World.LateEntered.IsSet);
            Assert.Equal(0, run.Result!.Observed.Calls.Write);
            Assert.Empty(run.Result.Observed.FamiliesWritten);
            var before = h.World.Trace.Snapshot().Calls;
            h.World.ReleaseLateAndWaitForSta();
            Assert.Equal(before, h.World.Trace.Snapshot().Calls);
            Assert.Equal(0, before.Count(c => c.EndsWith(".SetLoads", StringComparison.Ordinal) || c.EndsWith(".SetTableForEditingArray", StringComparison.Ordinal)));
            examined++;
        }
        Assert.Equal(3, examined);
    }
}
