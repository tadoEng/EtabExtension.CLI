// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

namespace EtabExtension.ScriptHost.Probe;

/// <summary>What the host reads about the target process before any COM call (§6 step 7).</summary>
public sealed record ProcessFacts(long StartTimeUtcTicks, string ExePath);

/// <summary>Step 7: the process probe. It reads; it never opens, starts, signals or closes a process.</summary>
public interface IProcessProbe
{
    /// <summary>The facts of a LIVE process with this pid, or null when none is alive or it cannot be read.</summary>
    ProcessFacts? Read(int pid);
}
