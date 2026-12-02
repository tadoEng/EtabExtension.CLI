// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;

namespace EtabExtension.ScriptHost.Api;

/// <summary>
/// The hook the host's call rewriter (CM-1b) emits calls to. It is NOT one of the four host types a
/// script may name: the symbol walk runs on the script's original text and denies this name there.
/// Its members (entry and completion receipts) land with the instrumentation slice CM-1b.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
#pragma warning disable CA1707, IDE1006 // the leading underscores keep the name out of any script's reach
public static class __Observe
#pragma warning restore CA1707, IDE1006
{
}
