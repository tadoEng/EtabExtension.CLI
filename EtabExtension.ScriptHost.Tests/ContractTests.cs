// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Nodes;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

/// <summary>The §5 contract (+ CM1-A1.1): closed schemas, camelCase, round trip; a bad request is exit 2 with no result file.</summary>
public sealed class ContractTests
{
    /// <summary>
    /// T18 (+ CM1-A1.1): the THREE schemas (request, check, run result) round-trip byte for byte; an unknown field
    /// injected into EVERY object of each document (top level and every nested record, counted) is refused; each
    /// of the 9 required check fields, when removed, is refused; a real `check` run writes a document that parses
    /// strictly; 5 bad requests each exit 2, write no result file and end stdout with a `rejected` line carrying
    /// the runId. Mutations it catches: a loose parser (UnmappedMemberHandling.Skip); a nested record that skips
    /// unknown fields ([JsonUnmappedMemberHandling(Skip)] on NamedMember); a check field made optional.
    /// </summary>
    [Fact]
    public void the_contract_is_closed_and_round_trips()
    {
        // ---- the 3 schemas round-trip, and every object level refuses an unknown field ----
        var requestJson = JsonSerializer.Serialize(SampleRequest(), Json.Strict);
        var checkJson = JsonSerializer.Serialize(SampleCheck(), Json.Strict);
        var resultJson = JsonSerializer.Serialize(SampleResult(), Json.Strict);
        Assert.Equal(requestJson, JsonSerializer.Serialize(JsonSerializer.Deserialize<ScriptRequest>(requestJson, Json.Strict), Json.Strict));
        Assert.Equal(checkJson, JsonSerializer.Serialize(JsonSerializer.Deserialize<CheckResult>(checkJson, Json.Strict), Json.Strict));
        Assert.Equal(resultJson, JsonSerializer.Serialize(JsonSerializer.Deserialize<ScriptResult>(resultJson, Json.Strict), Json.Strict));
        Assert.Contains("\"class\":\"compileFailed\"", resultJson, StringComparison.Ordinal);
        Assert.Contains("\"family\":\"fileSystem\"", resultJson, StringComparison.Ordinal);
        Assert.Contains("\"schema\":\"scripthost.check.v1\"", checkJson, StringComparison.Ordinal);
        var schemas = 3;

        var requestObjects = AssertEveryObjectRefusesAnUnknownField<ScriptRequest>(requestJson);
        var checkObjects = AssertEveryObjectRefusesAnUnknownField<CheckResult>(checkJson);
        var resultObjects = AssertEveryObjectRefusesAnUnknownField<ScriptResult>(resultJson);
        Assert.Equal(5, requestObjects); // root, target, units, expect[0], limits
        Assert.Equal(6, checkObjects); // root, diagnostics[0], denied[0], members[0], members[1], timing
        Assert.Equal(22, resultObjects); // root + every nested record of the fully populated sample

        // ---- the 9 required check fields are pinned ----
        string[] required = ["schema", "runId", "hostBuildId", "scriptDigest", "passed", "diagnostics", "denied", "members", "timing"];
        var top = JsonNode.Parse(checkJson)!.AsObject();
        Assert.Equal(required.Order(StringComparer.Ordinal), top.Select(p => p.Key).Order(StringComparer.Ordinal));
        foreach (var field in required)
        {
            var copy = JsonNode.Parse(checkJson)!.AsObject();
            copy.Remove(field);
            var ex = Record.Exception(() => JsonSerializer.Deserialize<CheckResult>(copy.ToJsonString(), Json.Strict));
            Assert.True(ex is JsonException, $"check field {field} is not required");
        }
        Assert.Equal(9, required.Length);

        // ---- a real check run writes a strictly parsing check document ----
        using var h = new Harness();
        var good = h.Check("int n = 0; string[] a = null; SapModel.FrameObj.GetNameList(ref n, ref a);", "frameObject");
        Assert.Equal(Cli.ExitOk, good.Exit);
        Assert.Equal(CheckResult.SchemaId, good.Result!.Schema);
        Assert.Equal(["started", "compiled", "done"], good.Phases);

        // ---- 5 bad requests (NEGATIVE FIXTURES) ----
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
        Assert.Equal(3, schemas);
    }

    /// <summary>Injects <c>zzUnknown</c> into each JSON object of the document in turn; every one must be refused. Returns the objects examined.</summary>
    private static int AssertEveryObjectRefusesAnUnknownField<T>(string json)
    {
        var paths = new List<List<object>>();
        Collect(JsonNode.Parse(json)!, [], paths);
        foreach (var path in paths)
        {
            var doc = JsonNode.Parse(json)!;
            var node = doc;
            foreach (var step in path)
            {
                node = step is int i ? node[i]! : node[(string)step]!;
            }
            node.AsObject()["zzUnknown"] = 1;
            var ex = Record.Exception(() => JsonSerializer.Deserialize<T>(doc.ToJsonString(), Json.Strict));
            Assert.True(ex is JsonException, $"{typeof(T).Name}: an unknown field at $/{string.Join('/', path)} was accepted");
        }
        return paths.Count;
    }

    private static void Collect(JsonNode node, List<object> path, List<List<object>> paths)
    {
        switch (node)
        {
            case JsonObject o:
                paths.Add(path);
                foreach (var (k, v) in o)
                {
                    if (v is not null) Collect(v, [.. path, k], paths);
                }
                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                {
                    if (a[i] is { } v) Collect(v, [.. path, i], paths);
                }
                break;
        }
    }

    private static ScriptRequest SampleRequest() => new()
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

    private static CheckResult SampleCheck() => new()
    {
        Schema = CheckResult.SchemaId,
        RunId = "r-1",
        HostBuildId = "0.1.0+gtest",
        ScriptDigest = Json.Sha256Hex("var x = 1;"),
        Passed = false,
        Diagnostics = [new ResultDiagnostic(1, 1, "error", "CS0103", "x")],
        Denied = [new DeniedItem("System.IO.File", DenyFamily.FileSystem, 1, 1)],
        Members =
        [
            new NamedMember("cFrameObj.GetNameList", ApiFamily.FrameObject, MemberAccess.Read, ReturnClass.CsiStatus, true),
            new NamedMember("cFrameObj.GetGUID", ApiFamily.FrameObject, null, null, false),
        ],
        Timing = new CheckTiming(12, 15),
    };

    private static ScriptResult SampleResult() => new()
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
        Thrown = new ThrownInfo("System.InvalidOperationException", "x", 1),
        Observed = new Observed
        {
            ModelFileBefore = @"C:\scratch\s1\model.edb",
            ModelFileAfter = @"C:\scratch\s1\model.edb",
            UnitsBefore = new UnitsEcho("kip", "ft", "F"),
            UnitsSet = new UnitsEcho("kip", "ft", "F"),
            UnitsRestored = new UnitsEcho("kip", "ft", "F"),
            Dialog = new DialogInfo("t", "x", "#32770", 4242),
            ModelIsLocked = false,
            UnitStatuses = new UnitStatuses(0, 0, 0),
            Calls = new CallCounts(1, 1, 0, 0, 0, 1, 0, 0),
            TableGuard = new TableGuardTrip("Story Definitions", TableGuardReason.UnknownKey, null, 1, 1),
            Trace = new TraceInfo(2, true, false),
            ReturnCodes = [new ReturnCodeLine("cFrameObj.GetNameList", 0, 1, 1)],
            TableEdits = [new TableEdit("Story Definitions", 2, false, false)],
            FamiliesWritten = [new FamilyWriteCounts(ApiFamily.FrameObject, 2, 1, 1)],
        },
        Claimed = new Claimed([new ClaimItem("stories", "3")], new ExpectOutcome(0, [new ClaimItem("stories", "2")])),
        TimedOut = false,
        Timing = new Timing(1, 0, 0, 1),
        Limits = new RequestLimits(),
    };
}
