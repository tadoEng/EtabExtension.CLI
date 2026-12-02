// CM-1 probe A0: the closed reference set candidate.
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;

static class Closed
{
    /// The runtime implementation assemblies a script may compile against, by file name.
    /// Everything else in the shared framework (System.Net.*, System.Diagnostics.Process,
    /// System.Reflection.Emit*, System.Console, System.IO.FileSystem*, ...) is left out.
    public static readonly string[] RuntimeFiles =
    {
        "System.Private.CoreLib.dll",
        "System.Runtime.dll",
        "System.Collections.dll",
        "System.Linq.dll",
        "netstandard.dll",
    };

    public static string RuntimeDir => RuntimeEnvironment.GetRuntimeDirectory();

    public static List<MetadataReference> References(string etabsDll, params string[] extraAssemblyPaths)
    {
        var list = RuntimeFiles.Select(f => (MetadataReference)MetadataReference.CreateFromFile(Path.Combine(RuntimeDir, f))).ToList();
        list.Add(MetadataReference.CreateFromFile(etabsDll));
        foreach (var p in extraAssemblyPaths) list.Add(MetadataReference.CreateFromFile(p));
        return list;
    }
}
