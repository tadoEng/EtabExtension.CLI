// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Frozen;
using System.Text.Json;
using EtabExtension.ScriptHost.Contract;
using Microsoft.CodeAnalysis;

namespace EtabExtension.ScriptHost.Compile;

/// <summary>ETABS member metadata. Admission is decided by the deny rules.</summary>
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

    internal MemberPolicyRow Resolve(ISymbol member)
    {
        var derived = Describe(member);
        return Find(derived.Member) is { Access: not null, Returns: not null } row
            && row == derived ? row : derived;
    }

    internal static MemberPolicyRow Describe(ISymbol member)
    {
        var owner = member.ContainingType.Name;
        var name = member.Name;
        var key = owner + "." + name;
        var family = ApiFamilies.OfMember(key);
        var access = member is IPropertySymbol
            || name.StartsWith("Get", StringComparison.Ordinal)
            || name.StartsWith("Count", StringComparison.Ordinal)
            || name is "IsSpringCoupled" or "TreeIsUpdateSuspended" or "VerifyPassed" or "VerifySections"
            || owner is "cAnalysisResults" or "cAnalysisResultsSetup" or "cDesignForces" or "cDesignResults"
            || owner == "cDatabaseTables" && (name.EndsWith("SelectedForDisplay", StringComparison.Ordinal)
                || name == "SetOutputOptionsForDisplay")
            ? MemberAccess.Read : MemberAccess.Write;
        var returns = PolicyGenerator.ReturnKind(member) switch
        {
            "void" => ReturnClass.Void,
            "int" when !name.StartsWith("Count", StringComparison.Ordinal) && !HasUndocumentedStatus(key) => ReturnClass.CsiStatus,
            _ => ReturnClass.Data,
        };
        var effect = ApiFamilies.IsViewRefresh(key) ? EffectClass.ViewOnly
            : key == "cAnalyze.RunAnalysis" ? EffectClass.Analysis : EffectClass.ModelData;
        return new MemberPolicyRow(key, family, effect, access, returns);
    }

    // Cardex documents only Int32 for these existing calls. Keep their established data-return contract.
    private static bool HasUndocumentedStatus(string key) => key is
        "cAreaObj.GetDesignOrientation" or "cAreaObj.GetProperty" or "cAreaObj.SetGroupAssign"
        or "cCaseResponseSpectrum.GetEccentricity" or "cCaseResponseSpectrum.GetLoads"
        or "cCaseResponseSpectrum.SetEccentricity" or "cCaseResponseSpectrum.SetLoads"
        or "cFrameObj.GetDesignOrientation" or "cPropMaterial.GetTypeOAPI";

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

/// <summary>Family, access, and return metadata for a member.</summary>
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
