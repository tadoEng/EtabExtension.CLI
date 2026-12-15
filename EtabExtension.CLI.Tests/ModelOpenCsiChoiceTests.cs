using System.Runtime.CompilerServices;
using Xunit;

namespace EtabExtension.CLI.Tests;

/// <summary>Guards the production file identity check at model open.</summary>
public sealed class ModelOpenCsiChoiceTests
{
    /// <summary>
    /// Same class of hazard as the CSI choice: every test supplies the identity check
    /// explicitly, so the production default is never exercised. Swapping it for a
    /// permissive stub would disable the guard against a same-named model in another
    /// folder while leaving the suite green.
    ///
    /// <para>Asserted on source text rather than by comparing delegates —
    /// a method-group conversion allocates a fresh delegate per call, so
    /// <c>Assert.Same</c> could never hold.</para>
    /// </summary>
    [Fact]
    public void TheOpenPrimitiveDefaultsToTheRealFileIdentityCheck()
    {
        var defaulting = Between(
            ReadRepositoryFile(ModelOpenSource),
            "compareIdentity ??",
            ")");

        Assert.Contains("WindowsFileIdentity.Compare", defaulting, StringComparison.Ordinal);
    }

    private static string ModelOpenSource => Path.Combine(
        "src", "EtabExtension.CLI", "Shared", "Infrastructure", "Etabs", "EtabsModelOpen.cs");

    private static string Between(string source, string start, string end)
    {
        var from = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"Could not find '{start}'.");
        var to = source.IndexOf(end, from + start.Length, StringComparison.Ordinal);
        Assert.True(to > from, $"Could not find '{end}' after '{start}'.");
        return source[from..to];
    }

    private static string ReadRepositoryFile(string relativePath)
    {
        var path = Path.Combine(RepositoryRoot(), relativePath);
        Assert.True(File.Exists(path), $"Expected source file not found: {path}");
        return File.ReadAllText(path);
    }

    /// <summary>
    /// Anchored to this file's own compile-time location, so it does not depend on the
    /// working directory or on where the test assembly was copied.
    /// </summary>
    private static string RepositoryRoot([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, ".."));
}
