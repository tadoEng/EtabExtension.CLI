// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Globalization;
using System.Text;

namespace EtabExtension.ScriptHost.Api;

/// <summary>The script's only output channel: lines the host collects into <c>stdout</c>, capped.</summary>
public sealed class ScriptLog
{
    private readonly StringBuilder text = new();
    private readonly int maxChars;
    private object gate = new(); // the run's lock once bound (CM1-C2): the host snapshots it from another thread
    private Func<bool> open = () => true;
    private bool truncated;
    private string? lastLine;

    public ScriptLog(int maxChars) => this.maxChars = maxChars;

    /// <summary>
    /// Host-only hook (CM1-C2): appends take the run's lock and are ignored once the run is closed, so the log
    /// and the claims share one terminal cutoff and one snapshot. Called before the script starts.
    /// </summary>
    internal void BindRun(object runLock, Func<bool> isOpen)
    {
        gate = runLock ?? throw new ArgumentNullException(nameof(runLock));
        open = isOpen ?? throw new ArgumentNullException(nameof(isOpen));
    }

    /// <summary>True once a line did not fit under the output cap.</summary>
    public bool Truncated
    {
        get
        {
            lock (gate)
            {
                return truncated;
            }
        }
    }

    /// <summary>Everything written so far, never longer than the cap.</summary>
    public string Text
    {
        get
        {
            lock (gate)
            {
                return text.ToString();
            }
        }
    }

    public void Info(string message) => Append(message ?? string.Empty);

    public void Value(string name, object? value) =>
        Append((name ?? string.Empty) + " = " + Convert.ToString(value, CultureInfo.InvariantCulture));

    /// <summary>The text and the truncation flag, read together.</summary>
    public (string Text, bool Truncated) Snapshot()
    {
        lock (gate)
        {
            return (text.ToString(), truncated);
        }
    }

    internal string? LastLine
    {
        get
        {
            lock (gate)
            {
                return lastLine;
            }
        }
    }

    private void Append(string line)
    {
        lock (gate)
        {
            if (!open())
            {
                return;
            }
            var start = line.LastIndexOf('\n') + 1;
            lastLine = line.Substring(start, Math.Min(maxChars, line.Length - start));
            if (truncated)
            {
                return; // capped, or the run is closed: the finished line is not committed
            }

            var room = maxChars - text.Length;
            if (line.Length + 1 > room)
            {
                if (room > 0)
                {
                    text.Append(line, 0, room);
                }

                truncated = true;
                return;
            }
            text.Append(line).Append('\n');
        }
    }
}
