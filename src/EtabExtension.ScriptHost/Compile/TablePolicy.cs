// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Frozen;
using System.Text.Json;
using System.Text.RegularExpressions;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Compile;

/// <summary>
/// Table deny rules and known editing shapes from the ETABS field inventory.
/// </summary>
public sealed class TablePolicy
{
    public const string SchemaId = "scripthost.table-policy.v2";
    public const string ResourceName = "table-policy.v23.json";
    internal const string GridSystemNameList = "cGridSys.GetNameList";
    internal const string AreaObjectNameList = "cAreaObj.GetNameList";
    internal const string UniformLoadSetAssignments = "Area Load Assignments - Uniform Load Sets";
    internal const string ShellUniformLoadSets = "Shell Uniform Load Sets";

    private readonly FrozenDictionary<string, TablePolicyRow> rows;
    private readonly FrozenSet<string> deniedKeys;
    private readonly IReadOnlyList<string> deniedPrefixes;
    private readonly IReadOnlyList<Regex> deniedPatterns;

    private TablePolicy(FrozenDictionary<string, TablePolicyRow> rows, TablePolicyFile doc, string sha256)
    {
        this.rows = rows;
        ClosedKeyCount = doc.ClosedTables.Count;
        FieldCount = doc.FieldCount;
        deniedKeys = doc.DeniedKeys.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        deniedPrefixes = doc.DeniedPrefixes;
        deniedPatterns = doc.DeniedPatterns.Select(pattern => new Regex(pattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)).ToArray();
        Sha256 = sha256;
    }

    public int KeyCount => rows.Count;

    public int ClosedKeyCount { get; }

    public int FieldCount { get; }

    public string Sha256 { get; }

    public IEnumerable<TablePolicyRow> Rows => rows.Values;

    public TablePolicyRow? Find(string tableKey) => rows.TryGetValue(tableKey, out var r) ? r : null;

    public bool IsDenied(string tableKey)
    {
        var key = tableKey.Trim();
        return deniedKeys.Contains(key) || deniedPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            || deniedPatterns.Any(pattern => pattern.IsMatch(key));
    }

    public static TablePolicy Committed { get; } = Load(PolicyResources.Read(ResourceName));

    public static TablePolicy Load(byte[] json)
    {
        var doc = JsonSerializer.Deserialize<TablePolicyFile>(json, Json.Strict)
            ?? throw new InvalidDataException("table policy: empty");
        if (doc.Schema != SchemaId) throw new InvalidDataException($"table policy: schema must be {SchemaId}");
        if (doc.KeyCount != doc.Tables.Count) throw new InvalidDataException($"table policy: keyCount {doc.KeyCount} != {doc.Tables.Count} tables");
        var fields = doc.Tables.Sum(t => t.Fields.Count);
        if (doc.FieldCount != fields) throw new InvalidDataException($"table policy: fieldCount {doc.FieldCount} != {fields} fields");
        var map = new Dictionary<string, TablePolicyRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in doc.Tables)
        {
            if (string.IsNullOrEmpty(t.TableKey)) throw new InvalidDataException("table policy: empty table key");
            foreach (var list in new[] { t.Fields, t.IdentityFields, t.ReadOnlyFields })
                if (list.Any(string.IsNullOrEmpty) || list.Distinct(StringComparer.Ordinal).Count() != list.Count)
                    throw new InvalidDataException($"table policy: {t.TableKey} has an empty or repeated field");
            if (t.Fields.Intersect(t.IdentityFields.Concat(t.ReadOnlyFields), StringComparer.Ordinal).Any()
                || t.Fields.Any(f => f.EndsWith("GUID", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"table policy: {t.TableKey} has an editable identity or read-only field");
            if (t.IdentityFields.Intersect(t.ReadOnlyFields, StringComparer.Ordinal).Any())
                throw new InvalidDataException($"table policy: {t.TableKey} has a read-only identity field");
            if (SymbolPolicy.NeverWritable.Contains(t.Family)) throw new InvalidDataException($"table policy: {t.TableKey} maps to a never-writable family");
            if ((t.TableClass == TableClass.GridLines) != (t.TableKey == "Grid Definitions - Grid Lines")
                || (t.TableClass == TableClass.GridLines && t.Family != ApiFamily.Grid))
                throw new InvalidDataException($"table policy: {t.TableKey} has an invalid grid policy");
            if (t.GridSystemSource != (t.TableClass == TableClass.GridLines ? GridSystemNameList : null))
                throw new InvalidDataException($"table policy: {t.TableKey} has an invalid grid system source");
            if ((t.TableClass == TableClass.UniformLoadSetAssignments) != (t.TableKey == UniformLoadSetAssignments)
                || (t.TableClass == TableClass.UniformLoadSetAssignments && (t.Family != ApiFamily.AreaObject
                    || !t.IdentityFields.SequenceEqual(["UniqueName", "LoadSet"], StringComparer.Ordinal)
                    || !t.ReadOnlyFields.SequenceEqual(["Story", "Label"], StringComparer.Ordinal) || t.Fields.Count != 0)))
                throw new InvalidDataException($"table policy: {t.TableKey} has an invalid uniform load set assignment policy");
            if (!map.TryAdd(t.TableKey, t)) throw new InvalidDataException($"table policy: duplicate key {t.TableKey}");
        }
        var closed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in doc.ClosedTables)
            if (string.IsNullOrEmpty(key) || map.ContainsKey(key) || !closed.Add(key))
                throw new InvalidDataException($"table policy: invalid or repeated closed key {key}");
        return new TablePolicy(map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase), doc, Json.Sha256Hex(json));
    }
}

public enum TableClass
{
    Definitions,
    Assignments,
    GridLines,
    UniformLoadSetAssignments,
    Other,
}

public sealed record TablePolicyRow(string TableKey, TableClass TableClass, ApiFamily Family,
    IReadOnlyList<string> IdentityFields, IReadOnlyList<string> ReadOnlyFields, IReadOnlyList<string> Fields,
    string? GridSystemSource = null);

public sealed record TablePolicyFile(string Schema, string EtabsApi, string InventorySha256, int KeyCount, int FieldCount,
    IReadOnlyList<string> DeniedKeys, IReadOnlyList<string> DeniedPrefixes, IReadOnlyList<string> DeniedPatterns,
    IReadOnlyList<TablePolicyRow> Tables, IReadOnlyList<string> ClosedTables);
