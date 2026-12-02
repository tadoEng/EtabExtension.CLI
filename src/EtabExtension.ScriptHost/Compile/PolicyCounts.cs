// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

namespace EtabExtension.ScriptHost.Compile;

/// <summary>
/// The 17 policy numbers (T1), COMPUTED from the tables themselves (never copied from the count constants),
/// reported by <c>ScriptHost version</c> and compared by the app with <c>scripthost.lock</c>.
/// </summary>
public sealed record PolicyCounts(
    int AllowedBclTypes,
    int AllowedBclNamespaces,
    int DeniedBclMembers,
    int AllowedHostTypes,
    int DeniedSyntax,
    int DeniedEtabsTypes,
    int DeniedEtabsMembers,
    int DenyFamilies,
    int TableGuardReasons,
    int ApiFamilies,
    int EtabsInterfaces,
    int HostComMembers,
    int EffectClasses,
    int ReturnClasses,
    int MemberPolicyRows,
    int TableKeys,
    int TableFields)
{
    public static PolicyCounts Current(MemberPolicy members, TablePolicy tables) => new(
        SymbolPolicy.AllowedBclTypes.Distinct(StringComparer.Ordinal).Count(),
        SymbolPolicy.AllowedBclNamespaces.Distinct(StringComparer.Ordinal).Count(),
        SymbolPolicy.DeniedBclMembers.Select(x => x.Member).Distinct(StringComparer.Ordinal).Count(),
        SymbolPolicy.AllowedHostTypes.Distinct(StringComparer.Ordinal).Count(),
        SymbolPolicy.DeniedSyntax.Select(x => x.Kind).Distinct().Count(),
        SymbolPolicy.DeniedEtabsTypes.Select(x => x.Type).Distinct(StringComparer.Ordinal).Count(),
        SymbolPolicy.DeniedEtabsMembers.Select(x => x.Member).Distinct(StringComparer.Ordinal).Count(),
        Enum.GetValues<DenyFamily>().Length,
        Enum.GetValues<TableGuardReason>().Length,
        Compile.ApiFamilies.Table.Select(r => r.Family).Distinct().Count(),
        Compile.ApiFamilies.InterfaceCount,
        SymbolPolicy.HostComMembers.Distinct(StringComparer.Ordinal).Count(),
        Enum.GetValues<EffectClass>().Length,
        Enum.GetValues<ReturnClass>().Length,
        members.RowCount,
        tables.KeyCount,
        tables.FieldCount);
}
