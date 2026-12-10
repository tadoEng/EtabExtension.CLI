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
    public HostGlobals(object sap, ScriptLog log, ScriptChecks check) : this(sap, log, check, null) { }

    public HostGlobals(object sap, ScriptLog log, ScriptChecks check, ScriptInput? input)
        : this(sap, log, check, input, null) { }

    public HostGlobals(object sap, ScriptLog log, ScriptChecks check, ScriptInput? input, string? practiceAnalysisRunId)
    {
        __sap = sap;
        Log = log;
        Check = check;
        Input = input;
        PracticeAnalysisRunId = practiceAnalysisRunId;
    }

    public object __sap;

    public ScriptLog Log;

    public ScriptChecks Check;

    /// <summary>The pinned session input record, if one was registered.</summary>
    public ScriptInput? Input { get; }

    /// <summary>The runner's current analysis run ID for this Practice invocation, if available.</summary>
    public string? PracticeAnalysisRunId { get; }
}
#pragma warning restore CA1051, CA1707, IDE1006
