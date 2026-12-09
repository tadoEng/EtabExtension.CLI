// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using EtabExtension.ScriptHost.Etabs;

namespace EtabExtension.ScriptHost.Compile;

/// <summary>Fresh host reads only. No baseline, type, schema or row identity comes from script claims.</summary>
internal static class EditScopeGuard
{
    private const int MaxNewGridLines = 200;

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
        if (edit[2] is not string[] fields || fields.Length == 0)
            return (TableGuardReason.RowIdentityChanged, "FieldsKeysIncluded");
        foreach (var field in fields)
            if (!oldFields.Contains(field, StringComparer.Ordinal)) return (TableGuardReason.UnknownField, field);
        if (edit[3] is not int count || count < 0)
            return (TableGuardReason.RowIdentityChanged, "NumberRecords");
        if (edit[4] is not string[] data || (long)count * fields.Length != data.Length)
            return (TableGuardReason.RowIdentityChanged, "TableData");
        var duplicate = fields.GroupBy(f => f, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null) return (TableGuardReason.RowIdentityChanged, duplicate.Key);
        var nullCell = Array.IndexOf(data, null);
        if (nullCell >= 0)
        {
            var nameColumn = Array.IndexOf(fields, "Name");
            var offset = nullCell / fields.Length * fields.Length;
            return (TableGuardReason.RowIdentityChanged,
                DescribeField(fields[nullCell % fields.Length], nameColumn < 0 ? null : data[offset + nameColumn]));
        }
        var identity = oldFields.Where(f => !policy.Fields.Contains(f, StringComparer.Ordinal)).ToArray();
        foreach (var field in identity)
            if (!fields.Contains(field, StringComparer.Ordinal)) return (TableGuardReason.RowIdentityChanged, field);
        var addedCount = count - oldCount;

        var existing = new Dictionary<string[], (int Remaining, bool Matched)>(RowIdentityComparer.Instance);
        foreach (var (_, key) in Rows(oldFields, oldData, identity))
            existing[key] = (existing.GetValueOrDefault(key).Remaining + 1, false);

        List<int>? addedOffsets = policy.RowPolicy == TableRowPolicy.AddOnly && addedCount is > 0 and <= MaxNewGridLines ? [] : null;
        var unmatched = new List<string[]>();
        foreach (var (offset, key) in Rows(fields, data, identity))
        {
            var copies = existing.GetValueOrDefault(key).Remaining;
            if (copies == 0)
            {
                unmatched.Add(key);
                addedOffsets?.Add(offset);
            }
            else
                existing[key] = (copies - 1, true);
        }

        var missing = existing.FirstOrDefault(pair => pair.Value.Remaining != 0);
        if (missing.Key is not null || (addedCount > 0 && policy.RowPolicy != TableRowPolicy.AddOnly))
            return (TableGuardReason.RowIdentityChanged, DescribeIdentityChange(identity, missing.Key, missing.Value.Matched, unmatched));
        if (addedCount > MaxNewGridLines) return (TableGuardReason.NewRowLimitExceeded, null);
        return addedOffsets is null ? null : CheckNewGridLines(oldFields, oldData, fields, data, addedOffsets);
    }

    private static string DescribeIdentityChange(string[] fields, string[]? missing, bool matched, List<string[]> unmatched)
    {
        if (fields.Length == 0) return "NumberRecords";
        var nameColumn = Array.IndexOf(fields, "Name");
        var row = missing ?? unmatched[0];
        var name = nameColumn < 0 ? null : row[nameColumn];
        if (missing is not null && !matched)
        {
            // A partly matched identity indicates a missing copy. For other missing identities,
            // compare the closest unmatched proposal with the same Name.
            var proposed = unmatched.Where(key => nameColumn < 0 || key[nameColumn] == name)
                .MinBy(key => key.Where((value, index) => value != missing[index]).Count());
            if (proposed is not null)
            {
                for (var i = 0; i < fields.Length; i++)
                    if (missing[i] != proposed[i]) return DescribeField(fields[i], name);
            }
        }

        return DescribeField(nameColumn < 0 ? fields[0] : fields[nameColumn], name);
    }

    private static string DescribeField(string field, string? name) =>
        string.IsNullOrEmpty(name) ? field : $"{field} (Name={name})";

    private static (TableGuardReason Reason, string? Field)? CheckNewGridLines(
        string[] oldFields, string[] oldData, string[] fields, string[] data, List<int> addedOffsets)
    {
        var nameColumn = Array.IndexOf(oldFields, "Name");
        var idColumn = Array.IndexOf(oldFields, "ID");
        if (nameColumn < 0) return (TableGuardReason.TrustedReadFailed, "Name");
        if (idColumn < 0) return (TableGuardReason.TrustedReadFailed, "ID");

        var systems = new HashSet<string>(StringComparer.Ordinal);
        var usedIds = new HashSet<(string Name, string Id)>();
        for (var offset = 0; offset < oldData.Length; offset += oldFields.Length)
        {
            var name = oldData[offset + nameColumn];
            systems.Add(name);
            usedIds.Add((name, oldData[offset + idColumn]));
        }

        foreach (var offset in addedOffsets)
        {
            string? Value(string field)
            {
                var column = Array.IndexOf(fields, field);
                return column < 0 ? null : data[offset + column];
            }

            var name = Value("Name");
            if (name is null || !systems.Contains(name)) return (TableGuardReason.UnknownGridSystem, "Name");
            var lineType = Value("LineType");
            if (lineType is not ("X (Cartesian)" or "Y (Cartesian)" or "General (Cartesian)"))
                return (TableGuardReason.NewRowInvalid, "LineType");
            var id = Value("ID");
            if (string.IsNullOrEmpty(id)) return (TableGuardReason.NewRowInvalid, "ID");
            if (!usedIds.Add((name, id))) return (TableGuardReason.DuplicateGridLineId, "ID");

            var ordinate = Value("Ordinate");
            if (lineType == "General (Cartesian)")
            {
                if (ordinate != "") return (TableGuardReason.NewRowInvalid, "Ordinate");
                if (!TryFinite(Value("X1"), out var x1)) return (TableGuardReason.NewRowInvalid, "X1");
                if (!TryFinite(Value("Y1"), out var y1)) return (TableGuardReason.NewRowInvalid, "Y1");
                if (!TryFinite(Value("X2"), out var x2)) return (TableGuardReason.NewRowInvalid, "X2");
                if (!TryFinite(Value("Y2"), out var y2)) return (TableGuardReason.NewRowInvalid, "Y2");
                if (x1 == x2 && y1 == y2) return (TableGuardReason.NewRowInvalid, "X2");
            }
            else if (!TryFinite(ordinate, out _))
                return (TableGuardReason.NewRowInvalid, "Ordinate");

            if (Value("BubbleLoc") is not ("Start" or "End" or "Both" or "None"))
                return (TableGuardReason.NewRowInvalid, "BubbleLoc");
            if (Value("Visible") is not ("Yes" or "No")) return (TableGuardReason.NewRowInvalid, "Visible");
        }

        return null;
    }

    private static bool TryFinite(string? value, out double number) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);

    private static bool Valid(string[] fields, int count, string[] data) =>
        count >= 0 && fields.Length > 0 && fields.All(f => !string.IsNullOrEmpty(f))
        && fields.Distinct(StringComparer.Ordinal).Count() == fields.Length
        && (long)count * fields.Length == data.Length && data.All(v => v is not null);

    private static IEnumerable<(int Offset, string[] Key)> Rows(string[] fields, string[] data, string[] identity)
    {
        var columns = identity.Select(f => Array.IndexOf(fields, f)).ToArray();
        for (var offset = 0; offset < data.Length; offset += fields.Length)
            yield return (offset, columns.Select(c => data[offset + c]).ToArray());
    }

    private sealed class RowIdentityComparer : IEqualityComparer<string[]>
    {
        internal static readonly RowIdentityComparer Instance = new();

        public bool Equals(string[]? x, string[]? y) =>
            ReferenceEquals(x, y) || (x is not null && y is not null && x.SequenceEqual(y, StringComparer.Ordinal));

        public int GetHashCode(string[] values)
        {
            var hash = new HashCode();
            foreach (var value in values)
                hash.Add(value, StringComparer.Ordinal);
            return hash.ToHashCode();
        }
    }
}
