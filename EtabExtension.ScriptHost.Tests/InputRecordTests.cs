// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using System.Text.Json.Nodes;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

[Collection(FakeEtabsGroup.Name)]
public sealed class InputRecordTests
{
    private const string Geometry = """
        {"sources":[],"units":{"length":"ft","force":"kip"},"stories":[{"name":"L1"}],
         "columns":[{"id":"C1","story":"L1","x":1.5,"y":2,"section":"P1","angle":0}],
         "slabs":[{"story":"L1","polygon":[[1,2],[3,4],[5,6]]}],"extra":{"job":"demo"}}
        """;

    // Mutations: omit Input from the run globals or omit InputsSha256 from either receipt.
    [Fact]
    public void typed_and_raw_inputs_reach_the_script_and_both_receipts_use_the_loaded_bytes()
    {
        using var h = new RunHarness();
        using var checkHost = new Harness();
        const string code = """
            var input = Input ?? throw new InvalidOperationException("missing inputs");
            var column = input.Columns[0];
            var point = input.Slabs[0].Polygon[1];
            var story = input.Stories[0].GetProperty("name").GetString();
            var job = input.Raw.GetProperty("extra").EnumerateObject().First().Value.GetString();
            var writable = false;
            try
            {
                ((IList<EtabExtension.ScriptHost.Api.InputColumn>)input.Columns)[0] = column;
                writable = true;
            }
            catch (Exception) { }
            if (writable) throw new InvalidOperationException("writable columns");
            if (input.Units.Length != "ft" || story != "L1" || column.Id != "C1" || column.X != 1.5
                || point.X != 3 || point.Y != 4 || job != "demo")
                throw new InvalidOperationException("wrong input");
            Log.Info("input read");
            """;
        var pin = WriteInputs(checkHost.Dir);
        var checkRequest = checkHost.Request(code);
        checkRequest["inputs"] = pin.DeepClone();
        var check = checkHost.Run(checkRequest);
        Assert.True(check.Result?.Passed == true, check.Describe());
        Assert.Equal(pin["sha256"]!.GetValue<string>(), check.Result!.InputsSha256);

        var runRequest = h.Request(code);
        runRequest["inputs"] = pin;
        var run = h.Run(runRequest);
        Assert.True(run.Result?.Class == RunClass.ReadOnly, run.Stderr + run.ResultText);
        Assert.Contains("input read", run.Result!.Stdout);
        Assert.Equal(check.Result.InputsSha256, run.Result.InputsSha256);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("ab4320cbfe1e4a10a6db234714d5f8ad")]
    public void practice_analysis_id_is_supplied_as_a_read_only_global(string? runId)
    {
        using var host = new RunHarness();
        var request = host.Request("""Log.Info(PracticeAnalysisRunId ?? "unavailable");""");
        request["limits"] = new JsonObject { ["maxAnalysisRuns"] = 0 };
        request["practiceAnalysisRunId"] = runId;
        var run = host.Run(request);
        Assert.Equal(RunClass.ReadOnly, run.Result?.Class);
        Assert.Contains(runId ?? "unavailable", run.Result!.Stdout, StringComparison.Ordinal);
    }

    // Mutations: make Input or its properties writable, or declare a writable list type.
    [Theory]
    [InlineData("Input = null;")]
    [InlineData("PracticeAnalysisRunId = null;")]
    [InlineData("Input!.Columns[0].X = 3;")]
    [InlineData("Input!.Columns[0] = Input.Columns[0];")]
    [InlineData("Input!.Slabs[0].Polygon[0] = (3, 4);")]
    [InlineData("Input!.Raw = default;")]
    public void scripts_cannot_assign_input_or_its_contents(string code)
    {
        using var h = new Harness();
        var check = h.Check(code);
        Assert.False(check.Result!.Passed, check.Describe());
        Assert.Contains(check.Result.Diagnostics, diagnostic => diagnostic.Id == "CS0200");
    }

    // Mutation: remove the System.IO namespace from the file-access deny rules.
    [Fact]
    public void input_source_paths_do_not_grant_scripts_file_access()
    {
        using var h = new Harness();
        var check = h.Check("var text = System.IO.File.ReadAllText(Input!.Sources[0].Path);");
        Assert.False(check.Result!.Passed, check.Describe());
        Assert.Contains(DenyFamily.FileSystem, check.DeniedFamilies);
    }

    // Mutation: accept loaded input bytes without checking them against the pinned SHA-256.
    [Fact]
    public void changed_input_bytes_are_rejected_before_attach()
    {
        using var h = new RunHarness();
        using var inputs = new Harness();
        var pin = WriteInputs(inputs.Dir);
        File.AppendAllText(pin["path"]!.GetValue<string>(), " ");
        var request = h.Request("Log.Info(\"must not run\");");
        request["inputs"] = pin;
        var run = h.Run(request);
        Assert.Equal(Cli.ExitBadRequest, run.Exit);
        Assert.Equal(["rejected"], run.Phases);
        Assert.Empty(run.Calls);
        Assert.Contains("inputs SHA-256 mismatch", run.Stderr);
    }

    private static JsonObject WriteInputs(string directory)
    {
        var path = Path.Combine(directory, "inputs.json");
        File.WriteAllText(path, Geometry, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return new JsonObject { ["path"] = path, ["sha256"] = Json.Sha256Hex(File.ReadAllBytes(path)) };
    }
}
