// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Frozen;

namespace EtabExtension.ScriptHost.Compile;

/// <summary>
/// Every counted table of the CM-1 card (§6.2, §6.3) lives here, with its count beside it (I-8).
/// The test <c>the_policy_counts_are_pinned</c> pins each count; a row deleted without its count fails it.
/// This is defence in depth, NOT a containment boundary (spec §5.0).
/// </summary>
public static class SymbolPolicy
{
    // ---- §6.2: outside ETABSv1 ----

    /// <summary>
    /// BCL types a script may name, by namespace-qualified name WITHOUT generic arity: one entry covers
    /// every arity (<c>Func</c>, <c>Action</c>, <c>ValueTuple</c>, <c>IComparable</c>/<c>IComparable&lt;T&gt;</c>).
    /// A type nested in an allowed type is allowed with it (e.g. <c>StringBuilder.AppendInterpolatedStringHandler</c>).
    /// </summary>
    public static readonly string[] AllowedBclTypes =
    [
        // System (40)
        "System.Object", "System.String", "System.Boolean", "System.Char", "System.Byte", "System.SByte",
        "System.Int16", "System.UInt16", "System.Int32", "System.UInt32", "System.Int64", "System.UInt64",
        "System.Single", "System.Double", "System.Decimal", "System.Void", "System.Enum", "System.Array",
        "System.Nullable", "System.ValueTuple", "System.Math", "System.MathF", "System.Convert", "System.Exception",
        "System.InvalidOperationException", "System.ArgumentException", "System.FormatException", "System.Func",
        "System.Action", "System.Predicate", "System.Comparison", "System.IComparable", "System.IEquatable",
        "System.IFormattable", "System.IFormatProvider", "System.IDisposable", "System.StringComparison",
        "System.StringComparer", "System.Index", "System.Range",
        // System.Text (1)
        "System.Text.StringBuilder",
        // System.Text.Json (3): immutable JSON values, properties and their enumerators
        "System.Text.Json.JsonElement", "System.Text.Json.JsonProperty", "System.Text.Json.JsonValueKind",
        // System.Globalization (2)
        "System.Globalization.CultureInfo", "System.Globalization.NumberStyles",
        // System.Collections (2)
        "System.Collections.IEnumerable", "System.Collections.IEnumerator",
        // System.Runtime.CompilerServices (1)
        "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler",
        // System.Linq (4)
        "System.Linq.Enumerable", "System.Linq.IGrouping", "System.Linq.IOrderedEnumerable", "System.Linq.ILookup",
    ];
    public const int AllowedBclTypesCount = 53;

    public static readonly string[] AllowedBclNamespaces = ["System.Collections.Generic"];
    public const int AllowedBclNamespacesCount = 1;

    /// <summary>Members of allowed BCL types that are still denied, with their family.</summary>
    public static readonly (string Member, DenyFamily Family)[] DeniedBclMembers =
    [
        ("System.Object.GetType", DenyFamily.Reflection),
    ];
    public const int DeniedBclMembersCount = 1;

    /// <summary>The ONLY host types a script may name (the API assembly); <c>__Observe</c> is not one of them.</summary>
    public static readonly string[] AllowedHostTypes =
    [
        "EtabExtension.ScriptHost.Api.HostGlobals",
        "EtabExtension.ScriptHost.Api.ScriptLog",
        "EtabExtension.ScriptHost.Api.ScriptChecks",
        "EtabExtension.ScriptHost.Api.ScriptCheckFailed",
        "EtabExtension.ScriptHost.Api.ScriptInput",
        "EtabExtension.ScriptHost.Api.InputColumn",
        "EtabExtension.ScriptHost.Api.InputSlab",
    ];
    public const int AllowedHostTypesCount = 7;

    /// <summary>Denied syntax and the family each is reported under.</summary>
    public static readonly (DeniedSyntaxKind Kind, DenyFamily Family)[] DeniedSyntax =
    [
        (DeniedSyntaxKind.Dynamic, DenyFamily.LateBinding),
        (DeniedSyntaxKind.Unsafe, DenyFamily.Syntax),
        (DeniedSyntaxKind.PointerType, DenyFamily.Syntax),
        (DeniedSyntaxKind.Fixed, DenyFamily.Syntax),
        (DeniedSyntaxKind.Stackalloc, DenyFamily.Syntax),
        (DeniedSyntaxKind.Extern, DenyFamily.Interop),
        (DeniedSyntaxKind.Attribute, DenyFamily.Interop),
        (DeniedSyntaxKind.ReferenceDirective, DenyFamily.Syntax),
        (DeniedSyntaxKind.LoadDirective, DenyFamily.Syntax),
        (DeniedSyntaxKind.Await, DenyFamily.Threading),
        (DeniedSyntaxKind.Lock, DenyFamily.Threading),
        (DeniedSyntaxKind.Finalizer, DenyFamily.Syntax),
    ];
    public const int DeniedSyntaxCount = 12;

    /// <summary>
    /// The family of a non-allowed BCL type, by exact type first, then by namespace prefix (§6.2).
    /// Anything that matches neither is <see cref="DenyFamily.Other"/>.
    /// </summary>
    public static readonly (string Type, DenyFamily Family)[] DeniedTypeFamilies =
    [
        ("System.Type", DenyFamily.Reflection),
        ("System.Activator", DenyFamily.Reflection),
        ("System.Environment", DenyFamily.Environment),
        ("System.AppDomain", DenyFamily.Environment),
        ("System.GC", DenyFamily.Environment),
        ("System.Runtime.CompilerServices.Unsafe", DenyFamily.Interop),
    ];

    public static readonly (string NamespacePrefix, DenyFamily Family)[] DeniedNamespaceFamilies =
    [
        ("System.IO", DenyFamily.FileSystem),
        ("System.Reflection", DenyFamily.Reflection),
        ("System.Diagnostics", DenyFamily.Process),
        ("System.Threading", DenyFamily.Threading),
        ("System.Net", DenyFamily.Network),
        ("System.Runtime.InteropServices", DenyFamily.Interop),
        ("Microsoft.Win32", DenyFamily.Environment),
    ];

    // ---- §6.3: ETABSv1 ----

    /// <summary>Every member of these types and every expression OF these types is denied.</summary>
    public static readonly (string Type, DenyFamily Family)[] DeniedEtabsTypes =
    [
        ("cFile", DenyFamily.EtabsFile),
        ("cOAPI", DenyFamily.EtabsApplication),
        ("cHelper", DenyFamily.EtabsApplication),
        ("Helper", DenyFamily.EtabsApplication),
        ("cPluginCallback", DenyFamily.EtabsApplication),
        ("cPluginContract", DenyFamily.EtabsApplication),
    ];
    public const int DeniedEtabsTypesCount = 6;

    /// <summary>Single members denied by documented effect; the family follows the EFFECT (CM1-L1).</summary>
    public static readonly (string Member, DenyFamily Family)[] DeniedEtabsMembers =
    [
        ("cSapModel.InitializeNewModel", DenyFamily.EtabsFile),
        ("cSapModel.SetPresentUnits_2", DenyFamily.EtabsUnits),
        ("cAnalyze.CreateAnalysisModel", DenyFamily.EtabsAnalysisRun),
        ("cAnalyze.DeleteResults", DenyFamily.EtabsAnalysisRun),
        ("cAnalyze.MergeAnalysisResults", DenyFamily.EtabsAnalysisRun),
        ("cAnalyze.ModifyUndeformedGeometry", DenyFamily.EtabsAnalysisRun),
        ("cAnalyze.ModifyUndeformedGeometryModeShape", DenyFamily.EtabsAnalysisRun),
        ("cDatabaseTables.GetTableForDisplayCSVFile", DenyFamily.EtabsFile),
        ("cDatabaseTables.GetTableForEditingCSVFile", DenyFamily.EtabsFile),
        ("cDatabaseTables.SetTableForEditingCSVFile", DenyFamily.EtabsFile),
        ("cDatabaseTables.ShowTablesInExcel", DenyFamily.EtabsExternalExecution),
        ("cPropFrame.ImportProp", DenyFamily.EtabsFile),
        ("cSapModel.SetModelIsLocked", DenyFamily.EtabsModelLock),
        ("cAnalyze.SetActiveDOF", DenyFamily.EtabsAnalysisRun),
        ("cAnalyze.SetDesignResponseOption", DenyFamily.EtabsAnalysisRun),
        ("cSapModel.SetMergeTol", DenyFamily.EtabsOptions),
        ("cSapModel.SetProjectInfo", DenyFamily.EtabsOptions),
        ("cSapModel.TreeSuspendUpdateData", DenyFamily.EtabsOptions),
        ("cSapModel.TreeResumeUpdateData", DenyFamily.EtabsOptions),
        ("cOptions.SetDefaultFunctionFolder", DenyFamily.EtabsOptions),
        ("cLoadCases.SetDesignType", DenyFamily.EtabsDesign),
        ("cFrameObj.SetDesignProcedure", DenyFamily.EtabsDesign),
        ("cEditGeneral.Move", DenyFamily.EtabsModelMutation),
        ("cEditArea.MergeToCreateUserMesh", DenyFamily.EtabsModelMutation),
        ("cLoadCases.Delete", DenyFamily.EtabsModelMutation),
        ("cGridSys.Delete", DenyFamily.EtabsModelMutation),
        ("cDatabaseTables.SetTableForEditingCSVString", DenyFamily.EtabsTableEditing),
    ];
    public const int DeniedEtabsMembersCount = 27;

    private static readonly FrozenSet<string> RestrictedMutationInterfaces = new[]
    {
        "cPropAreaSpring", "cPropLineSpring", "cPropPointSpring", "cPropLink", "cPropTendon",
        "cLinkObj", "cTendonObj", "cConstraint", "cGenDispl", "cSectionCut", "cTower",
    }.ToFrozenSet(StringComparer.Ordinal);

    internal const string ExistingModelUnlock = "cSapModel.SetModelIsLocked";

    internal static DenyFamily? EtabsDenial(string owner, string name, MemberAccess? access, bool unlock = false)
    {
        if (DeniedEtabsTypeMap.TryGetValue(owner, out var typeFamily)) return typeFamily;
        var member = owner + "." + name;
        if (DeniedEtabsMemberMap.TryGetValue(member, out var memberFamily)
            && !(unlock && member == ExistingModelUnlock)) return memberFamily;
        if (owner == "cAnalyze" && name.StartsWith("SetSolverOption", StringComparison.Ordinal))
            return DenyFamily.EtabsAnalysisRun;
        if (owner == "cCombo" && name.StartsWith("AddDesignDefaultCombos", StringComparison.Ordinal))
            return DenyFamily.EtabsDesign;
        if (access != MemberAccess.Write) return null;
        if (ApiFamilies.Of(owner) == ApiFamily.Design) return DenyFamily.EtabsDesign;
        if (owner == "cSelect" || (name.StartsWith("Set", StringComparison.Ordinal) && name.Contains("Selected", StringComparison.Ordinal)))
            return DenyFamily.EtabsSelection;
        if (name.StartsWith("SetGUID", StringComparison.OrdinalIgnoreCase) || RestrictedMutationInterfaces.Contains(owner))
            return DenyFamily.EtabsModelMutation;
        return null;
    }

    /// <summary>The ETABS deny families of the generated manifest.</summary>
    public static readonly DenyFamily[] EtabsManifestFamilies =
    [
        DenyFamily.EtabsFile, DenyFamily.EtabsApplication, DenyFamily.EtabsDesign, DenyFamily.EtabsAnalysisRun,
        DenyFamily.EtabsModelLock, DenyFamily.EtabsUnits, DenyFamily.EtabsExternalExecution,
        DenyFamily.EtabsOptions, DenyFamily.EtabsSelection, DenyFamily.EtabsModelMutation, DenyFamily.EtabsTableEditing,
    ];
    public const int EtabsManifestFamiliesCount = 11;

    public const int DenyFamiliesCount = 23;
    public const int TableGuardReasonsCount = 13;
    public const int ApiFamiliesCount = 27;
    public const int EtabsInterfacesCount = 143;
    public const int EffectClassesCount = 9;
    public const int ReturnClassesCount = 3;

    /// <summary>API families that can never be in a request's <c>writeFamilies</c> (bad request).</summary>
    public static readonly ApiFamily[] NeverWritable =
        [ApiFamily.Design];

    /// <summary>The host's own COM surface (§6): the ONLY members the run pipeline (CM-1c) may dispatch.</summary>
    public static readonly string[] HostComMembers =
    [
        "Helper..ctor",
        "cHelper.GetObjectProcess",
        "cOAPI.SapModel",
        "cSapModel.GetModelFilename",
        "cSapModel.GetPresentUnits_2",
        "cSapModel.SetPresentUnits_2",
        "cSapModel.GetModelIsLocked",
        "cSapModel.DatabaseTables",
        "cDatabaseTables.CancelTableEditing",
    ];
    public const int HostComMembersCount = 9;

    // ---- lookups ----

    internal static readonly FrozenSet<string> AllowedBclTypeSet = AllowedBclTypes.ToFrozenSet(StringComparer.Ordinal);
    internal static readonly FrozenSet<string> AllowedHostTypeSet = AllowedHostTypes.ToFrozenSet(StringComparer.Ordinal);
    internal static readonly FrozenDictionary<string, DenyFamily> DeniedEtabsTypeMap =
        DeniedEtabsTypes.ToFrozenDictionary(x => x.Type, x => x.Family, StringComparer.Ordinal);
    internal static readonly FrozenDictionary<string, DenyFamily> DeniedEtabsMemberMap =
        DeniedEtabsMembers.ToFrozenDictionary(x => x.Member, x => x.Family, StringComparer.Ordinal);
    internal static readonly FrozenDictionary<string, DenyFamily> DeniedBclMemberMap =
        DeniedBclMembers.ToFrozenDictionary(x => x.Member, x => x.Family, StringComparer.Ordinal);
    internal static readonly FrozenDictionary<DeniedSyntaxKind, DenyFamily> DeniedSyntaxMap =
        DeniedSyntax.ToFrozenDictionary(x => x.Kind, x => x.Family);

    /// <summary>The §6.2 family of a type that is not allowed, from its namespace-qualified name.</summary>
    public static DenyFamily FamilyOfBclName(string qualifiedName)
    {
        foreach (var (type, family) in DeniedTypeFamilies)
        {
            if (qualifiedName == type) return family;
        }
        foreach (var (prefix, family) in DeniedNamespaceFamilies)
        {
            if (qualifiedName == prefix || qualifiedName.StartsWith(prefix + ".", StringComparison.Ordinal)) return family;
        }
        return DenyFamily.Other;
    }
}
