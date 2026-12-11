// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

[Collection(FakeEtabsGroup.Name)]
public sealed class ViewRefreshPolicyTests
{
    [Theory]
    [InlineData("cView.RefreshView", "SapModel.View.RefreshView(Window: 0, Zoom: false);")]
    [InlineData("cView.RefreshWindow", "SapModel.View.RefreshWindow(Window: 0);")]
    public void refresh_must_not_be_callable_as_anything_except_an_application_view_only_write(string member, string code)
    {
        using var h = new Harness();
        var row = new MemberPolicyRow(member, ApiFamily.Application, EffectClass.ViewOnly, MemberAccess.Write, ReturnClass.CsiStatus);
        Assert.Equal(row, MemberPolicy.Committed.Find(member));
        var accepted = h.Check(code, "application");
        Assert.True(accepted.Result!.Passed, accepted.Describe());
        var named = Assert.Single(accepted.Result.Members, m => m.Member == member);
        Assert.True(named.Callable);
        Assert.Equal(ApiFamily.Application, named.Family);
        Assert.Equal(MemberAccess.Write, named.Access);
        Assert.Equal(ReturnClass.CsiStatus, named.Returns);

        foreach (var intent in new[] { Array.Empty<string>(), new[] { "view" } })
        {
            var refused = h.Check(code, intent);
            Assert.False(refused.Result!.Passed, refused.Describe());
            Assert.Contains(refused.Result.Denied, d => d.Symbol == "ETABSv1." + member && d.Family == DenyFamily.ApiFamilyOutsideIntent);
        }

        // Metadata cannot turn a refresh into a read or move it outside application intent.
        var changed = row with { Family = ApiFamily.View, Access = MemberAccess.Read };
        var check = h.CheckWith(MemberPolicy.FromRows([changed]), code);
        Assert.Contains(check.Result!.Denied, d => d.Family == DenyFamily.ApiFamilyOutsideIntent);
    }

    [Fact]
    public void check_reports_a_units_write_even_when_the_script_also_reads_and_refreshes()
    {
        using var h = new Harness();
        var check = h.Check("""
            SapModel.GetModelIsLocked();
            SapModel.SetPresentUnits(eUnits.kip_ft_F);
            SapModel.View.RefreshView(0, false);
            """, "application");
        Assert.True(check.Result!.Passed, check.Describe());
        Assert.Contains(check.Result.Members, m => m.Member == "cSapModel.GetModelIsLocked" && m.Access == MemberAccess.Read);
        Assert.Collection(check.Result.Members.Where(m => m.Access == MemberAccess.Write),
            m => Assert.Equal("cSapModel.SetPresentUnits", m.Member),
            m => Assert.Equal("cView.RefreshView", m.Member));
    }

    [Fact]
    public void refresh_forwards_arguments_and_counts_nonzero_returns_as_failed_application_calls()
    {
        using var h = new RunHarness();
        var run = h.Run("""
            SapModel.View.RefreshView(Window: 0, Zoom: false);
            SapModel.View.RefreshWindow();
            SapModel.View.RefreshView(Window: -1);
            SapModel.View.RefreshWindow(Window: -1);
            """, "application");
        Assert.Equal(0, run.Exit);
        Assert.NotNull(run.Result);
        var observed = run.Result.Observed;
        Assert.Equal(4, observed.Calls.Write);
        Assert.Equal(2, observed.Calls.NonZeroStatus);
        Assert.Equal(new FamilyWriteCounts(ApiFamily.Application, 2, 2, 0), Assert.Single(observed.FamiliesWritten));
        foreach (var member in new[] { "cView.RefreshView", "cView.RefreshWindow" })
        {
            Assert.Contains(observed.ReturnCodes, r => r.Member == member && r.Code == 0 && r.Count == 1);
            Assert.Contains(observed.ReturnCodes, r => r.Member == member && r.Code == 7 && r.Count == 1);
        }
        Assert.Contains(run.Items, item => item.StartsWith("call:cView.RefreshView(0,False)@log", StringComparison.Ordinal));
        Assert.Contains(run.Items, item => item.StartsWith("call:cView.RefreshWindow(0)@log", StringComparison.Ordinal));
    }
}
