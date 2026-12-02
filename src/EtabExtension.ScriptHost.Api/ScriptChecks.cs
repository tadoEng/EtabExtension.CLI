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

    public IReadOnlyList<KeyValuePair<string, string>> Claims => claims;

    public void Claim(string what, object? value) =>
        claims.Add(new(what ?? string.Empty, Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty));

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
