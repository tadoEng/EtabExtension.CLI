// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Nodes;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

/// <summary>The §5 contract: closed schemas, camelCase, round trip; a bad request is exit 2 with no result file.</summary>
public sealed class ContractTests
{
    /// <summary>
    /// T18: the 2 frozen schemas (request, result) round-trip byte for byte; 5 bad requests each exit 2, write no
    /// result file and end stdout with a `rejected` line carrying the runId.
    /// Mutation it catches: a loose parser (UnmappedMemberHandling.Skip / unknown fields ignored).
    /// </summary>
    [Fact]
    public void the_contract_is_closed_and_round_trips()
    {
        // ---- the 2 schemas round-trip ----
        var request = new ScriptRequest
        {
            Schema = ScriptRequest.SchemaId,
            RunId = "r-1",
            Target = new RequestTarget { Pid = 4242, StartTimeUtcTicks = 638_000_000_000_000_000, ExePath = @"C:\Program Files\Computers and Structures\ETABS 23\ETABS.exe" },
            EtabsApiDll = @"C:\Program Files\Computers and Structures\ETABS 23\ETABSv1.dll",
            ExpectedModelPath = @"C:\scratch\s1\model.edb",
            Units = new RequestUnits { Force = "kip", Length = "ft", Temperature = "F" },
            WriteFamilies = ["story", "frameObject"],
            Code = "var x = 1;",
            Expect = [new ExpectItem { What = "stories", Value = "3" }],
            Limits = new RequestLimits(),
            ResultPath = @"C:\scratch\s1\result.json",
        };
        var requestJson = JsonSerializer.Serialize(request, Json.Strict);
        Assert.Equal(requestJson, JsonSerializer.Serialize(JsonSerializer.Deserialize<ScriptRequest>(requestJson, Json.Strict), Json.Strict));

        var result = new ScriptResult
        {
            Schema = ScriptResult.SchemaId,
            RunId = "r-1",
            HostBuildId = "0.1.0+gtest",
            ScriptDigest = Json.Sha256Hex("var x = 1;"),
            Class = RunClass.CompileFailed,
            UncertainReason = null,
            Attached = false,
            Diagnostics = [new ResultDiagnostic(1, 1, "error", "CS0103", "x")],
            Denied = [new DeniedItem("System.IO.File", DenyFamily.FileSystem, 1, 1)],
            Stdout = string.Empty,
            StdoutTruncated = false,
            Thrown = null,
            Observed = Observed.NotAttached,
            Claimed = new Claimed([], new ExpectOutcome(0, [])),
            TimedOut = false,
            Timing = new Timing(1, 0, 0, 1),
            Limits = new RequestLimits(),
        };
        var resultJson = JsonSerializer.Serialize(result, Json.Strict);
        var back = JsonSerializer.Deserialize<ScriptResult>(resultJson, Json.Strict);
        Assert.Equal(resultJson, JsonSerializer.Serialize(back, Json.Strict));
        Assert.Contains("\"class\":\"compileFailed\"", resultJson, StringComparison.Ordinal);
        Assert.Contains("\"family\":\"fileSystem\"", resultJson, StringComparison.Ordinal);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ScriptResult>(resultJson.Replace("\"timedOut\":false", "\"timedOut\":false,\"extra\":1", StringComparison.Ordinal), Json.Strict));
        var schemas = 2;

        // ---- 5 bad requests (NEGATIVE FIXTURES) ----
        using var h = new Harness();
        var bad = new (string Name, Action<JsonObject> Perturb)[]
        {
            ("an unknown field", r => r["sandbox"] = true),
            ("units missing", r => r.Remove("units")),
            ("a wrong schema", r => r["schema"] = "scripthost.request.v0"),
            ("a never-writable family", r => r["writeFamilies"] = new JsonArray("analysis")),
            ("a unit that is not an eForce member", r => r["units"]!["force"] = "kips"),
        };
        foreach (var (name, perturb) in bad)
        {
            var r = h.Request("var x = 1;");
            perturb(r);
            var runId = r["runId"]!.GetValue<string>();
            var run = h.Run(r);
            Assert.True(run.Exit == Cli.ExitBadRequest, $"{name}: {run.Describe()}");
            Assert.False(run.ResultFileExists, name);
            Assert.Equal("rejected", run.Phases[^1]);
            Assert.Single(run.StdoutLines);
            Assert.Equal(runId, JsonNode.Parse(run.StdoutLines[^1])!["runId"]!.GetValue<string>());
        }
        Assert.Equal(5, bad.Length);
        Assert.Equal(2, schemas);
    }
}
