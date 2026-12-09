// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Frozen;
using System.Text.Json;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Compile;

/// <summary>
/// The reviewed table-key / editable-field → build-family map (CM1-L2). Read at run time by the table guard of
/// <see cref="Receipts"/>, which checks the ACTUAL key and fields in the entry receipt. With an empty file no table edit passes.
/// </summary>
public sealed class TablePolicy
{
    public const string SchemaId = "scripthost.table-policy.v1";
    public const string ResourceName = "table-policy.v23.json";

    private readonly FrozenDictionary<string, TablePolicyRow> rows;

    private TablePolicy(FrozenDictionary<string, TablePolicyRow> rows, int keyCount, int fieldCount, string sha256)
    {
        this.rows = rows;
        KeyCount = keyCount;
        FieldCount = fieldCount;
        Sha256 = sha256;
    }

    public int KeyCount { get; }

    public int FieldCount { get; }

    public string Sha256 { get; }

    public IEnumerable<TablePolicyRow> Rows => rows.Values;

    public TablePolicyRow? Find(string tableKey) => rows.TryGetValue(tableKey, out var r) ? r : null;

    public static TablePolicy Committed { get; } = Load(PolicyResources.Read(ResourceName));

    public static TablePolicy Load(byte[] json)
    {
        var doc = JsonSerializer.Deserialize<TablePolicyFile>(json, Json.Strict)
            ?? throw new InvalidDataException("table policy: empty");
        if (doc.Schema != SchemaId) throw new InvalidDataException($"table policy: schema must be {SchemaId}");
        if (doc.KeyCount != doc.Tables.Count) throw new InvalidDataException($"table policy: keyCount {doc.KeyCount} != {doc.Tables.Count} tables");
        var fields = doc.Tables.Sum(t => t.Fields.Count);
        if (doc.FieldCount != fields) throw new InvalidDataException($"table policy: fieldCount {doc.FieldCount} != {fields} fields");
        var map = new Dictionary<string, TablePolicyRow>(StringComparer.Ordinal);
        foreach (var t in doc.Tables)
        {
            if (t.Fields.Count == 0) throw new InvalidDataException($"table policy: {t.TableKey} has no fields");
            if (t.Fields.Distinct(StringComparer.Ordinal).Count() != t.Fields.Count) throw new InvalidDataException($"table policy: {t.TableKey} repeats a field");
            if (SymbolPolicy.NeverWritable.Contains(t.Family)) throw new InvalidDataException($"table policy: {t.TableKey} maps to a never-writable family");
            if (t.RowPolicy == TableRowPolicy.AddOnly && t.TableKey != "Grid Definitions - Grid Lines")
                throw new InvalidDataException($"table policy: {t.TableKey} cannot admit new rows");
            if (!map.TryAdd(t.TableKey, t)) throw new InvalidDataException($"table policy: duplicate key {t.TableKey}");
        }
        return new TablePolicy(map.ToFrozenDictionary(StringComparer.Ordinal), doc.KeyCount, doc.FieldCount, Json.Sha256Hex(json));
    }
}

public enum TableRowPolicy
{
    ExistingRowsOnly,
    AddOnly,
}

public sealed record TablePolicyRow(string TableKey, ApiFamily Family, IReadOnlyList<string> Fields,
    TableRowPolicy RowPolicy = TableRowPolicy.ExistingRowsOnly);

public sealed record TablePolicyFile(string Schema, string EtabsApi, int KeyCount, int FieldCount, IReadOnlyList<TablePolicyRow> Tables);
