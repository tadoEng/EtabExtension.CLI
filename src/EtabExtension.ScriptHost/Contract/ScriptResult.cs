// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using EtabExtension.ScriptHost.Compile;

namespace EtabExtension.ScriptHost.Contract;

/// <summary>The run's honest class (§6.5).</summary>
public enum RunClass
{
    CompileFailed,
    ReadOnly,
    Mutated,
    Uncertain,
}

/// <summary>Why a run is <see cref="RunClass.Uncertain"/> (§5; 11 values).</summary>
public enum UncertainReason
{
    Timeout,
    Dialog,
    DialogBeforeRun,
    TargetChanged,
    ModelFileChanged,
    UnitsNotSet,
    UnitsNotRestored,
    ComFailure,
    IncompleteCall,
    HostFailure,
}

/// <summary><c>scripthost.result.v2</c> (additive per-family write outcomes). Written once, temp + rename.</summary>
public sealed record ScriptResult
{
    public const string SchemaId = "scripthost.result.v2";

    public required string Schema { get; init; }
    public required string RunId { get; init; }
    public required string HostBuildId { get; init; }
    public required string ScriptDigest { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InputsSha256 { get; init; }
    [JsonPropertyName("class")]
    public required RunClass Class { get; init; }
    public required UncertainReason? UncertainReason { get; init; }
    public required bool Attached { get; init; }
    public required IReadOnlyList<ResultDiagnostic> Diagnostics { get; init; }
    public required IReadOnlyList<DeniedItem> Denied { get; init; }
    public required string Stdout { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastLogLine { get; init; }
    public required bool StdoutTruncated { get; init; }
    public required ThrownInfo? Thrown { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ComFailureInfo? ComFailure { get; init; }
    public required Observed Observed { get; init; }
    public required Claimed Claimed { get; init; }
    public required bool TimedOut { get; init; }
    public required Timing Timing { get; init; }
    public required RequestLimits Limits { get; init; }
}

public sealed record ResultDiagnostic(int Line, int Column, string Severity, string Id, string Message);

/// <summary>A pre-attach rejection (CM1-M1: <c>denied[]</c> is pre-attach only).</summary>
public sealed record DeniedItem(string Symbol, DenyFamily Family, int Line, int Column);

public sealed record ThrownInfo(string Type, string Message, int? Line);

/// <summary>Exception from a reviewed COM dispatch, captured before the run is frozen.</summary>
public sealed record ComFailureInfo(string Type, int HResult, string Message)
{
    internal static ComFailureInfo Capture(Exception exception)
    {
        var type = exception.GetType().FullName ?? exception.GetType().Name;
        string message;
        try
        {
            message = exception.Message ?? string.Empty;
        }
        catch (Exception getter) when (getter is not OutOfMemoryException)
        {
            message = $"(the exception's Message getter threw {getter.GetType().FullName})";
        }
        return new(type, exception.HResult, message.Length > 500 ? message[..500] : message);
    }

    internal static ComFailureInfo? FromComException(Exception exception) => exception switch
    {
        COMException direct => Capture(direct),
        TargetInvocationException { InnerException: COMException inner } => Capture(inner),
        _ => null,
    };
}

public sealed record Observed
{
    public required string? ModelFileBefore { get; init; }
    public required string? ModelFileAfter { get; init; }
    public required UnitsEcho? UnitsBefore { get; init; }
    public required UnitsEcho? UnitsSet { get; init; }
    public required UnitsEcho? UnitsRestored { get; init; }
    public required DialogInfo? Dialog { get; init; }
    public required bool? ModelIsLocked { get; init; }
    public required UnitStatuses UnitStatuses { get; init; }
    public required CallCounts Calls { get; init; }
    public required TableGuardTrip? TableGuard { get; init; }

    /// <summary>A pre-dispatch policy refusal with no later script exception or independent run failure.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GuardRefusal? GuardRefusal { get; init; }
    public required TraceInfo Trace { get; init; }
    public required IReadOnlyList<ReturnCodeLine> ReturnCodes { get; init; }
    /// <summary>The first eight nonzero status receipts in call order, with table keys when captured.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<NonZeroStatusReceipt>? NonZeroStatuses { get; init; }
    public required IReadOnlyList<TableEdit> TableEdits { get; init; }
    public required IReadOnlyList<FamilyWriteCounts> FamiliesWritten { get; init; }

    /// <summary>The observed block of a run that never attached: no host fact exists.</summary>
    public static Observed NotAttached { get; } = new()
    {
        ModelFileBefore = null,
        ModelFileAfter = null,
        UnitsBefore = null,
        UnitsSet = null,
        UnitsRestored = null,
        Dialog = null,
        ModelIsLocked = null,
        UnitStatuses = new UnitStatuses(null, null, null),
        Calls = new CallCounts(0, 0, 0, 0, 0, 0, 0, 0),
        TableGuard = null,
        Trace = new TraceInfo(0, true, false),
        ReturnCodes = [],
        TableEdits = [],
        FamiliesWritten = [],
    };
}

public sealed record UnitsEcho(string Force, string Length, string Temperature);

public sealed record DialogInfo(string Title, string Text, string ClassName, int Pid);

public sealed record UnitStatuses(int? Get, int? Set, int? Restore);

public sealed record CallCounts(int Entered, int Completed, int Threw, int Incomplete, int Refused, int Read, int Write, int NonZeroStatus);

public sealed record TableGuardTrip(string Key, TableGuardReason Reason, string? Field, int Line, int Sequence);

public sealed record GuardRefusal(string Member, string Reason, string? Field, string? Row, int Line, int Sequence);

public sealed record TraceInfo(int Receipts, bool Complete, bool Truncated);

public sealed record ReturnCodeLine(string Member, int Code, int Count, int FirstLine);

public sealed record NonZeroStatusReceipt(string Member, string? Key, int Code);

public sealed record TableEdit(string Key, int FieldCount, bool Applied, bool ReadBackObserved);

/// <summary>Entered writes only: zero-status/normal completions succeed; nonzero statuses fail; thrown/pending calls are uncertain.</summary>
public sealed record FamilyWriteCounts(ApiFamily Family, int Successful, int Failed, int Uncertain);

public sealed record Claimed(IReadOnlyList<ClaimItem> Claims, ExpectOutcome Expect);

public sealed record ClaimItem(string What, string Value);

public sealed record ExpectOutcome(int Matched, IReadOnlyList<ClaimItem> Mismatched);

public sealed record Timing(long CompileMs, long AttachMs, long RunMs, long TotalMs);
