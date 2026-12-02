// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;

namespace EtabExtension.ScriptHost.Probe;

/// <summary>The real process probe: start time and image path of one pid. Read only.</summary>
public sealed class Win32ProcessProbe : IProcessProbe
{
    public ProcessFacts? Read(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited)
            {
                return null;
            }
            var path = p.MainModule?.FileName;
            return path is null ? null : new ProcessFacts(p.StartTime.ToUniversalTime().Ticks, path);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null; // not alive, or not readable: either way the target is not the one named
        }
    }
}
