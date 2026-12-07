// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

/// <summary>The run-time table key / field guard (§6.3, CM1-L2, CM1-M1), on the fake.</summary>
public sealed class TableGuardTests
{
    private const string Grid = "Grid Definitions - Grid Lines";

    private static string Edit(string key, string fields, string after = "", int records = 1) => $$"""
        var db = SapModel.DatabaseTables;
        int v = 0; string[] f = { {{fields}} }; string[] d = { {{(fields.Contains("Ordinate", StringComparison.Ordinal) ? records == 99 ? "\"A\", \"NONZERO\"" : records == 98 ? "\"A\", \"THROW\"" : "\"A\", \"X\"" : "\"A\"")}} };
        try { db.SetTableForEditingArray("{{key}}", ref v, ref f, 1, ref d); Log.Info("edited"); }
        catch (Exception) { Log.Info("caught"); }
        {{after}}
        int n = 0; string[] s = null;
        try { SapModel.Story.GetNameList(ref n, ref s); Log.Info("later call ran"); }
        catch (Exception) { Log.Info("later call refused"); }
        """;

    private const string Apply = """
        int fe = 0, em = 0, wm = 0, im = 0; string ilog = "";
        db.ApplyEditedTables(false, ref fe, ref em, ref wm, ref im, ref ilog);
        """;

    private const string Cancel = """
        db.CancelTableEditing();
        """;

    private const string ReadBack = $$"""
        int rv = 0, nr = 0; string[] rf = null, rd = null;
        db.GetTableForEditingArray("{{Grid}}", "", ref rv, ref rf, ref nr, ref rd);
        """;

    /// <summary>
    /// T25 (CM1-L2, CM1-M1): 3 negatives (a key whose family is outside writeFamilies, an unknown key, an unknown
    /// field): the edit member reaches the fake 0 times, observed.tableGuard carries the matching reason of the 3,
    /// the walk denied NOTHING (denied[] empty: the trip is a run-time host fact), and a later ETABS call of the
    /// same script is refused too (latch, calls.refused ≥ 1). 2 authorised controls: a mapped key + fields edit
    /// is applied and read back (readBackObserved); a table read for display with writeFamilies = []. + 1: an
    /// applied edit with no later read has readBackObserved == false. + 2 (P2-4): (a) ONE authorised story write
    /// that reaches the fake and returns 0, THEN a rejected table edit: the write's entry and completion receipts
    /// and its returnCodes line are kept, tableGuard is non-null; (b) the pre-attach control: the same table member
    /// with `tables` absent from writeFamilies is refused statically (check: apiFamilyOutsideIntent, no run, so no
    /// tableGuard). 8 cases. The result-file half (class uncertain / hostFailure, attached == true, the string
    /// compileFailed nowhere in the file) needs CM-1c's run pipeline and classifier: T16 there.
    /// Mutations it catches: bypass the guard (EnterTableEdit admits without Guard); check the key and skip the
    /// fields; drop the latch (RefuseIfLatched returns); clear the receipts when the guard trips.
    /// </summary>
    [Fact]
    public void a_table_edit_passes_the_key_and_field_policy_before_it_reaches_etabs()
    {
        var cases = 0;

        // ---- 3 negatives ----
        var negatives = new (string Name, string Code, string[] Families, TableGuardReason Reason, string? Field)[]
        {
            ("family outside intent", Edit(Grid, "\"Name\", \"Ordinate\""), ["tables"], TableGuardReason.FamilyOutsideIntent, null),
            ("unknown key", Edit("No Such Table", "\"Name\""), ["tables", "grid"], TableGuardReason.UnknownKey, null),
            ("unknown field", Edit(Grid, "\"Name\", \"Bogus\""), ["tables", "grid"], TableGuardReason.UnknownField, "Bogus"),
        };
        foreach (var (name, code, families, reason, field) in negatives)
        {
            var run = Instrumented.Run(code, families);
            Assert.False(run.Instrumented!.Refused, $"{name}: {run.Describe()}");
            Assert.DoesNotContain("cDatabaseTables.SetTableForEditingArray", run.Trace.Calls);
            var trip = run.Receipts!.TableGuard;
            Assert.NotNull(trip);
            Assert.Equal(reason, trip.Reason);
            Assert.Equal(field, trip.Field);
            Assert.Equal(3, trip.Line);
            Assert.DoesNotContain("cStory.GetNameList", run.Trace.Calls); // the latch: a later call never reaches the fake
            Assert.Equal(["caught", "later call refused"], run.Log.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            Assert.True(run.Receipts.Calls.Refused >= 2, $"{name}: refused {run.Receipts.Calls.Refused}");
            Assert.Empty(run.Receipts.TableEdits);
            cases++;
        }

        // ---- control 1: a mapped edit, applied, then read back ----
        var ok = Instrumented.Run(Edit(Grid, "\"Name\", \"Ordinate\"", Apply + ReadBack), ["tables", "grid"]);
        Assert.Null(ok.Receipts!.TableGuard);
        Assert.Contains("cDatabaseTables.SetTableForEditingArray", ok.Trace.Calls);
        Assert.Equal([new TableEdit(Grid, 2, true, true)], ok.Receipts.TableEdits);
        Assert.Contains("later call ran", ok.Log.Text, StringComparison.Ordinal);
        cases++;

        // ---- control 2: a display read with writeFamilies = [] ----
        const string display = $$"""
            string[] keys = null; int v = 0, nr = 0; string[] f = null, d = null;
            SapModel.DatabaseTables.GetTableForDisplayArray("{{Grid}}", ref keys, "", ref v, ref f, ref nr, ref d);
            """;
        var read = Instrumented.Run(display, []);
        Assert.Null(read.Receipts!.TableGuard);
        Assert.Contains("cDatabaseTables.GetTableForDisplayArray", read.Trace.Calls);
        Assert.Equal(0, read.Receipts.Calls.Refused);
        cases++;

        // ---- + 1: applied, never read back ----
        var noRead = Instrumented.Run(Edit(Grid, "\"Name\"", Apply), ["tables", "grid"]);
        Assert.Equal([new TableEdit(Grid, 1, true, false)], noRead.Receipts!.TableEdits);
        cases++;

        // ---- + 2 (a): one authorised write, then a rejected table edit ----
        const string storyThenTable = """
            string[] names = { "L1" }; double[] h = { 12 }; bool[] m = { true }; string[] sim = { "" }; bool[] sp = { false }; double[] sph = { 0 }; int[] col = { 0 };
            SapModel.Story.SetStories_2(0, 1, ref names, ref h, ref m, ref sim, ref sp, ref sph, ref col);
            """;
        var mixed = Instrumented.Run(storyThenTable + Edit("No Such Table", "\"Name\""), ["story", "tables"]);
        var write = Assert.Single(mixed.Receipts!.Entries, e => e.Site.Member == "cStory.SetStories_2");
        Assert.Equal(ReceiptOutcome.Returned, write.Outcome);
        Assert.Equal(0, write.Code);
        Assert.Equal(1, mixed.Receipts.Calls.Write);
        Assert.Equal(mixed.Receipts.Calls.Entered, mixed.Receipts.Calls.Completed); // every receipt before the trip is kept and complete
        Assert.Contains(mixed.Receipts.ReturnCodes, l => l.Member == "cStory.SetStories_2" && l.Code == 0 && l.Count == 1);
        Assert.Equal(TableGuardReason.UnknownKey, mixed.Receipts.TableGuard!.Reason);
        Assert.Contains("cStory.SetStories_2", mixed.Trace.Calls);
        cases++;

        // ---- + 2 (b): the pre-attach control ----
        using var h = new Harness();
        var statically = h.Check(Edit(Grid, "\"Name\""), "grid");
        Assert.False(statically.Result!.Passed, statically.Describe());
        Assert.Contains(statically.Result.Denied, d => d.Family == DenyFamily.ApiFamilyOutsideIntent && d.Symbol == "ETABSv1.cDatabaseTables.SetTableForEditingArray");
        Assert.False(statically.Attached);
        cases++;

        Assert.Equal(8, cases);
    }

    /// <summary>
    /// Sol r1 P2 (CM1-B1): only a setter that returned 0 stages an edit, and only a staged, non-cancelled edit can
    /// become applied. Each case edits a mapped key, then applies (0) and reads back (0): (1) a NON-ZERO setter
    /// (status 7) and (2) a THROWING setter (caught by the script) stay listed with applied == false and
    /// readBackObserved == false; (3) control: a setter returning 0 is applied and read back; (4) control: a
    /// successful cancel after a successful setter discards it, so the later apply does not apply it. 4 cases.
    /// Mutations it catches: apply every non-cancelled edit (drop the Staged filter in Completed / TableApply);
    /// stage regardless of the setter's status (Staged = true); cancel discards nothing.
    /// </summary>
    [Fact]
    public void a_failed_table_staging_is_never_applied()
    {
        var cases = new (string Name, string Code, TableEdit Expected)[]
        {
            ("non-zero setter", Edit(Grid, "\"Name\", \"Ordinate\"", Apply + ReadBack, records: 99), new TableEdit(Grid, 2, false, false)),
            ("throwing setter", Edit(Grid, "\"Name\", \"Ordinate\"", Apply + ReadBack, records: 98), new TableEdit(Grid, 2, false, false)),
            ("staged (control)", Edit(Grid, "\"Name\", \"Ordinate\"", Apply + ReadBack), new TableEdit(Grid, 2, true, true)),
            ("cancelled (control)", Edit(Grid, "\"Name\", \"Ordinate\"", Cancel + Apply + ReadBack), new TableEdit(Grid, 2, false, false)),
        };
        foreach (var (name, code, expected) in cases)
        {
            var run = Instrumented.Run(code, ["tables", "grid"]);
            Assert.True(run.Instrumented is { Refused: false }, $"{name}: {run.Describe()}");
            Assert.Null(run.Receipts!.TableGuard);
            Assert.Contains("cDatabaseTables.SetTableForEditingArray", run.Trace.Calls); // every attempt reached the fake
            Assert.Contains("cDatabaseTables.ApplyEditedTables", run.Trace.Calls);
            Assert.Equal([expected], run.Receipts.TableEdits);
        }
        Assert.Equal(4, cases.Length);

        // the failed attempts keep their own receipts: the status 7 is a return code, the throw is a Threw receipt
        var nonZero = Instrumented.Run(cases[0].Code, ["tables", "grid"]);
        Assert.Contains(nonZero.Receipts!.ReturnCodes, l => l.Member == "cDatabaseTables.SetTableForEditingArray" && l.Code == 7);
        var threw = Instrumented.Run(cases[1].Code, ["tables", "grid"]);
        Assert.Equal(ReceiptOutcome.Threw, Assert.Single(threw.Receipts!.Entries, e => e.Site.Member == "cDatabaseTables.SetTableForEditingArray").Outcome);
        Assert.StartsWith("caught", threw.Log.Text, StringComparison.Ordinal);
    }

    /// <summary>
    /// The guarded table members are exactly the 5 counted in CallRewriter.TableMembers, and every `tables` WRITE
    /// row of the committed member policy is one of them (so no write row can bypass the guard). 5 + rows counted.
    /// Mutation it catches: remove SetTableForEditingArray from TableMembers (its write would run as a plain call).
    /// </summary>
    [Fact]
    public void every_table_write_member_has_a_run_time_guard()
    {
        Assert.Equal(CallRewriter.TableMembersCount, CallRewriter.TableMembers.Count);
        var writes = MemberPolicy.Committed.Rows.Where(r => r.Family == ApiFamily.Tables && r.Access == MemberAccess.Write).Select(r => r.Member).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["cDatabaseTables.ApplyEditedTables", "cDatabaseTables.CancelTableEditing", "cDatabaseTables.SetTableForEditingArray"], writes);
        Assert.All(writes, w => Assert.True(CallRewriter.TableMembers.ContainsKey(w), w));
        Assert.Equal(CallSiteKind.TableEdit, CallRewriter.TableMembers["cDatabaseTables.SetTableForEditingArray"].Kind);

        // and a script using a table write the rewriter has no guard for is refused before attach
        var noGuard = MemberPolicy.FromRows(MemberPolicy.Committed.Rows.Append(
            new MemberPolicyRow("cDatabaseTables.GetAvailableTables", ApiFamily.Tables, EffectClass.ModelData, MemberAccess.Write, ReturnClass.CsiStatus))
            .Where((r, i) => !(r.Member == "cDatabaseTables.GetAvailableTables" && r.Access == MemberAccess.Read)));
        var run = Instrumented.Run("int n = 0; string[] k = null, nm = null; int[] it = null; SapModel.DatabaseTables.GetAvailableTables(ref n, ref k, ref nm, ref it);", ["tables"], members: noGuard);
        Assert.True(run.Instrumented!.Refused, run.Describe());
        Assert.Contains(run.Instrumented.Refusals, r => r.Message.Contains("has no run-time guard", StringComparison.Ordinal));
    }
}
