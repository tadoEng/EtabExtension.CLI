// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;

namespace EtabExtension.ScriptHost.Contract;

/// <summary>
/// <c>scripthost.check.v1</c>: the document the <c>check</c> verb writes to <c>resultPath</c> (steps 1-5 of §6).
/// The frozen §5 result has no class for "passed the checks without running", so <c>check</c> does not
/// pretend to have run: <c>passed</c> is true exactly when <c>run</c> would go on to step 6, and a refusal
/// carries the same <c>diagnostics</c> and <c>denied</c> lists a <c>run</c> result would (class compileFailed).
/// </summary>
public sealed record CheckResult
{
    public const string SchemaId = "scripthost.check.v1";

    public required string Schema { get; init; }
    public required string RunId { get; init; }
    public required string HostBuildId { get; init; }
    public required string ScriptDigest { get; init; }
    public required bool Passed { get; init; }
    public required IReadOnlyList<ResultDiagnostic> Diagnostics { get; init; }
    public required IReadOnlyList<DeniedItem> Denied { get; init; }

    /// <summary>Every distinct ETABSv1 member the script names, with its reviewed policy row (null when unreviewed).</summary>
    public required IReadOnlyList<NamedMember> Members { get; init; }
    public required CheckTiming Timing { get; init; }
}

public sealed record NamedMember(string Member, ApiFamily? Family, MemberAccess? Access, ReturnClass? Returns, bool Callable);

public sealed record CheckTiming(long CompileMs, long TotalMs);
