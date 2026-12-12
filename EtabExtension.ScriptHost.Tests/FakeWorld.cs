// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using EtabExtension.ScriptHost.Api;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;
using EtabExtension.ScriptHost.Probe;
using EtabExtension.ScriptHost.Run;
using ETABSv1;

namespace EtabExtension.ScriptHost.Tests;

/// <summary>The run-pipeline tests share the static <see cref="FakeControl"/> hook, so they never run in parallel.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class FakeEtabsGroup
{
    public const string Name = "fake-etabs";
}

/// <summary>
/// One fake ETABS for the run pipeline (no ETABS process, ever): the host's attach reaches it through
/// <see cref="FakeControl"/> and the REAL <c>ComSession</c> reflection; its model is the <see cref="FakeModel"/>
/// proxy. It owns the open file name, the present units, the CSI statuses of the host unit calls, the lock
/// state, an injected hang or dialog, and what the process and dialog probes see. Every call is in <see cref="Trace"/>.
/// </summary>
public sealed class FakeWorld : IDisposable
{
    public const int Pid = 4242;
    public const string ModelPath = @"C:\scratch\cm1c\model.edb";
    public static readonly long StartTicks = new DateTime(2026, 12, 3, 8, 0, 0, DateTimeKind.Utc).Ticks;
    public static readonly string ExePath = Path.Combine(AppContext.BaseDirectory, "ETABS.exe");

    private readonly ManualResetEventSlim release = new(false);
#pragma warning disable CA2213 // left to the GC on purpose: an abandoned STA thread may still wait on it
    private readonly ManualResetEventSlim late = new(false);
#pragma warning restore CA2213
    private readonly Dictionary<string, int> occurrences = [];
    private int setCalls;
    private long skewTicks;

    public FakeWorld()
    {
        Trace = new Trace(new ScriptLog(1)) { World = this };
        FakeControl.Log = n => Trace.AddCall(n, "call:" + n);
        FakeControl.Attach = (_, pid) =>
        {
            MaybeLate("cHelper.GetObjectProcess");
            return AttachThrows || pid != Pid ? throw new COMException("fake: no ETABS answers") : FakeModel.Create<cOAPI>(Trace);
        };
    }

    /// <summary>The call that returns LATE (normally, after <see cref="ReleaseLate"/>): its member and its occurrence (1-based).</summary>
    public (string Member, int Occurrence)? LateCall { get; set; }

    /// <summary>Set when the late call has been entered (it is now blocked).</summary>
    public ManualResetEventSlim LateEntered { get; } = new(false);

    /// <summary>Set when the STA thread of the run ended (the abandoned thread too).</summary>
    public ManualResetEventSlim StaExited { get; } = new(false);

    /// <summary>The SetPresentUnits_2 call (1-based: 1 = set, 2 = restore) that throws a COM exception; null = none.</summary>
    public int? SetThrowsAt { get; set; }
    public COMException SetFailure { get; set; } = new("fake: SetPresentUnits_2 failed");

    /// <summary>The unit SET opens a dialog and returns 0 (a returning call that leaves a dialog).</summary>
    public bool DialogOnSet { get; set; }

    /// <summary>Reading the lock state spends this much extra wall clock (the deadline jumps past its limit).</summary>
    public TimeSpan? SkewOnLockRead { get; set; }

    /// <summary>The dialog probe throws (a host failure that is not a COM dispatch).</summary>
    public bool DialogProbeThrows { get; set; }

    /// <summary>How often the watcher polls; long values leave only the completion check.</summary>
    public TimeSpan WatchInterval { get; set; } = TimeSpan.FromMilliseconds(20);

    public TimeSpan Skew => TimeSpan.FromTicks(Interlocked.Read(ref skewTicks));

    public Trace Trace { get; }

    public string FileName { get; set; } = ModelPath;

    /// <summary>Optional successive raw file names for the host's before/after identity reads.</summary>
    public Queue<string> FileNames { get; } = [];

    public (string Force, string Length, string Temperature) Units { get; set; } = ("kN", "m", "C");

    public int GetStatus { get; set; }

    /// <summary>The status of each SetPresentUnits_2 call in order (set, then restore); missing = 0.</summary>
    public List<int> SetStatuses { get; } = [];

    public bool Locked { get; set; }

    public bool AttachThrows { get; set; }

    /// <summary>What the dialog probe sees for the pid (set by a test, or by the injected DIALOG call).</summary>
    public DialogInfo? Dialog { get; set; }

    /// <summary>What the process probe sees for the pid; null = no such process.</summary>
    public ProcessFacts? Process { get; set; } = new(StartTicks, ExePath);

    public static DialogInfo SampleDialog => new("ETABS", "The model is locked.\nUnlock it?", "#32770", Pid);

    public RunDependencies Dependencies => new(new ProcessProbe(this), new DialogProbe(this), WatchInterval, () => Skew, () => StaExited.Set());

    /// <summary>Blocks the configured late call until <see cref="ReleaseLate"/>; then the call goes on normally.</summary>
    public void MaybeLate(string member)
    {
        int n;
        lock (occurrences)
        {
            n = occurrences[member] = occurrences.GetValueOrDefault(member) + 1;
        }
        if (LateCall is { } c && c.Member == member && c.Occurrence == n)
        {
            LateEntered.Set();
            late.Wait(TimeSpan.FromSeconds(60));
        }
    }

    /// <summary>Lets the late call return, then waits (bounded) until the abandoned STA thread ended.</summary>
    public void ReleaseLateAndWaitForSta()
    {
        late.Set();
        Assert.True(StaExited.Wait(TimeSpan.FromSeconds(30)), "the STA thread did not end after the late call returned");
    }

    public bool ReadLocked()
    {
        if (SkewOnLockRead is { } skew)
        {
            Interlocked.Exchange(ref skewTicks, skew.Ticks);
        }
        return Locked;
    }

    public object ReadUnits(object?[] a)
    {
        a[0] = Enum.Parse<eForce>(Units.Force);
        a[1] = Enum.Parse<eLength>(Units.Length);
        a[2] = Enum.Parse<eTemperature>(Units.Temperature);
        return GetStatus;
    }

    public object WriteUnits(object?[] a)
    {
        var i = Interlocked.Increment(ref setCalls) - 1;
        if (SetThrowsAt == i + 1)
        {
            throw SetFailure;
        }
        if (DialogOnSet && i == 0)
        {
            Dialog = SampleDialog;
        }
        var status = i < SetStatuses.Count ? SetStatuses[i] : 0;
        if (status == 0)
        {
            Units = (a[0]!.ToString()!, a[1]!.ToString()!, a[2]!.ToString()!);
        }
        return status;
    }

    /// <summary>A call that never returns while the test runs (a hang, or a modal dialog ETABS waits on).</summary>
    public object Block(bool dialog)
    {
        if (dialog)
        {
            Dialog = SampleDialog;
        }
        release.Wait(TimeSpan.FromSeconds(60));
        throw new COMException("fake: released at the end of the test");
    }

    public void Dispose()
    {
        release.Set(); // the abandoned STA thread ends; the pipeline records nothing more once abandoned
        late.Set();
        FakeControl.Log = null!;
        FakeControl.Attach = null!;
        release.Dispose();
        // late, LateEntered and StaExited are left to the GC: an abandoned STA thread may still touch them
    }

    private sealed class ProcessProbe(FakeWorld w) : IProcessProbe
    {
        public ProcessFacts? Read(int pid) => pid == Pid ? w.Process : null;
    }

    private sealed class DialogProbe(FakeWorld w) : IDialogProbe
    {
        public DialogInfo? Find(int pid) =>
            w.DialogProbeThrows ? throw new InvalidOperationException("fake: the dialog probe failed")
            : pid == Pid ? w.Dialog : null;
    }
}

/// <summary>Runs the real <c>ScriptHost run</c> entry point in-process against a <see cref="FakeWorld"/>.</summary>
internal sealed class RunHarness : IDisposable
{
    public RunHarness() => World = new FakeWorld();

    public FakeWorld World { get; }

    private Harness Files { get; } = new();

    public void Dispose()
    {
        World.Dispose();
        Files.Dispose();
    }

    /// <summary>A valid run request as a mutable JSON object.</summary>
    public JsonObject Request(string code, params string[] writeFamilies)
    {
        var r = Files.Request(code, writeFamilies);
        r["target"] = new JsonObject { ["pid"] = FakeWorld.Pid, ["startTimeUtcTicks"] = FakeWorld.StartTicks, ["exePath"] = FakeWorld.ExePath };
        r["expectedModelPath"] = FakeWorld.ModelPath;
        return r;
    }

    public PipelineRun Run(string code, params string[] writeFamilies) => Run(Request(code, writeFamilies));

    public PipelineRun Run(JsonObject request)
    {
        var path = Path.Combine(Files.Dir, Guid.NewGuid().ToString("N") + ".request.json");
        File.WriteAllText(path, request.ToJsonString());
        var stdout = new TracingWriter(World.Trace);
        var stderr = new StringWriter();
        var exit = Cli.Run(["run", "--request", path], stdout, stderr, MemberPolicy.Committed, World.Dependencies);
        var resultPath = request["resultPath"]?.GetValue<string>();
        var text = resultPath is not null && File.Exists(resultPath) ? File.ReadAllText(resultPath) : null;
        var result = text is null ? null : JsonSerializer.Deserialize<ScriptResult>(text, Json.Strict);
        var (items, calls) = World.Trace.Snapshot();
        return new PipelineRun(exit, [.. stdout.Lines], stderr.ToString(), result, text, items, calls, request["runId"]?.GetValue<string>());
    }

    /// <summary>stdout that also records each phase line in the shared trace (T19: order against the COM calls).</summary>
    private sealed class TracingWriter(Trace trace) : StringWriter
    {
        private readonly List<string> lines = [];

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (lines)
                {
                    return [.. lines];
                }
            }
        }

        public override void WriteLine(string? value)
        {
            lock (lines)
            {
                lines.Add(value ?? string.Empty);
            }
            trace.Add("phase:" + JsonNode.Parse(value ?? "{}")?["phase"]?.GetValue<string>());
        }
    }
}

internal sealed record PipelineRun(int Exit, string[] StdoutLines, string Stderr, ScriptResult? Result, string? ResultText, string[] Items, string[] Calls, string? RunId)
{
    public IReadOnlyList<string> Phases => [.. StdoutLines.Select(l => JsonNode.Parse(l)!["phase"]!.GetValue<string>())];

    /// <summary>The ETABS calls the SCRIPT made (host COM members excluded).</summary>
    public IReadOnlyList<string> ScriptCalls => [.. Calls.Where(c => !HostMembers.Contains(c))];

    public static readonly string[] HostMembers = ["Helper..ctor", "cHelper.GetObjectProcess", "cOAPI.get_SapModel", "cSapModel.GetModelFilename", "cSapModel.GetPresentUnits_2", "cSapModel.SetPresentUnits_2", "cSapModel.GetModelIsLocked"];

    public (RunClass, UncertainReason?) Class => (Result!.Class, Result.UncertainReason);

    public string Describe() =>
        $"exit {Exit}; class {Result?.Class}/{Result?.UncertainReason}; attached {Result?.Attached}; phases [{string.Join(",", Phases)}]; calls [{string.Join(",", Calls)}]; stdout [{Result?.Stdout.Replace('\n', '|')}]; thrown {Result?.Thrown}; diagnostics [{string.Join(" | ", Result?.Diagnostics.Select(d => $"{d.Id}@{d.Line}: {d.Message}") ?? [])}]; denied [{string.Join(",", Result?.Denied.Select(d => d.Symbol) ?? [])}]; stderr {Stderr}";
}
