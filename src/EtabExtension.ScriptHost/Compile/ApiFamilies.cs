// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Frozen;

namespace EtabExtension.ScriptHost.Compile;

/// <summary>
/// EVERY ETABSv1 interface (ETABS 23: 143) in exactly one of the 26 API families (CM-1 card §6.3).
/// Reviewed by hand from the interface names; <c>tools/gen-scripthost-policy.ps1</c> lists any interface of a
/// newer DLL that is missing here, and an interface with no family uses the conservative <c>model</c> family.
/// </summary>
public static class ApiFamilies
{
    public static readonly (ApiFamily Family, string[] Interfaces)[] Table =
    [
        (ApiFamily.Story, ["cStory", "cTower"]),
        (ApiFamily.Grid, ["cGridSys", "cGenRefLine"]),
        (ApiFamily.Material, ["cPropMaterial", "cPropMaterialTD"]),
        (ApiFamily.FrameSection, ["cPropFrame", "cPropFrameSDShape"]),
        (ApiFamily.AreaProperty, ["cPropArea"]),
        (ApiFamily.OtherProperty, ["cPropAreaSpring", "cPropLineSpring", "cPropPointSpring", "cPropLink", "cPropRebar", "cPropTendon", "cGenDispl", "cSectionCut"]),
        (ApiFamily.PointObject, ["cPointObj"]),
        (ApiFamily.FrameObject, ["cFrameObj"]),
        (ApiFamily.AreaObject, ["cAreaObj"]),
        (ApiFamily.LinkTendonObject, ["cLinkObj", "cTendonObj"]),
        (ApiFamily.Label, ["cPierLabel", "cSpandrelLabel"]),
        (ApiFamily.Diaphragm, ["cDiaphragm", "cConstraint"]),
        (ApiFamily.Group, ["cGroup"]),
        (ApiFamily.LoadPattern, ["cLoadPatterns", "cAutoSeismic", "cAutoWind", "cAutoWindBridge", "cPattern"]),
        (ApiFamily.LoadCase,
        [
            "cLoadCases", "cCaseBuckling", "cCaseDirectHistoryLinear", "cCaseDirectHistoryNonlinear", "cCaseHyperStatic",
            "cCaseModalEigen", "cCaseModalHistoryLinear", "cCaseModalHistoryNonlinear", "cCaseModalRitz",
            "cCaseResponseSpectrum", "cCaseStaticLinear", "cCaseStaticNonlinear", "cCaseStaticNonlinearStaged",
        ]),
        (ApiFamily.Function, ["cFunction", "cFunctionRS", "cFunctionTH"]),
        (ApiFamily.Combo, ["cCombo"]),
        (ApiFamily.Tables, ["cDatabaseTables"]),
        (ApiFamily.Select, ["cSelect"]),
        (ApiFamily.Edit, ["cEditArea", "cEditFrame", "cEditGeneral", "cEditPoint"]),
        (ApiFamily.View, ["cView", "cNamedDisplay", "cNamedSet"]),
        (ApiFamily.Options, ["cOptions"]),
        (ApiFamily.Results, ["cAnalysisResults", "cAnalysisResultsSetup"]),
        (ApiFamily.Analysis, ["cAnalyze", "cAreaElm", "cLineElm", "cLinkElm", "cPointElm"]),
        (ApiFamily.Design,
        [
            "cDesignCompositeBeam", "cDesignCompositeColumn", "cDesignConcrete", "cDesignConcreteShell", "cDesignConcreteSlab",
            "cDesignForces", "cDesignResults", "cDesignShearWall", "cDesignSteel", "cDesignStrip", "cDetailing",
            "cDCoACI318_08_IBC2009", "cDCoACI318_11", "cDCoACI318_14", "cDCoACI318_19", "cDCoACI318_25", "cDCoACI350_20",
            "cDCoAS_3600_09", "cDCoAS_3600_2018", "cDCoBS8110_97", "cDCoChinese_2010", "cDCoEurocode_2_2004",
            "cDCoEurocode_2_2023", "cDCoHong_Kong_CP_2013", "cDCoIndian_IS_456_2000", "cDCoItalianNTC2008C",
            "cDCoKDS1420_2022", "cDCoMexican_RCDF_2004", "cDCoMexican_RCDF_2017", "cDCompColAISC360_22",
            "cDCompColCSAS16_19", "cDCompColCSAS16_24", "cDCompColEurocode_4_2004", "cDCompColIS11384_2022",
            "cDCompColKDS143100_2022", "cDConcreteShellDesignRequest", "cDConcShellACI350_20", "cDConcShellEurocode_2_2004",
            "cDConcSlabACI318_14", "cDConcSlabACI318_19", "cDConcSlabACI318_25", "cDCoNZS_3101_2006", "cDCoSP63133302011",
            "cDCoTCVN5574_2018", "cDCoTS_500_2000", "cDCoTS_500_2000_R2018", "cDStAISC_ASD89", "cDStAISC_LRFD93",
            "cDStAISC360_05_IBC2006", "cDStAISC360_10", "cDStAISC360_16", "cDStAISC360_22", "cDStAustralian_AS4100_2020",
            "cDStAustralian_AS4100_98", "cDStBS5950_2000", "cDStCanadian_S16_09", "cDStCanadian_S16_14",
            "cDStCanadian_S16_19", "cDStCanadian_S16_24", "cDStChinese_2010", "cDStChinese_2018", "cDStEN1993_1_1_2005",
            "cDStEN1993_1_1_2022", "cDStEurocode_3_2005", "cDStIndian_IS_800_2007", "cDStItalianNTC2008S",
            "cDStItalianNTC2018S", "cDStKDS143100_2022", "cDStNewZealand_NZS3404_97", "cDStSP16_13330_2011",
            "cDStSP16_13330_2017",
        ]),
        (ApiFamily.Application, ["cSapModel", "cOAPI", "cHelper", "cFile", "cPluginCallback", "cPluginContract"]),
    ];

    private static readonly FrozenDictionary<string, ApiFamily> ByInterface =
        Table.SelectMany(row => row.Interfaces.Select(i => (i, row.Family)))
             .ToFrozenDictionary(x => x.i, x => x.Family, StringComparer.Ordinal);

    /// <summary>Number of interfaces in the table.</summary>
    public static int InterfaceCount => ByInterface.Count;

    /// <summary>Reviewed overrides for model locking and viewport refreshes.</summary>
    public static ApiFamily OfMember(string member) => member switch
    {
        "cSapModel.SetModelIsLocked" => ApiFamily.Analysis,
        _ when IsViewRefresh(member) => ApiFamily.Application,
        _ => Of(member[..member.IndexOf('.', StringComparison.Ordinal)]) ?? ApiFamily.Model,
    };

    internal static bool IsViewRefresh(string member) => member is "cView.RefreshView" or "cView.RefreshWindow";

    /// <summary>All mapped interface names.</summary>
    public static IEnumerable<string> Interfaces => ByInterface.Keys;

    /// <summary>The family of an interface, or null when it is unmapped.</summary>
    public static ApiFamily? Of(string interfaceName) =>
        ByInterface.TryGetValue(interfaceName, out var f) ? f : null;
}
