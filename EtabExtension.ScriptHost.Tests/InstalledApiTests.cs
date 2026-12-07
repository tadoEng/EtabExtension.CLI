// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;
using Microsoft.CodeAnalysis;

namespace EtabExtension.ScriptHost.Tests;

/// <summary>[REAL-DLL] tests: they read the INSTALLED ETABSv1.dll as metadata (Roslyn); ETABS is never started.</summary>
public sealed class InstalledApiTests
{
    /// <summary>The installed API; override with SCRIPTHOST_ETABS_API_DLL.</summary>
    public static string InstalledDll =>
        Environment.GetEnvironmentVariable("SCRIPTHOST_ETABS_API_DLL")
        ?? @"C:\Program Files\Computers and Structures\ETABS 23\ETABSv1.dll";

    /// <summary>
    /// T20 [REAL-DLL]: a fresh generation of the deny manifest is byte-equal to the committed file; the DLL has
    /// 202 types = 143 interfaces + 58 enums + 1 class, all 143 interfaces mapped, the 15 denied types and the
    /// 14 denied members exist; EVERY reviewed member-policy row names a real member whose return kind fits its
    /// class; rows counted. Absent DLL = SKIPPED, which is NOT passed.
    /// Mutation it catches: a deny or policy row naming nothing real; an unmapped interface; a void member
    /// classed csiStatus.
    /// </summary>
    [Fact]
    public void the_generated_deny_manifest_and_the_member_policy_match_the_installed_api()
    {
        if (!File.Exists(InstalledDll)) Assert.Skip($"SKIPPED (= NOT passed): no installed ETABSv1.dll at {InstalledDll}");

        var fresh = PolicyGenerator.GenerateDeniedManifest(InstalledDll);
        var committed = PolicyResources.Read(DeniedManifest.ResourceName);
        Assert.Equal(System.Text.Encoding.UTF8.GetString(committed), System.Text.Encoding.UTF8.GetString(fresh));
        Assert.Equal(7, DeniedManifest.Committed.FamilyCount);
        Assert.Equal(DeniedManifest.Committed.MemberCount, DeniedManifest.Committed.Families.Sum(f => f.Members.Count));

        var meta = PolicyGenerator.EtabsMetadata.Read(InstalledDll);
        Assert.Equal(202, meta.Types.Count);
        Assert.Equal(143, meta.Types.Count(t => t.TypeKind == TypeKind.Interface));
        Assert.Equal(58, meta.Types.Count(t => t.TypeKind == TypeKind.Enum));
        Assert.Equal(1, meta.Types.Count(t => t.TypeKind == TypeKind.Class));

        var (unmapped, extra) = PolicyGenerator.CheckFamilies(InstalledDll);
        Assert.Empty(unmapped);
        Assert.Empty(extra);

        var deniedTypes = SymbolPolicy.DeniedEtabsTypes.Count(t => meta.Type(t.Type) is not null);
        var deniedMembers = SymbolPolicy.DeniedEtabsMembers.Count(m =>
        {
            var dot = m.Member.IndexOf('.', StringComparison.Ordinal);
            return meta.Type(m.Member[..dot]) is { } t && !t.GetMembers(m.Member[(dot + 1)..]).IsEmpty;
        });
        Assert.Equal(15, deniedTypes);
        Assert.Equal(14, deniedMembers);

        var problems = PolicyGenerator.CheckMemberPolicy(InstalledDll, MemberPolicy.Committed);
        Assert.Empty(problems);
        Assert.Equal(154, MemberPolicy.Committed.RowCount); // 26 additions minus 6 creation/deletion rows

        // the generator's own guard: a void member classed csiStatus and a row naming nothing are reported
        var broken = MemberPolicy.FromRows(
        [
            new MemberPolicyRow("cPluginCallback.Finish", ApiFamily.Application, EffectClass.ModelData, MemberAccess.Write, ReturnClass.CsiStatus),
            new MemberPolicyRow("cFrameObj.NoSuchMember", ApiFamily.FrameObject, EffectClass.ModelData, MemberAccess.Read, ReturnClass.CsiStatus),
        ]);
        var brokenProblems = PolicyGenerator.CheckMemberPolicy(InstalledDll, broken);
        Assert.Contains(brokenProblems, p => p.StartsWith("cPluginCallback.Finish: returns CsiStatus but the member returns void", StringComparison.Ordinal));
        Assert.Contains(brokenProblems, p => p == "cFrameObj.NoSuchMember: no such member");
    }
}
