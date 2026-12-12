// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using EtabExtension.ScriptHost.Etabs;

namespace EtabExtension.ScriptHost.Compile;

/// <summary>Fresh host reads only. No baseline, type, schema or row identity comes from script claims.</summary>
internal static class EditScopeGuard
{
    internal static (TableGuardReason Reason, string? Field)? CheckTable(string tableKey, TablePolicyRow? policy, object? model, object receiver, object?[] edit, RunGate run)
    {
        var uniformLoadSets = policy?.TableClass == TableClass.UniformLoadSetAssignments;
        var gridLines = policy?.TableClass == TableClass.GridLines;
        if (ReadEditingTable(receiver, tableKey, run) is not { } baseline)
            return (TableGuardReason.TrustedReadFailed, null);
        var (oldFields, oldCount, oldData) = baseline;
        policy ??= ReadTableSchema(receiver, tableKey, run);
        if (policy is null || FindNullCell(oldFields, oldData, policy.ReadOnlyFields) >= 0)
            return (TableGuardReason.TrustedReadFailed, null);
        var required = policy.IdentityFields;
        var baselineFields = oldFields.ToHashSet(StringComparer.Ordinal);
        if (oldFields.Length != 0)
            foreach (var field in required)
                if (!baselineFields.Contains(field)) return (TableGuardReason.TrustedReadFailed, field);
        if (edit[2] is not string[] fields || fields.Length == 0)
            return (TableGuardReason.RowIdentityChanged, "FieldsKeysIncluded");
        var importable = policy.Fields.Concat(required).ToHashSet(StringComparer.Ordinal);
        var readOnly = policy.ReadOnlyFields.ToHashSet(StringComparer.Ordinal);
        // Without headers on a zero-row read, only the pinned importable schema can be proposed.
        var allowed = oldFields.Length == 0 ? importable : baselineFields;
        foreach (var field in fields)
            if (!allowed.Contains(field) || (!importable.Contains(field) && !readOnly.Contains(field)))
                return (TableGuardReason.UnknownField, field);
        foreach (var field in oldFields)
            if (!importable.Contains(field) && !readOnly.Contains(field)) return (TableGuardReason.TrustedReadFailed, field);
        if (edit[3] is not int count || count < 0)
            return (TableGuardReason.RowIdentityChanged, "NumberRecords");
        if (edit[4] is not string[] data || (long)count * fields.Length != data.Length)
            return (TableGuardReason.RowIdentityChanged, "TableData");
        var duplicate = fields.GroupBy(f => f, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null) return (TableGuardReason.RowIdentityChanged, duplicate.Key);
        foreach (var field in required)
            if (!fields.Contains(field, StringComparer.Ordinal))
                return (TableGuardReason.RowIdentityChanged, oldCount == 0 ? field : $"{field} (row 1)");
        // CSI may return display-only columns. Check any the script sent against
        // the same trusted rows, then omit them from the actual setter call.
        var identity = required.Concat(fields.Where(readOnly.Contains)).ToArray();
        var nameColumn = Array.FindIndex(identity, f => f is "Name" or "UniqueName" or "Material" or "LoadPattern");
        if (nameColumn < 0 && identity.Length > 0) nameColumn = 0;
        var nullCell = FindNullCell(fields, data, policy.ReadOnlyFields);
        var nullRowOffset = nullCell < 0 ? -1 : nullCell / fields.Length * fields.Length;

        var existing = new Dictionary<string[], int>(RowIdentityComparer.Instance);
        foreach (var (_, key) in Rows(oldFields, oldData, identity))
            existing[key] = existing.GetValueOrDefault(key) + 1;

        var seenIdentities = new HashSet<string[]>(RowIdentityComparer.Instance);
        var repeatedIdentities = new HashSet<string[]>(RowIdentityComparer.Instance);
        foreach (var (_, key) in Rows(oldFields, oldData, [.. required]))
            if (!seenIdentities.Add(key)) repeatedIdentities.Add(key);
        var addedOffsets = new List<int>();
        var unmatched = new List<string[]>();
        string[]? nullRow = null;
        foreach (var (offset, key) in Rows(fields, data, identity))
        {
            if (offset == nullRowOffset) nullRow = key;
            var copies = existing.GetValueOrDefault(key);
            if (copies == 0)
            {
                unmatched.Add(key);
                addedOffsets.Add(offset);
            }
            else
                existing[key] = copies - 1;
        }

        var missing = existing.FirstOrDefault(pair => pair.Value != 0).Key;
        if (nullRow is not null)
        {
            // Account for the other rows first so a null or changed Name can be traced to the trusted row.
            var original = existing.ContainsKey(nullRow) ? nullRow
                : ClosestIdentity(nullRow, existing.Where(pair => pair.Value != 0).Select(pair => pair.Key), nameColumn);
            return (TableGuardReason.RowIdentityChanged, DescribeField(fields[nullCell % fields.Length],
                identity, nameColumn, original ?? nullRow, nullRowOffset / fields.Length + 1));
        }

        if (missing is not null)
            return (TableGuardReason.RowIdentityChanged, DescribeIdentityChange(identity, nameColumn, missing, unmatched, Math.Min(oldCount, count) + 1));

        // A live table can repeat a selector tuple without exposing an importable ordinal.
        // For those tuples, preserve the full importable rows so a duplicate cannot replace
        // another component. Unique selector tuples still allow changes to editable values.
        if (repeatedIdentities.Count > 0)
        {
            var columns = oldFields.Where(importable.Contains).ToArray();
            var omitted = columns.FirstOrDefault(field => !fields.Contains(field, StringComparer.Ordinal));
            if (omitted is not null) return (TableGuardReason.RowIdentityChanged, omitted);
            var completeIdentity = required.Concat(columns.Where(field => !required.Contains(field, StringComparer.Ordinal))).ToArray();
            var repeatedRows = new Dictionary<string[], int>(RowIdentityComparer.Instance);
            foreach (var (_, key) in Rows(oldFields, oldData, completeIdentity))
                if (repeatedIdentities.Contains(key[..required.Count]))
                    repeatedRows[key] = repeatedRows.GetValueOrDefault(key) + 1;
            foreach (var (offset, key) in Rows(fields, data, completeIdentity))
            {
                if (!repeatedIdentities.Contains(key[..required.Count])) continue;
                var copies = repeatedRows.GetValueOrDefault(key);
                if (copies == 0)
                    return (TableGuardReason.RowIdentityChanged, DescribeField("TableData", identity, nameColumn, key, offset / fields.Length + 1));
                repeatedRows[key] = copies - 1;
            }
        }

        foreach (var key in unmatched)
        {
            if (!seenIdentities.Add(key[..required.Count]))
                return (gridLines ? TableGuardReason.DuplicateGridLineId : uniformLoadSets
                    ? TableGuardReason.DuplicateAreaAssignment : TableGuardReason.RowIdentityChanged,
                    DescribeIdentityChange(identity, nameColumn, null, [key], 1));
            for (var i = required.Count; i < key.Length; i++)
                if (!string.IsNullOrEmpty(key[i]))
                    return (uniformLoadSets ? TableGuardReason.NewRowInvalid : TableGuardReason.RowIdentityChanged,
                        DescribeField(identity[i], identity, nameColumn, key, 1));
        }
        if (addedOffsets.Count > 0 && gridLines)
        {
            var grid = model is null ? null : ComSession.GuardRead(model, "cSapModel.GridSys", [], run);
            object?[] names = [-1, null];
            if (grid is null || ComSession.GuardRead(grid, TablePolicy.GridSystemNameList, names, run) is not 0)
                return (TableGuardReason.TrustedReadFailed, null);
            var systems = names[1] as string[] ?? [];
            if (!Equals(names[0], systems.Length) || systems.Any(string.IsNullOrEmpty))
                return (TableGuardReason.TrustedReadFailed, null);
            if (CheckNewGridLines(systems.ToHashSet(StringComparer.Ordinal), oldFields, oldData, fields, data, addedOffsets) is { } invalidGrid)
                return invalidGrid;
        }
        if (addedOffsets.Count > 0 && uniformLoadSets
            && CheckNewUniformLoadSetAssignments(model, receiver, run, oldFields, oldData, fields, data, addedOffsets, readOnly) is { } invalidAssignment)
            return invalidAssignment;
        if (readOnly.Count > 0)
        {
            var columns = Enumerable.Range(0, fields.Length).Where(i => !readOnly.Contains(fields[i])).ToArray();
            if (columns.Length == 0) return (TableGuardReason.UnknownField, $"{fields[0]} (row 1)");
            if (columns.Length != fields.Length)
            {
                edit[2] = columns.Select(i => fields[i]).ToArray();
                var importableData = new string[count * columns.Length];
                for (var row = 0; row < count; row++)
                    for (var i = 0; i < columns.Length; i++)
                        importableData[row * columns.Length + i] = data[row * fields.Length + columns[i]];
                edit[4] = importableData;
            }
        }
        return null;
    }

    private static string DescribeIdentityChange(string[] fields, int nameColumn, string[]? missing, List<string[]> unmatched, int rowNumber)
    {
        if (fields.Length == 0) return $"NumberRecords (row {rowNumber})";
        var row = missing ?? unmatched[0];
        var idColumn = Array.IndexOf(fields, "ID");
        if (missing is not null)
        {
            // A matched copy still leaves any missing copies available for field-by-field comparison.
            var proposed = ClosestIdentity(missing, unmatched, nameColumn);
            if (proposed is not null)
            {
                var differences = Enumerable.Range(0, fields.Length).Where(i => missing[i] != proposed[i]).ToArray();
                if (differences.Length == 1 && differences[0] != idColumn)
                    return DescribeField(fields[differences[0]], fields, nameColumn, row, rowNumber);
            }
        }

        if (idColumn >= 0 && nameColumn >= 0 && fields[nameColumn] == "Name")
            return $"ID (Name={row[nameColumn]}, ID={row[idColumn]})";
        return DescribeField(fields[idColumn >= 0 ? idColumn : nameColumn], fields, nameColumn, row, rowNumber);
    }

    private static string DescribeField(string field, string[] identity, int nameColumn, string[] row, int rowNumber) =>
        RowName(row, nameColumn) is { Length: > 0 } name
            ? $"{field} ({identity[nameColumn]}={name})"
            : $"{field} (row {rowNumber})";

    private static string[]? ClosestIdentity(string[] row, IEnumerable<string[]> candidates, int nameColumn) =>
        candidates.MinBy(key => (RowName(key, nameColumn) != RowName(row, nameColumn),
            key.Where((value, index) => value != row[index]).Count()));

    private static string? RowName(string[] row, int nameColumn) => nameColumn < 0 ? null : row[nameColumn];

    private static string DescribeField(string field, string? name) =>
        string.IsNullOrEmpty(name) ? field : $"{field} (Name={name})";

    private static (TableGuardReason Reason, string? Field)? CheckNewUniformLoadSetAssignments(
        object? model, object receiver, RunGate run, string[] oldFields, string[] oldData, string[] fields, string[] data,
        List<int> addedOffsets, HashSet<string> readOnly)
    {
        const string uniqueName = "UniqueName";
        const string loadSet = "LoadSet";
        var areas = model is null ? null : ComSession.GuardRead(model, "cSapModel.AreaObj", [], run);
        object?[] names = [-1, null];
        if (areas is null || ComSession.GuardRead(areas, TablePolicy.AreaObjectNameList, names, run) is not 0)
            return (TableGuardReason.TrustedReadFailed, uniqueName);
        var areaNames = names[1] as string[] ?? [];
        if (!Equals(names[0], areaNames.Length) || areaNames.Any(string.IsNullOrWhiteSpace))
            return (TableGuardReason.TrustedReadFailed, uniqueName);
        var existingAreas = areaNames.ToHashSet(StringComparer.Ordinal);

        if (ReadEditingTable(receiver, TablePolicy.ShellUniformLoadSets, run) is not { } definitions)
            return (TableGuardReason.TrustedReadFailed, loadSet);
        var (definitionFields, _, definitionData) = definitions;
        var setNameColumn = Array.IndexOf(definitionFields, "Name");
        if (setNameColumn < 0 && definitionFields.Length != 0) return (TableGuardReason.TrustedReadFailed, loadSet);
        var existingSets = new HashSet<string>(StringComparer.Ordinal);
        for (var offset = 0; offset < definitionData.Length; offset += definitionFields.Length)
        {
            var name = definitionData[offset + setNameColumn];
            if (string.IsNullOrWhiteSpace(name)) return (TableGuardReason.TrustedReadFailed, loadSet);
            existingSets.Add(name); // A set can have several load-pattern rows.
        }

        var oldNameColumn = Array.IndexOf(oldFields, uniqueName);
        var assignedAreas = new HashSet<string>(StringComparer.Ordinal);
        for (var offset = 0; offset < oldData.Length; offset += oldFields.Length)
            assignedAreas.Add(oldData[offset + oldNameColumn]);

        var nameColumn = Array.IndexOf(fields, uniqueName);
        var setColumn = Array.IndexOf(fields, loadSet);
        var displayColumns = Enumerable.Range(0, fields.Length).Where(i => readOnly.Contains(fields[i])).ToArray();
        foreach (var offset in addedOffsets)
        {
            var name = data[offset + nameColumn];
            string Field(string field) => string.IsNullOrEmpty(name) ? field : $"{field} (UniqueName={name})";

            if (!existingAreas.Contains(name)) return (TableGuardReason.UnknownAreaObject, Field(uniqueName));
            if (!existingSets.Contains(data[offset + setColumn])) return (TableGuardReason.UnknownLoadSet, Field(loadSet));
            if (!assignedAreas.Add(name)) return (TableGuardReason.DuplicateAreaAssignment, Field(uniqueName));
            foreach (var column in displayColumns)
                if (!string.IsNullOrEmpty(data[offset + column])) return (TableGuardReason.NewRowInvalid, Field(fields[column]));
        }

        return null;
    }

    private static (TableGuardReason Reason, string? Field)? CheckNewGridLines(
        HashSet<string> systems, string[] oldFields, string[] oldData, string[] fields, string[] data, List<int> addedOffsets)
    {
        var nameColumn = Array.IndexOf(oldFields, "Name");
        var idColumn = Array.IndexOf(oldFields, "ID");

        var usedIds = new HashSet<(string Name, string Id)>();
        for (var offset = 0; offset < oldData.Length; offset += oldFields.Length)
            usedIds.Add((oldData[offset + nameColumn], oldData[offset + idColumn]));

        foreach (var offset in addedOffsets)
        {
            string? Value(string field)
            {
                var column = Array.IndexOf(fields, field);
                return column < 0 ? null : data[offset + column];
            }

            var name = Value("Name");
            if (name is null || !systems.Contains(name))
                return (TableGuardReason.UnknownGridSystem, DescribeField("Name", name));
            var lineType = Value("LineType");
            if (lineType is not ("X (Cartesian)" or "Y (Cartesian)" or "General (Cartesian)"))
                return Invalid("LineType");
            var id = Value("ID");
            if (string.IsNullOrEmpty(id)) return Invalid("ID");
            if (!usedIds.Add((name, id))) return (TableGuardReason.DuplicateGridLineId, DescribeField("ID", name));

            var ordinate = Value("Ordinate");
            if (lineType == "General (Cartesian)")
            {
                if (ordinate != "") return Invalid("Ordinate");
                if (!TryFinite(Value("X1"), out var x1)) return Invalid("X1");
                if (!TryFinite(Value("Y1"), out var y1)) return Invalid("Y1");
                if (!TryFinite(Value("X2"), out var x2)) return Invalid("X2");
                if (!TryFinite(Value("Y2"), out var y2)) return Invalid("Y2");
                if (x1 == x2 && y1 == y2) return Invalid("X2");
            }
            else if (!TryFinite(ordinate, out _))
                return Invalid("Ordinate");

            if (Value("BubbleLoc") is not ("Start" or "End" or "Both" or "None"))
                return Invalid("BubbleLoc");
            if (Value("Visible") is not ("Yes" or "No")) return Invalid("Visible");

            (TableGuardReason, string) Invalid(string field) => (TableGuardReason.NewRowInvalid, DescribeField(field, name));
        }

        return null;
    }

    private static bool TryFinite(string? value, out double number) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);

    private static TablePolicyRow? ReadTableSchema(object receiver, string key, RunGate run)
    {
        object?[] args = [key, 0, -1, null, null, null, null, null];
        if (ComSession.GuardRead(receiver, "cDatabaseTables.GetAllFieldsInTable", args, run) is not 0
            || args[3] is not string[] fields || args[7] is not bool[] importable
            || !Equals(args[2], fields.Length) || fields.Length != importable.Length
            || fields.Length == 0 || fields.Any(string.IsNullOrEmpty)
            || fields.Distinct(StringComparer.Ordinal).Count() != fields.Length)
            return null;
        var writable = fields.Where((field, index) => importable[index] && !field.EndsWith("GUID", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (writable.Length == 0) return null;
        var identity = writable.Where(field => field is "Name" or "UniqueName" or "ID" or "LoadPattern" or "LoadCase" or "Story" or "Mode").ToArray();
        return new TablePolicyRow(key, TableClass.Other, ApiFamily.Model, identity,
            fields.Except(writable, StringComparer.Ordinal).ToArray(),
            writable.Except(identity, StringComparer.Ordinal).ToArray());
    }

    private static (string[] Fields, int Count, string[] Data)? ReadEditingTable(object receiver, string key, RunGate run)
    {
        object?[] args = [key, "", 0, null, -1, null];
        if (ComSession.GuardRead(receiver, "cDatabaseTables.GetTableForEditingArray", args, run) is not 0
            || args[4] is not int count || count < 0)
            return null;

        // ETABS may leave either array unset when the editing table has no rows.
        var fields = args[3] as string[] ?? (count == 0 && args[3] is null ? [] : null);
        var data = args[5] as string[] ?? (count == 0 && args[5] is null ? [] : null);
        if (fields is null || data is null || (count > 0 && fields.Length == 0)
            || fields.Any(string.IsNullOrEmpty) || fields.Distinct(StringComparer.Ordinal).Count() != fields.Length
            || (long)count * fields.Length != data.Length)
            return null;
        return (fields, count, data);
    }

    private static int FindNullCell(string[] fields, string[] data, IReadOnlyList<string>? blankFields)
    {
        for (var i = 0; i < data.Length; i++)
            if (data[i] is null && blankFields?.Contains(fields[i % fields.Length], StringComparer.Ordinal) != true) return i;
        return -1;
    }

    private static IEnumerable<(int Offset, string[] Key)> Rows(string[] fields, string[] data, string[] identity)
    {
        var columns = identity.Select(f => Array.IndexOf(fields, f)).ToArray();
        for (var offset = 0; offset < data.Length; offset += fields.Length)
            yield return (offset, columns.Select(c => data[offset + c] ?? "").ToArray());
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
