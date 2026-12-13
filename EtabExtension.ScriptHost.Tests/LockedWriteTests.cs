// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Nodes;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

[Collection(FakeEtabsGroup.Name)]
public sealed class LockedWriteTests
{
    private const string Solve = "SapModel.Analyze.RunAnalysis();";
    private const string Flag = """SapModel.Analyze.SetRunCaseFlag("EXISTING", true);""";
    private const string Cancel = "SapModel.DatabaseTables.CancelTableEditing();";
    private const string ApplyTables = """
        int f = 0, e = 0, w = 0, i = 0; string log = "";
        SapModel.DatabaseTables.ApplyEditedTables(false, ref f, ref e, ref w, ref i, ref log);
        """;
    private const string Stage = """
        int v = 0; string[] fields = { "Name" }; string[] data = { "A" };
        SapModel.DatabaseTables.SetTableForEditingArray("Grid Definitions - Grid Lines", ref v, ref fields, 1, ref data);
        """;
    private const string Scale = """
        void Scale(string name) {
            string[] l = { "U1" }, f = { "DBE" }, c = { "Global" }; double[] s = { 2 }, a = { 0 };
            SapModel.LoadCases.ResponseSpectrum.SetLoads(name, 1, ref l, ref f, ref s, ref c, ref a);
        }
        Scale("RSA-X"); Scale("RSA-Y");
        """;
    private const string ScaleMember = "cCaseResponseSpectrum.SetLoads";
    private const string SolveMember = "cAnalyze.RunAnalysis";
    private const string FlagMember = "cAnalyze.SetRunCaseFlag";
    private const string CancelMember = "cDatabaseTables.CancelTableEditing";
    private const string Authorization = "ETABEXT_SCRIPT_RUN_REQUEST_SHA256";

    // Mutations: ignore live lock or protected journal phase, cancel staging before identity/admission,
    // or let a direct request grant its own scale exception.
    [Fact]
    public void LockedAdmission_refuses_locked_or_journal_writes_before_table_staging()
    {
        foreach (var (locked, protectedJournal) in new[] { (true, false), (false, true) })
        {
            using var h = new RunHarness();
            h.World.Locked = locked;
            var request = h.Request(Catch(Stage) + Catch(Cancel), "tables", "grid");
            if (protectedJournal) SetPhase(request, "protected");
            var run = h.Run(request);
            Refused(run, "cDatabaseTables.SetTableForEditingArray");
            Assert.DoesNotContain(CancelMember, run.Calls);
            Assert.DoesNotContain("cDatabaseTables.SetTableForEditingArray", run.Calls);
            Assert.Null(run.Result!.Observed.TableGuard);
            Assert.Equal(0, run.Result.Observed.Calls.Write);
        }

        foreach (var locked in new[] { false, true })
        {
            using var h = new RunHarness();
            h.World.Locked = locked;
            var request = h.Request(Flag, "analysis");
            SetPhase(request, "beforeAnalysis");
            var run = AuthorizedRun(h, request);
            if (locked) Refused(run, FlagMember);
            else Assert.Contains(FlagMember, run.Calls);
        }

        using (var h = new RunHarness())
        {
            var request = h.Request(Stage, "tables", "grid");
            request["expectedModelPath"] = Path.Combine(Path.GetTempPath(), "different.edb");
            var run = h.Run(request);
            Assert.Equal(UncertainReason.ModelFileChanged, run.Result!.UncertainReason);
            Assert.DoesNotContain(CancelMember, run.Calls);
        }

        using (var h = new RunHarness())
        {
            h.World.Locked = true;
            var request = h.Request(Scale, "loadCase");
            AddPinnedInputs(request);
            SetPhase(request, "scale");
            Refused(h.Run(request), ScaleMember);
        }
    }

    // Mutations: bypass the rollback scope, or keep refusing repairs in existing-model mode.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExistingModel_repairs_a_locked_model_only_with_runner_admission(bool authorized)
    {
        using var h = new RunHarness();
        h.World.Locked = true;
        var request = h.Request(Flag, "analysis");
        SetPhase(request, "existingModel");

        var run = authorized ? AuthorizedRun(h, request) : h.Run(request);

        if (authorized)
        {
            Assert.Equal(RunClass.Mutated, run.Result!.Class);
            Assert.Single(run.Calls, call => call == FlagMember);
        }
        else
        {
            Refused(run, FlagMember);
            Assert.DoesNotContain(FlagMember, run.Calls);
        }
    }

    // Mutation: remove the mode or false-argument check from the unlock exception.
    [Theory]
    [InlineData("beforeAnalysis", false, false)]
    [InlineData("existingModel", true, false)]
    [InlineData("existingModel", false, true)]
    public void Unlock_is_admitted_only_in_existing_model_mode_with_false(string phase, bool lockIt, bool unlocks)
    {
        using var h = new RunHarness();
        h.World.Locked = true;
        const string unlock = "cSapModel.SetModelIsLocked";
        var request = h.Request(lockIt ? "SapModel.SetModelIsLocked(true);" : "SapModel.SetModelIsLocked(false);", "analysis");
        SetPhase(request, phase);

        var run = AuthorizedRun(h, request);

        if (unlocks)
        {
            Assert.DoesNotContain(run.Result!.Denied, entry => entry.Family == DenyFamily.EtabsModelLock);
            Assert.Single(run.Calls, call => call == unlock);
        }
        else
        {
            Assert.Equal(RunClass.CompileFailed, run.Result!.Class);
            Assert.Contains(run.Result.Denied, entry => entry.Family == DenyFamily.EtabsModelLock);
            Assert.Empty(run.Calls);
        }
    }

    // Mutation: admit a model write after the first solve was admitted, even if refused calls are caught.
    [Fact]
    public void SameScript_refuses_setter_apply_cancel_and_second_solve_before_dispatch()
    {
        foreach (var (code, member) in new[]
        {
            (Flag, FlagMember), (ApplyTables, "cDatabaseTables.ApplyEditedTables"), (Solve, SolveMember),
        })
        {
            using var h = new RunHarness();
            var run = h.Run(Solve + Catch(code) + Catch(Cancel), "analysis", "tables");
            Refused(run, member);
            Assert.Equal(1, run.Calls.Count(call => call == SolveMember));
            Assert.Equal(1, run.Calls.Count(call => call == CancelMember)); // startup only
            Assert.Equal(1, run.Result!.Observed.Calls.Write);
            Assert.Equal(2, run.Result.Observed.Calls.Refused);
            var executed = Assert.Single(run.Result.Observed.ReturnCodes, entry => entry.Member == SolveMember);
            Assert.Equal(0, executed.Code);
            Assert.Equal(1, executed.Count);
            if (member != SolveMember) Assert.DoesNotContain(member, run.Calls);
        }

        using var unlock = new RunHarness();
        var denied = unlock.Run(Solve + "SapModel.SetModelIsLocked(false);", "analysis");
        Assert.Equal(RunClass.CompileFailed, denied.Result!.Class);
        Assert.Empty(denied.Calls);
    }

    // Mutation: validate an invalid target before the same-script solve's write guard.
    [Theory]
    [InlineData("""SapModel.FrameObj.Delete("F1", eItemType.SelectedObjects);""",
        "cFrameObj.Delete", "namedTargetsRequired")]
    [InlineData("""SapModel.PropMaterial.SetMaterial("C1", eMatType.Concrete, GUID: "override");""",
        "cPropMaterial.SetMaterial", "guidReadOnly")]
    public void SameScript_postAnalysisWrite_precedes_target_errors(
        string setter, string member, string targetError)
    {
        using var before = new RunHarness();
        var control = before.Run(Catch(setter), "frameObject", "material");
        Assert.Equal(targetError, control.Result?.Observed.GuardRefusal?.Reason);

        using var after = new RunHarness();
        var run = after.Run(Solve + Catch(setter), "analysis", "frameObject", "material");
        Refused(run, member);
        Assert.DoesNotContain(member, run.Calls);
        Assert.Equal(1, run.Result!.Observed.Calls.Write);
    }

    // Mutations: disregard digest or input pin, permit an extra setter, replay the scope, or spend
    // the scope on each individual case rather than on the approved execution.
    [Fact]
    public void ScaleScope_binds_digest_and_input_and_claims_one_execution_for_multiple_cases()
    {
        using var h = new RunHarness();
        h.World.Locked = true;
        var request = h.Request(Scale, "loadCase");
        AddPinnedInputs(request);
        SetPhase(request, "scale");
        var resultPath = request["resultPath"]!.GetValue<string>();
        var applied = AuthorizedRun(h, request);
        Assert.True(applied.Result?.Class == RunClass.Mutated, applied.Describe());
        Assert.Equal(2, applied.Result!.Observed.Calls.Write);
        Assert.Equal(2, applied.Calls.Count(call => call == ScaleMember));
        Assert.True(applied.Result.Observed.ModelIsLocked);
        File.Delete(resultPath);
        Refused(AuthorizedRun(h, request), ScaleMember);

        foreach (var key in new[] { "digest", "inputsSha256" })
        {
            using var mismatch = new RunHarness();
            mismatch.World.Locked = true;
            request = mismatch.Request(Scale, "loadCase");
            AddPinnedInputs(request);
            SetPhase(request, "scale");
            request["analysisAdmission"]![key] = new string('0', 64);
            Refused(AuthorizedRun(mismatch, request), ScaleMember);
        }

        using var extra = new RunHarness();
        extra.World.Locked = true;
        request = extra.Request(Catch(Flag) + Scale, "loadCase", "analysis");
        AddPinnedInputs(request);
        SetPhase(request, "scale");
        var refused = AuthorizedRun(extra, request);
        Refused(refused, FlagMember);
        Assert.DoesNotContain(ScaleMember, refused.Calls);
    }

    // Mutations: block Results selection or view refresh, dispatch changed rerun flags, or erase
    // the refusal/executed receipts when a script catches the refusal.
    [Fact]
    public void ReadRegression_preserves_results_and_views_and_refuses_actual_rerun_flags()
    {
        const string reads = """
            SapModel.Results.Setup.DeselectAllCasesAndCombosForOutput();
            SapModel.Results.Setup.SetCaseSelectedForOutput("EXISTING");
            SapModel.View.RefreshView();
            SapModel.View.RefreshWindow();
            """;
        using (var h = new RunHarness())
        {
            h.World.Locked = true;
            var run = h.Run(reads, "application");
            Assert.Equal(0, run.Result!.Observed.Calls.Refused);
            Assert.Contains("cAnalysisResultsSetup.SetCaseSelectedForOutput", run.Calls);
            Assert.Contains("cView.RefreshView", run.Calls);
            Assert.Contains("cView.RefreshWindow", run.Calls);
        }

        foreach (var changeFlags in new[] { false, true })
        {
            using var h = new RunHarness();
            h.World.Locked = true;
            var request = h.Request(reads + $"if ({(changeFlags ? "true" : "false")}) " + Catch(Flag) + Catch(Solve),
                "analysis", "application");
            AddPinnedInputs(request);
            SetPhase(request, "finalSolve");
            var run = AuthorizedRun(h, request);
            Assert.DoesNotContain(FlagMember, run.Calls);
            Assert.Equal(!changeFlags, run.Calls.Contains(SolveMember, StringComparer.Ordinal));
            if (changeFlags)
            {
                Refused(run, FlagMember);
                Assert.Equal(2, run.Result!.Observed.Calls.Refused);
                Assert.Contains(run.Result.Observed.ReturnCodes, entry => entry.Member == "cView.RefreshView");
            }
        }
    }

    private static string Catch(string code) => " try { " + code + " } catch { } ";

    private static void Refused(PipelineRun run, string member)
    {
        Assert.True(run.Result?.Observed.GuardRefusal is { Reason: "postAnalysisWrite" }, run.Describe());
        Assert.Equal(member, run.Result!.Observed.GuardRefusal!.Member);
    }

    private static void AddPinnedInputs(JsonObject request)
    {
        var path = Path.ChangeExtension(request["resultPath"]!.GetValue<string>(), ".inputs.json");
        const string input = """{"sources":[],"units":{"length":"ft","force":"kip"},"stories":[],"columns":[],"slabs":[],"extra":{}}""";
        File.WriteAllText(path, input);
        request["inputs"] = new JsonObject { ["path"] = path, ["sha256"] = Json.Sha256Hex(input) };
    }

    private static void SetPhase(JsonObject request, string phase) =>
        request["analysisAdmission"] = new JsonObject
        {
            ["phase"] = phase,
            ["digest"] = Json.Sha256Hex(request["code"]!.GetValue<string>()),
            ["inputsSha256"] = request["inputs"]?["sha256"]?.DeepClone(),
        };

    private static PipelineRun AuthorizedRun(RunHarness harness, JsonObject request)
    {
        var previous = Environment.GetEnvironmentVariable(Authorization);
        try
        {
            Environment.SetEnvironmentVariable(Authorization, Json.Sha256Hex(request.ToJsonString()));
            return harness.Run(request);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Authorization, previous);
        }
    }
}
