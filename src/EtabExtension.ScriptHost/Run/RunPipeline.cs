// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using EtabExtension.ScriptHost.Api;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;
using EtabExtension.ScriptHost.Etabs;
using EtabExtension.ScriptHost.Probe;

namespace EtabExtension.ScriptHost.Run;

/// <summary>What the run verb is wired to. Tests replace the probes; the COM session is always <see cref="ComSession"/>.</summary>
public sealed record RunDependencies(IProcessProbe Processes, IDialogProbe Dialogs, TimeSpan WatchInterval)
{
    public static RunDependencies Real { get; } = new(new Win32ProcessProbe(), new Win32DialogProbe(), StaRunner.DefaultWatchInterval);
}

/// <summary>
/// <c>ScriptHost run</c>, steps 2-14 of §6 for a request that passed step 1. Every outcome after step 1 is a
/// result file (exit 0); after the <c>attaching</c> line no outcome is <c>compileFailed</c> (CM1-M1).
/// </summary>
public sealed class RunPipeline(ValidatedRequest request, MemberPolicy members, RunDependencies deps, PhaseWriter phases)
{
    private readonly ScriptRequest raw = request.Raw;
    private readonly object gate = new();
    private readonly HashSet<UncertainReason> reasons = [];
    private readonly ScriptLog log = new(request.Limits.OutputChars);
    private readonly ScriptChecks checks = new();
    private Receipts? receipts;
    private bool abandoned;
    private string? modelFileBefore;
    private string? modelFileAfter;
    private UnitsEcho? unitsBefore;
    private UnitsEcho? unitsSet;
    private UnitsEcho? unitsRestored;
    private int? getStatus;
    private int? setStatus;
    private int? restoreStatus;
    private bool? modelIsLocked;
    private DialogInfo? dialog;
    private Exception? thrown;
    private long attachMs;
    private long runMs;

    public ScriptResult Execute()
    {
        var total = Stopwatch.StartNew();
        var outcome = ScriptChecker.Check(request, members, out var compiled);
        phases.Write("compiled", raw.RunId);
        if (!outcome.Passed || compiled is null)
        {
            return Rejected(outcome, outcome.Diagnostics, total);
        }

        // step 6: instrument; an unsupported shape is refused here, before attach (never run unobserved)
        var instrumented = CallRewriter.Instrument(compiled, members);
        if (instrumented.Refused)
        {
            return Rejected(outcome, [.. outcome.Diagnostics, .. instrumented.Refusals], total);
        }

        // step 7: the process probe; 0 COM calls when the target is not the one named
        var target = raw.Target!;
        if (!TargetMatches(target))
        {
            lock (gate)
            {
                reasons.Add(UncertainReason.TargetChanged);
            }
            return Build(outcome, attached: false, StaStop.Completed, total);
        }

        // step 8: the attaching line is flushed BEFORE the first COM call
        phases.Write("attaching", raw.RunId);
        StaOutcome sta;
        try
        {
            sta = StaRunner.Run(() => EtabsPhase(instrumented.Script!, instrumented.Sites, target.Pid), target.Pid, deps.Dialogs, TimeSpan.FromSeconds(request.Limits.WallClockSec), deps.WatchInterval);
        }
#pragma warning disable CA1031 // after attaching every failure is a result (uncertain / hostFailure), never a missing file
        catch (Exception)
#pragma warning restore CA1031
        {
            sta = new StaOutcome(StaStop.Completed, null, new InvalidOperationException("the watcher failed"), 0);
        }
        lock (gate)
        {
            abandoned = sta.Stop != StaStop.Completed; // a late STA step can no longer change the facts
            if (sta.Stop == StaStop.Timeout)
            {
                reasons.Add(UncertainReason.Timeout);
            }
            if (sta.Stop == StaStop.Dialog)
            {
                dialog = sta.Dialog;
                reasons.Add(receipts is null ? UncertainReason.DialogBeforeRun : UncertainReason.Dialog);
            }
            if (sta.Fault is not null)
            {
                reasons.Add(UncertainReason.HostFailure);
            }
        }
        return Build(outcome, attached: true, sta.Stop, total);
    }

    /// <summary>
    /// Steps 8-13 on the STA thread. Every fact is recorded under the gate; nothing is recorded once abandoned.
    /// The script's own exceptions never leave <c>RunAsync</c> (they are the result's <c>thrown</c>), so an
    /// exception out of this method comes from a HOST COM call: <c>comFailure</c>.
    /// </summary>
    private void EtabsPhase(Microsoft.CodeAnalysis.Scripting.Script<object> script, IReadOnlyList<CallSite> sites, int pid)
    {
        try
        {
            EtabsSteps(script, sites, pid);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Record(() => reasons.Add(UncertainReason.ComFailure));
        }
    }

    private void EtabsSteps(Microsoft.CodeAnalysis.Scripting.Script<object> script, IReadOnlyList<CallSite> sites, int pid)
    {
        var sw = Stopwatch.StartNew();
        var session = ComSession.Attach(raw.EtabsApiDll, pid);
        var before = session.GetModelFilename();
        attachMs = sw.ElapsedMilliseconds;
        Record(() => modelFileBefore = before);

        // step 9: the expected scratch file, or nothing runs
        if (!SamePath(before, raw.ExpectedModelPath!))
        {
            Record(() => reasons.Add(UncertainReason.ModelFileChanged));
            return;
        }

        // step 10: a dialog already open
        if (deps.Dialogs.Find(pid) is { } open)
        {
            Record(() =>
            {
                dialog = open;
                reasons.Add(UncertainReason.DialogBeforeRun);
            });
            return;
        }

        // step 11: read, set, echo; both statuses checked
        var requested = new UnitsEcho(raw.Units.Force, raw.Units.Length, raw.Units.Temperature);
        var (gs, current) = session.GetPresentUnits();
        Record(() =>
        {
            getStatus = gs;
            unitsBefore = current;
        });
        if (gs != 0)
        {
            Record(() => reasons.Add(UncertainReason.UnitsNotSet));
            return;
        }
        var ss = session.SetPresentUnits(requested);
        Record(() =>
        {
            setStatus = ss;
            unitsSet = ss == 0 ? requested : null;
            if (ss != 0)
            {
                reasons.Add(UncertainReason.UnitsNotSet);
            }
        });

        if (ss == 0)
        {
            // step 12: the script, with the host receipts installed on ITS flow
            var book = new Receipts(sites, TablePolicy.Committed, request.WriteFamilies, request.Limits.MaxReceipts);
            if (!Record(() => receipts = book))
            {
                return;
            }
            phases.Write("running", raw.RunId);
            var run = Stopwatch.StartNew();
            using (book.Install())
            {
                var state = script.RunAsync(new HostGlobals(session.SapModel, log, checks), catchException: _ => true).GetAwaiter().GetResult();
                Record(() => thrown = state.Exception);
            }
            runMs = run.ElapsedMilliseconds;
        }

        // step 13: restore (also after a failed set: the host never leaves units it may have changed), re-read
        if (abandoned)
        {
            return;
        }
        var rs = session.SetPresentUnits(current);
        Record(() =>
        {
            restoreStatus = rs;
            unitsRestored = rs == 0 ? current : null;
            if (rs != 0)
            {
                reasons.Add(UncertainReason.UnitsNotRestored);
            }
        });
        if (rs == 0 && ss == 0)
        {
            phases.Write("restored", raw.RunId);
        }
        var after = session.GetModelFilename();
        var locked = session.GetModelIsLocked();
        Record(() =>
        {
            modelFileAfter = after;
            modelIsLocked = locked;
            if (!SamePath(after, raw.ExpectedModelPath!))
            {
                reasons.Add(UncertainReason.ModelFileChanged);
            }
        });
    }

    /// <summary>Applies a fact unless the watcher already gave up on this thread.</summary>
    private bool Record(Action apply)
    {
        lock (gate)
        {
            if (abandoned)
            {
                return false;
            }
            apply();
            return true;
        }
    }

    private bool TargetMatches(RequestTarget target)
    {
        var facts = deps.Processes.Read(target.Pid);
        return facts is not null
            && facts.StartTimeUtcTicks == target.StartTimeUtcTicks
            && SamePath(facts.ExePath, target.ExePath)
            && File.Exists(raw.EtabsApiDll);
    }

    private static bool SamePath(string a, string b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
        && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private ScriptResult Rejected(CheckOutcome outcome, IReadOnlyList<ResultDiagnostic> diagnostics, Stopwatch total) => new()
    {
        Schema = ScriptResult.SchemaId,
        RunId = raw.RunId,
        HostBuildId = Cli.HostBuildId,
        ScriptDigest = outcome.ScriptDigest,
        Class = Classifier.Classify(new RunFacts { RejectedBeforeAttach = true }).Class,
        UncertainReason = null,
        Attached = false,
        Diagnostics = diagnostics,
        Denied = outcome.Denied,
        Stdout = string.Empty,
        StdoutTruncated = false,
        Thrown = null,
        Observed = Observed.NotAttached,
        Claimed = new Claimed([], Expect([])),
        TimedOut = false,
        Timing = new Timing(outcome.CompileMs, 0, 0, total.ElapsedMilliseconds),
        Limits = request.Limits,
    };

    private ScriptResult Build(CheckOutcome outcome, bool attached, StaStop stop, Stopwatch total)
    {
        lock (gate)
        {
            abandoned = true; // the result is a snapshot: nothing later changes it
            var calls = receipts?.Calls;
            var facts = new RunFacts { Attached = attached, Reasons = reasons, Calls = calls, TableGuard = receipts?.TableGuard };
            var (cls, reason) = Classifier.Classify(facts);
            var claims = checks.Claims.Select(c => new ClaimItem(c.Key, c.Value)).ToList();
            return new ScriptResult
            {
                Schema = ScriptResult.SchemaId,
                RunId = raw.RunId,
                HostBuildId = Cli.HostBuildId,
                ScriptDigest = outcome.ScriptDigest,
                Class = cls,
                UncertainReason = reason,
                Attached = attached,
                Diagnostics = outcome.Diagnostics,
                Denied = outcome.Denied,
                Stdout = log.Text,
                StdoutTruncated = log.Truncated,
                Thrown = thrown is null ? null : new ThrownInfo(thrown.GetType().FullName ?? thrown.GetType().Name, thrown.Message, null),
                Observed = new Observed
                {
                    ModelFileBefore = modelFileBefore,
                    ModelFileAfter = modelFileAfter,
                    UnitsBefore = unitsBefore,
                    UnitsSet = unitsSet,
                    UnitsRestored = unitsRestored,
                    Dialog = dialog,
                    ModelIsLocked = modelIsLocked,
                    UnitStatuses = new UnitStatuses(getStatus, setStatus, restoreStatus),
                    Calls = calls ?? new CallCounts(0, 0, 0, 0, 0, 0, 0, 0),
                    TableGuard = receipts?.TableGuard,
                    Trace = receipts?.Trace ?? new TraceInfo(0, true, false),
                    ReturnCodes = receipts?.ReturnCodes ?? [],
                    TableEdits = receipts?.TableEdits ?? [],
                },
                Claimed = new Claimed(claims, Expect(claims)),
                TimedOut = stop == StaStop.Timeout,
                Timing = new Timing(outcome.CompileMs, attachMs, runMs, total.ElapsedMilliseconds),
                Limits = request.Limits,
            };
        }
    }

    /// <summary>The request's <c>expect</c> against the script's claims: matched count and the unmatched expectations.</summary>
    private ExpectOutcome Expect(IReadOnlyList<ClaimItem> claims)
    {
        var expect = raw.Expect ?? [];
        var mismatched = expect.Where(e => !claims.Any(c => c.What == e.What && c.Value == e.Value)).Select(e => new ClaimItem(e.What, e.Value)).ToList();
        return new ExpectOutcome(expect.Count - mismatched.Count, mismatched);
    }
}
