// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EtabExtension.ScriptHost.Tests;

/// <summary>
/// Publishes ScriptHost once with <c>build-scripthost.ps1</c> into a fresh temporary folder (CM-1d, card §4 and §10).
/// It starts no ETABS: the only program run from the output is <c>ScriptHost version</c>. The folder is deleted on
/// dispose.
/// </summary>
public sealed class PublishedHost : IDisposable
{
    public const string BuildId = "0.1.0+gbuildscripttest";

    public PublishedHost()
    {
        Scratch = Directory.CreateTempSubdirectory("scripthost-build-").FullName;
        OutputDir = Path.Combine(Scratch, "out");
        Result = BuildScript.Run("-BuildId", BuildId, "-OutputDir", OutputDir);
    }

    public string Scratch { get; }

    public string OutputDir { get; }

    public ProcessResult Result { get; }

    public string ManifestPath => Path.Combine(OutputDir, BuildScript.ManifestName);

    public void Dispose() => Directory.Delete(Scratch, recursive: true);
}

public sealed record ProcessResult(int ExitCode, string Stdout, string Stderr);

internal static class BuildScript
{
    public const string ManifestName = "scripthost-files.sha256";

    public static string ScriptPath => Path.Combine(SourceTree.Root, "build-scripthost.ps1");

    public static ProcessResult Run(params string[] scriptArgs)
    {
        string[] args = ["-NoProfile", "-NonInteractive", "-File", ScriptPath, .. scriptArgs];
        return Start("pwsh", SourceTree.Root, args);
    }

    public static ProcessResult Start(string fileName, string workingDirectory, IEnumerable<string> args)
    {
        var info = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("could not start " + fileName);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(5)))
        {
            process.Kill(entireProcessTree: true); // only the process this test started
            throw new TimeoutException(fileName + " did not finish within 5 minutes");
        }
        return new ProcessResult(process.ExitCode, stdout.Result, stderr.Result);
    }

    public static string Sha256Hex(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
}

/// <summary>CM-1d: the build script, the file manifest and the lock inputs (card §4, §10; D-CM1-4).</summary>
public sealed partial class BuildScriptTests(PublishedHost published) : IClassFixture<PublishedHost>
{
    /// <summary>The published file set, pinned: a package or publish-mode change moves the lock surface.</summary>
    public const int PublishedFileCount = 63;

    /// <summary>The 7 lock inputs the script prints, in this order (card §10 without version and source-commit).</summary>
    private static readonly string[] LockInputKeys =
    [
        "build-id", "sha256", "files-sha256", "contract",
        "denied-manifest-sha256", "member-policy-sha256", "table-policy-sha256",
    ];

    [GeneratedRegex("^(?<name>[^ ].*)  (?<sha>[0-9a-f]{64})$")]
    private static partial Regex ManifestLine();

    [GeneratedRegex("^(?<key>[a-z0-9-]+) = \"(?<value>[^\"]*)\"$")]
    private static partial Regex LockLine();

    /// <summary>
    /// B1: no build id, no build. 3 script cases (missing, empty, blank): each exits nonzero and creates no output
    /// folder; plus a Release <c>dotnet build</c> of the project without the property fails with the csproj's message.
    /// Mutations it catches: drop the script's blank-id validation (a "  " build id publishes); delete the csproj
    /// target RequireScriptHostBuildId (a Release build without an id succeeds).
    /// </summary>
    [Fact]
    public void no_build_id_means_no_build()
    {
        using var scratch = new TempFolder();
        var cases = new (string Name, string[] Args)[]
        {
            ("missing", []),
            ("empty", ["-BuildId", ""]),
            ("blank", ["-BuildId", "  "]),
        };
        foreach (var (name, extra) in cases)
        {
            var output = Path.Combine(scratch.Path, name);
            var result = BuildScript.Run([.. extra, "-OutputDir", output]);
            Assert.True(result.ExitCode != 0, $"{name}: the script published without a build id\n{result.Stdout}");
            Assert.False(Directory.Exists(output), $"{name}: the output folder was created");
        }
        Assert.Equal(3, cases.Length);

        var project = Path.Combine(SourceTree.ScriptHostSrc, "EtabExtension.ScriptHost.csproj");
        var build = BuildScript.Start("dotnet", SourceTree.Root,
            ["build", project, "-c", "Release", "--disable-build-servers", "-o", Path.Combine(scratch.Path, "release")]);
        Assert.NotEqual(0, build.ExitCode);
        Assert.Contains("needs -p:ScriptHostBuildId=", build.Stdout + build.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// B2 (D-CM1-4): the publish is framework-dependent and not single-file. 4 loose assemblies are present,
    /// the runtime config names the shared framework Microsoft.NETCore.App, and 3 runtime files are absent.
    /// Mutations it catches: publish with --self-contained true; publish with -p:PublishSingleFile=true.
    /// </summary>
    [Fact]
    public void the_publish_is_framework_dependent_and_not_single_file()
    {
        Assert.True(published.Result.ExitCode == 0, published.Result.Stdout + published.Result.Stderr);

        string[] loose = ["ScriptHost.exe", "ScriptHost.dll", "EtabExtension.ScriptHost.Api.dll", "Microsoft.CodeAnalysis.CSharp.Scripting.dll"];
        Assert.All(loose, f => Assert.True(File.Exists(Path.Combine(published.OutputDir, f)), f + " is missing"));
        Assert.Equal(4, loose.Length);

        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(published.OutputDir, "ScriptHost.runtimeconfig.json")));
        var options = config.RootElement.GetProperty("runtimeOptions");
        Assert.False(options.TryGetProperty("includedFrameworks", out _), "the runtime is bundled");
        Assert.Equal("Microsoft.NETCore.App", options.GetProperty("framework").GetProperty("name").GetString());

        string[] runtimeFiles = ["coreclr.dll", "hostfxr.dll", "System.Private.CoreLib.dll"];
        Assert.All(runtimeFiles, f => Assert.False(File.Exists(Path.Combine(published.OutputDir, f)), f + " is bundled"));
        Assert.Equal(3, runtimeFiles.Length);
    }

    /// <summary>
    /// B3 (card §4): <c>scripthost-files.sha256</c> lists every published file once, in subfolders too ("/"
    /// separators), sorted by ordinal name, as "name  sha256" in lowercase hex, LF line ends, UTF-8 without a BOM;
    /// it does not list itself. The 63 lines are counted against the files on disk and against the pin, and each
    /// hash is recomputed. Mutations it catches: enumerate the top folder only; drop the ordinal sort; write
    /// uppercase hex; write CRLF line ends.
    /// </summary>
    [Fact]
    public void the_manifest_lists_every_published_file_sorted_with_its_sha256()
    {
        Assert.True(published.Result.ExitCode == 0, published.Result.Stdout + published.Result.Stderr);
        var bytes = File.ReadAllBytes(published.ManifestPath);
        Assert.False(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble), "the manifest has a BOM");
        var text = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain('\r', text);
        Assert.EndsWith("\n", text, StringComparison.Ordinal);

        var lines = text[..^1].Split('\n');
        var onDisk = Directory.EnumerateFiles(published.OutputDir, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(published.OutputDir, p).Replace('\\', '/'))
            .Where(n => n != BuildScript.ManifestName)
            .Order(StringComparer.Ordinal)
            .ToList();

        var names = new List<string>();
        foreach (var line in lines)
        {
            var match = ManifestLine().Match(line);
            Assert.True(match.Success, "malformed line: " + line);
            var name = match.Groups["name"].Value;
            names.Add(name);
            Assert.Equal(BuildScript.Sha256Hex(Path.Combine(published.OutputDir, name)), match.Groups["sha"].Value);
        }

        Assert.Equal(onDisk, names); // every file once, in ordinal order, the manifest itself excluded
        Assert.Contains(names, n => n.Contains('/', StringComparison.Ordinal));
        Assert.Equal(PublishedFileCount, names.Count);
    }

    /// <summary>
    /// B4 (card §10): the 7 printed lock inputs, in order, match the build. build-id is the requested id;
    /// sha256 is ScriptHost.exe's; files-sha256 is the manifest's; contract, denied-manifest-sha256,
    /// member-policy-sha256 and table-policy-sha256 equal the committed policies' values. The published
    /// <c>ScriptHost version</c> reports the same build id. Mutations it catches: print the hash of ScriptHost.dll
    /// as sha256; print the hash of another file as files-sha256; drop -p:ScriptHostBuildId from the publish.
    /// </summary>
    [Fact]
    public void the_lock_inputs_match_the_published_files_and_the_host()
    {
        Assert.True(published.Result.ExitCode == 0, published.Result.Stdout + published.Result.Stderr);

        var printed = published.Result.Stdout.Split('\n')
            .Select(l => LockLine().Match(l.TrimEnd('\r')))
            .Where(m => m.Success)
            .Select(m => (Key: m.Groups["key"].Value, Value: m.Groups["value"].Value))
            .ToList();
        Assert.Equal(LockInputKeys, printed.Select(p => p.Key));
        var lockInputs = printed.ToDictionary(p => p.Key, p => p.Value);

        using var version = JsonDocument.Parse(JsonSerializer.Serialize(Cli.VersionInfo(Compile.MemberPolicy.Committed)));
        var root = version.RootElement;
        var expected = new Dictionary<string, string>
        {
            ["build-id"] = PublishedHost.BuildId,
            ["sha256"] = BuildScript.Sha256Hex(Path.Combine(published.OutputDir, "ScriptHost.exe")),
            ["files-sha256"] = BuildScript.Sha256Hex(published.ManifestPath),
            ["contract"] = "scripthost.v2",
            ["denied-manifest-sha256"] = root.GetProperty("deniedManifestSha256").GetString()!,
            ["member-policy-sha256"] = root.GetProperty("memberPolicySha256").GetString()!,
            ["table-policy-sha256"] = root.GetProperty("tablePolicySha256").GetString()!,
        };
        Assert.Equal(LockInputKeys.Length, expected.Count);
        Assert.All(LockInputKeys, k => Assert.Equal(expected[k], lockInputs[k]));

        var run = BuildScript.Start(Path.Combine(published.OutputDir, "ScriptHost.exe"), published.OutputDir, ["version"]);
        Assert.Equal(0, run.ExitCode);
        using var reported = JsonDocument.Parse(run.Stdout);
        Assert.Equal(PublishedHost.BuildId, reported.RootElement.GetProperty("hostBuildId").GetString());
    }

    /// <summary>
    /// B5: a non-empty output folder is refused before publishing and left exactly as it was (1 file, same bytes),
    /// so no stale file can enter the manifest. Mutation it catches: drop the empty-folder check.
    /// </summary>
    [Fact]
    public void a_non_empty_output_folder_is_refused_and_left_untouched()
    {
        using var scratch = new TempFolder();
        var output = Path.Combine(scratch.Path, "out");
        Directory.CreateDirectory(output);
        var stale = Path.Combine(output, "stale.txt");
        File.WriteAllText(stale, "left from an earlier build");

        var result = BuildScript.Run("-BuildId", PublishedHost.BuildId, "-OutputDir", output);

        Assert.NotEqual(0, result.ExitCode);
        var files = Directory.EnumerateFileSystemEntries(output, "*", SearchOption.AllDirectories).ToList();
        Assert.Equal([stale], files);
        Assert.Equal("left from an earlier build", File.ReadAllText(stale));
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("scripthost-build-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
