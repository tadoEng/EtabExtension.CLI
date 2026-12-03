// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Probe;

/// <summary>
/// The dialog watcher's eyes (§6.5 "Dialog", I-7). It READS the class, title and the text of the child controls
/// of a dialog window of the target pid. It reports; it never answers, clicks, closes or focuses anything.
/// </summary>
public interface IDialogProbe
{
    /// <summary>The first open dialog of the pid, or null.</summary>
    DialogInfo? Find(int pid);
}
