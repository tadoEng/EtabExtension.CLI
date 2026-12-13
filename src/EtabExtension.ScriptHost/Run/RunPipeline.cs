// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Runtime.ExceptionServices;
using EtabExtension.ScriptHost.Api;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;
using EtabExtension.ScriptHost.Etabs;
using EtabExtension.ScriptHost.Probe;

namespace EtabExtension.ScriptHost.Run;

/// <summary>
/// What the run verb is wired to. Tests replace the probes; the COM session is always <see cref="ComSession"/>.
/// <c>ClockSkew</c> and <c>StaExited</c> are test hooks (a deadline that jumps; the abandoned STA's end) and are
/// null in the real host.
/// </summary>
public sealed record RunDependencies(IProcessProbe Processes, IDialogProbe Dialogs, TimeSpan WatchInterval, Func<TimeSpan>? ClockSkew = null, Action? StaExited = null)
{
    public static RunDependencies Real { get; } = new(new Win32ProcessProbe(), new Win32DialogProbe(), StaRunner.DefaultWatchInterval);
}

/// <summary>
/// <c>ScriptHost run</c>, steps 2-14 of §6 for a request that passed step 1. Every outcome after step 1 is a
/// result file (exit 0); after the <c>attaching</c> line no outcome is <c>compileFailed</c> (CM1-M1).
/// <para>
/// One <see cref="RunGate"/> is the run's terminal state (CM1-C1 ruling 2). The watcher closes it when it abandons
/// the STA, and the pipeline closes it when the STA returned. The result is built only from the
/// <see cref="Frozen"/> snapshot taken at that moment. No host or script dispatch, phase line or fact is accepted
/// after it.
/// </para>
/// </summary>
public sealed class RunPipeline(ValidatedRequest request, MemberPolicy members, RunDependencies deps, PhaseWriter phases)
{
    /// <summary>The message reported while the exception's <c>Message</c> getter has not returned (the run closed first).</summary>
    public const string MessageNotRead = "(not read: the run closed before the exception's Message getter returned)";

    private readonly ScriptRequest raw = request.Raw;
    private readonly RunGate gate = new();
    private readonly HashSet<UncertainReason> reasons = [];
    private readonly ScriptLog log = new(request.Limits.OutputChars);
    private readonly ScriptChecks checks = new();
    private Receipts? receipts;
    private bool scriptStarted;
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
    private ThrownInfo? thrown;
    private ComFailureInfo? comFailure;
    private long attachMs;
    private long runMs;
    private Frozen? frozen;

    public ScriptResult Execute()
    {
        var total = Stopwatch.StartNew();
        log.BindRun(gate.Sync, () => !gate.Terminal); // one lock and one cutoff for log, claims and receipts (CM1-C2)
        checks.BindRun(gate.Sync, () => !gate.Terminal);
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
            gate.Commit(() => reasons.Add(UncertainReason.TargetChanged));
            Close(abandoned: false);
            return Build(outcome, attached: false, watcher: new HashSet<UncertainReason>(), timedOut: false, total);
        }

        // step 8: the attaching line is flushed BEFORE the first COM call; the deadline starts before it too
        phases.Write("attaching", raw.RunId);
        var deadline = new Deadline(TimeSpan.FromSeconds(request.Limits.WallClockSec), deps.ClockSkew);
        HashSet<UncertainReason> watcher = [];
        var timedOut = false;
        try
        {
            var sta = StaRunner.Run(
                () => EtabsPhase(instrumented.Script!, instrumented.Sites, outcome.ScriptDigest, target.Pid, deadline),
                target.Pid,
                deps.Dialogs,
                deadline,
                deps.WatchInterval,
                abandon: () => Close(abandoned: true),
                deps.StaExited);
            Close(abandoned: false); // a no-op when the watcher already closed the run
            switch (sta.Stop)
            {
                case StaStop.Timeout:
                    watcher.Add(UncertainReason.Timeout);
                    timedOut = true;
                    break;
                case StaStop.Dialog:
                    // receipts allocation is not proof the script began: the explicit start flag is (CM1-C1 ruling 3)
                    watcher.Add(frozen!.ScriptStarted ? UncertainReason.Dialog : UncertainReason.DialogBeforeRun);
                    frozen = frozen with { Dialog = frozen.Dialog ?? sta.Dialog };
                    break;
                case StaStop.WatcherFailed:
                    watcher.Add(UncertainReason.HostFailure);
                    break;
            }
            if (sta.Fault is not null && sta.Stop != StaStop.WatcherFailed)
            {
                watcher.Add(UncertainReason.HostFailure);
            }
        }
#pragma warning disable CA1031 // after attaching every failure is a result (uncertain / hostFailure), never a missing file
        catch (Exception)
#pragma warning restore CA1031
        {
            Close(abandoned: true);
            watcher.Add(UncertainReason.HostFailure);
        }
        return Build(outcome, attached: true, watcher, timedOut, total);
    }

    /// <summary>
    /// Steps 8-13 on the STA thread. Only a failed reviewed COM dispatch is <c>comFailure</c>. Any other host
    /// exception is <c>hostFailure</c> (Sol r1 P2-5 on #50; a dialog-probe failure, a loader failure). A closed
    /// run ends the steps silently. The script's own exceptions never leave <c>RunAsync</c>: they are
    /// <c>thrown</c>.
    /// </summary>
    private void EtabsPhase(Microsoft.CodeAnalysis.Scripting.Script<object> script, IReadOnlyList<CallSite> sites, string digest, int pid, Deadline deadline)
    {
        try
        {
            EtabsSteps(script, sites, digest, pid, deadline);
        }
        catch (RunClosedException)
        {
            // the watcher closed the run: nothing more is dispatched or recorded
        }
        catch (HostComDispatchException e)
        {
            TryCommit(() => reasons.Add(UncertainReason.ComFailure));
            var detail = ComFailureInfo.Capture(e.InnerException ?? e);
            TryCommit(() => comFailure = detail);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            TryCommit(() => reasons.Add(UncertainReason.HostFailure));
        }
    }

    private void EtabsSteps(Microsoft.CodeAnalysis.Scripting.Script<object> script, IReadOnlyList<CallSite> sites, string digest, int pid, Deadline deadline)
    {
        var sw = Stopwatch.StartNew();
        var session = ComSession.Attach(raw.EtabsApiDll, pid, gate);
        var before = session.GetModelFilename();
        gate.Commit(() =>
        {
            modelFileBefore = before;
            attachMs = sw.ElapsedMilliseconds;
        });

        // step 9: the expected scratch file, or nothing runs
        if (!SameModelFile(before, raw.ExpectedModelPath!))
        {
            gate.Commit(() => reasons.Add(UncertainReason.ModelFileChanged));
            return;
        }

        // step 10: a dialog already open
        if (deps.Dialogs.Find(pid) is { } open)
        {
            gate.Commit(() =>
            {
                dialog = open;
                reasons.Add(UncertainReason.DialogBeforeRun);
            });
            return;
        }

        var ownsStaging = request.WriteFamilies.Contains(ApiFamily.Tables);
        var mayWrite = ownsStaging || sites.Any(site => site.Access == MemberAccess.Write && !ApiFamilies.IsViewRefresh(site.Member));
        var liveLocked = mayWrite && session.GetModelIsLocked();
        var admission = GetAnalysisAdmission(liveLocked, digest);
        // Verify model identity and admission before taking ownership of table staging.
        if ((admission is AnalysisAdmission.Open or AnalysisAdmission.ExistingModel) && ownsStaging
            && session.CancelTableEditing() != 0)
        {
            gate.Commit(() => reasons.Add(UncertainReason.ComFailure));
            return;
        }

        // step 11: read, set, echo; both statuses checked
        var requested = new UnitsEcho(raw.Units.Force, raw.Units.Length, raw.Units.Temperature);
        var (gs, current) = session.GetPresentUnits();
        gate.Commit(() =>
        {
            getStatus = gs;
            unitsBefore = current;
            if (gs != 0)
            {
                reasons.Add(UncertainReason.UnitsNotSet);
            }
        });
        if (gs != 0)
        {
            return; // a failed GET gives no trusted value to restore (ruling 7)
        }
        var ss = session.SetPresentUnits(requested);
        gate.Commit(() =>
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
            // checked again immediately before the script (Sol r1 P1-2 on #50): a dialog is dialogBeforeRun, and a
            // spent deadline starts nothing. Neither restores: with a modal dialog or no time left, no COM call.
            if (deps.Dialogs.Find(pid) is { } early)
            {
                gate.Commit(() =>
                {
                    dialog = early;
                    reasons.Add(UncertainReason.DialogBeforeRun);
                });
                return;
            }
            if (deadline.Passed)
            {
                return; // the watcher's completion check reports the timeout
            }

            // step 12: the script, with the host receipts installed on ITS flow
            var book = new Receipts(sites, TablePolicy.Committed, request.WriteFamilies, request.Limits.MaxReceipts, gate, session.SapModel, request.Limits.MaxAnalysisRuns, admission);
            gate.Commit(() =>
            {
                receipts = book;
                scriptStarted = true;
                phases.Write("running", raw.RunId);
            });
            var run = Stopwatch.StartNew();
            using (book.Install())
            {
                // Scripts cannot start threads or await. Scope the process-wide notification to this script's STA.
                var scriptThread = Environment.CurrentManagedThreadId;
                var scriptAssemblyName = script.GetCompilation().AssemblyName;
                void ObserveException(object? sender, FirstChanceExceptionEventArgs args)
                {
                    if (Environment.CurrentManagedThreadId == scriptThread) book.ObserveScriptException(args.Exception, scriptAssemblyName);
                }

                AppDomain.CurrentDomain.FirstChanceException += ObserveException;
                try
                {
                    var state = script.RunAsync(new HostGlobals(session.SapModel, log, checks, request.Input), catchException: _ => true)
                        .GetAwaiter().GetResult();
                    if (state.Exception is { } e)
                    {
                        CaptureThrown(e); // inside the watched phase, observation still installed (Sol r1 P1-3 on #50)
                    }
                }
                finally
                {
                    AppDomain.CurrentDomain.FirstChanceException -= ObserveException;
                }
            }
            gate.Commit(() => runMs = run.ElapsedMilliseconds);
        }

        // step 13: restore (also after a failed set: the host never leaves units it may have changed), re-read
        var rs = session.SetPresentUnits(current);
        gate.Commit(() =>
        {
            restoreStatus = rs;
            unitsRestored = rs == 0 ? current : null;
            if (rs != 0)
            {
                reasons.Add(UncertainReason.UnitsNotRestored);
            }
            if (rs == 0 && ss == 0)
            {
                phases.Write("restored", raw.RunId);
            }
        });
        var after = session.GetModelFilename();
        var locked = session.GetModelIsLocked();
        gate.Commit(() =>
        {
            modelFileAfter = after;
            modelIsLocked = locked;
            if (!SameModelFile(after, raw.ExpectedModelPath!))
            {
                reasons.Add(UncertainReason.ModelFileChanged);
            }
        });
    }

    private AnalysisAdmission GetAnalysisAdmission(bool liveLocked, string digest)
    {
        if (raw.AnalysisAdmission is not { } scope)
            return liveLocked ? AnalysisAdmission.Protected : AnalysisAdmission.Open;
        if (!request.RunnerAuthorized || scope.Digest != digest || scope.InputsSha256 != raw.Inputs?.Sha256)
            return AnalysisAdmission.Protected;
        if (request.IsExistingModel(digest))
            return AnalysisAdmission.ExistingModel;
        if (scope.Phase == "beforeAnalysis" && !liveLocked)
            return AnalysisAdmission.Open;
        if (!liveLocked || request.Input is null)
            return AnalysisAdmission.Protected;
        var admission = scope.Phase switch
        {
            "scale" => AnalysisAdmission.Scale,
            "finalSolve" => AnalysisAdmission.FinalSolve,
            _ => AnalysisAdmission.Protected,
        };
        if (admission == AnalysisAdmission.Protected) return admission;

        // Claim before any script dispatch, including when the child dies before writing a result.
        try
        {
            using var claim = File.Open(raw.ResultPath + ".analysis-claim", FileMode.CreateNew, FileAccess.Write, FileShare.None);
            return admission;
        }
        catch (IOException)
        {
            return AnalysisAdmission.Protected;
        }
    }

    /// <summary>
    /// The script's exception, read ONCE on the STA under the watcher. GetType is not virtual. The type is
    /// committed first. The virtual <c>Message</c> getter is the script's code: a throwing getter gives a fallback
    /// text, and a getter that never returns leaves <see cref="MessageNotRead"/> when the watcher closes the run.
    /// Result construction calls nothing on the exception.
    /// </summary>
    private void CaptureThrown(Exception e)
    {
        var type = e.GetType().FullName ?? e.GetType().Name;
        gate.Commit(() => thrown = new ThrownInfo(type, MessageNotRead, null));
        string message;
        try
        {
            message = e.Message ?? string.Empty;
        }
        catch (Exception getter) when (getter is not OutOfMemoryException)
        {
            message = $"(the exception's Message getter threw {getter.GetType().FullName ?? getter.GetType().Name})";
        }
        gate.Commit(() => thrown = new ThrownInfo(type, message, null));
    }

    private void TryCommit(Action apply)
    {
        try
        {
            gate.Commit(apply);
        }
        catch (RunClosedException)
        {
            // closed: the fact arrived late and is not accepted
        }
    }

    /// <summary>
    /// Closes the run once and freezes every fact under the gate's lock. An abandoned run reports no restore,
    /// file name or lock state read after it, even when step 13 had begun (CM1-C1 ruling 2).
    /// </summary>
    private void Close(bool abandoned) => gate.Close(() => frozen = new Frozen(
        Reasons: new HashSet<UncertainReason>(reasons),
        ScriptStarted: scriptStarted,
        ModelFileBefore: modelFileBefore,
        ModelFileAfter: abandoned ? null : modelFileAfter,
        UnitsBefore: unitsBefore,
        UnitsSet: unitsSet,
        UnitsRestored: abandoned ? null : unitsRestored,
        Statuses: new UnitStatuses(getStatus, setStatus, restoreStatus),
        ModelIsLocked: abandoned ? null : modelIsLocked,
        Dialog: dialog,
        Thrown: thrown,
        ComFailure: comFailure,
        Receipts: receipts?.Snapshot(),
        Log: log.Snapshot(),
        LastLogLine: log.LastLine,
        Claims: [.. checks.Claims.Select(c => new ClaimItem(c.Key, c.Value))],
        AttachMs: attachMs,
        RunMs: runMs));

    /// <summary>Every fact of a closed run, immutable.</summary>
    private sealed record Frozen(
        IReadOnlySet<UncertainReason> Reasons,
        bool ScriptStarted,
        string? ModelFileBefore,
        string? ModelFileAfter,
        UnitsEcho? UnitsBefore,
        UnitsEcho? UnitsSet,
        UnitsEcho? UnitsRestored,
        UnitStatuses Statuses,
        bool? ModelIsLocked,
        DialogInfo? Dialog,
        ThrownInfo? Thrown,
        ComFailureInfo? ComFailure,
        ReceiptSnapshot? Receipts,
        (string Text, bool Truncated) Log,
        string? LastLogLine,
        IReadOnlyList<ClaimItem> Claims,
        long AttachMs,
        long RunMs);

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

    private static bool SameModelFile(string reported, string expected)
    {
        if (string.IsNullOrWhiteSpace(reported) || string.IsNullOrWhiteSpace(expected)) return false;
        var currentFull = Path.GetFullPath(reported);
        var expectedFull = Path.GetFullPath(expected);
        // Same rule as CLI Features/SaveModel/SaveModelService.IsLockSiblingOf (also used by SaveAndExit).
        // ScriptHost has no project reference to the CLI. ETABS can report this sibling after a save.
        return SamePath(currentFull, expectedFull)
            || (string.Equals(Path.GetExtension(currentFull), ".$et", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.ChangeExtension(currentFull, null), Path.ChangeExtension(expectedFull, null), StringComparison.OrdinalIgnoreCase));
    }

    private ScriptResult Rejected(CheckOutcome outcome, IReadOnlyList<ResultDiagnostic> diagnostics, Stopwatch total) => new()
    {
        Schema = ScriptResult.SchemaId,
        RunId = raw.RunId,
        HostBuildId = Cli.HostBuildId,
        ScriptDigest = outcome.ScriptDigest,
        InputsSha256 = request.Raw.Inputs?.Sha256,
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

    private ScriptResult Build(CheckOutcome outcome, bool attached, IReadOnlySet<UncertainReason> watcher, bool timedOut, Stopwatch total)
    {
        var f = frozen ?? throw new InvalidOperationException("the result is built only from a closed run");
        var calls = f.Receipts?.Calls;
        var reasons = new HashSet<UncertainReason>([.. f.Reasons, .. watcher]);
        // The table-guard classifier takes precedence even over independent failures.
        // The receipt snapshot also withholds attestation after a later script exception, including a caught one.
        var guardRefusal = f.Receipts?.GuardRefusal;
        // Post-analysis refusals remain evidence even when the script catches them and tries again.
        if (guardRefusal?.Reason != "postAnalysisWrite" && (reasons.Count != 0
            || f.Thrown is not null && f.Thrown.Type != typeof(EtabsCallRefusedException).FullName))
            guardRefusal = null;
        if (f.Receipts?.ScopeGuardFailed == true) reasons.Add(UncertainReason.HostFailure);
        var facts = new RunFacts { Attached = attached, Reasons = reasons, Calls = calls, TableGuard = f.Receipts?.TableGuard };
        var (cls, reason) = Classifier.Classify(facts);
        return new ScriptResult
        {
            Schema = ScriptResult.SchemaId,
            RunId = raw.RunId,
            HostBuildId = Cli.HostBuildId,
            ScriptDigest = outcome.ScriptDigest,
            InputsSha256 = request.Raw.Inputs?.Sha256,
            Class = cls,
            UncertainReason = reason,
            Attached = attached,
            Diagnostics = outcome.Diagnostics,
            Denied = outcome.Denied,
            Stdout = f.Log.Text,
            LastLogLine = f.LastLogLine,
            StdoutTruncated = f.Log.Truncated,
            Thrown = f.Thrown,
            ComFailure = f.ComFailure ?? f.Receipts?.ComFailure,
            Observed = new Observed
            {
                ModelFileBefore = f.ModelFileBefore,
                ModelFileAfter = f.ModelFileAfter,
                UnitsBefore = f.UnitsBefore,
                UnitsSet = f.UnitsSet,
                UnitsRestored = f.UnitsRestored,
                Dialog = f.Dialog,
                ModelIsLocked = f.ModelIsLocked,
                UnitStatuses = f.Statuses,
                Calls = calls ?? new CallCounts(0, 0, 0, 0, 0, 0, 0, 0),
                TableGuard = f.Receipts?.TableGuard,
                GuardRefusal = guardRefusal,
                Trace = f.Receipts?.Trace ?? new TraceInfo(0, true, false),
                ReturnCodes = f.Receipts?.ReturnCodes ?? [],
                NonZeroStatuses = f.Receipts?.NonZeroStatuses is { Count: > 0 } statuses ? statuses : null,
                TableEdits = f.Receipts?.TableEdits ?? [],
                FamiliesWritten = f.Receipts?.FamiliesWritten ?? [],
            },
            Claimed = new Claimed(f.Claims, Expect(f.Claims)),
            TimedOut = timedOut,
            Timing = new Timing(outcome.CompileMs, f.AttachMs, f.RunMs, total.ElapsedMilliseconds),
            Limits = request.Limits,
        };
    }

    /// <summary>The request's <c>expect</c> against the script's claims: matched count and the unmatched expectations.</summary>
    private ExpectOutcome Expect(IReadOnlyList<ClaimItem> claims)
    {
        var expect = raw.Expect ?? [];
        var mismatched = expect.Where(e => !claims.Any(c => c.What == e.What && c.Value == e.Value)).Select(e => new ClaimItem(e.What, e.Value)).ToList();
        return new ExpectOutcome(expect.Count - mismatched.Count, mismatched);
    }
}
