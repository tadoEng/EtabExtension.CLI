// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Nodes;
using EtabExtension.ScriptHost.Api;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;
using EtabExtension.ScriptHost.Run;

namespace EtabExtension.ScriptHost.Tests;

/// <summary>
/// The Sol r1 fold of #50 (CM1-C1):
/// <list type="bullet">
///   <item>the one terminal run state and its frozen snapshot;</item>
///   <item>the watch on completion and before the script;</item>
///   <item>the thrown message read under the watcher;</item>
///   <item>the single reason;</item>
///   <item>comFailure only for a reviewed COM dispatch.</item>
/// </list>
/// </summary>
[Collection(FakeEtabsGroup.Name)]
public sealed class RunClosureTests
{
    private const string Read = "return SapModel.FrameObj.Count();";

    /// <summary>
    /// F1 (Sol r1 P1-1, ruling 2): 5 late-return cases with wallClockSec = 1. Each blocks one call until the
    /// watcher abandoned the run, then lets it RETURN normally: the attach, the unit set, a script dispatch, the
    /// restore, and the file-name read after a completed restore. Each result is uncertain / timeout with
    /// unitsRestored, modelFileAfter and modelIsLocked null. After the late return the STA dispatches no further COM
    /// call and writes no phase line: the call log and the phase lines are unchanged once the thread ended.
    /// Case-specific facts:
    /// <list type="bullet">
    ///   <item>no file name before a late attach;</item>
    ///   <item>no set status and no script after a late set;</item>
    ///   <item>1 pending receipt, and the script's next call never dispatched;</item>
    ///   <item>no restore status after a late restore;</item>
    ///   <item>a restore status of 0 but unitsRestored null after a late final read.</item>
    /// </list>
    /// Plus a direct control on <see cref="Receipts"/>: after the gate closes, a late completion leaves the entry
    /// pending, and a new entry is refused.
    /// Mutations it catches:
    /// <list type="bullet">
    ///   <item>ComSession.Dispatch skips the run's admission;</item>
    ///   <item>Receipts admits after the run closed;</item>
    ///   <item>Receipts accepts a late completion;</item>
    ///   <item>the abandoned snapshot keeps unitsRestored, modelFileAfter and modelIsLocked.</item>
    /// </list>
    /// </summary>
    [Fact]
    public void a_call_that_returns_after_the_run_closed_changes_nothing()
    {
        var cases = new (string Name, (string Member, int Occurrence) Late, string Code, string[] Families, Action<PipelineRun> Check)[]
        {
            ("attach", ("cHelper.GetObjectProcess", 1), Read, [], run =>
            {
                Assert.Null(run.Result!.Observed.ModelFileBefore);
                Assert.Empty(run.ScriptCalls);
            }),
            ("unit set", ("cSapModel.SetPresentUnits_2", 1), Read, [], run =>
            {
                Assert.Null(run.Result!.Observed.UnitStatuses.Set);
                Assert.Null(run.Result.Observed.UnitsSet);
                Assert.Empty(run.ScriptCalls);
            }),
            ("script dispatch", ("cFrameObj.SetSection", 1), "SapModel.FrameObj.SetSection(\"X\", \"Y\"); SapModel.FrameObj.Count();", ["frameObject"], run =>
            {
                Assert.Equal(1, run.Result!.Observed.Calls.Incomplete);
                Assert.DoesNotContain("cFrameObj.Count", run.ScriptCalls); // the next call was never dispatched
                Assert.False(run.Result.Observed.Trace.Complete);
            }),
            ("restore", ("cSapModel.SetPresentUnits_2", 2), Read, [], run =>
            {
                Assert.Null(run.Result!.Observed.UnitStatuses.Restore);
                Assert.True(run.Result.Observed.Calls.Entered > 0 && run.Result.Observed.Calls.Completed == run.Result.Observed.Calls.Entered); // the script ran to its end
            }),
            ("final read", ("cSapModel.GetModelFilename", 2), Read, [], run =>
            {
                Assert.Equal(0, run.Result!.Observed.UnitStatuses.Restore); // step 13 had partially completed
                Assert.Contains("restored", run.Phases);
            }),
        };

        foreach (var (name, late, code, families, check) in cases)
        {
            using var h = new RunHarness();
            h.World.LateCall = late;
            var req = h.Request(code, families);
            req["limits"] = new JsonObject { ["wallClockSec"] = 1 };
            var run = h.Run(req);

            Assert.True(run.Class == (RunClass.Uncertain, UncertainReason.Timeout), $"{name}: {run.Describe()}");
            Assert.True(h.World.LateEntered.IsSet, $"{name}: the late call was never entered");
            Assert.Null(run.Result!.Observed.UnitsRestored);
            Assert.Null(run.Result.Observed.ModelFileAfter);
            Assert.Null(run.Result.Observed.ModelIsLocked);
            check(run);

            var (itemsBefore, callsBefore) = h.World.Trace.Snapshot();
            h.World.ReleaseLateAndWaitForSta();
            var (itemsAfter, callsAfter) = h.World.Trace.Snapshot();
            Assert.True(callsBefore.SequenceEqual(callsAfter), $"{name}: a COM call after the late return: [{string.Join(",", callsAfter.Skip(callsBefore.Length))}]");
            Assert.Equal(itemsBefore.Count(i => i.StartsWith("phase:", StringComparison.Ordinal)), itemsAfter.Count(i => i.StartsWith("phase:", StringComparison.Ordinal)));
        }
        Assert.Equal(5, cases.Length);

        // the receipt sink itself: a closed run admits nothing and accepts no late completion
        var site = new CallSite(1, "cFrameObj.Count", 1, 1, ApiFamily.FrameObject, MemberAccess.Read, ReturnClass.Data, CallSiteKind.Plain);
        var gate = new RunGate();
        var book = new Receipts([site], TablePolicy.Committed, new HashSet<ApiFamily>(), 10, gate);
        IObserveSink sink = book;
        var ticket = sink.Enter(1);
        Assert.True(gate.Close(() => { }));
        sink.Done(ticket);
        Assert.Equal(ReceiptOutcome.Pending, Assert.Single(book.Entries).Outcome);
        Assert.Throws<EtabsCallRefusedException>(() => sink.Enter(1));
        Assert.Single(book.Entries);
    }

    /// <summary>
    /// F2 (Sol r1 P1-2, ruling 3): 3 controls.
    /// <list type="bullet">
    ///   <item>(a) A unit SET that returns 0 and leaves a dialog: dialogBeforeRun, no "running" line, 0 script
    ///   calls.</item>
    ///   <item>(b) A script call that returns at once and leaves a dialog. The watcher's poll is 10 s, so only the
    ///   completion check sees it: uncertain / dialog, and the script ran to its end.</item>
    ///   <item>(c) The deadline is spent during the final lock-state read; the body returns, with the poll at 10 s:
    ///   uncertain / timeout, timedOut, and the completed run's facts are kept.</item>
    /// </list>
    /// Mutations it catches: drop the check before the script; StaRunner returns Completed on Join without the
    /// dialog check; StaRunner returns Completed on Join without the deadline check.
    /// </summary>
    [Fact]
    public void completion_and_the_script_start_are_checked_for_dialogs_and_the_deadline()
    {
        var controls = 0;
        using (var h = new RunHarness())
        {
            h.World.DialogOnSet = true;
            h.World.WatchInterval = TimeSpan.FromSeconds(10);
            var run = h.Run("Log.Info(\"ran\"); " + Read);
            Assert.True(run.Class == (RunClass.Uncertain, UncertainReason.DialogBeforeRun), run.Describe());
            Assert.Empty(run.ScriptCalls);
            Assert.DoesNotContain("running", run.Phases);
            Assert.Equal(FakeWorld.SampleDialog, run.Result!.Observed.Dialog);
            controls++;
        }

        using (var h = new RunHarness())
        {
            h.World.WatchInterval = TimeSpan.FromSeconds(10);
            var run = h.Run("SapModel.FrameObj.SetSection(\"POPUP\", \"X\"); Log.Info(\"after\");", "frameObject");
            Assert.True(run.Class == (RunClass.Uncertain, UncertainReason.Dialog), run.Describe());
            Assert.Equal("after\n", run.Result!.Stdout);
            Assert.Equal(FakeWorld.SampleDialog, run.Result.Observed.Dialog);
            controls++;
        }

        using (var h = new RunHarness())
        {
            h.World.WatchInterval = TimeSpan.FromSeconds(10);
            h.World.SkewOnLockRead = TimeSpan.FromSeconds(60);
            var req = h.Request(Read);
            req["limits"] = new JsonObject { ["wallClockSec"] = 5 };
            var run = h.Run(req);
            Assert.True(run.Class == (RunClass.Uncertain, UncertainReason.Timeout), run.Describe());
            Assert.True(run.Result!.TimedOut);
            Assert.False(run.Result.Observed.ModelIsLocked); // the body returned: its facts are kept
            controls++;
        }
        Assert.Equal(3, controls);
    }

    /// <summary>
    /// F3 (Sol r1 P1-3): 2 controls. Both script exceptions override the virtual Message.
    /// <list type="bullet">
    ///   <item>(a) A throwing getter: the result is written, readOnly, and thrown carries the type and the
    ///   fallback text.</item>
    ///   <item>(b) A getter that never returns (it blocks in an ETABS call) with wallClockSec = 1: the result is
    ///   written, uncertain / timeout, and thrown carries the type and <see cref="RunPipeline.MessageNotRead"/>.</item>
    /// </list>
    /// Mutation it catches: Build reads thrown.Message after the watched phase (old RunPipeline.Build).
    /// </summary>
    [Fact]
    public void the_thrown_message_is_read_once_under_the_watcher()
    {
        using (var h = new RunHarness())
        {
            var run = h.Run("""
                class Odd : Exception { public override string Message => throw new InvalidOperationException("getter"); }
                throw new Odd();
                """);
            Assert.True(run.Exit == 0 && run.Class == (RunClass.ReadOnly, null), run.Describe());
            Assert.EndsWith("Odd", run.Result!.Thrown!.Type, StringComparison.Ordinal);
            Assert.Equal("(the exception's Message getter threw System.InvalidOperationException)", run.Result.Thrown.Message);
        }

        using (var h = new RunHarness())
        {
            var req = h.Request("""
                class Stuck : Exception
                {
                    private readonly cSapModel model;
                    public Stuck(cSapModel model) { this.model = model; }
                    public override string Message { get { model.FrameObj.SetSection("HANG", "X"); return "never"; } }
                }
                throw new Stuck(SapModel);
                """, "frameObject");
            req["limits"] = new JsonObject { ["wallClockSec"] = 1 };
            var run = h.Run(req);
            Assert.True(run.Exit == 0 && run.Class == (RunClass.Uncertain, UncertainReason.Timeout), run.Describe());
            Assert.EndsWith("Stuck", run.Result!.Thrown!.Type, StringComparison.Ordinal);
            Assert.Equal(RunPipeline.MessageNotRead, run.Result.Thrown.Message);
        }
    }

    /// <summary>
    /// F4 (Sol r1 P2-4, ruling 1): 2 combined controls, each with a restore that throws a COM exception.
    /// <list type="bullet">
    ///   <item>(a) A table-guard trip and the failed restore: uncertain / hostFailure, with the trip kept.</item>
    ///   <item>(b) A unit-set status of 6 and the failed restore: uncertain / comFailure (fixed diagnostic
    ///   priority), with the set status kept and no restore status.</item>
    /// </list>
    /// Mutations it catches: rank the guard through ReasonPrecedence (comFailure wins); move unitsNotSet ahead of
    /// comFailure.
    /// </summary>
    [Fact]
    public void a_table_guard_trip_reports_host_failure_over_every_other_reason()
    {
        using (var h = new RunHarness())
        {
            h.World.SetThrowsAt = 2;
            var run = h.Run(ClassTableTests.StoryWrite + ClassTableTests.RejectedEdit, "story", "tables", "grid");
            Assert.True(run.Class == (RunClass.Uncertain, UncertainReason.HostFailure), run.Describe());
            Assert.NotNull(run.Result!.Observed.TableGuard);
            Assert.Null(run.Result.Observed.UnitStatuses.Restore);
        }

        using (var h = new RunHarness())
        {
            h.World.SetStatuses.Add(6);
            h.World.SetThrowsAt = 2;
            var run = h.Run(Read);
            Assert.True(run.Class == (RunClass.Uncertain, UncertainReason.ComFailure), run.Describe());
            Assert.Equal(6, run.Result!.Observed.UnitStatuses.Set);
            Assert.Null(run.Result.Observed.UnitStatuses.Restore);
        }
        Assert.Equal(UncertainReason.ComFailure, Classifier.ReasonPrecedence[1]);
    }

    /// <summary>
    /// F5 (Sol r1 P2-5): (a) the dialog probe throws after the attach (step 10, and again at completion; the poll
    /// is 10 s): uncertain / hostFailure, attached, the file name read. (b) control: a failed attach dispatch is
    /// uncertain / comFailure. 1 + 1.
    /// Mutation it catches: EtabsPhase records every exception as comFailure.
    /// </summary>
    [Fact]
    public void only_a_failed_reviewed_com_dispatch_is_a_com_failure()
    {
        using (var h = new RunHarness())
        {
            h.World.DialogProbeThrows = true;
            h.World.WatchInterval = TimeSpan.FromSeconds(10);
            var run = h.Run(Read);
            Assert.True(run.Class == (RunClass.Uncertain, UncertainReason.HostFailure), run.Describe());
            Assert.True(run.Result!.Attached);
            Assert.Equal(FakeWorld.ModelPath, run.Result.Observed.ModelFileBefore);
        }

        using (var h = new RunHarness())
        {
            h.World.AttachThrows = true;
            var run = h.Run(Read);
            Assert.True(run.Class == (RunClass.Uncertain, UncertainReason.ComFailure), run.Describe());
        }
    }
}
