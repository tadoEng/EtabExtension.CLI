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

    /// <summary>A copy of the claims so far (the host snapshots it from another thread, CM1-C1 ruling 2).</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Claims
    {
        get
        {
            lock (claims)
            {
                return claims.ToArray();
            }
        }
    }

    public void Claim(string what, object? value)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty; // the script's ToString runs outside the lock
        lock (claims)
        {
            claims.Add(new(what ?? string.Empty, text));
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
