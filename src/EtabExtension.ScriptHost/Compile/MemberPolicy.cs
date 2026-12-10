// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Frozen;
using System.Text.Json;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Compile;

/// <summary>
/// One REVIEWED row per callable ETABSv1 member (CM1-L1, CM1-L4). The callable set IS the reviewed set:
/// a member without a row, with an unreviewed effect, or without an
/// access or return class is refused before attach. A status is never inferred from <c>Int32</c>.
/// </summary>
public sealed class MemberPolicy
{
    public const string SchemaId = "scripthost.member-policy.v1";
    public const string ResourceName = "member-policy.v23.json";

    private readonly FrozenDictionary<string, MemberPolicyRow> rows;

    private MemberPolicy(FrozenDictionary<string, MemberPolicyRow> rows, int declaredRowCount, string sha256)
    {
        this.rows = rows;
        DeclaredRowCount = declaredRowCount;
        Sha256 = sha256;
    }

    public int DeclaredRowCount { get; }

    public int RowCount => rows.Count;

    public string Sha256 { get; }

    public IEnumerable<MemberPolicyRow> Rows => rows.Values;

    /// <summary>Model data and the exact reviewed analysis and viewport operations.</summary>
    public static bool IsCallableEffect(MemberPolicyRow row) => ApiFamilies.IsViewRefresh(row.Member)
        ? row is { Effect: EffectClass.ViewOnly, Family: ApiFamily.Application,
            Access: MemberAccess.Write, Returns: ReturnClass.CsiStatus }
        : row.Effect == EffectClass.ModelData
            || row is { Member: "cAnalyze.RunAnalysis", Family: ApiFamily.Analysis,
                Effect: EffectClass.Analysis, Access: MemberAccess.Write, Returns: ReturnClass.CsiStatus };

    public MemberPolicyRow? Find(string member) => rows.TryGetValue(member, out var r) ? r : null;

    public static MemberPolicy Committed { get; } = Load(PolicyResources.Read(ResourceName));

    /// <summary>Loads and checks a policy file; a malformed file fails closed (throws).</summary>
    public static MemberPolicy Load(byte[] json)
    {
        var doc = JsonSerializer.Deserialize<MemberPolicyFile>(json, Json.Strict)
            ?? throw new InvalidDataException("member policy: empty");
        if (doc.Schema != SchemaId) throw new InvalidDataException($"member policy: schema must be {SchemaId}");
        if (doc.RowCount != doc.Rows.Count) throw new InvalidDataException($"member policy: rowCount {doc.RowCount} != {doc.Rows.Count} rows");
        var map = new Dictionary<string, MemberPolicyRow>(StringComparer.Ordinal);
        foreach (var row in doc.Rows)
        {
            if (!map.TryAdd(row.Member, row)) throw new InvalidDataException($"member policy: duplicate row {row.Member}");
        }
        return new MemberPolicy(map.ToFrozenDictionary(StringComparer.Ordinal), doc.RowCount, Json.Sha256Hex(json));
    }

    /// <summary>Builds an in-memory policy (tests and the generator).</summary>
    public static MemberPolicy FromRows(IEnumerable<MemberPolicyRow> rows)
    {
        var list = rows.ToList();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new MemberPolicyFile(SchemaId, string.Empty, list.Count, list), Json.Pretty);
        return Load(bytes);
    }
}

/// <summary>A reviewed row. <see cref="Access"/> and <see cref="Returns"/> are nullable only so that an
/// incomplete row can be represented and REFUSED (T24); the committed file has both on every row.</summary>
public sealed record MemberPolicyRow(string Member, ApiFamily Family, EffectClass Effect, MemberAccess? Access, ReturnClass? Returns);

public sealed record MemberPolicyFile(string Schema, string EtabsApi, int RowCount, IReadOnlyList<MemberPolicyRow> Rows);

/// <summary>Reads the committed policy files embedded in the ScriptHost assembly.</summary>
public static class PolicyResources
{
    public static byte[] Read(string name)
    {
        using var s = typeof(PolicyResources).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException($"missing embedded policy {name}");
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }
}
