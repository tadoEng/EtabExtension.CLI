// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Etabs;

namespace EtabExtension.ScriptHost.Compile;

/// <summary>Fresh host reads only. No baseline, type, schema or row identity comes from script claims.</summary>
internal static class EditScopeGuard
{
    internal static void CheckLoads(string member, object model, object receiver, object?[] edit, RunGate run)
    {
        var spectrum = member == "cCaseResponseSpectrum.SetLoads";
        var cases = ComSession.GuardRead(model, "cSapModel.LoadCases", [], run)
            ?? throw new InvalidDataException("missing load cases");
        object?[] type = [edit[0], ComSession.GuardCaseType("0"), -1];
        var code = ComSession.GuardRead(cases, "cLoadCases.GetTypeOAPI", type, run);
        if (code is not 0 || !Equals(type[1], ComSession.GuardCaseType(spectrum ? "ResponseSpectrum" : "LinearStatic")))
            throw new InvalidDataException("case missing, wrong type, or type read failed");

        object?[] before = spectrum ? [edit[0], -1, null, null, null, null, null] : [edit[0], -1, null, null, null];
        var read = member.Replace(".SetLoads", ".GetLoads", StringComparison.Ordinal);
        if (ComSession.GuardRead(receiver, read, before, run) is not 0)
            throw new InvalidDataException("load read failed");
        if (before[1] is not int count || count < 0 || !Equals(edit[1], count))
            throw new InvalidDataException("NumberLoads changed");
        const int sf = 4;
        for (var column = 2; column < before.Length; column++)
        {
            if (before[column] is not Array baseline || edit[column] is not Array proposed
                || baseline.Length != count || proposed.Length != count)
                throw new InvalidDataException("malformed load arrays");
            if (column != sf && !baseline.Cast<object?>().SequenceEqual(proposed.Cast<object?>()))
                throw new InvalidDataException("non-SF load entry changed");
        }
    }

    internal static (TableGuardReason Reason, string? Field)? CheckTable(TablePolicyRow policy, object receiver, object?[] edit, RunGate run)
    {
        object?[] before = [edit[0], "", 0, null, -1, null];
        if (ComSession.GuardRead(receiver, "cDatabaseTables.GetTableForEditingArray", before, run) is not 0)
            return (TableGuardReason.TrustedReadFailed, null);
        if (before[3] is not string[] oldFields || before[4] is not int oldCount || before[5] is not string[] oldData
            || !Valid(oldFields, oldCount, oldData)) return (TableGuardReason.TrustedReadFailed, null);
        if (edit[2] is not string[] fields || edit[3] is not int count || edit[4] is not string[] data)
            return (TableGuardReason.RowIdentityChanged, null);
        foreach (var field in fields)
            if (!oldFields.Contains(field, StringComparer.Ordinal)) return (TableGuardReason.UnknownField, field);
        if (!Valid(fields, count, data))
            return (TableGuardReason.RowIdentityChanged, null);
        var identity = oldFields.Where(f => !policy.Fields.Contains(f, StringComparer.Ordinal)).ToArray();
        foreach (var field in identity)
            if (!fields.Contains(field, StringComparer.Ordinal)) return (TableGuardReason.RowIdentityChanged, field);
        var oldRows = Rows(oldFields, oldCount, oldData, identity);
        var newRows = Rows(fields, count, data, identity);
        if (oldRows.Count != newRows.Count || oldRows.Any(kv => !newRows.TryGetValue(kv.Key, out var n) || n != kv.Value))
            return (TableGuardReason.RowIdentityChanged, null);
        return null;
    }

    private static bool Valid(string[] fields, int count, string[] data) =>
        count >= 0 && fields.Length > 0 && fields.All(f => !string.IsNullOrEmpty(f))
        && fields.Distinct(StringComparer.Ordinal).Count() == fields.Length
        && (long)count * fields.Length == data.Length && data.All(v => v is not null);

    private static Dictionary<string, int> Rows(string[] fields, int count, string[] data, string[] identity)
    {
        var columns = identity.Select(f => Array.IndexOf(fields, f)).ToArray();
        var rows = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var row = 0; row < count; row++)
        {
            // JSON preserves column boundaries, including embedded separators and empty strings.
            var key = System.Text.Json.JsonSerializer.Serialize(columns.Select(c => data[row * fields.Length + c]).ToArray());
            rows[key] = rows.GetValueOrDefault(key) + 1;
        }
        return rows;
    }
}
