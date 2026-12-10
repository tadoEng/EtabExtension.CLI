// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;
using System.Text.Json.Nodes;

namespace EtabExtension.ScriptHost.Tests;

[Collection(FakeEtabsGroup.Name)]
public sealed class CheckAnalysisPolicyTests
{
    /// <summary>
    /// Examines 12 reviewed members (10 operations and 2 navigation properties), including 4 writes
    /// checked with correct, empty and wrong intent. Mutations: drop a check-analysis row;
    /// charge model locking to application; require write intent for output selection; infer RS status.
    /// </summary>
    [Fact]
    public void reviewed_check_analysis_and_scale_members_use_their_exact_policy_classes()
    {
        var cases = new (string Member, ApiFamily Family, MemberAccess Access, ReturnClass Returns, string Code)[]
        {
            ("cAnalyze.RunAnalysis", ApiFamily.Analysis, MemberAccess.Write, ReturnClass.CsiStatus,
                "SapModel.Analyze.RunAnalysis();"),
            ("cSapModel.GetModelIsLocked", ApiFamily.Application, MemberAccess.Read, ReturnClass.Data,
                "SapModel.GetModelIsLocked();"),
            ("cAnalysisResults.BaseReact", ApiFamily.Results, MemberAccess.Read, ReturnClass.CsiStatus,
                """
                int n = 0; string[] c = null, t = null; double[] d = null; double x = 0, y = 0, z = 0;
                SapModel.Results.BaseReact(ref n, ref c, ref t, ref d, ref d, ref d, ref d, ref d, ref d, ref d, ref x, ref y, ref z);
                """),
            ("cAnalysisResultsSetup.DeselectAllCasesAndCombosForOutput", ApiFamily.Results, MemberAccess.Read, ReturnClass.CsiStatus,
                "SapModel.Results.Setup.DeselectAllCasesAndCombosForOutput();"),
            ("cAnalysisResultsSetup.SetCaseSelectedForOutput", ApiFamily.Results, MemberAccess.Read, ReturnClass.CsiStatus,
                "SapModel.Results.Setup.SetCaseSelectedForOutput(\"EXISTING\");"),
            ("cCaseResponseSpectrum.SetLoads", ApiFamily.LoadCase, MemberAccess.Write, ReturnClass.Data,
                """
                string[] l = { "U1" }, f = { "DBE" }, c = { "Global" }; double[] s = { 1 }, a = { 0 };
                SapModel.LoadCases.ResponseSpectrum.SetLoads("EXISTING_RS", 1, ref l, ref f, ref s, ref c, ref a);
                """),
            ("cCaseResponseSpectrum.GetLoads", ApiFamily.LoadCase, MemberAccess.Read, ReturnClass.Data,
                """
                int n = 0; string[] l = null, f = null, c = null; double[] s = null, a = null;
                SapModel.LoadCases.ResponseSpectrum.GetLoads("EXISTING", ref n, ref l, ref f, ref s, ref c, ref a);
                """),
            ("cCaseStaticLinear.SetLoads", ApiFamily.LoadCase, MemberAccess.Write, ReturnClass.CsiStatus,
                """
                string[] t = { "Load" }, l = { "EXISTING_PATTERN" }; double[] s = { 4.5 };
                SapModel.LoadCases.StaticLinear.SetLoads("EXISTING", 1, ref t, ref l, ref s);
                """),
            ("cCaseStaticLinear.GetLoads", ApiFamily.LoadCase, MemberAccess.Read, ReturnClass.CsiStatus,
                """
                int n = 0; string[] t = null, l = null; double[] s = null;
                SapModel.LoadCases.StaticLinear.GetLoads("EXISTING", ref n, ref t, ref l, ref s);
                """),
            ("cSapModel.Results", ApiFamily.Application, MemberAccess.Read, ReturnClass.Data,
                "var results = SapModel.Results;"),
            ("cAnalysisResults.Setup", ApiFamily.Results, MemberAccess.Read, ReturnClass.Data,
                "var setup = SapModel.Results.Setup;"),
        };
        using var h = new Harness();
        var examined = 0;
        var writes = 0;
        foreach (var c in cases)
        {
            var row = MemberPolicy.Committed.Find(c.Member);
            Assert.NotNull(row);
            Assert.Equal(c.Member == "cAnalyze.RunAnalysis" ? EffectClass.Analysis : EffectClass.ModelData, row.Effect);
            Assert.Equal(c.Family, row.Family);
            Assert.Equal(c.Access, row.Access);
            Assert.Equal(c.Returns, row.Returns);
            var intent = c.Access == MemberAccess.Write ? new[] { JsonName(c.Family) } : [];
            var run = h.Check(c.Code, intent);
            Assert.Equal(0, run.Exit);
            Assert.NotNull(run.Result);
            Assert.True(run.Result.Passed, c.Member + ": " + run.Describe());
            Assert.Empty(run.Result.Denied);
            var named = Assert.Single(run.Result.Members, m => m.Member == c.Member);
            Assert.True(named.Callable);
            Assert.Equal(c.Family, named.Family);
            Assert.False(run.Attached);
            var instrumented = Instrumented.Run(c.Code, intent);
            Assert.NotNull(instrumented.Receipts);
            var entry = Assert.Single(instrumented.Receipts.Entries, e => e.Site.Member == c.Member);
            Assert.Equal(c.Family, entry.Site.Family);
            Assert.Equal(c.Access, entry.Site.Access);
            Assert.Equal(c.Returns, entry.Site.Returns);
            if (c.Access == MemberAccess.Write)
            {
                foreach (var missing in new[] { Array.Empty<string>(), new[] { "frameObject" } })
                {
                    var refused = h.Check(c.Code, missing);
                    Assert.False(refused.Result!.Passed, refused.Describe());
                    Assert.Contains(refused.Result.Denied, d => d.Family == DenyFamily.ApiFamilyOutsideIntent);
                }
                writes++;
            }
            examined++;
        }
        Assert.Equal(11, examined);
        Assert.Equal(11, cases.Select(c => c.Member).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(3, writes);
        Assert.Equal(8, cases.Count(c => c.Access == MemberAccess.Read));
    }

    /// <summary>Examines 5 refusals with matching intent. Mutation: widen analysis or case creation admission.</summary>
    [Fact]
    public void check_analysis_does_not_admit_neighbouring_operations()
    {
        var cases = new[]
        {
            ("SapModel.SetModelIsLocked(false);", "analysis", DenyFamily.EtabsModelLock),
            ("bool[] dof = new bool[6]; SapModel.Analyze.SetActiveDOF(ref dof);", "analysis", DenyFamily.EtabsAnalysisRun),
            ("SapModel.Analyze.CreateAnalysisModel();", "analysis", DenyFamily.EtabsAnalysisRun),
            ("SapModel.Analyze.DeleteResults(\"EXISTING\");", "analysis", DenyFamily.EtabsAnalysisRun),
            ("SapModel.File.Save(\"model.edb\");", "application", DenyFamily.EtabsFile),
        };
        using var h = new Harness();
        var examined = 0;
        foreach (var (code, family, denied) in cases)
        {
            var run = h.Check(code, family);
            Assert.Equal(0, run.Exit);
            Assert.NotNull(run.Result);
            Assert.False(run.Result.Passed, run.Describe());
            Assert.DoesNotContain(run.Result.Diagnostics, d => d.Severity == "error");
            Assert.Contains(run.Result.Denied, d => d.Family == denied);
            Assert.False(run.Attached);
            examined++;
        }
        Assert.Equal(5, examined);
    }

    [Fact]
    public void two_analysis_runs_are_admitted_and_the_third_is_refused_before_dispatch()
    {
        var run = Instrumented.Run("""
            SapModel.Analyze.RunAnalysis();
            SapModel.Analyze.RunAnalysis();
            SapModel.Analyze.RunAnalysis();
            """, ["analysis"]);
        Assert.Equal(2, run.Trace.Calls.Count(call => call == "cAnalyze.RunAnalysis"));
        Assert.Equal("analysisRunLimit", run.Receipts!.Snapshot().GuardRefusal!.Reason);
    }

    /// <summary>
    /// Examines 2 exported families and 4 writes (3 successful, 1 failed), plus result-selection and lock reads.
    /// Mutation: drop analysis from familiesWritten; count a failed analysis call as success.
    /// </summary>
    [Fact]
    public void analysis_writes_are_exported_like_case_writes_and_selection_stays_read()
    {
        using var h = new RunHarness();
        var run = h.Run("""
            SapModel.Analyze.RunAnalysis();
            SapModel.Analyze.SetRunCaseFlag("EXISTING", true);
            SapModel.Analyze.SetRunCaseFlag("FAIL", true); // fake returns status 7
            string[] t = { "Load" }, l = { "EXISTING_PATTERN" }; double[] s = { 4.5 };
            SapModel.LoadCases.StaticLinear.SetLoads("EXISTING", 1, ref t, ref l, ref s);
            SapModel.Results.Setup.DeselectAllCasesAndCombosForOutput();
            SapModel.Results.Setup.SetCaseSelectedForOutput("EXISTING");
            SapModel.GetModelIsLocked();
            """, "analysis", "loadCase");
        Assert.Equal(0, run.Exit);
        Assert.NotNull(run.Result);
        Assert.Equal(RunClass.Mutated, run.Result.Class);
        var families = run.Result.Observed.FamiliesWritten;
        Assert.Equal(2, families.Count);
        Assert.Equal(new FamilyWriteCounts(ApiFamily.LoadCase, 1, 0, 0), families[0]);
        Assert.Equal(new FamilyWriteCounts(ApiFamily.Analysis, 2, 1, 0), families[1]);
        Assert.Equal(4, families.Sum(f => f.Successful + f.Failed + f.Uncertain));
        Assert.Equal(4, run.Result.Observed.Calls.Write);
        Assert.Equal(2, JsonNode.Parse(run.ResultText!)!["observed"]!["familiesWritten"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("SapModel.Analyze.SetRunCaseFlag(\"EXISTING\", true); SapModel.Analyze.RunAnalysis();", true)]
    [InlineData("SapModel.Analyze.RunAnalysis(); SapModel.Analyze.SetRunCaseFlag(\"EXISTING\", true);", false)]
    public void analysis_freshness_uses_receipt_order(string code, bool expected)
    {
        using var h = new RunHarness();
        var run = h.Run(code, "analysis");
        Assert.Equal(RunClass.Mutated, run.Result?.Class);
        Assert.Equal(expected, run.Result!.Observed.AnalysisAfterLastWrite);
    }

    [Theory]
    [InlineData(false, 4, false)]
    [InlineData(true, 1, false)]
    [InlineData(true, 4, true)]
    public void design_reads_require_a_locked_model_with_finished_analysis(bool locked, int caseStatus, bool allowed)
    {
        using var h = new RunHarness();
        h.World.Locked = locked;
        h.World.Trace.AnalysisCaseStatus = caseStatus;
        var run = h.Run("""string code = ""; SapModel.DesignConcrete.GetCode(ref code);""");
        Assert.Equal(allowed, run.Result!.Thrown is null);
        Assert.Equal(allowed, run.ScriptCalls.Contains("cDesignConcrete.GetCode", StringComparer.Ordinal));
        if (!allowed)
            Assert.Equal("designReadRequiresAnalysis", run.Result.Observed.GuardRefusal!.Reason);
    }

    private static string JsonName(ApiFamily family) => char.ToLowerInvariant(family.ToString()[0]) + family.ToString()[1..];
}
