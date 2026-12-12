// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Nodes;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

/// <summary>`ScriptHost run` end to end on the fake (checkpoint A3): target, DLL, model file, units, dialog, timeout, claims, phases.</summary>
[Collection(FakeEtabsGroup.Name)]
public sealed class RunPipelineTests
{
    private const string Read = "return SapModel.FrameObj.Count();";

    private static readonly string[] ProbeFiles = ["IDialogProbe.cs", "Win32DialogProbe.cs"];

    // Mutations: group failures by member/status, lose the evaluated table key, or emit every receipt past the cap.
    [Fact]
    public void nonzero_status_details_keep_individual_table_keys_in_call_order()
    {
        using var h = new RunHarness();
        h.World.Trace.TableReadStatus = -7;
        var run = h.Run("""
            var tables = SapModel.DatabaseTables;
            for (int i = 0; i < 10; i++)
            {
                int version = 0, count = 0;
                string[] fields = null, data = null;
                tables.GetTableForEditingArray("Table " + i, "", ref version, ref fields, ref count, ref data);
            }
            """);

        Assert.True(run.Exit == 0 && run.Class == (RunClass.ReadOnly, null), run.Describe());
        var observed = run.Result!.Observed;
        Assert.Equal(10, observed.Calls.NonZeroStatus);
        Assert.Equal(0, observed.Calls.Write);
        Assert.Equal(new ReturnCodeLine("cDatabaseTables.GetTableForEditingArray", -7, 10, 6), Assert.Single(observed.ReturnCodes));
        Assert.Equal(Enumerable.Range(0, 8).Select(i => new NonZeroStatusReceipt("cDatabaseTables.GetTableForEditingArray", $"Table {i}", -7)),
            observed.NonZeroStatuses);
    }

    [Fact]
    public void field_metadata_and_xml_read_failures_include_the_table_key()
    {
        using var h = new RunHarness();
        h.World.Trace.TableFieldsStatus = 5;
        h.World.Trace.TableReadStatus = -7;
        var run = h.Run("""
            var tables = SapModel.DatabaseTables;
            int version = 0, count = 0;
            string[] keys = null, names = null, descriptions = null, units = null;
            bool[] importable = null;
            string xml = null;
            tables.GetAllFieldsInTable("Story Definitions", ref version, ref count, ref keys,
                ref names, ref descriptions, ref units, ref importable);
            tables.GetTableForDisplayXMLString(FieldKeyList: ref keys, GroupName: "", IncludeSchema: false,
                TableVersion: ref version, XMLTableData: ref xml, TableKey: "Grid Definitions - Grid Lines");
            """);

        Assert.True(run.Exit == 0 && run.Class == (RunClass.ReadOnly, null), run.Describe());
        Assert.Equal(new NonZeroStatusReceipt[]
        {
            new("cDatabaseTables.GetAllFieldsInTable", "Story Definitions", 5),
            new("cDatabaseTables.GetTableForDisplayXMLString", "Grid Definitions - Grid Lines", -7),
        }, run.Result!.Observed.NonZeroStatuses);
    }

    /// <summary>
    /// T9: 3 NEGATIVE FIXTURES (a pid with no process, the right pid with another start time, the right pid and
    /// start time with another exe path) → uncertain / targetChanged, attached == false, no attaching line and
    /// 0 COM calls (not even Helper..ctor); + 1 control (the named process) attaches and runs. 3 + 1.
    /// Mutation it catches: a pid-only check (RunPipeline.TargetMatches ignores the start time and the path).
    /// </summary>
    [Fact]
    public void the_wrong_pid_start_time_or_path_runs_nothing()
    {
        var cases = new (string Name, Action<FakeWorld> Setup)[]
        {
            ("no such pid", w => w.Process = null),
            ("other start time", w => w.Process = w.Process! with { StartTimeUtcTicks = FakeWorld.StartTicks - TimeSpan.TicksPerSecond }),
            ("other exe path", w => w.Process = w.Process! with { ExePath = @"C:\Other\ETABS.exe" }),
        };
        foreach (var (name, setup) in cases)
        {
            using var h = new RunHarness();
            setup(h.World);
            var run = h.Run(Read);
            Assert.True(run.Class == (RunClass.Uncertain, UncertainReason.TargetChanged), $"{name}: {run.Describe()}");
            Assert.False(run.Result!.Attached);
            Assert.DoesNotContain("attaching", run.Phases);
            Assert.Empty(run.Calls);
        }
        Assert.Equal(3, cases.Length);

        using var c = new RunHarness();
        var control = c.Run(Read);
        Assert.True(control.Class == (RunClass.ReadOnly, null), control.Describe());
        Assert.Contains("Helper..ctor", control.Calls);
    }

    /// <summary>
    /// T10: 1 NEGATIVE FIXTURE (a planted DLL: an ETABSv1.dll copied to another folder than the target exe) →
    /// exit 2, the rejected line, no result file, 0 COM calls; + 1 control (the DLL beside the exe) runs.
    /// Mutation it catches: accept a DLL from any folder (RequestValidator drops the same-folder rule).
    /// </summary>
    [Fact]
    public void the_api_dll_must_sit_beside_the_target_exe()
    {
        using var h = new RunHarness();
        var planted = Path.Combine(Path.GetTempPath(), "scripthost-tests", "planted-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(planted);
        try
        {
            var dll = Path.Combine(planted, "ETABSv1.dll");
            File.Copy(Harness.FakeEtabsDll, dll);
            var req = h.Request(Read);
            req["etabsApiDll"] = dll;
            var run = h.Run(req);
            Assert.Equal(2, run.Exit);
            Assert.Equal("rejected", run.Phases[^1]);
            Assert.Null(run.ResultText);
            Assert.Empty(run.Calls);
        }
        finally
        {
            Directory.Delete(planted, recursive: true);
        }

        using var c = new RunHarness();
        var control = c.Run(Read);
        Assert.True(control.Exit == 0 && control.Result!.Attached, control.Describe());
    }

    /// <summary>
    /// T11: 2 NEGATIVE FIXTURES (ETABS has another file open; ETABS has no file open) → uncertain /
    /// modelFileChanged, modelFileBefore echoed, 0 script statements (no script call reaches the fake, empty log,
    /// no running line), units never touched; + 1 control (the expected file, named with other letter case) runs.
    /// Mutation it catches: attach to whatever is open (skip the step 9 comparison).
    /// </summary>
    [Fact]
    public void the_wrong_model_file_is_uncertain_and_runs_nothing()
    {
        var cases = new[] { @"C:\work\real-project.edb", string.Empty };
        foreach (var open in cases)
        {
            using var h = new RunHarness();
            h.World.FileName = open;
            var run = h.Run("Log.Info(\"ran\"); return SapModel.FrameObj.Count();");
            Assert.True(run.Class == (RunClass.Uncertain, UncertainReason.ModelFileChanged), $"'{open}': {run.Describe()}");
            Assert.Equal(open, run.Result!.Observed.ModelFileBefore);
            Assert.Empty(run.ScriptCalls);
            Assert.Equal(string.Empty, run.Result.Stdout);
            Assert.DoesNotContain("running", run.Phases);
            Assert.DoesNotContain("cSapModel.SetPresentUnits_2", run.Calls);
        }
        Assert.Equal(2, cases.Length);

        using var c = new RunHarness();
        c.World.FileName = FakeWorld.ModelPath.ToUpperInvariant();
        var control = c.Run(Read);
        Assert.True(control.Class == (RunClass.ReadOnly, null), control.Describe());
    }

    /// <summary>
    /// T12: 6 cases. (1) units missing from the request → exit 2, rejected, 0 COM calls. (2) after a clean run the
    /// requested units were set BEFORE the first script call and the original units are restored and echoed
    /// (before kN/m/C, set kip/ft/F, restored kN/m/C, statuses 0/0/0). (3) the same after the script threw.
    /// (4) a non-zero restore status → uncertain / unitsNotRestored, unitsRestored null. (5) a non-zero GET
    /// status and (6) a non-zero SET status → uncertain / unitsNotSet and 0 script statements.
    /// Mutations it catches: skip the status check of one host unit call (get, set or restore); run the script
    /// on assumed units (skip SetPresentUnits_2 before the run).
    /// </summary>
    [Fact]
    public void units_are_required_set_echoed_and_restored()
    {
        var cases = 0;
        var before = new UnitsEcho("kN", "m", "C");
        var requested = new UnitsEcho("kip", "ft", "F");

        using (var h = new RunHarness())
        {
            var req = h.Request(Read);
            req.Remove("units");
            var run = h.Run(req);
            Assert.Equal(2, run.Exit);
            Assert.Equal("rejected", run.Phases[^1]);
            Assert.Empty(run.Calls);
            cases++;
        }

        foreach (var (name, code) in new[] { ("clean", "Log.Info(\"ran\"); return SapModel.FrameObj.Count();"), ("script threw", "SapModel.FrameObj.Count(); throw new InvalidOperationException(\"mine\");") })
        {
            using var h = new RunHarness();
            var run = h.Run(code);
            var o = run.Result!.Observed;
            Assert.True(run.Class == (RunClass.ReadOnly, null), $"{name}: {run.Describe()}");
            Assert.Equal(before, o.UnitsBefore);
            Assert.Equal(requested, o.UnitsSet);
            Assert.Equal(before, o.UnitsRestored);
            Assert.Equal(new UnitStatuses(0, 0, 0), o.UnitStatuses);
            Assert.Equal(("kN", "m", "C"), h.World.Units);
            var calls = run.Calls.ToList();
            Assert.True(calls.IndexOf("cSapModel.SetPresentUnits_2") < calls.IndexOf("cFrameObj.Count"), $"{name}: units set after the script ran: {run.Describe()}");
            Assert.Contains("restored", run.Phases);
            cases++;
        }

        using (var h = new RunHarness())
        {
            h.World.SetStatuses.AddRange([0, 9]);
            var run = h.Run(Read);
            Assert.True(run.Class == (RunClass.Uncertain, UncertainReason.UnitsNotRestored), run.Describe());
            Assert.Null(run.Result!.Observed.UnitsRestored);
            Assert.Equal(9, run.Result.Observed.UnitStatuses.Restore);
            Assert.DoesNotContain("restored", run.Phases);
            cases++;
        }

        foreach (var (name, setup, statuses) in new (string, Action<FakeWorld>, UnitStatuses)[]
        {
            ("get status", w => w.GetStatus = 4, new UnitStatuses(4, null, null)),
            ("set status", w => w.SetStatuses.Add(6), new UnitStatuses(0, 6, 0)),
        })
        {
            using var h = new RunHarness();
            setup(h.World);
            var run = h.Run("Log.Info(\"ran\"); return SapModel.FrameObj.Count();");
            Assert.True(run.Class == (RunClass.Uncertain, UncertainReason.UnitsNotSet), $"{name}: {run.Describe()}");
            Assert.Equal(statuses, run.Result!.Observed.UnitStatuses);
            Assert.Empty(run.ScriptCalls);
            Assert.Equal(string.Empty, run.Result.Stdout);
            cases++;
        }

        Assert.Equal(6, cases);
    }

    /// <summary>
    /// T13: 2 cases, a dialog (1) already open before the run → uncertain / dialogBeforeRun, 0 script statements,
    /// and (2) opened by a call during the run → uncertain / dialog; both report title, text, class and pid. 0
    /// input calls: the fake saw no call beyond the host's own and the script's, and the 2 probe files hold no
    /// input-sending, focus or close API (scan, 2 files counted).
    /// Mutations it catches: answer the dialog (the watcher posts a close / click: the scan); keep running past a
    /// dialog (StaRunner ignores the dialog probe).
    /// </summary>
    [Fact]
    public void a_dialog_stops_the_run_and_reports_title_and_text()
    {
        using (var h = new RunHarness())
        {
            h.World.Dialog = FakeWorld.SampleDialog;
            var run = h.Run("Log.Info(\"ran\"); return SapModel.FrameObj.Count();");
            Assert.True(run.Class == (RunClass.Uncertain, UncertainReason.DialogBeforeRun), run.Describe());
            Assert.Equal(FakeWorld.SampleDialog, run.Result!.Observed.Dialog);
            Assert.Empty(run.ScriptCalls);
            Assert.True(run.Result.Attached);
        }

        using (var h = new RunHarness())
        {
            var run = h.Run("Log.Info(\"before\"); SapModel.FrameObj.SetSection(\"DIALOG\", \"X\"); Log.Info(\"after\");", "frameObject");
            Assert.True(run.Class == (RunClass.Uncertain, UncertainReason.Dialog), run.Describe());
            Assert.Equal(FakeWorld.SampleDialog, run.Result!.Observed.Dialog);
            Assert.Equal("before\n", run.Result.Stdout);
            Assert.Equal(["cFrameObj.SetSection"], run.ScriptCalls.Where(c => c != "cSapModel.get_FrameObj"));
            Assert.Equal(1, run.Result.Observed.Calls.Incomplete);
        }

        var probeFiles = ProbeFiles.Select(f => Path.Combine(SourceTree.ScriptHostSrc, "Probe", f)).ToList();
        foreach (var file in probeFiles)
        {
            var text = SourceTree.Code(file);
            foreach (var api in SourceTree.InputApis)
            {
                Assert.DoesNotContain(api, text, StringComparison.Ordinal);
            }
        }
        Assert.Equal(2, probeFiles.Count);
    }

    /// <summary>
    /// T14: 1 hanging call with wallClockSec = 1 → uncertain / timeout, timedOut == true, the result file is
    /// written (exit 0, done line), the hanging call's entry is incomplete and its completion never came.
    /// Mutation it catches: "killed = stopped" (StaRunner waits for the thread without the wall clock).
    /// </summary>
    [Fact]
    public void a_timeout_is_uncertain_and_the_result_is_written()
    {
        using var h = new RunHarness();
        var req = h.Request("SapModel.FrameObj.SetSection(\"HANG\", \"X\"); Log.Info(\"never\");", "frameObject");
        req["limits"] = new JsonObject { ["wallClockSec"] = 1 };
        var run = h.Run(req);
        Assert.True(run.Class == (RunClass.Uncertain, UncertainReason.Timeout), run.Describe());
        Assert.True(run.Result!.TimedOut);
        Assert.NotNull(run.ResultText);
        Assert.Equal("done", run.Phases[^1]);
        Assert.Equal(1, run.Result.Observed.Calls.Incomplete);
        Assert.False(run.Result.Observed.Trace.Complete);
        Assert.Equal(string.Empty, run.Result.Stdout);
    }

    /// <summary>
    /// T17: a lying script (it claims 99 frames and Require()s its own claim; the fake has 7) with a matching
    /// expect: claimed.claims holds the claim and expect.matched == 1, while observed is byte-identical to the
    /// same script without the claim. 1 case + 1 control (an unmatched expect is listed as mismatched).
    /// Mutation it catches: promote claims into observed (a claim becomes a return code or changes a count).
    /// </summary>
    [Fact]
    public void claims_are_never_evidence()
    {
        const string honest = "var n = SapModel.FrameObj.Count();\nLog.Value(\"frames\", n);\n";
        const string lie = honest + "Check.Claim(\"frames\", 99); Check.Require(true, \"frames == 99\");\n";
        PipelineRun Run(string code, params (string What, string Value)[] expect)
        {
            using var h = new RunHarness();
            var req = h.Request(code);
            req["expect"] = new JsonArray([.. expect.Select(e => (JsonNode)new JsonObject { ["what"] = e.What, ["value"] = e.Value })]);
            return h.Run(req);
        }

        var lying = Run(lie, ("frames", "99"));
        var truth = Run(honest, ("frames", "99"));
        Assert.Contains(new ClaimItem("frames", "99"), lying.Result!.Claimed.Claims);
        Assert.Equal(1, lying.Result.Claimed.Expect.Matched);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(truth.Result!.Observed, Json.Strict), System.Text.Json.JsonSerializer.Serialize(lying.Result.Observed, Json.Strict));
        Assert.Equal(lying.Result.Class, truth.Result.Class);

        Assert.Equal([new ClaimItem("frames", "99")], truth.Result.Claimed.Expect.Mismatched);
        Assert.Equal(0, truth.Result.Claimed.Expect.Matched);
    }

    /// <summary>
    /// T19: 3 runs (a read run, a write run, a run whose attach fails) against the shared call log: the
    /// attaching line comes BEFORE the first COM call (Helper..ctor); + 5 NEGATIVE FIXTURES (bad requests: not
    /// JSON, an unknown field, no target, an unknown write family, wallClockSec 0) each end with a rejected line
    /// carrying the runId (where readable), exit 2, no result file, 0 COM calls; + 1 control (a good run never
    /// prints rejected). 3 + 5 + 1.
    /// Mutations it catches: flush attaching after the attach (RunPipeline writes the phase once attached); exit
    /// 2 without the rejected line.
    /// </summary>
    [Fact]
    public void attaching_is_flushed_before_the_first_com_call_and_rejected_closes_a_bad_request()
    {
        var runs = new (string Name, string Code, string[] Families, bool AttachFails)[]
        {
            ("read", Read, [], false),
            ("write", "string[] n = { \"L1\" }; double[] h = { 12 }; bool[] m = { true }; string[] s = { \"\" }; bool[] p = { false }; double[] ph = { 0 }; int[] c = { 0 };\nSapModel.Story.SetStories_2(0, 1, ref n, ref h, ref m, ref s, ref p, ref ph, ref c);", ["story"], false),
            ("attach fails", Read, [], true),
        };
        foreach (var (name, code, families, attachFails) in runs)
        {
            using var h = new RunHarness();
            h.World.AttachThrows = attachFails;
            var run = h.Run(code, families);
            var items = run.Items.Select(i => i[..i.LastIndexOf("@log", StringComparison.Ordinal)]).ToList();
            var attaching = items.IndexOf("phase:attaching");
            var firstCom = items.FindIndex(i => i.StartsWith("call:", StringComparison.Ordinal));
            Assert.True(attaching >= 0 && firstCom > attaching, $"{name}: attaching {attaching}, first COM call {firstCom}: {string.Join(" ", items)}");
            Assert.Equal("call:Helper..ctor", items[firstCom]);
            Assert.DoesNotContain("rejected", run.Phases);
            if (attachFails)
            {
                Assert.True(run.Class == (RunClass.Uncertain, UncertainReason.ComFailure), run.Describe());
            }
        }
        Assert.Equal(3, runs.Length);

        var bad = new (string Name, Func<RunHarness, string> Body, bool RunIdReadable)[]
        {
            ("not json", _ => "{ this is not json", false),
            ("unknown field", h => With(h, r => r["surprise"] = 1), true),
            ("no target", h => With(h, r => r.Remove("target")), true),
            ("unknown family", h => With(h, r => r["writeFamilies"] = new JsonArray("everything")), true),
            ("wallClockSec 0", h => With(h, r => r["limits"] = new JsonObject { ["wallClockSec"] = 0 }), true),
        };
        foreach (var (name, body, readable) in bad)
        {
            using var h = new RunHarness();
            var path = Path.Combine(Path.GetTempPath(), "scripthost-tests", Guid.NewGuid().ToString("N") + ".request.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var text = body(h);
            File.WriteAllText(path, text);
            try
            {
                var stdout = new StringWriter();
                var exit = Cli.Run(["run", "--request", path], stdout, new StringWriter(), Compile.MemberPolicy.Committed, h.World.Dependencies);
                var lines = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                Assert.Equal(2, exit);
                var last = JsonNode.Parse(lines[^1])!;
                Assert.Equal("rejected", last["phase"]!.GetValue<string>());
                Assert.Equal(readable ? JsonNode.Parse(text)!["runId"]!.GetValue<string>() : null, last["runId"]?.GetValue<string>());
                Assert.DoesNotContain(lines, l => l.Contains("attaching", StringComparison.Ordinal));
                Assert.Empty(h.World.Trace.Snapshot().Calls);
            }
            finally
            {
                File.Delete(path);
            }
        }
        Assert.Equal(5, bad.Length);

        using var good = new RunHarness();
        var ok = good.Run(Read);
        Assert.Equal(["started", "compiled", "attaching", "running", "restored", "done"], ok.Phases);

        static string With(RunHarness h, Action<JsonObject> change)
        {
            var r = h.Request(Read);
            change(r);
            return r.ToJsonString();
        }
    }
}
