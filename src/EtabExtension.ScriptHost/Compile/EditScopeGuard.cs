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

    internal static (TableGuardReason Reason, string? Field)? CheckTable(TablePolicyRow policy, object? model, object receiver, object?[] edit, RunGate run)
    {
        var uniformLoadSets = policy.TableClass == TableClass.UniformLoadSetAssignments;
        var gridLines = policy.TableClass == TableClass.GridLines;
        var blankFields = uniformLoadSets ? policy.ReadOnlyFields : null;
        object?[] before = [edit[0], "", 0, null, -1, null];
        if (ComSession.GuardRead(receiver, "cDatabaseTables.GetTableForEditingArray", before, run) is not 0)
            return (TableGuardReason.TrustedReadFailed, null);
        var oldData = before[5] as string[] ?? (uniformLoadSets && before[5] is null && before[4] is 0 ? [] : null);
        if (before[3] is not string[] oldFields || before[4] is not int oldCount || oldData is null
            || !HasTableShape(oldFields, oldCount, oldData) || FindNullCell(oldFields, oldData, blankFields) >= 0)
            return (TableGuardReason.TrustedReadFailed, null);
        var baselineFields = oldFields.ToHashSet(StringComparer.Ordinal);
        foreach (var field in policy.IdentityFields)
            if (!baselineFields.Contains(field)) return (TableGuardReason.TrustedReadFailed, field);
        if (edit[2] is not string[] fields || fields.Length == 0)
            return (TableGuardReason.RowIdentityChanged, "FieldsKeysIncluded");
        var known = policy.Fields.Concat(policy.IdentityFields).Concat(policy.ReadOnlyFields).ToHashSet(StringComparer.Ordinal);
        foreach (var field in fields)
            if (!known.Contains(field) || !baselineFields.Contains(field)) return (TableGuardReason.UnknownField, field);
        foreach (var field in oldFields)
            if (!known.Contains(field)) return (TableGuardReason.TrustedReadFailed, field);
        if (edit[3] is not int count || count < 0)
            return (TableGuardReason.RowIdentityChanged, "NumberRecords");
        if (edit[4] is not string[] data || (long)count * fields.Length != data.Length)
            return (TableGuardReason.RowIdentityChanged, "TableData");
        var duplicate = fields.GroupBy(f => f, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null) return (TableGuardReason.RowIdentityChanged, duplicate.Key);
        var readOnly = policy.ReadOnlyFields.ToHashSet(StringComparer.Ordinal);
        var required = policy.IdentityFields.Where(f => !readOnly.Contains(f)).ToArray();
        foreach (var field in required)
            if (!fields.Contains(field, StringComparer.Ordinal))
                return (TableGuardReason.RowIdentityChanged, oldCount == 0 ? field : $"{field} (row 1)");
        // CSI may return display-only columns. Check any the script sent against
        // the same trusted rows, then omit them from the actual setter call.
        var identity = required.Concat(fields.Where(readOnly.Contains)).ToArray();
        var addedCount = count - oldCount;
        var nameColumn = Array.FindIndex(identity, f => f is "Name" or "UniqueName" or "Material" or "LoadPattern");
        if (nameColumn < 0 && identity.Length > 0) nameColumn = 0;
        var nullCell = FindNullCell(fields, data, blankFields);
        var nullRowOffset = nullCell < 0 ? -1 : nullCell / fields.Length * fields.Length;

        var existing = new Dictionary<string[], int>(RowIdentityComparer.Instance);
        foreach (var (_, key) in Rows(oldFields, oldData, identity, uniformLoadSets))
            existing[key] = existing.GetValueOrDefault(key) + 1;

        List<int>? addedOffsets = policy.RowPolicy == TableRowPolicy.AddOnly && addedCount > 0
            && (!gridLines || addedCount <= MaxNewGridLines) ? [] : null;
        var unmatched = new List<string[]>();
        string[]? nullRow = null;
        foreach (var (offset, key) in Rows(fields, data, identity, uniformLoadSets))
        {
            if (offset == nullRowOffset) nullRow = key;
            var copies = existing.GetValueOrDefault(key);
            if (copies == 0)
            {
                unmatched.Add(key);
                addedOffsets?.Add(offset);
            }
            else
                existing[key] = copies - 1;
        }

        var missing = existing.FirstOrDefault(pair => pair.Value != 0).Key;
        if (missing is not null && policy.RowPolicy == TableRowPolicy.AddOnly)
        {
            // Unmatched proposed rows can be independent additions. Identify the missing trusted row directly.
            var idColumn = Array.IndexOf(identity, "ID");
            var field = idColumn >= 0 && nameColumn >= 0
                ? $"ID (Name={missing[nameColumn]}, ID={missing[idColumn]})"
                : DescribeIdentityChange(identity, nameColumn, missing, unmatched, 1);
            return (TableGuardReason.RowIdentityChanged, field);
        }

        if (nullRow is not null)
        {
            // Account for the other rows first so a null or changed Name can be traced to the trusted row.
            var original = existing.ContainsKey(nullRow) ? nullRow
                : ClosestIdentity(nullRow, existing.Where(pair => pair.Value != 0).Select(pair => pair.Key), nameColumn);
            return (TableGuardReason.RowIdentityChanged, DescribeField(fields[nullCell % fields.Length],
                identity, nameColumn, original ?? nullRow, nullRowOffset / fields.Length + 1));
        }

        if (missing is not null || (addedCount != 0 && policy.RowPolicy != TableRowPolicy.AddOnly))
            return (TableGuardReason.RowIdentityChanged, DescribeIdentityChange(identity, nameColumn, missing, unmatched,
                Math.Min(oldCount, count) + 1));
        if (gridLines && addedCount > MaxNewGridLines)
            return (TableGuardReason.NewRowLimitExceeded, null);
        if (addedOffsets is not null && gridLines)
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
        if (addedOffsets is not null && uniformLoadSets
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
        if (missing is not null)
        {
            // A matched copy still leaves any missing copies available for field-by-field comparison.
            var proposed = ClosestIdentity(missing, unmatched, nameColumn);
            if (proposed is not null)
            {
                if (nameColumn >= 0 && proposed[nameColumn] != row[nameColumn])
                    return DescribeField(fields[nameColumn], fields, nameColumn, row, rowNumber);
                for (var i = 0; i < fields.Length; i++)
                    if (missing[i] != proposed[i]) return DescribeField(fields[i], fields, nameColumn, row, rowNumber);
            }
        }

        return DescribeField(fields[nameColumn], fields, nameColumn, row, rowNumber);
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

        object?[] definitions = [TablePolicy.ShellUniformLoadSets, "", 0, null, -1, null];
        if (ComSession.GuardRead(receiver, "cDatabaseTables.GetTableForEditingArray", definitions, run) is not 0
            || definitions[3] is not string[] definitionFields || definitions[4] is not int definitionCount
            || definitions[5] is not string[] definitionData || !HasTableShape(definitionFields, definitionCount, definitionData))
            return (TableGuardReason.TrustedReadFailed, loadSet);
        var setNameColumn = Array.IndexOf(definitionFields, "Name");
        if (setNameColumn < 0) return (TableGuardReason.TrustedReadFailed, loadSet);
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
        if (nameColumn < 0) return (TableGuardReason.TrustedReadFailed, "Name");
        if (idColumn < 0) return (TableGuardReason.TrustedReadFailed, "ID");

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

    private static bool HasTableShape(string[] fields, int count, string[] data) =>
        count >= 0 && fields.Length > 0 && fields.All(f => !string.IsNullOrEmpty(f))
        && fields.Distinct(StringComparer.Ordinal).Count() == fields.Length
        && (long)count * fields.Length == data.Length;

    private static int FindNullCell(string[] fields, string[] data, IReadOnlyList<string>? blankFields)
    {
        for (var i = 0; i < data.Length; i++)
            if (data[i] is null && blankFields?.Contains(fields[i % fields.Length], StringComparer.Ordinal) != true) return i;
        return -1;
    }

    private static IEnumerable<(int Offset, string[] Key)> Rows(string[] fields, string[] data, string[] identity, bool normalizeBlanks)
    {
        var columns = identity.Select(f => Array.IndexOf(fields, f)).ToArray();
        for (var offset = 0; offset < data.Length; offset += fields.Length)
            yield return (offset, columns.Select(c => normalizeBlanks ? data[offset + c] ?? "" : data[offset + c]).ToArray());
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
