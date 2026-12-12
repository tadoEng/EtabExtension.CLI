// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;

namespace EtabExtension.ScriptHost.Tests;

public sealed class BuildMemberPolicyTests
{
    /// <summary>
    /// Examines all 26 new rows through real check admission and instrumentation.
    /// Mutation: drop a reviewed row.
    /// </summary>
    [Fact]
    public void all_twenty_six_reviewed_members_are_admitted()
    {
        var cases = new (string Member, ApiFamily Family, MemberAccess Access, ReturnClass Returns, string Code)[]
        {
            ("cAreaObj.SetProperty", ApiFamily.AreaObject, MemberAccess.Write, ReturnClass.CsiStatus,
                """SapModel.AreaObj.SetProperty("N", "N", eItemType.Objects);"""),
            ("cAreaObj.SetSpandrel", ApiFamily.AreaObject, MemberAccess.Write, ReturnClass.CsiStatus,
                """SapModel.AreaObj.SetSpandrel("N", "N", eItemType.Objects);"""),
            ("cAreaObj.GetSpandrel", ApiFamily.AreaObject, MemberAccess.Read, ReturnClass.CsiStatus,
                """string a1 = "N"; SapModel.AreaObj.GetSpandrel("N", ref a1);"""),
            ("cAreaObj.Count", ApiFamily.AreaObject, MemberAccess.Read, ReturnClass.Data,
                """SapModel.AreaObj.Count();"""),
            ("cAreaObj.GetNameListOnStory", ApiFamily.AreaObject, MemberAccess.Read, ReturnClass.CsiStatus,
                """int a1 = 0; string[] a2 = new string[6]; SapModel.AreaObj.GetNameListOnStory("N", ref a1, ref a2);"""),
            ("cFrameObj.SetSpandrel", ApiFamily.FrameObject, MemberAccess.Write, ReturnClass.CsiStatus,
                """SapModel.FrameObj.SetSpandrel("N", "N", eItemType.Objects);"""),
            ("cFrameObj.GetSpandrel", ApiFamily.FrameObject, MemberAccess.Read, ReturnClass.CsiStatus,
                """string a1 = "N"; SapModel.FrameObj.GetSpandrel("N", ref a1);"""),
            ("cFrameObj.GetNameListOnStory", ApiFamily.FrameObject, MemberAccess.Read, ReturnClass.CsiStatus,
                """int a1 = 0; string[] a2 = new string[6]; SapModel.FrameObj.GetNameListOnStory("N", ref a1, ref a2);"""),
            ("cPropFrame.SetRebarBeam", ApiFamily.FrameSection, MemberAccess.Write, ReturnClass.CsiStatus,
                """SapModel.PropFrame.SetRebarBeam("N", "N", "N", 0, 0, 0, 0, 0, 0);"""),
            ("cPropFrame.GetRebarBeam", ApiFamily.FrameSection, MemberAccess.Read, ReturnClass.CsiStatus,
                """string a1 = "N"; string a2 = "N"; double a3 = 0; double a4 = 0; double a5 = 0; double a6 = 0; double a7 = 0; double a8 = 0; SapModel.PropFrame.GetRebarBeam("N", ref a1, ref a2, ref a3, ref a4, ref a5, ref a6, ref a7, ref a8);"""),
            ("cPropFrame.SetCircle", ApiFamily.FrameSection, MemberAccess.Write, ReturnClass.CsiStatus,
                """SapModel.PropFrame.SetCircle("N", "N", 0, 0, "N", "");"""),
            ("cPropFrame.GetCircle", ApiFamily.FrameSection, MemberAccess.Read, ReturnClass.CsiStatus,
                """string a1 = "N"; string a2 = "N"; double a3 = 0; int a4 = 0; string a5 = "N"; string a6 = "N"; SapModel.PropFrame.GetCircle("N", ref a1, ref a2, ref a3, ref a4, ref a5, ref a6);"""),
            ("cPointObj.Count", ApiFamily.PointObject, MemberAccess.Read, ReturnClass.Data,
                """SapModel.PointObj.Count();"""),
            ("cPointObj.GetNameListOnStory", ApiFamily.PointObject, MemberAccess.Read, ReturnClass.CsiStatus,
                """int a1 = 0; string[] a2 = new string[6]; SapModel.PointObj.GetNameListOnStory("N", ref a1, ref a2);"""),
            ("cGridSys.SetGridSys", ApiFamily.Grid, MemberAccess.Write, ReturnClass.CsiStatus,
                """SapModel.GridSys.SetGridSys("N", 0, 0, 0);"""),
            ("cGridSys.GetGridSys", ApiFamily.Grid, MemberAccess.Read, ReturnClass.CsiStatus,
                """double a1 = 0; double a2 = 0; double a3 = 0; SapModel.GridSys.GetGridSys("N", ref a1, ref a2, ref a3);"""),
            ("cGridSys.GetNameList", ApiFamily.Grid, MemberAccess.Read, ReturnClass.CsiStatus,
                """int a0 = 0; string[] a1 = new string[6]; SapModel.GridSys.GetNameList(ref a0, ref a1);"""),
            ("cSpandrelLabel.SetSpandrel", ApiFamily.Label, MemberAccess.Write, ReturnClass.CsiStatus,
                """SapModel.SpandrelLabel.SetSpandrel("N", false);"""),
            ("cSpandrelLabel.GetSpandrel", ApiFamily.Label, MemberAccess.Read, ReturnClass.CsiStatus,
                """bool a1 = false; SapModel.SpandrelLabel.GetSpandrel("N", ref a1);"""),
            ("cSpandrelLabel.GetNameList", ApiFamily.Label, MemberAccess.Read, ReturnClass.CsiStatus,
                """int a0 = 0; string[] a1 = new string[6]; bool[] a2 = new bool[6]; SapModel.SpandrelLabel.GetNameList(ref a0, ref a1, ref a2);"""),
            ("cAutoSeismic.SetASCE716_1", ApiFamily.LoadPattern, MemberAccess.Write, ReturnClass.CsiStatus,
                """bool[] a1 = new bool[6]; SapModel.LoadPatterns.AutoSeismic.SetASCE716_1("N", ref a1, 0, 0, 0, 0, false, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);"""),
            ("cAutoSeismic.GetASCE716_1", ApiFamily.LoadPattern, MemberAccess.Read, ReturnClass.CsiStatus,
                """bool[] a1 = new bool[6]; double a2 = 0; int a3 = 0; int a4 = 0; double a5 = 0; bool a6 = false; double a7 = 0; double a8 = 0; double a9 = 0; double a10 = 0; double a11 = 0; double a12 = 0; double a13 = 0; double a14 = 0; double a15 = 0; int a16 = 0; double a17 = 0; double a18 = 0; SapModel.LoadPatterns.AutoSeismic.GetASCE716_1("N", ref a1, ref a2, ref a3, ref a4, ref a5, ref a6, ref a7, ref a8, ref a9, ref a10, ref a11, ref a12, ref a13, ref a14, ref a15, ref a16, ref a17, ref a18);"""),
            ("cLoadPatterns.AutoSeismic", ApiFamily.LoadPattern, MemberAccess.Read, ReturnClass.Data,
                """var value = SapModel.LoadPatterns.AutoSeismic;"""),
            ("cSapModel.SetPresentUnits", ApiFamily.Application, MemberAccess.Write, ReturnClass.CsiStatus,
                """SapModel.SetPresentUnits(eUnits.kip_ft_F);"""),
            ("cSapModel.GridSys", ApiFamily.Application, MemberAccess.Read, ReturnClass.Data,
                """var value = SapModel.GridSys;"""),
            ("cSapModel.SpandrelLabel", ApiFamily.Application, MemberAccess.Read, ReturnClass.Data,
                """var value = SapModel.SpandrelLabel;"""),
        };
        using var h = new Harness();
        var examined = 0;
        foreach (var c in cases)
        {
            var row = MemberPolicy.Committed.Find(c.Member);
            Assert.NotNull(row);
            Assert.Equal(EffectClass.ModelData, row.Effect);
            Assert.Equal(c.Family, row.Family);
            Assert.Equal(c.Access, row.Access);
            Assert.Equal(c.Returns, row.Returns);
            var intent = c.Access == MemberAccess.Write ? new[] { JsonName(c.Family) } : [];
            var run = h.Check(c.Code, intent);
            Assert.Equal(0, run.Exit);
            Assert.NotNull(run.Result);
            Assert.True(run.Result.Passed, c.Member + ": " + run.Describe());
            Assert.Empty(run.Result.Denied);
            var member = Assert.Single(run.Result.Members, m => m.Member == c.Member);
            Assert.True(member.Callable);
            Assert.Equal(c.Family, member.Family);
            Assert.Equal(c.Access, member.Access);
            Assert.Equal(c.Returns, member.Returns);
            Assert.False(run.Attached);
            var instrumented = Instrumented.Run(c.Code, intent);
            Assert.NotNull(instrumented.Receipts);
            Assert.Contains(instrumented.Receipts.Entries, e => e.Site.Member == c.Member);
            if (c.Access == MemberAccess.Write)
            {
                var refused = h.Check(c.Code);
                Assert.False(refused.Result!.Passed, refused.Describe());
                Assert.Contains(refused.Result.Denied, d => d.Family == DenyFamily.ApiFamilyOutsideIntent);
            }
            examined++;
        }
        Assert.Equal(26, examined);
        Assert.Equal(26, cases.Select(c => c.Member).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(9, cases.Count(c => c.Access == MemberAccess.Write));
        Assert.Equal(17, cases.Count(c => c.Access == MemberAccess.Read));
    }

    /// <summary>
    /// Host-only unit writes remain denied while ordinary material writes are admitted.
    /// </summary>
    [Fact]
    public void material_mutations_are_admitted_and_host_only_unit_writes_are_refused()
    {
        using var h = new Harness();
        var cases = new[]
        {
            ("""SapModel.PropMaterial.SetMPUniaxial("M", 1, 1);""", "material", (DenyFamily?)null),
            ("SapModel.SetPresentUnits_2(eForce.kip, eLength.ft, eTemperature.F);", "application", DenyFamily.EtabsUnits),
        };
        var examined = 0;
        foreach (var (code, family, denied) in cases)
        {
            var run = h.Check(code, family);
            Assert.Equal(0, run.Exit);
            Assert.NotNull(run.Result);
            Assert.Equal(denied is null, run.Result.Passed);
            if (denied is not null) Assert.Single(run.Result.Denied, d => d.Family == denied);
            Assert.DoesNotContain(run.Result.Diagnostics, d => d.Severity == "error");
            Assert.False(run.Attached);
            examined++;
        }
        Assert.Equal(2, examined);
    }

    /// <summary>
    /// Examines six refused calls, each with matching write intent.
    /// Mutation: readmit template-owned creation/deletion.
    /// </summary>
    [Fact]
    public void admit_load_and_combo_creation_but_refuse_load_case_deletion()
    {
        var cases = new[]
        {
            ("cLoadPatterns.Add", "loadPattern", "SapModel.LoadPatterns.Add(\"N\", eLoadPatternType.Dead, 0, true);"),
            ("cLoadPatterns.Delete", "loadPattern", "SapModel.LoadPatterns.Delete(\"N\");"),
            ("cCaseModalEigen.SetCase", "loadCase", "SapModel.LoadCases.ModalEigen.SetCase(\"N\");"),
            ("cCaseStaticLinear.SetCase", "loadCase", "SapModel.LoadCases.StaticLinear.SetCase(\"N\");"),
            ("cCombo.Add", "combo", "SapModel.RespCombo.Add(\"N\", 0);"),
            ("cLoadCases.Delete", "loadCase", "SapModel.LoadCases.Delete(\"N\");"),
        };
        using var h = new Harness();
        var examined = 0;
        foreach (var (member, family, code) in cases)
        {
            var run = h.Check(code, family);
            Assert.Equal(0, run.Exit);
            Assert.NotNull(run.Result);
            Assert.DoesNotContain(run.Result.Diagnostics, d => d.Severity == "error");
            Assert.Equal(member != "cLoadCases.Delete", run.Result.Passed);
            if (member == "cLoadCases.Delete")
                Assert.Single(run.Result.Denied, d => d.Family == DenyFamily.EtabsModelMutation);
            Assert.False(run.Attached);
            examined++;
        }
        Assert.Equal(6, examined);
        Assert.Equal(6, cases.Select(c => c.Item1).Distinct(StringComparer.Ordinal).Count());
    }

    private static string JsonName(ApiFamily family) => char.ToLowerInvariant(family.ToString()[0]) + family.ToString()[1..];
}
