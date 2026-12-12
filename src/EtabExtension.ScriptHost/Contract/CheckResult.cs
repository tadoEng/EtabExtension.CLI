// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;
using EtabExtension.ScriptHost.Compile;

namespace EtabExtension.ScriptHost.Contract;

/// <summary>
/// <c>scripthost.check.v1</c> (card amendment CM1-A1.1): <c>check --request &lt;file&gt;</c> writes this CLOSED document
/// to <c>resultPath</c>. Required fields: schema, runId, hostBuildId, scriptDigest, passed, diagnostics, denied,
/// members, timing. <c>passed</c> means steps 1-5 succeeded and step 6 may proceed; it establishes no execution
/// or mutation outcome. <c>members</c> is policy-walk information, never execution evidence. Unknown fields are
/// rejected at every object level (<see cref="Json.Strict"/>). Exit 0 means the document was written, including
/// a failed check; a bad request keeps exit 2 and the final <c>rejected</c> phase. T18 covers this schema.
/// </summary>
public sealed record CheckResult
{
    public const string SchemaId = "scripthost.check.v1";

    public required string Schema { get; init; }
    public required string RunId { get; init; }
    public required string HostBuildId { get; init; }
    public required string ScriptDigest { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InputsSha256 { get; init; }
    public required bool Passed { get; init; }
    public required IReadOnlyList<ResultDiagnostic> Diagnostics { get; init; }
    public required IReadOnlyList<DeniedItem> Denied { get; init; }

    /// <summary>Every distinct ETABSv1 member the script names, with its reviewed policy row (null when unreviewed).</summary>
    public required IReadOnlyList<NamedMember> Members { get; init; }
    public required CheckTiming Timing { get; init; }
}

public sealed record NamedMember(string Member, ApiFamily? Family, MemberAccess? Access, ReturnClass? Returns, bool Callable);

public sealed record CheckTiming(long CompileMs, long TotalMs);
