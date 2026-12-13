// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Reflection;
using System.Text.Json;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;
using EtabExtension.ScriptHost.Run;

namespace EtabExtension.ScriptHost;

/// <summary>
/// The verbs (§5). The agent never sees a command line. Exit codes: 0 = a result file was written;
/// 2 = bad request (no result file; the LAST stdout line is <c>rejected</c>); 64 = usage; anything else = no result.
/// <c>run</c> is §6 steps 1-14 (CM-1c): <see cref="RunPipeline"/>.
/// </summary>
public static class Cli
{
    public const string Contract = "scripthost.v2";
    public const int ExitOk = 0;
    public const int ExitBadRequest = 2;
    public const int ExitHostFailure = 3;
    public const int ExitUsage = 64;

    public static string HostBuildId { get; } =
        typeof(Cli).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "ScriptHostBuildId")?.Value
        ?? "unknown";

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr) =>
        Run(args, stdout, stderr, MemberPolicy.Committed);

    /// <summary>Entry point with an injectable member policy (tests).</summary>
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr, MemberPolicy members) =>
        Run(args, stdout, stderr, members, RunDependencies.Real);

    /// <summary>Entry point with an injectable member policy and run dependencies (tests: the probes).</summary>
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr, MemberPolicy members, RunDependencies deps)
    {
        if (args.Length == 1 && args[0] == "version")
        {
            stdout.WriteLine(JsonSerializer.Serialize(VersionInfo(members), Json.Strict));
            stdout.Flush();
            return ExitOk;
        }
        if (args.Length == 3 && args[0] == "check" && args[1] == "--request")
            return CheckVerb(args[2], stdout, stderr, members);
        if (args.Length == 3 && args[0] == "run" && args[1] == "--request")
            return RunVerb(args[2], stdout, stderr, members, deps);
        stderr.WriteLine("usage: ScriptHost version | check --request <file> | run --request <file>");
        return ExitUsage;
    }

    public static object VersionInfo(MemberPolicy members) => new
    {
        hostBuildId = HostBuildId,
        contract = Contract,
        supportsInputRecord = true,
        policy = PolicyCounts.Current(members, TablePolicy.Committed),
        deniedManifestSha256 = Json.Sha256Hex(PolicyResources.Read(DeniedManifest.ResourceName)),
        memberPolicySha256 = members.Sha256,
        tablePolicySha256 = TablePolicy.Committed.Sha256,
    };

    /// <summary>Step 1 for both verbs: parse and validate, or close with <c>rejected</c> (exit 2).</summary>
    private static ValidatedRequest? ReadRequest(string requestPath, RequestVerb verb, PhaseWriter phases, TextWriter stderr)
    {
        string? runId = null;
        try
        {
            var text = File.ReadAllText(requestPath);
            runId = RequestValidator.TryReadRunId(text); // so a strict-parse failure still closes with its runId
            var raw = RequestValidator.Parse(text);
            runId = raw.RunId;
            var (validated, problems) = RequestValidator.Validate(raw, verb);
            var unitProblems = IsAbsoluteDll(raw.EtabsApiDll) ? ScriptChecker.ValidateUnits(raw.Units, raw.EtabsApiDll) : [];
            if (validated is null || unitProblems.Count > 0)
            {
                Reject(phases, stderr, runId, [.. problems, .. unitProblems]);
                return null;
            }
            // A standalone request may narrow admission. Exceptions require the runner's exact child request.
            return validated with
            {
                RunnerAuthorized = raw.AnalysisAdmission is { } admission
                    && (verb == RequestVerb.Run || admission.Phase == "existingModel")
                    && Environment.GetEnvironmentVariable("ETABEXT_SCRIPT_RUN_REQUEST_SHA256") == Json.Sha256Hex(text),
            };
        }
        catch (Exception e) when (e is JsonException or BadRequestException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Reject(phases, stderr, runId, [e.Message]);
            return null;
        }
    }

    private static int RunVerb(string requestPath, TextWriter stdout, TextWriter stderr, MemberPolicy members, RunDependencies deps)
    {
        var phases = new PhaseWriter(stdout);
        if (ReadRequest(requestPath, RequestVerb.Run, phases, stderr) is not { } request)
            return ExitBadRequest;

        phases.Write("started", request.Raw.RunId);
        try
        {
            var result = new RunPipeline(request, members, deps, phases).Execute();
            ResultFile.WriteOnce(request.Raw.ResultPath, JsonSerializer.SerializeToUtf8Bytes(result, Json.Pretty));
            phases.Write("done", request.Raw.RunId);
            return ExitOk;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            stderr.WriteLine("host failure: " + e.Message); // no result file: CM-2 quarantines (uncertain after attaching)
            return ExitHostFailure;
        }
    }

    private static int CheckVerb(string requestPath, TextWriter stdout, TextWriter stderr, MemberPolicy members)
    {
        var phases = new PhaseWriter(stdout);
        if (ReadRequest(requestPath, RequestVerb.Check, phases, stderr) is not { } request)
            return ExitBadRequest;

        phases.Write("started", request.Raw.RunId);
        try
        {
            var total = System.Diagnostics.Stopwatch.StartNew();
            var outcome = ScriptChecker.Check(request, members);
            phases.Write("compiled", request.Raw.RunId);
            var doc = new CheckResult
            {
                Schema = CheckResult.SchemaId,
                RunId = request.Raw.RunId,
                HostBuildId = HostBuildId,
                ScriptDigest = outcome.ScriptDigest,
                InputsSha256 = request.Raw.Inputs?.Sha256,
                Passed = outcome.Passed,
                Diagnostics = outcome.Diagnostics,
                Denied = outcome.Denied,
                Members = outcome.Members,
                Timing = new CheckTiming(outcome.CompileMs, total.ElapsedMilliseconds),
            };
            ResultFile.WriteOnce(request.Raw.ResultPath, JsonSerializer.SerializeToUtf8Bytes(doc, Json.Pretty));
            phases.Write("done", request.Raw.RunId);
            return ExitOk;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            stderr.WriteLine("host failure: " + e.Message);
            return ExitHostFailure;
        }
    }

    private static bool IsAbsoluteDll(string? p) => !string.IsNullOrWhiteSpace(p) && Path.IsPathFullyQualified(p);

    private static int Reject(PhaseWriter phases, TextWriter stderr, string? runId, IReadOnlyList<string> problems)
    {
        foreach (var p in problems) stderr.WriteLine("bad request: " + p);
        phases.Write("rejected", runId); // the LAST line of a bad request, flushed before exit 2
        return ExitBadRequest;
    }
}

/// <summary>Phase lines on stdout: one JSON object per line, flushed (§5; 7 phases, counted).</summary>
public sealed class PhaseWriter(TextWriter stdout)
{
    public static readonly string[] Phases = ["started", "compiled", "attaching", "running", "restored", "done", "rejected"];
    public const int PhasesCount = 7;

    private readonly object gate = new();

    public void Write(string phase, string? runId)
    {
        if (!Phases.Contains(phase)) throw new ArgumentOutOfRangeException(nameof(phase), phase, "unknown phase");
        lock (gate) // the STA thread writes running / restored while the watcher thread writes the rest
        {
            stdout.WriteLine(JsonSerializer.Serialize(new { phase, runId }, Json.Strict));
            stdout.Flush();
        }
    }
}

/// <summary>One result file, written once: temp + rename, never overwritten (I-4).</summary>
public static class ResultFile
{
    public static void WriteOnce(string path, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(path) ?? throw new IOException("resultPath has no folder");
        var tmp = Path.Combine(dir, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllBytes(tmp, bytes);
        try
        {
            File.Move(tmp, path, overwrite: false);
        }
        catch
        {
            File.Delete(tmp);
            throw;
        }
    }
}
