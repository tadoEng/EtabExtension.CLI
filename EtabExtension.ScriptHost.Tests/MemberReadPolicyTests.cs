// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;

namespace EtabExtension.ScriptHost.Tests;

public sealed class MemberReadPolicyTests
{
    /// <summary>
    /// Exactly 12 reviewed reads pass the real check path with empty write intent, in their interface families.
    /// Mutations it catches: drop one row (even with rowCount adjusted); change read to write; change modelData
    /// to unclassified; assign a different API family; remove or change the reviewed return class.
    /// </summary>
    [Fact]
    public void the_twelve_reviewed_members_are_admitted_as_model_data_reads()
    {
        var cases = new (string Member, ApiFamily Family, ReturnClass Returns, string Code)[]
        {
            ("cPropMaterial.GetMPUniaxial", ApiFamily.Material, ReturnClass.CsiStatus,
                "double e = 0, a = 0; SapModel.PropMaterial.GetMPUniaxial(\"M\", ref e, ref a);"),
            ("cPropFrame.GetTypeOAPI", ApiFamily.FrameSection, ReturnClass.CsiStatus,
                "ETABSv1.eFramePropType t = default; SapModel.PropFrame.GetTypeOAPI(\"S\", ref t);"),
            ("cPropArea.GetNameList", ApiFamily.AreaProperty, ReturnClass.CsiStatus,
                "int n = 0; string[] names = null; SapModel.PropArea.GetNameList(ref n, ref names);"),
            ("cPointObj.GetLabelFromName", ApiFamily.PointObject, ReturnClass.CsiStatus,
                "string label = \"\", story = \"\"; SapModel.PointObj.GetLabelFromName(\"P\", ref label, ref story);"),
            ("cFrameObj.GetLabelFromName", ApiFamily.FrameObject, ReturnClass.CsiStatus,
                "string label = \"\", story = \"\"; SapModel.FrameObj.GetLabelFromName(\"F\", ref label, ref story);"),
            ("cFrameObj.GetDesignOrientation", ApiFamily.FrameObject, ReturnClass.Data,
                "ETABSv1.eFrameDesignOrientation t = default; SapModel.FrameObj.GetDesignOrientation(\"F\", ref t);"),
            ("cAreaObj.GetLabelFromName", ApiFamily.AreaObject, ReturnClass.CsiStatus,
                "string label = \"\", story = \"\"; SapModel.AreaObj.GetLabelFromName(\"A\", ref label, ref story);"),
            ("cAreaObj.GetProperty", ApiFamily.AreaObject, ReturnClass.Data,
                "string property = \"\"; SapModel.AreaObj.GetProperty(\"A\", ref property);"),
            ("cAreaObj.GetDesignOrientation", ApiFamily.AreaObject, ReturnClass.Data,
                "ETABSv1.eAreaDesignOrientation t = default; SapModel.AreaObj.GetDesignOrientation(\"A\", ref t);"),
            ("cPointObj.GetDiaphragm", ApiFamily.PointObject, ReturnClass.CsiStatus,
                "ETABSv1.eDiaphragmOption t = default; string name = \"\"; SapModel.PointObj.GetDiaphragm(\"P\", ref t, ref name);"),
            ("cPierLabel.GetNameList", ApiFamily.Label, ReturnClass.CsiStatus,
                "int n = 0; string[] names = null; SapModel.PierLabel.GetNameList(ref n, ref names);"),
            ("cPropMaterial.GetTypeOAPI", ApiFamily.Material, ReturnClass.Data,
                "ETABSv1.eMatType t = default; int symmetry = 0; SapModel.PropMaterial.GetTypeOAPI(\"M\", ref t, ref symmetry);"),
        };
        using var h = new Harness();
        var examined = 0;
        foreach (var (member, family, returns, code) in cases)
        {
            var row = MemberPolicy.Committed.Find(member);
            Assert.NotNull(row);
            Assert.Equal(EffectClass.ModelData, row.Effect);
            Assert.Equal(MemberAccess.Read, row.Access);
            Assert.Equal(family, row.Family);
            Assert.Equal(returns, row.Returns);

            var run = h.Check(code); // writeFamilies = []: an accidental write must fail admission
            Assert.Equal(0, run.Exit);
            Assert.NotNull(run.Result);
            Assert.True(run.Result.Passed, run.Describe());
            Assert.Empty(run.Result.Denied);
            Assert.DoesNotContain(run.Result.Diagnostics, d => d.Severity == "error");
            var admitted = Assert.Single(run.Result.Members, m => m.Member == member);
            Assert.True(admitted.Callable);
            Assert.Equal(family, admitted.Family);
            Assert.Equal(MemberAccess.Read, admitted.Access);
            Assert.Equal(returns, admitted.Returns);
            Assert.False(run.Attached);
            examined++;
        }
        Assert.Equal(12, examined);
        Assert.Equal(12, cases.Select(c => c.Member).Distinct(StringComparer.Ordinal).Count());
    }

    /// <summary>
    /// Reviewing a getter does not admit its neighbouring setter, even with write intent for that family.
    /// Mutations it catches: add an unreviewed cPropMaterial.SetMPUniaxial row; default an absent row to callable.
    /// </summary>
    [Fact]
    public void the_neighbouring_unreviewed_setter_is_still_refused()
    {
        using var h = new Harness();
        var run = h.Check("SapModel.PropMaterial.SetMPUniaxial(\"M\", 200000, 0.00001);", "material");
        Assert.Equal(0, run.Exit);
        Assert.NotNull(run.Result);
        Assert.False(run.Result.Passed, run.Describe());
        Assert.DoesNotContain(run.Result.Diagnostics, d => d.Severity == "error");
        Assert.Contains(run.Result.Denied, d => d.Symbol == "ETABSv1.cPropMaterial.SetMPUniaxial"
            && d.Family == DenyFamily.EtabsUnclassified);
        var member = Assert.Single(run.Result.Members, m => m.Member == "cPropMaterial.SetMPUniaxial");
        Assert.False(member.Callable);
        Assert.False(run.Attached);
    }
}
