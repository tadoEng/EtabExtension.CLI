using System.Text.Json;
using EtabExtension.CLI.Features.Serve;
using EtabExtension.CLI.Shared.Common;
using EtabExtension.CLI.Shared.Infrastructure.Etabs;
using EtabExtension.CLI.Shared.Infrastructure.Etabs.Session;
using Xunit;

namespace EtabExtension.CLI.Tests;

/// <summary>
/// Cloud-licence start card, slice S2 parity fixtures. Each case drives the REAL launch path
/// (the session or the launcher on the offline fakes, so the failure is built by
/// <see cref="LaunchFailureFinalizer"/>) and then the REAL serve response path (a
/// <see cref="ServeLoop"/> whose dispatcher throws that failure for <c>open-model</c>), and keeps
/// the <c>error</c> text of the answer. With <c>ETABEXT_S1_FIXTURE_DIR</c> set, one
/// <c>&lt;case&gt;.txt</c> per case is written there for the app's decoder tests. ETABS-free.
/// </summary>
public sealed class LaunchFailureFixtureExportTests
{
    private const string OutputVariable = "ETABEXT_S1_FIXTURE_DIR";

    private static readonly StartupWindow Licence = new(0x300, " License Message", "WindowsForms10");

    private sealed class ThrowingDispatcher(Exception failure) : IServeDispatcher
    {
        public IReadOnlyCollection<string> Capabilities { get; } = ["open-model"];

        public Task<object> DispatchAsync(string command, JsonElement? request, CancellationToken ct) =>
            throw failure;
    }

    private sealed class DoneCoordinator : IServeShutdownCoordinator
    {
        public Task<Result<ManagedEtabsShutdownData>> ShutdownAsync() =>
            Task.FromResult(Result.Ok(new ManagedEtabsShutdownData(
                ManagedEtabsShutdownState.Succeeded,
                ProcessExitConfirmed: true,
                Forced: false,
                RecordRetained: false,
                ApplicationExitReturnCode: 0,
                OwnedPid: 42)));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static SessionRig Session(Action<LauncherRig> arm, bool refusesToExit = false)
    {
        var launcher = new LauncherRig(process: new FakeSpawnedProcess(Kit.Identity) { RefusesToExit = refusesToExit });
        arm(launcher);
        return new SessionRig(launcher, processExitsOnApplicationExit: !refusesToExit);
    }

    private static EtabsLaunchException FromSession(SessionRig rig) =>
        Assert.IsType<EtabsLaunchException>(Record.Exception(() => rig.Session.GetOrStartOwned()));

    private static EtabsLaunchException FromLauncher(LauncherRig rig, EtabsLaunchState state) =>
        Assert.IsType<EtabsLaunchException>(
            Task.Run(() => Record.Exception(() => rig.Launcher.Launch(state))).Within("the launch to fail"));

    private static ManagedEtabsLauncherOptions Quick(int forcedExitMs = 300) => new()
    {
        StartupDeadline = TimeSpan.FromMilliseconds(200),
        AttachPollInterval = TimeSpan.FromMilliseconds(10),
        ForcedExitTimeout = TimeSpan.FromMilliseconds(forcedExitMs),
        GracefulCleanupWait = TimeSpan.Zero
    };

    private static EtabsLaunchException LateHandleKilled()
    {
        var late = new LauncherRig(Quick(forcedExitMs: 5000), SystemManagedEtabsClock.Instance);
        var state = late.NewState();
        late.Spawner.BeforeReturn = () => Kit.WaitUntil(
            () => state.Lifecycle != LaunchLifecycle.Launching,
            "the start timeout to take the launch");
        return FromLauncher(late, state);
    }

    private static EtabsLaunchException WorkerNeverReports()
    {
        var stuck = new LauncherRig(Quick(), SystemManagedEtabsClock.Instance);
        var release = new ManualResetEventSlim(false);
        stuck.Spawner.BeforeReturn = () => release.Signalled("the test to release the stuck start");
        try
        {
            return FromLauncher(stuck, stuck.NewState());
        }
        finally
        {
            release.Set();
        }
    }

    /// <summary>The cases, in file order. Each name is the fixture's file stem.</summary>
    private static (string Name, Func<EtabsLaunchException> Run)[] Cases() =>
    [
        ("licence-sign-in-blocked", () => FromSession(Session(l => l.Windows.Windows.Add((Kit.Identity.Pid, Licence))))),
        ("licence-sign-in-exit-unconfirmed", () => FromSession(Session(l => l.Windows.Windows.Add((Kit.Identity.Pid, Licence)), refusesToExit: true))),
        ("licence-sign-in-record-retained", () => FromSession(Session(l =>
        {
            l.Windows.Windows.Add((Kit.Identity.Pid, Licence));
            l.Records.ClearFails = true;
        }))),
        ("start-timeout", () => FromSession(Session(l => l.Attach.NullsBeforeSuccess = int.MaxValue))),
        ("start-timeout-record-retained", () => FromSession(Session(l =>
        {
            l.Attach.NullsBeforeSuccess = int.MaxValue;
            l.Records.ClearFails = true;
        }))),
        ("late-handle-killed", LateHandleKilled),
        ("worker-never-reports", WorkerNeverReports),
        ("process-start-failed", () => FromSession(Session(l => l.Spawner.Failure = new InvalidOperationException("no such file")))),
        ("identity-read-failed", () => FromSession(Session(l => l.Process.BeforeReadIdentity = () => throw new InvalidOperationException("no main module")))),
        ("hide-failed-exit-unconfirmed", () => FromSession(Session(l => l.Api.HideFault = _ => new InvalidOperationException("Hide refused"), refusesToExit: true))),
        ("external-instance", () => FromSession(Session(l => l.Census.Preflight = [Kit.Identity with { Pid = 99 }]))),
    ];

    /// <summary>The <c>error</c> text the serve loop answers for <paramref name="failure"/>.</summary>
    private static async Task<string> ServeAnswer(EtabsLaunchException failure)
    {
        using var reader = new StringReader("{\"id\":1,\"command\":\"open-model\",\"request\":{}}\n");
        await using var writer = new StringWriter();
        var loop = new ServeLoop(
            new ThrowingDispatcher(failure),
            new DoneCoordinator(),
            new ManagedEtabsStartIntentScope(),
            capabilities => new ServeHandshake(
                "etab-cli-serve",
                1,
                "0.1.0",
                "0.1.0+gtest",
                Environment.ProcessId,
                Path.GetFullPath(Environment.ProcessPath!),
                capabilities),
            TextWriter.Null);
        await loop.RunAsync(reader, writer, TestContext.Current.CancellationToken);
        var answer = writer.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line))
            .Single(element => element.TryGetProperty("id", out _));
        Assert.False(answer.GetProperty("success").GetBoolean());
        return answer.GetProperty("error").GetString()!;
    }

    // Eleven cases, each one launch failure through the real finalizer and one serve answer.
    // Mutation caught: a fixture that is not what the helper answers (the app's parity check
    // compares the files' sha256 with the list this run produced).
    [Fact]
    public async Task EveryLaunchFailureCaseIsAnsweredWithItsTypedDetail()
    {
        var cases = Cases();
        var written = 0;
        var directory = Environment.GetEnvironmentVariable(OutputVariable);
        foreach (var (name, run) in cases)
        {
            var error = await ServeAnswer(run());
            Assert.Contains(EtabsTypedFailureCodes.DetailMarker, error, StringComparison.Ordinal);
            Assert.EndsWith("; command=open-model", error, StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
                await File.WriteAllTextAsync(Path.Combine(directory, name + ".txt"), error + "\n", TestContext.Current.CancellationToken);
                written++;
            }
        }

        Assert.Equal(11, cases.Length);
        Assert.True(string.IsNullOrEmpty(directory) || written == 11, $"{written} written");
    }
}
