// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System;

namespace EtabExtension.ScriptHost.Api;

/// <summary>Thrown by <see cref="ScriptChecks.Require"/>; a script's own exception, never an ETABS failure.</summary>
#pragma warning disable CA1710 // the frozen host type name (CM-1 card section 4)
public sealed class ScriptCheckFailed : Exception
#pragma warning restore CA1710
{
    public ScriptCheckFailed()
    {
    }

    public ScriptCheckFailed(string what)
        : base("check failed: " + what)
    {
    }

    public ScriptCheckFailed(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
