// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Nodes;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

/// <summary>Runs the real <c>ScriptHost check</c> entry point in-process against the FakeEtabs stub.</summary>
internal sealed class Harness : IDisposable
{
    public static readonly string FakeEtabsDll = Path.Combine(AppContext.BaseDirectory, "ETABSv1.dll");

    public Harness()
    {
        Dir = Path.Combine(Path.GetTempPath(), "scripthost-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Dir);
    }

    public string Dir { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>A valid check request as a mutable JSON object (tests perturb it for the negative fixtures).</summary>
    public JsonObject Request(string code, params string[] writeFamilies) => new()
    {
        ["schema"] = ScriptRequest.SchemaId,
        ["runId"] = "t-" + Guid.NewGuid().ToString("N")[..8],
        ["etabsApiDll"] = FakeEtabsDll,
        ["units"] = new JsonObject { ["force"] = "kip", ["length"] = "ft", ["temperature"] = "F" },
        ["writeFamilies"] = new JsonArray(writeFamilies.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()),
        ["code"] = code,
        ["resultPath"] = Path.Combine(Dir, Guid.NewGuid().ToString("N") + ".json"),
    };

    public CheckRun Check(string code, params string[] writeFamilies) => Run(Request(code, writeFamilies));

    public CheckRun CheckWith(MemberPolicy policy, string code, params string[] writeFamilies) => Run(Request(code, writeFamilies), policy);

    public CheckRun Run(JsonObject request, MemberPolicy? policy = null)
    {
        var path = Path.Combine(Dir, Guid.NewGuid().ToString("N") + ".request.json");
        File.WriteAllText(path, request.ToJsonString());
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = Cli.Run(["check", "--request", path], stdout, stderr, policy ?? MemberPolicy.Committed);
        var resultPath = request["resultPath"]?.GetValue<string>();
        CheckResult? result = null;
        if (resultPath is not null && File.Exists(resultPath))
            result = JsonSerializer.Deserialize<CheckResult>(File.ReadAllText(resultPath), Json.Strict);
        var lines = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new CheckRun(exit, lines, stderr.ToString(), result, resultPath is not null && File.Exists(resultPath));
    }
}

internal sealed record CheckRun(int Exit, string[] StdoutLines, string Stderr, CheckResult? Result, bool ResultFileExists)
{
    public IReadOnlyList<string> Phases => StdoutLines.Select(l => JsonNode.Parse(l)!["phase"]!.GetValue<string>()).ToList();

    public bool Attached => Phases.Contains("attaching");

    public IReadOnlyList<DenyFamily> DeniedFamilies => Result?.Denied.Select(d => d.Family).Distinct().ToList() ?? [];

    public string Describe() =>
        $"exit {Exit}; passed {Result?.Passed}; denied [{string.Join(", ", Result?.Denied.Select(d => $"{d.Family}:{d.Symbol}@{d.Line}:{d.Column}") ?? [])}]; diagnostics [{string.Join(" | ", Result?.Diagnostics.Select(d => $"{d.Id}@{d.Line}: {d.Message}") ?? [])}]; stderr {Stderr}";
}
