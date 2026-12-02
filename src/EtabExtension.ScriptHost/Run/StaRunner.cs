// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using EtabExtension.ScriptHost.Contract;
using EtabExtension.ScriptHost.Probe;

namespace EtabExtension.ScriptHost.Run;

/// <summary>How the STA phase ended.</summary>
public enum StaStop
{
    /// <summary>The body returned (or threw: see <see cref="StaOutcome.Fault"/>).</summary>
    Completed,

    /// <summary>The wall clock ran out; the thread is abandoned (a kill is not proof, §6.5).</summary>
    Timeout,

    /// <summary>The watcher saw a dialog of the target pid; the thread is abandoned, nothing is answered.</summary>
    Dialog,
}

public sealed record StaOutcome(StaStop Stop, DialogInfo? Dialog, Exception? Fault, long ElapsedMs);

/// <summary>
/// Step 12: ONE background STA thread runs the whole ETABS phase (attach, host unit calls, the script, the
/// restore). The calling thread is the watcher: every <c>interval</c> it asks the dialog probe about the target
/// pid and checks the wall clock. On a dialog or a timeout it stops waiting and returns; the STA thread is
/// abandoned, never interrupted (it may still be inside a COM call), and the process exits after the result.
/// </summary>
public static class StaRunner
{
    public static readonly TimeSpan DefaultWatchInterval = TimeSpan.FromMilliseconds(250);

    public static StaOutcome Run(Action body, int pid, IDialogProbe dialogs, TimeSpan wallClock, TimeSpan interval)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(dialogs);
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
            var left = wallClock - clock.Elapsed;
            if (thread.Join(left < interval ? (left > TimeSpan.Zero ? left : TimeSpan.Zero) : interval))
            {
                return new StaOutcome(StaStop.Completed, null, fault, clock.ElapsedMilliseconds);
            }
            if (dialogs.Find(pid) is { } dialog)
            {
                return new StaOutcome(StaStop.Dialog, dialog, null, clock.ElapsedMilliseconds);
            }
            if (clock.Elapsed >= wallClock)
            {
                return new StaOutcome(StaStop.Timeout, null, null, clock.ElapsedMilliseconds);
            }
        }
    }
}
