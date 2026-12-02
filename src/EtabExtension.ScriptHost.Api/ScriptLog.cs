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
    private readonly object gate = new(); // the host snapshots it from another thread (CM1-C1 ruling 2)
    private readonly int maxChars;
    private bool truncated;

    public ScriptLog(int maxChars) => this.maxChars = maxChars;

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

    private void Append(string line)
    {
        lock (gate)
        {
            if (truncated)
            {
                return;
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
