// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabSharp.Core;

namespace EtabExtension.CLI.Shared.Infrastructure.Etabs;

/// <summary>Reads the EDB identity from a caller-owned ETABS application.</summary>
public static class EtabsCurrentModelPath
{
    public static string? Read(ETABSApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var model = app.SapModel;
        return Read(model.GetModelFilepath, model.GetModelFilename);
    }

    internal static string? Read(Func<string> getFolder, Func<bool, string> getFilename)
    {
        // ETABS 23.3 can report the text twin after Save when IncludePath is true.
        var folder = getFolder();
        var filename = getFilename(false);
        if (string.IsNullOrWhiteSpace(folder)
            || !Path.IsPathFullyQualified(folder)
            || string.IsNullOrWhiteSpace(filename)
            || Path.GetFileName(filename) != filename)
        {
            return null;
        }

        return ResolveOpenFile(Path.Combine(folder, filename));
    }

    /// <summary>Returns a fully qualified EDB path when ETABS supplied one.</summary>
    public static string? ResolveOpenFile(string? reported)
    {
        var trimmed = reported?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        if (!Path.IsPathFullyQualified(trimmed))
        {
            return null;
        }

        if (string.IsNullOrEmpty(Path.GetFileName(trimmed)))
        {
            return null;
        }

        return string.Equals(Path.GetExtension(trimmed), ".edb", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : null;
    }

    /// <summary>True when the reported value is usable as a model file path.</summary>
    public static bool NamesAFile(string? reported) => ResolveOpenFile(reported) is not null;

    /// <summary>
    /// True when ETABS answered with something non-blank that still names no usable file.
    /// Worth reporting: it means the model state cannot be trusted, not that nothing is
    /// open.
    /// </summary>
    public static bool ReportedWithoutFileName(string? reported) =>
        !string.IsNullOrWhiteSpace(reported) && ResolveOpenFile(reported) is null;

    /// <summary>The reported value as it should appear in operator-facing diagnostics.</summary>
    public static string Describe(string? reported) =>
        string.IsNullOrWhiteSpace(reported) ? "(none)" : reported.Trim();
}
