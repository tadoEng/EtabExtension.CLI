// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Etabs;

/// <summary>
/// The host's view of ONE attached ETABS: the 9 reviewed host COM members (§6 "Host COM surface") and nothing
/// else. The script receives <see cref="SapModel"/> only, through the prelude cast; it never holds the
/// application or helper objects (I-3).
/// </summary>
public interface IEtabsSession
{
    /// <summary>The model object handed to the script as <c>__sap</c>.</summary>
    object SapModel { get; }

    /// <summary>Clear the attached model's pending table edits; returns the CSI status.</summary>
    int CancelTableEditing();

    /// <summary><c>cSapModel.GetModelFilename(true)</c>: the full path of the open model.</summary>
    string GetModelFilename();

    /// <summary><c>cSapModel.GetPresentUnits_2</c>: the CSI status and the units read.</summary>
    (int Status, UnitsEcho Units) GetPresentUnits();

    /// <summary><c>cSapModel.SetPresentUnits_2</c>: the CSI status.</summary>
    int SetPresentUnits(UnitsEcho units);

    /// <summary><c>cSapModel.GetModelIsLocked</c>.</summary>
    bool GetModelIsLocked();
}
