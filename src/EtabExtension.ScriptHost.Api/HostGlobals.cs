// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

namespace EtabExtension.ScriptHost.Api;

/// <summary>
/// The globals object of a script. The host prelude casts <see cref="__sap"/> to
/// <c>ETABSv1.cSapModel SapModel</c>; the script never sees the attach objects.
/// </summary>
#pragma warning disable CA1051, CA1707, IDE1006 // public fields with the frozen names are the script's surface
public sealed class HostGlobals
{
    public HostGlobals(object sap, ScriptLog log, ScriptChecks check)
    {
        __sap = sap;
        Log = log;
        Check = check;
    }

    public object __sap;

    public ScriptLog Log;

    public ScriptChecks Check;
}
#pragma warning restore CA1051, CA1707, IDE1006
