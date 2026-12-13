// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Serialization;
using EtabExtension.ScriptHost.Api;
using EtabExtension.ScriptHost.Compile;

namespace EtabExtension.ScriptHost.Contract;

/// <summary><c>scripthost.request.v1</c> (CM-1 card §5, FROZEN). A closed schema: an unknown field is a bad request.</summary>
public sealed record ScriptRequest
{
    public const string SchemaId = "scripthost.request.v1";
    public const int MaxRunIdLength = 64;
    public const int MaxCodeChars = 200_000;
    public const int MaxExpect = 64;

    public required string Schema { get; init; }
    public required string RunId { get; init; }
    public RequestTarget? Target { get; init; }
    public required string EtabsApiDll { get; init; }
    public string? ExpectedModelPath { get; init; }
    public required RequestUnits Units { get; init; }
    public required IReadOnlyList<string> WriteFamilies { get; init; }
    public required string Code { get; init; }
    public IReadOnlyList<ExpectItem>? Expect { get; init; }
    public RequestLimits? Limits { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RequestInputs? Inputs { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RequestAnalysisAdmission? AnalysisAdmission { get; init; }
    public required string ResultPath { get; init; }
}

public sealed record RequestAnalysisAdmission(string Phase, string Digest, string? InputsSha256);

public sealed record RequestInputs
{
    public required string Path { get; init; }
    public required string Sha256 { get; init; }
}

public sealed record RequestTarget
{
    public required int Pid { get; init; }
    public required long StartTimeUtcTicks { get; init; }
    public required string ExePath { get; init; }
}

public sealed record RequestUnits
{
    public required string Force { get; init; }
    public required string Length { get; init; }
    public required string Temperature { get; init; }
}

public sealed record ExpectItem
{
    public required string What { get; init; }
    public required string Value { get; init; }
}

/// <summary>Limits; every field is optional and defaults to the card's value.</summary>
public sealed record RequestLimits
{
    public int WallClockSec { get; init; } = 300;
    public int OutputChars { get; init; } = 64_000;
    public int MaxDiagnostics { get; init; } = 50;
    public int MemoryMb { get; init; } = 2048;
    public int MaxAnalysisRuns { get; init; } = 2;
    public int MaxReceipts { get; init; } = 200_000;
}

/// <summary>Which verb the request is validated for.</summary>
public enum RequestVerb
{
    Check,
    Run,
}

/// <summary>A request that passed step 1 of §6, with its typed values.</summary>
public sealed record ValidatedRequest(ScriptRequest Raw, RequestLimits Limits, IReadOnlySet<ApiFamily> WriteFamilies)
{
    public ScriptInput? Input { get; init; }
    internal bool RunnerAuthorized { get; init; }

    internal bool IsExistingModel(string digest) =>
        RunnerAuthorized && Raw.AnalysisAdmission is { Phase: "existingModel" } scope
        && scope.Digest == digest && scope.InputsSha256 == Raw.Inputs?.Sha256;
}

/// <summary>Parsing and step 1 of §6 (size, units declared, families known). Every failure is a bad request (exit 2).</summary>
public static class RequestValidator
{
    public static ScriptRequest Parse(string json)
    {
        var r = JsonSerializer.Deserialize<ScriptRequest>(json, Json.Strict)
            ?? throw new BadRequestException("the request is null");
        return r;
    }

    /// <summary>
    /// Best effort: the top-level <c>runId</c> string of a request that may not parse strictly (bounded by
    /// <see cref="ScriptRequest.MaxRunIdLength"/>); null when absent or unreadable. Used only to label the
    /// <c>rejected</c> phase line.
    /// </summary>
    public static string? TryReadRunId(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("runId", out var id)
                && id.ValueKind == JsonValueKind.String
                && id.GetString() is { Length: > 0 and <= ScriptRequest.MaxRunIdLength } s
                ? s
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Validates the parsed request; returns the problems (empty = valid).</summary>
    public static (ValidatedRequest? Request, IReadOnlyList<string> Problems) Validate(ScriptRequest r, RequestVerb verb)
    {
        var problems = new List<string>();
        if (r.Schema != ScriptRequest.SchemaId) problems.Add($"schema must be {ScriptRequest.SchemaId}");
        if (string.IsNullOrEmpty(r.RunId) || r.RunId.Length > ScriptRequest.MaxRunIdLength)
            problems.Add($"runId must be 1..{ScriptRequest.MaxRunIdLength} characters");
        if (!IsAbsolute(r.EtabsApiDll)) problems.Add("etabsApiDll must be an absolute path");
        if (!IsAbsolute(r.ResultPath)) problems.Add("resultPath must be an absolute path");
        if (verb == RequestVerb.Run)
        {
            if (r.Target is null) problems.Add("target is required for run");
            if (r.ExpectedModelPath is null) problems.Add("expectedModelPath is required for run");
        }
        if (r.ExpectedModelPath is not null && !IsAbsolute(r.ExpectedModelPath)) problems.Add("expectedModelPath must be an absolute path");
        if (r.Target is not null)
        {
            if (r.Target.Pid <= 0) problems.Add("target.pid must be positive");
            if (r.Target.StartTimeUtcTicks <= 0) problems.Add("target.startTimeUtcTicks must be positive");
            if (!IsAbsolute(r.Target.ExePath)) problems.Add("target.exePath must be an absolute path");
            else if (IsAbsolute(r.EtabsApiDll) && !SameFolder(r.Target.ExePath, r.EtabsApiDll))
                problems.Add("etabsApiDll must be in the folder of target.exePath");
        }
        if (string.IsNullOrWhiteSpace(r.Units.Force) || string.IsNullOrWhiteSpace(r.Units.Length) || string.IsNullOrWhiteSpace(r.Units.Temperature))
            problems.Add("units.force, units.length and units.temperature are required");
        if (r.Expect is { Count: > ScriptRequest.MaxExpect }) problems.Add($"expect holds at most {ScriptRequest.MaxExpect} items");

        var limits = r.Limits ?? new RequestLimits();
        if (limits.WallClockSec is < 1 or > 600) problems.Add("limits.wallClockSec must be 1..600");
        if (limits.OutputChars < 1) problems.Add("limits.outputChars must be positive");
        if (limits.MaxDiagnostics < 1) problems.Add("limits.maxDiagnostics must be positive");
        if (limits.MemoryMb < 1) problems.Add("limits.memoryMb must be positive");
        if (limits.MaxAnalysisRuns is < 0 or > 2) problems.Add("limits.maxAnalysisRuns must be 0..2");
        if (limits.MaxReceipts < 1) problems.Add("limits.maxReceipts must be positive");

        var families = new HashSet<ApiFamily>();
        foreach (var f in r.WriteFamilies)
        {
            if (!TryParseFamily(f, out var family)) problems.Add($"writeFamilies: unknown family '{f}'");
            else if (SymbolPolicy.NeverWritable.Contains(family)) problems.Add($"writeFamilies: '{f}' can never be written");
            else families.Add(family);
        }

        if (problems.Count != 0) return (null, problems);
        return (new ValidatedRequest(r, limits, families) { Input = ReadInputs(r.Inputs) }, problems);
    }

    private static ScriptInput? ReadInputs(RequestInputs? inputs)
    {
        if (inputs is null) return null;
        if (!IsAbsolute(inputs.Path)) throw new BadRequestException("inputs.path must be an absolute path");
        var bytes = File.ReadAllBytes(inputs.Path);
        if (Json.Sha256Hex(bytes) != inputs.Sha256) throw new BadRequestException("inputs SHA-256 mismatch");
        // Parse the same bytes that were hashed. A UTF-8 BOM, when present, is part of the pin.
        var json = bytes.AsMemory();
        if (json.Span.StartsWith("\uFEFF"u8)) json = json[3..];
        try
        {
            using var document = JsonDocument.Parse(json);
            return new ScriptInput(document.RootElement);
        }
        catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException or FormatException or IndexOutOfRangeException)
        {
            throw new BadRequestException("invalid inputs record: " + e.Message);
        }
    }

    /// <summary>Parses a family by its contract (camelCase) name only.</summary>
    public static bool TryParseFamily(string text, out ApiFamily family)
    {
        foreach (var f in Enum.GetValues<ApiFamily>())
        {
            if (JsonNamingPolicy.CamelCase.ConvertName(f.ToString()) == text)
            {
                family = f;
                return true;
            }
        }
        family = default;
        return false;
    }

    private static bool IsAbsolute(string? p) =>
        !string.IsNullOrWhiteSpace(p) && Path.IsPathFullyQualified(p);

    private static bool SameFolder(string exePath, string dllPath) =>
        string.Equals(
            Path.GetFullPath(Path.GetDirectoryName(exePath) ?? string.Empty).TrimEnd('\\', '/'),
            Path.GetFullPath(Path.GetDirectoryName(dllPath) ?? string.Empty).TrimEnd('\\', '/'),
            StringComparison.OrdinalIgnoreCase);
}

public sealed class BadRequestException : Exception
{
    public BadRequestException()
    {
    }

    public BadRequestException(string message)
        : base(message)
    {
    }

    public BadRequestException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
