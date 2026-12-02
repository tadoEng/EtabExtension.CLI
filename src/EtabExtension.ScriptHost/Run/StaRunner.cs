// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using EtabExtension.ScriptHost.Contract;
using EtabExtension.ScriptHost.Probe;

namespace EtabExtension.ScriptHost.Run;

/// <summary>How the STA phase ended.</summary>
public enum StaStop
{
    /// <summary>The body returned within the wall clock, and no dialog of the target was open when it did.</summary>
    Completed,

    /// <summary>The wall clock ran out (while running, or by the time the body returned).</summary>
    Timeout,

    /// <summary>The watcher saw a dialog of the target pid (while running, or when the body returned).</summary>
    Dialog,

    /// <summary>The watcher itself failed (the dialog probe threw): a host failure, never a COM failure.</summary>
    WatcherFailed,
}

/// <summary>
/// The watcher's verdict. <paramref name="Abandoned"/> is true when the body had NOT returned: the run was closed
/// atomically before this outcome was returned, and the thread was left behind.
/// </summary>
public sealed record StaOutcome(StaStop Stop, DialogInfo? Dialog, Exception? Fault, long ElapsedMs, bool Abandoned);

/// <summary>
/// The wall clock of steps 8-13 (CM1-C1 ruling 3). It starts before the first COM dispatch. <c>skew</c> is a
/// test hook that adds to the measured time; it is null in the real host.
/// </summary>
public sealed class Deadline
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Func<TimeSpan>? skew;

    public Deadline(TimeSpan limit, Func<TimeSpan>? skew = null)
    {
        Limit = limit;
        this.skew = skew;
    }

    public TimeSpan Limit { get; }

    public TimeSpan Elapsed => clock.Elapsed + (skew is null ? TimeSpan.Zero : skew());

    public bool Passed => Elapsed >= Limit;

    public TimeSpan Left => Passed ? TimeSpan.Zero : Limit - Elapsed;
}

/// <summary>
/// Steps 8-13 run on ONE background STA thread: the attach, the host unit calls, the script and the restore. The
/// calling thread is the watcher.
/// <list type="bullet">
///   <item>Every <c>interval</c>, and once more when the body returns, it asks the dialog probe about the target
///   pid and checks the deadline (Sol r1 P1-2 on #50: completion is validated too).</item>
///   <item>When the body has not returned and a dialog, the deadline or a probe failure stops the wait, it calls
///   <c>abandon</c> BEFORE returning. That call closes the run atomically. The thread is abandoned, never
///   interrupted: it may still be inside a COM call. The process exits after the result.</item>
/// </list>
/// </summary>
public static class StaRunner
{
    public static readonly TimeSpan DefaultWatchInterval = TimeSpan.FromMilliseconds(250);

    public static StaOutcome Run(Action body, int pid, IDialogProbe dialogs, Deadline deadline, TimeSpan interval, Action abandon, Action? exited = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(deadline);
        ArgumentNullException.ThrowIfNull(abandon);
        Exception? fault = null;
        var thread = new Thread(() =>
        {
            try
            {
                body();
            }
#pragma warning disable CA1031 // the body's fault is the result's fact: it is reported, never swallowed
            catch (Exception e)
#pragma warning restore CA1031
            {
                fault = e;
            }
            finally
            {
                if (exited is not null)
                {
                    exited(); // a test hook (the COM-dispatch scan forbids the reflective-call spelling here)
                }
            }
        })
        {
            IsBackground = true, // an abandoned thread never keeps the process alive
            Name = "scripthost-sta",
        };
        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.STA); // ScriptHost runs beside ETABS: Windows only
        }
        var clock = Stopwatch.StartNew();
        thread.Start();
        while (true)
        {
            var left = deadline.Left;
            var joined = thread.Join(left < interval ? left : interval);
            DialogInfo? dialog = null;
            Exception? watcherFault = null;
            try
            {
                dialog = dialogs.Find(pid);
            }
#pragma warning disable CA1031 // a failing probe is a host failure of the run, reported in the result
            catch (Exception e)
#pragma warning restore CA1031
            {
                watcherFault = e;
            }
            StaStop? stop = watcherFault is not null ? StaStop.WatcherFailed
                : dialog is not null ? StaStop.Dialog
                : deadline.Passed ? StaStop.Timeout
                : joined ? StaStop.Completed
                : null;
            if (stop is null)
            {
                continue;
            }
            if (!joined)
            {
                abandon(); // atomic: no dispatch, phase line or fact after this
            }
            return new StaOutcome(stop.Value, dialog, joined ? fault : watcherFault, clock.ElapsedMilliseconds, Abandoned: !joined);
        }
    }
}
