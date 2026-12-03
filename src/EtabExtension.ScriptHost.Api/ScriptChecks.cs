// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;

namespace EtabExtension.ScriptHost.Api;

/// <summary>The script's CLAIMS. They are reported under <c>claimed</c> and are never evidence.</summary>
public sealed class ScriptChecks
{
    private readonly List<KeyValuePair<string, string>> claims = new();
    private object gate = new(); // the run's lock once bound (CM1-C2)
    private Func<bool> open = () => true;

    /// <summary>Host-only hook (CM1-C2): claims take the run's lock and are ignored once the run is closed.</summary>
    internal void BindRun(object runLock, Func<bool> isOpen)
    {
        gate = runLock ?? throw new ArgumentNullException(nameof(runLock));
        open = isOpen ?? throw new ArgumentNullException(nameof(isOpen));
    }

    /// <summary>A copy of the claims so far (the host snapshots it from another thread, CM1-C1 ruling 2).</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Claims
    {
        get
        {
            lock (gate)
            {
                return claims.ToArray();
            }
        }
    }

    public void Claim(string what, object? value)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty; // the script's ToString runs outside the lock
        lock (gate)
        {
            if (open())
            {
                claims.Add(new(what ?? string.Empty, text)); // after closure the finished claim is not committed
            }
        }
    }

    /// <summary>Throws <see cref="ScriptCheckFailed"/> when the condition is false.</summary>
#pragma warning disable CA1822 // an instance member: the script reaches it as Check.Require
    public void Require(bool condition, string what)
    {
        if (!condition)
        {
            throw new ScriptCheckFailed(what);
        }
    }
#pragma warning restore CA1822
}
