// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

[Collection(FakeEtabsGroup.Name)]
public sealed class AgentBuildPolicyRowsTests
{
    internal static readonly string[] AllWritableFamilies = Enum.GetValues<ApiFamily>()
        .Except(SymbolPolicy.NeverWritable)
        .Select(f => char.ToLowerInvariant(f.ToString()[0]) + f.ToString()[1..]).ToArray();

    // Mutation: move a reviewed row to the wrong family, or admit writes without intent.
    [Fact]
    public void three_write_members_require_their_own_family()
    {
        var cases = new (string Member, string Family, ReturnClass Returns, string Code)[]
        {
            ("cAreaObj.SetGroupAssign", "areaObject", ReturnClass.Data,
                """SapModel.AreaObj.SetGroupAssign("SAMPLE_AREA", "SAMPLE_GROUP");"""),
            ("cCaseResponseSpectrum.SetEccentricity", "loadCase", ReturnClass.Data,
                """SapModel.LoadCases.ResponseSpectrum.SetEccentricity("SAMPLE_CASE", 0.125);"""),
            ("cAnalyze.SetRunCaseFlag", "analysis", ReturnClass.CsiStatus,
                """SapModel.Analyze.SetRunCaseFlag("SAMPLE_CASE", false);"""),
        };
        using var h = new Harness();
        var examined = 0;
        foreach (var c in cases)
        {
            var row = MemberPolicy.Committed.Find(c.Member);
            Assert.NotNull(row);
            Assert.Equal(Enum.Parse<ApiFamily>(c.Family, ignoreCase: true), row.Family);
            Assert.Equal(EffectClass.ModelData, row.Effect);
            Assert.Equal(MemberAccess.Write, row.Access);
            Assert.Equal(c.Returns, row.Returns);
            var admitted = h.Check(c.Code, c.Family);
            Assert.True(admitted.Result!.Passed, c.Member + ": " + admitted.Describe());
            Assert.Empty(admitted.Result.Denied);
            Assert.False(admitted.Attached);
            var run = Instrumented.Run(c.Code, [c.Family]);
            Assert.False(run.Instrumented!.Refused, run.Describe());
            Assert.Null(run.Thrown);
            Assert.Equal(1, run.Trace.Calls.Count(n => n == c.Member));
            var receipt = Assert.Single(run.Receipts!.Entries, e => e.Site.Member == c.Member);
            Assert.Equal(MemberAccess.Write, receipt.Site.Access);
            Assert.Equal(c.Returns == ReturnClass.CsiStatus ? 0 : (int?)null, receipt.Code);
            Assert.Equal(1, run.Receipts.Calls.Write);
            examined++;
            var refused = h.Check(c.Code, AllWritableFamilies.Where(f => f != c.Family).ToArray());
            Assert.False(refused.Result!.Passed, refused.Describe());
            Assert.DoesNotContain(refused.Result.Diagnostics, d => d.Severity == "error");
            Assert.Contains(refused.Result.Denied, d => d.Family == DenyFamily.ApiFamilyOutsideIntent
                && d.Symbol == "ETABSv1." + c.Member);
            Assert.False(refused.Attached);
            examined++;
        }
        Assert.Equal(3, cases.Length);
        Assert.Equal(6, examined);
    }

    // Mutation: mark either read as a write.
    [Fact]
    public void two_reads_run_read_only_without_write_intent()
    {
        var cases = new (string Member, ReturnClass Returns, string Code)[]
        {
            ("cCaseResponseSpectrum.GetEccentricity", ReturnClass.Data,
                """double value = 0; SapModel.LoadCases.ResponseSpectrum.GetEccentricity("SAMPLE_CASE", ref value);"""),
            ("cAnalyze.GetRunCaseFlag", ReturnClass.CsiStatus,
                """int n = 0; string[] names = null; bool[] flags = null; SapModel.Analyze.GetRunCaseFlag(ref n, ref names, ref flags);"""),
        };
        var examined = 0;
        foreach (var c in cases)
        {
            var row = MemberPolicy.Committed.Find(c.Member);
            Assert.NotNull(row);
            Assert.Equal(MemberAccess.Read, row.Access);
            Assert.Equal(c.Returns, row.Returns);
            using var h = new RunHarness();
            var run = h.Run(c.Code);
            Assert.True(run.Class == (RunClass.ReadOnly, null), run.Describe());
            Assert.True(run.Result!.Attached);
            Assert.Null(run.Result.Thrown);
            Assert.Empty(run.Result.Denied);
            Assert.Equal(0, run.Result.Observed.Calls.Write);
            Assert.Empty(run.Result.Observed.FamiliesWritten);
            Assert.Equal(1, run.ScriptCalls.Count(n => n == c.Member));
            examined++;
        }
        Assert.Equal(2, examined);
    }

    // Mutation: admit an entire interface instead of its reviewed members.
    [Fact]
    public void analysis_lifecycle_calls_are_denied_and_case_definitions_are_admitted()
    {
        var cases = new (string Member, string Code)[]
        {
            ("cAnalyze.CreateAnalysisModel", "SapModel.Analyze.CreateAnalysisModel();"),
            ("cAnalyze.DeleteResults", """SapModel.Analyze.DeleteResults("SAMPLE_CASE");"""),
            ("cCaseResponseSpectrum.SetCase", """SapModel.LoadCases.ResponseSpectrum.SetCase("SAMPLE_CASE");"""),
            ("cLoadPatterns.Add", """SapModel.LoadPatterns.Add("SAMPLE_PATTERN", eLoadPatternType.Dead);"""),
            ("cCombo.Add", """SapModel.RespCombo.Add("SAMPLE_COMBO", 0);"""),
        };
        using var h = new Harness();
        var examined = 0;
        foreach (var c in cases)
        {
            var run = h.Check(c.Code, AllWritableFamilies);
            var analysis = c.Member.StartsWith("cAnalyze.", StringComparison.Ordinal);
            Assert.Equal(!analysis, run.Result!.Passed);
            Assert.DoesNotContain(run.Result.Diagnostics, d => d.Severity == "error");
            if (analysis)
                Assert.Contains(run.Result.Denied, d => d.Family == DenyFamily.EtabsAnalysisRun && d.Symbol == "ETABSv1." + c.Member);
            Assert.False(run.Attached);
            examined++;
        }
        Assert.Equal(5, examined);
    }
}
