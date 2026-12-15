// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabSharp.Core;

namespace EtabExtension.CLI.Shared.Infrastructure.Etabs;

public enum ModelPathState
{
    Unverified,
    NoModel,
    Path
}

public readonly record struct ModelPathReading
{
    private ModelPathReading(ModelPathState state, string? filePath = null, string? detail = null)
    {
        State = state;
        FilePath = filePath;
        Detail = detail;
    }

    public ModelPathState State { get; }
    public string? FilePath { get; }
    private string? Detail { get; }

    internal static ModelPathReading NoModel => new(ModelPathState.NoModel);

    internal static ModelPathReading Unverified(string detail) =>
        new(ModelPathState.Unverified, detail: detail);

    internal static ModelPathReading FromFilename(string? filename)
    {
        if (string.IsNullOrWhiteSpace(filename))
            return NoModel;

        var path = EtabsCurrentModelPath.ResolveOpenFile(filename);
        return path is null
            ? Unverified("ETABS reported an unusable model path.")
            : new(ModelPathState.Path, path);
    }

    internal string IdentityError() => EtabsApiDiagnosticFormatter.Bounded(
        $"[{EtabsApiErrorCodes.ModelIdentityUnverified}] ETABS model identity is unverified. {Detail}");
}

/// <summary>Reads the EDB identity from a caller-owned ETABS application.</summary>
public static class EtabsCurrentModelPath
{
    public static ModelPathReading Read(ETABSApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        try
        {
            var model = app.SapModel;
            return Read(model.GetModelFilepath, model.GetModelFilename);
        }
        catch (Exception exception)
        {
            return ReadFailed("ETABS.SapModel", exception);
        }
    }

    internal static ModelPathReading Read(Func<string?> getFolder, Func<bool, string?> getFilename)
    {
        var operation = "cSapModel.GetModelFilepath";
        try
        {
            var folder = getFolder();
            operation = EtabsModelOpen.ReadCurrentPathOperation;
            // ETABS 23.3 can report the text twin after Save when IncludePath is true.
            var filename = getFilename(false);

            const string untitled = "(Untitled)";
            if (string.Equals(filename?.Trim(), untitled, StringComparison.Ordinal)
                && (string.IsNullOrWhiteSpace(folder) || string.Equals(folder, untitled, StringComparison.Ordinal)))
            {
                var fullName = getFilename(true);
                if (string.IsNullOrWhiteSpace(fullName) || string.Equals(fullName, untitled, StringComparison.Ordinal))
                {
                    return ModelPathReading.NoModel;
                }
            }

            if (!string.IsNullOrWhiteSpace(folder)
                && (!Path.IsPathFullyQualified(folder) || folder.IndexOfAny(Path.GetInvalidPathChars()) >= 0))
            {
                return ModelPathReading.Unverified("ETABS reported an invalid model folder.");
            }

            if (string.IsNullOrWhiteSpace(filename))
            {
                // The old empty-workspace signal was a blank full-name read. Use
                // that signal only to confirm an empty workspace.
                return string.IsNullOrWhiteSpace(getFilename(true))
                    ? ModelPathReading.NoModel
                    : ModelPathReading.Unverified("ETABS reported a full name without a short model name.");
            }

            if (string.IsNullOrWhiteSpace(folder)
                || Path.GetFileName(filename) != filename
                || filename.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || !string.Equals(Path.GetExtension(filename), ".edb", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(filename)))
            {
                return ModelPathReading.Unverified("ETABS reported an invalid model folder or short name.");
            }

            return ModelPathReading.FromFilename(Path.GetFullPath(Path.Combine(folder, filename)));
        }
        catch (Exception exception)
        {
            return ReadFailed(operation, exception);
        }
    }

    private static ModelPathReading ReadFailed(string operation, Exception exception) =>
        ModelPathReading.Unverified(EtabsApiDiagnosticFormatter.Exception(operation, exception));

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
