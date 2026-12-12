// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

[Collection(FakeEtabsGroup.Name)]
public sealed class TableStagingSessionTests
{
    private const string Wind = "Load Pattern Definitions - Auto Wind - ASCE 7-16";
    private const string Start = """
        var db = SapModel.DatabaseTables; int v = 0;
        string[] f = { "Name", "WindSpeed", "IsAuto", "TopStory", "BotStory", "Set", "Story", "Diaphragm" };
        string[] d = { "A", "110", "No", "L2", "Base", "", "", "" };
        """;
    private const string Stage = $$"""
        try { db.SetTableForEditingArray("{{Wind}}", ref v, ref f, 1, ref d); } catch { }
        """;
    private const string Apply = "try { int fe = 0, e = 0, w = 0, i = 0; string log = \"\"; db.ApplyEditedTables(false, ref fe, ref e, ref w, ref i, ref log); } catch { }";
    private const string Cancel = "try { db.CancelTableEditing(); } catch { }";
    private static readonly string[] StartupCalls = ["Helper..ctor", "cHelper.GetObjectProcess", "cOAPI.get_SapModel", "cSapModel.GetModelFilename", "cSapModel.GetModelIsLocked", "cSapModel.get_DatabaseTables", "cDatabaseTables.CancelTableEditing"];

    private static void Configure(Trace t)
    {
        t.TableFields = ["Name", "WindSpeed", "IsAuto", "TopStory", "BotStory", "Set", "Story", "Diaphragm"];
        t.TableData = ["A", "100", "No", "L2", "Base", "", "", ""];
        t.TableRecords = 1;
    }

    private static FakeRun Run(string code, Action<Trace>? setup = null) => Instrumented.Run(Start + code,
        ["tables", "loadPattern"], configure: t => { Configure(t); setup?.Invoke(t); });

    private static void Counts(FakeRun run, int setters, int applies, int cancels, int refusals)
    {
        Assert.False(run.Instrumented!.Refused, run.Describe());
        Assert.Null(run.Thrown);
        Assert.Equal(setters, run.Trace.Calls.Count(c => c == "cDatabaseTables.SetTableForEditingArray"));
        Assert.Equal(applies, run.Trace.Calls.Count(c => c == "cDatabaseTables.ApplyEditedTables"));
        Assert.Equal(cancels, run.Trace.Calls.Count(c => c == "cDatabaseTables.CancelTableEditing"));
        Assert.Equal(refusals, run.Receipts!.Calls.Refused);
    }

    [Fact(DisplayName = "bare apply")]
    public void bare_apply() => Counts(Run(Apply), 0, 0, 0, 1); // 1 case

    [Fact(DisplayName = "apply after a failed stage")]
    public void apply_after_a_failed_stage()
    {
        var examined = 0;
        foreach (var value in new[] { "NONZERO", "THROW" })
        {
            // A valid stage on either side of the failed attempt cannot restore eligibility.
            var run = Run(Stage + $"d[1] = \"{value}\";" + Stage + "d[1] = \"120\";" + Stage + Apply);
            Counts(run, 3, 0, 0, 1);
            Assert.True(run.Receipts!.ScopeGuardFailed);
            Assert.All(run.Receipts.TableEdits, e => Assert.False(e.Applied));
            examined++;
        }
        Assert.Equal(2, examined);
    }

    [Fact(DisplayName = "apply after a refused stage")]
    public void apply_after_a_refused_stage()
    {
        var run = Run(Stage + "d[0] = \"RENAMED\";" + Stage + Apply + Cancel + Apply);
        Counts(run, 1, 0, 1, 3);
        Assert.NotNull(run.Receipts!.TableGuard);
        Assert.All(run.Receipts.TableEdits, e => Assert.False(e.Applied)); // 1 case; cancel never erases the guard latch
    }

    [Fact(DisplayName = "valid wind stage then apply")]
    public void valid_wind_stage_then_apply()
    {
        var run = Run(Stage + Apply);
        Counts(run, 1, 1, 0, 0);
        Assert.False(run.Receipts!.ScopeGuardFailed);
        Assert.True(Assert.Single(run.Receipts.TableEdits).Applied); // 1 case
    }

    [Fact(DisplayName = "second apply without a new stage")]
    public void second_apply_without_a_new_stage()
    {
        var examined = 0;
        foreach (var outcome in new[] { "success", "nonzero", "throw" })
        {
            var run = Run(Stage + Apply + Apply, t => { t.ApplyStatus = outcome == "nonzero" ? 7 : 0; t.ApplyThrows = outcome == "throw"; });
            Counts(run, 1, 1, 0, 1);
            Assert.Equal(outcome == "success", Assert.Single(run.Receipts!.TableEdits).Applied);
            examined++;
        }
        Assert.Equal(3, examined);
    }

    [Fact(DisplayName = "cancel consumes stages and only successful cancel restores eligibility")]
    public void cancel_consumes_stages()
    {
        var examined = 0;
        foreach (var outcome in new[] { "success", "nonzero", "throw" })
        {
            var run = Run(Stage + Cancel + Apply + Stage + Apply,
                t => { t.CancelStatus = outcome == "nonzero" ? 7 : 0; t.CancelThrows = outcome == "throw"; });
            Counts(run, 2, outcome == "success" ? 1 : 0, 1, outcome == "success" ? 1 : 2);
            Assert.False(run.Receipts!.TableEdits[0].Applied);
            examined++;
        }
        Assert.Equal(3, examined);
        var recovered = Run("d[1] = \"NONZERO\";" + Stage + Cancel + "d[1] = \"120\";" + Stage + Apply);
        Counts(recovered, 2, 1, 1, 0);
        Assert.False(recovered.Receipts!.TableEdits[0].Applied);
        Assert.True(recovered.Receipts.TableEdits[1].Applied); // fourth case: reset a failed setter
    }

    [Fact(DisplayName = "skip the run-start cancel")]
    public void skip_the_run_start_cancel()
    {
        using var h = new RunHarness();
        Configure(h.World.Trace);
        h.World.Trace.PendingUncheckedTables = 1; // unrelated pending GUI/earlier-run table alongside the wind edit
        var run = h.Run(Start + Stage + Apply, "tables", "loadPattern");
        Assert.Equal((RunClass.Mutated, (UncertainReason?)null), run.Class);
        // Identity and live lock checks precede the first staging operation.
        Assert.Equal(StartupCalls, run.Calls.Take(StartupCalls.Length));
        Assert.Equal(1, run.Calls.Count(c => c == "cDatabaseTables.CancelTableEditing"));
        Assert.Equal(1, run.Calls.Count(c => c == "cDatabaseTables.SetTableForEditingArray"));
        Assert.Equal(1, run.Calls.Count(c => c == "cDatabaseTables.ApplyEditedTables"));
        Assert.Equal(0, h.World.Trace.AppliedUncheckedTables);
        Assert.Equal(0, run.Result!.Observed.Calls.Refused); // 1 case
    }

    [Fact(DisplayName = "failed run-start cancel")]
    public void failed_run_start_cancel()
    {
        var examined = 0;
        foreach (var throwing in new[] { false, true })
        {
            using var h = new RunHarness();
            h.World.Trace.CancelStatus = 7;
            h.World.Trace.CancelThrows = throwing;
            var run = h.Run("SapModel.FrameObj.SetSection(\"F1\", \"S1\");", "tables", "frameObject");
            Assert.Equal((RunClass.Uncertain, (UncertainReason?)UncertainReason.ComFailure), run.Class);
            Assert.Equal(StartupCalls, run.Calls);
            Assert.Equal("cDatabaseTables.CancelTableEditing", run.Calls[^1]);
            Assert.Equal(0, run.Result!.Observed.Calls.Entered);
            Assert.Equal(0, run.Result.Observed.Calls.Write);
            Assert.DoesNotContain("running", run.Phases);
            examined++;
        }
        Assert.Equal(2, examined);
    }
}
