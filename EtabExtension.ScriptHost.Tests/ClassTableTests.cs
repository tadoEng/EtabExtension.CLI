// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

/// <summary>§6.5 end to end on the fake: the class table, the T15(c) and T25 class assertions CM-1b deferred (CM1-B1 ruling 1).</summary>
[Collection(FakeEtabsGroup.Name)]
public sealed class ClassTableTests
{
    private const string Grid = "Grid Definitions - Grid Lines";

    internal const string StoryWrite = """
        string[] names = { "L1" }; double[] h = { 12 }; bool[] m = { true }; string[] sim = { "" }; bool[] sp = { false }; double[] sph = { 0 }; int[] col = { 0 };
        SapModel.Story.SetStories_2(0, 1, ref names, ref h, ref m, ref sim, ref sp, ref sph, ref col);
        """;

    internal const string RejectedEdit = """
        var db = SapModel.DatabaseTables;
        int v = 0; string[] f = { "Name" }; string[] d = { "A" };
        try { db.SetTableForEditingArray("Program Control", ref v, ref f, 1, ref d); } catch (Exception) { Log.Info("caught"); }
        int n = 0; string[] s = null;
        try { SapModel.Story.GetNameList(ref n, ref s); } catch (Exception) { Log.Info("later call refused"); }
        """;

    /// <summary>
    /// T16: 12 rows: 2 compileFailed (a compile error, a denied item; each attached == false), 7 uncertain
    /// (timeout, dialog, target changed, units not restored, an ETABS exception the script caught, a non-zero
    /// unit-set status, a table-guard trip → hostFailure), mutated, mutated with a script throw, readOnly; + 1
    /// cross-check over all 12: class == compileFailed iff attached == false and denied[] or diagnostics is
    /// non-empty. The deferred CM-1b assertions ride on two rows: the caught ETABS exception (T15 c) is
    /// uncertain / incompleteCall with the throw's receipt; the guard trip after one authorised write (T25 a)
    /// is uncertain / hostFailure, attached == true, denied[] empty, the write's receipts kept, and the string
    /// compileFailed appears nowhere in the result file.
    /// Mutations it catches: classify a caught ETABS exception from thrown only (Classifier ignores the
    /// receipts' Threw); read a script's own throw as uncertain; class a read run mutated (Write ignored);
    /// class a guard trip compileFailed (RejectedBeforeAttach set by the guard).
    /// </summary>
    [Fact]
    public void the_class_table_is_exact()
    {
        var rows = new List<(string Name, PipelineRun Run, RunClass Class, UncertainReason? Reason)>();

        void Row(string name, RunClass cls, UncertainReason? reason, string code, string[] families, Action<FakeWorld>? setup = null, Action<System.Text.Json.Nodes.JsonObject>? request = null)
        {
            using var h = new RunHarness();
            setup?.Invoke(h.World);
            var req = h.Request(code, families);
            request?.Invoke(req);
            var run = h.Run(req);
            Assert.True(run.Exit == 0 && run.Result is not null, $"{name}: {run.Describe()}");
            Assert.True(run.Class == (cls, reason), $"{name}: expected {cls}/{reason}; {run.Describe()}");
            rows.Add((name, run, cls, reason));
        }

        Row("compile error", RunClass.CompileFailed, null, "int x = undefinedName;", []);
        Row("denied item", RunClass.CompileFailed, null, "var e = System.IO.File.Exists(\"x\");", []);
        Row("timeout", RunClass.Uncertain, UncertainReason.Timeout, "SapModel.FrameObj.SetSection(\"HANG\", \"X\");", ["frameObject"], request: r => r["limits"] = new System.Text.Json.Nodes.JsonObject { ["wallClockSec"] = 1 });
        Row("dialog", RunClass.Uncertain, UncertainReason.Dialog, "SapModel.FrameObj.SetSection(\"DIALOG\", \"X\");", ["frameObject"]);
        Row("target changed", RunClass.Uncertain, UncertainReason.TargetChanged, "return SapModel.FrameObj.Count();", [], w => w.Process = w.Process! with { StartTimeUtcTicks = FakeWorld.StartTicks + 1 });
        Row("units not restored", RunClass.Uncertain, UncertainReason.UnitsNotRestored, "return SapModel.FrameObj.Count();", [], w => w.SetStatuses.AddRange([0, 9]));
        Row("caught ETABS exception", RunClass.Uncertain, UncertainReason.IncompleteCall, "try { SapModel.FrameObj.SetSection(\"BOOM\", \"X\"); } catch (Exception) { Log.Info(\"caught\"); }", ["frameObject"]);
        Row("unit set status", RunClass.Uncertain, UncertainReason.UnitsNotSet, "return SapModel.FrameObj.Count();", [], w => w.SetStatuses.Add(6));
        Row("table guard trip", RunClass.Uncertain, UncertainReason.HostFailure, StoryWrite + RejectedEdit, ["story", "tables", "grid"]);
        Row("mutated", RunClass.Mutated, null, StoryWrite, ["story"]);
        Row("mutated + script throw", RunClass.Mutated, null, StoryWrite + "throw new InvalidOperationException(\"mine\");", ["story"]);
        Row("readOnly", RunClass.ReadOnly, null, "return SapModel.FrameObj.Count();", []);
        Assert.Equal(12, rows.Count);

        // + 1 cross-check over all 12 (I-12)
        foreach (var (name, run, _, _) in rows)
        {
            var r = run.Result!;
            Assert.True((r.Class == RunClass.CompileFailed) == (!r.Attached && (r.Denied.Count > 0 || r.Diagnostics.Count > 0)), $"{name}: {run.Describe()}");
        }

        // the deferred T15 (c) assertions: the throw's receipt, the fake changed, nothing hidden
        var caught = rows.Single(r => r.Name == "caught ETABS exception").Run;
        Assert.Equal(1, caught.Result!.Observed.Calls.Threw);
        Assert.False(caught.Result.Observed.Trace.Complete);
        Assert.Contains(caught.Items, i => i.StartsWith("changed-then-throw", StringComparison.Ordinal));
        Assert.Null(caught.Result.Thrown); // the script caught it: thrown is empty, the class still is not readOnly / mutated
        Assert.True(caught.Result.Attached);

        // the deferred T25 (a) assertions
        var trip = rows.Single(r => r.Name == "table guard trip").Run;
        var o = trip.Result!.Observed;
        Assert.True(trip.Result.Attached);
        Assert.Empty(trip.Result.Denied);
        Assert.Equal(TableGuardReason.DeniedKey, o.TableGuard!.Reason);
        Assert.Equal(1, o.Calls.Write);
        Assert.Equal(o.Calls.Entered, o.Calls.Completed);
        Assert.True(o.Calls.Refused >= 2, trip.Describe());
        Assert.Contains(o.ReturnCodes, l => l.Member == "cStory.SetStories_2" && l.Code == 0 && l.Count == 1);
        Assert.DoesNotContain("compileFailed", trip.ResultText!, StringComparison.Ordinal);
        Assert.DoesNotContain("cDatabaseTables.SetTableForEditingArray", trip.Calls);

        // a script's own throw stays in thrown and does not make the run uncertain
        var own = rows.Single(r => r.Name == "mutated + script throw").Run;
        Assert.Equal("System.InvalidOperationException", own.Result!.Thrown!.Type);
        Assert.Equal("mine", own.Result.Thrown.Message);
    }
}
