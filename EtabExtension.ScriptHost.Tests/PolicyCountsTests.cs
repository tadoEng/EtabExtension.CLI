// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;

namespace EtabExtension.ScriptHost.Tests;

public sealed class PolicyCountsTests
{
    /// <summary>
    /// T1 (I-8): the 17 policy numbers, COMPUTED from the tables, equal the pinned values; every count constant
    /// equals its table. Mutation it catches: delete one row of a table in SymbolPolicy.cs or of a policy JSON
    /// and leave its count constant.
    /// </summary>
    [Fact]
    public void the_policy_counts_are_pinned()
    {
        var pinned = new PolicyCounts(
            AllowedBclTypes: 50,
            AllowedBclNamespaces: 1,
            DeniedBclMembers: 1,
            AllowedHostTypes: 4,
            DeniedSyntax: 12,
            DeniedEtabsTypes: 15,
            DeniedEtabsMembers: 15,
            DenyFamilies: 19,
            TableGuardReasons: 3,
            ApiFamilies: 26,
            EtabsInterfaces: 143,
            HostComMembers: 7,
            EffectClasses: 8,
            ReturnClasses: 3,
            MemberPolicyRows: 134, // 122 reviewed rows + 12 Cardex-reviewed read-only members
            TableKeys: 8,          // pinned at CM-1a acceptance
            TableFields: 54);      // pinned at CM-1a acceptance

        var current = PolicyCounts.Current(MemberPolicy.Committed, TablePolicy.Committed);
        Assert.Equal(pinned, current);

        // The count constants in SymbolPolicy.cs equal their tables (both edited together, or this fails).
        var constants = new (int Constant, int Table)[]
        {
            (SymbolPolicy.AllowedBclTypesCount, SymbolPolicy.AllowedBclTypes.Length),
            (SymbolPolicy.AllowedBclNamespacesCount, SymbolPolicy.AllowedBclNamespaces.Length),
            (SymbolPolicy.DeniedBclMembersCount, SymbolPolicy.DeniedBclMembers.Length),
            (SymbolPolicy.AllowedHostTypesCount, SymbolPolicy.AllowedHostTypes.Length),
            (SymbolPolicy.DeniedSyntaxCount, SymbolPolicy.DeniedSyntax.Length),
            (SymbolPolicy.DeniedEtabsTypesCount, SymbolPolicy.DeniedEtabsTypes.Length),
            (SymbolPolicy.DeniedEtabsMembersCount, SymbolPolicy.DeniedEtabsMembers.Length),
            (SymbolPolicy.DenyFamiliesCount, Enum.GetValues<DenyFamily>().Length),
            (SymbolPolicy.TableGuardReasonsCount, Enum.GetValues<TableGuardReason>().Length),
            (SymbolPolicy.ApiFamiliesCount, Enum.GetValues<ApiFamily>().Length),
            (SymbolPolicy.EtabsInterfacesCount, ApiFamilies.InterfaceCount),
            (SymbolPolicy.HostComMembersCount, SymbolPolicy.HostComMembers.Length),
            (SymbolPolicy.EffectClassesCount, Enum.GetValues<EffectClass>().Length),
            (SymbolPolicy.ReturnClassesCount, Enum.GetValues<ReturnClass>().Length),
            (SymbolPolicy.EtabsManifestFamiliesCount, SymbolPolicy.EtabsManifestFamilies.Length),
            (MemberPolicy.Committed.DeclaredRowCount, MemberPolicy.Committed.RowCount),
        };
        Assert.All(constants, c => Assert.Equal(c.Constant, c.Table));

        // Every one of the 26 families has at least one interface; no interface is in two families.
        Assert.Equal(26, ApiFamilies.Table.Select(r => r.Family).Distinct().Count());
        Assert.Equal(ApiFamilies.Table.Sum(r => r.Interfaces.Length), ApiFamilies.InterfaceCount);

        // Every committed member-policy row is callable as written: modelData, an access and a return class,
        // and its family is the interface's family.
        Assert.All(MemberPolicy.Committed.Rows, r =>
        {
            Assert.Equal(EffectClass.ModelData, r.Effect);
            Assert.NotNull(r.Access);
            Assert.NotNull(r.Returns);
            Assert.Equal(ApiFamilies.Of(r.Member[..r.Member.IndexOf('.', StringComparison.Ordinal)]), r.Family);
        });

        // Examined: 17 pinned numbers + 16 constant/table pairs.
        Assert.Equal(17, typeof(PolicyCounts).GetProperties().Length);
        Assert.Equal(16, constants.Length);
    }
}
