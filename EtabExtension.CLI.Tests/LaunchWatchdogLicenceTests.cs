using System.Collections.Concurrent;
using System.Text.Json;
using EtabExtension.CLI.Features.OpenModel;
using EtabExtension.CLI.Features.OpenModel.Models;
using EtabExtension.CLI.Features.Serve;
using EtabExtension.CLI.Shared.Common;
using EtabExtension.CLI.Shared.Infrastructure.Etabs.Session;
using EtabSharp.Core;
using Xunit;

namespace EtabExtension.CLI.Tests;

/// <summary>
/// Cloud-licence start card, slice S1, rule R6: the concurrent modal-dialog watchdog never
/// bypasses the launch-phase grace, keeps no flag of its own, derives "launch phase" from the
/// current attempt's lifecycle read before AND after each scan, and still reports every ordinary
/// <c>#32770</c> in every phase. T11, T11a, T11b and T11c run through the dispatcher with the
/// real watchdog over the real session and launcher; T11d, T11e and T11f drive the real watchdog
/// over real launch states (see each test for why).
/// </summary>
public sealed class LaunchWatchdogLicenceTests
{
    private static readonly ManagedProcessIdentity Identity = Kit.Identity;

    // T11, two cases asserted in one run each. Mutations caught: the watchdog bypassing the grace
    // (a launch-phase licence #32770 reported as ETABS_MODAL_DIALOG), and the watchdog blinded to
    // ordinary modals (an ordinary #32770 planted with it no longer reported).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALaunchPhaseLicenceDialogIsLeftToTheLauncherButAnOrdinaryOneIsStillReported(bool ordinaryToo)
    {
        var clock = new ScaledClock(TimeSpan.FromMilliseconds(1));
        var rig = new LauncherRig(clock: clock);
        var dialogs = new LicenceDialogSource(rig.Cell) { OrdinaryUp = ordinaryToo };
        var gone = TimeSpan.FromSeconds(5);
        var licenceUp = true;
        rig.Windows.Dynamic = _ =>
        {
            if (licenceUp && clock.Elapsed >= gone)
            {
                // Never let the licence window go before the watchdog has looked at it (an
                // ordinary dialog ends the watch at its first scan).
                Kit.WaitUntil(
                    () => dialogs.ScansWhileLicenceUp >= (ordinaryToo ? 1 : 3),
                    "watchdog scans of the licence dialog");
                licenceUp = false;
                dialogs.LicenceUp = false;
            }

            return licenceUp ? [new StartupWindow(LicenceDialogSource.Licence.Handle, LicenceDialogSource.Licence.Title, "#32770")] : [];
        };
        await using var dispatch = new LaunchDispatchRig(rig, dialogs);

        var result = Assert.IsAssignableFrom<Result>(await dispatch.OpenAsync());

        Assert.True(
            dialogs.ScansWhileLicenceUp >= (ordinaryToo ? 1 : 3),
            $"{dialogs.ScansWhileLicenceUp} scans saw the licence dialog");
        Assert.Equal(0, dialogs.Dismissals);
        if (ordinaryToo)
        {
            Assert.False(result.Success);
            Assert.StartsWith("[ETABS_MODAL_DIALOG] ", result.Error, StringComparison.Ordinal);
            Assert.Contains(LicenceDialogSource.Ordinary.Title, result.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("License Message", result.Error, StringComparison.Ordinal);
            dispatch.FinishLaunch();
        }
        else
        {
            Assert.True(result.Success, result.Error);
            Assert.True(dispatch.Session.Session.IsStarted);
            Assert.True(clock.Elapsed >= gone);
        }
    }

    // T11a (Ready). The licence dialog is still up when the Commit CAS makes the attempt Ready:
    // the next scan reports it, within one poll. Mutation caught: a suppression that outlives the
    // CAS (a flag kept past Ready) - nothing would ever be reported.
    [Fact]
    public async Task ALicenceDialogStillUpAtReadyIsReportedByTheNextScan()
    {
        var rig = new LauncherRig();
        var dialogs = new LicenceDialogSource(rig.Cell);
        var once = 0;
        rig.Windows.Dynamic = _ =>
        {
            if (Interlocked.Exchange(ref once, 1) == 0)
            {
                Kit.WaitUntil(() => dialogs.ScansInLaunchPhase >= 2, "launch-phase scans");
            }

            return [];
        };
        await using var dispatch = new LaunchDispatchRig(rig, dialogs, holdOpen: true);

        var result = Assert.IsAssignableFrom<Result>(await dispatch.OpenAsync().WaitAsync(Kit.TestDeadline, TestContext.Current.CancellationToken));

        Assert.False(result.Success);
        Assert.StartsWith("[ETABS_MODAL_DIALOG] ", result.Error, StringComparison.Ordinal);
        Assert.Contains("License Message", result.Error, StringComparison.Ordinal);
        Assert.True(dialogs.ScansInLaunchPhase >= 2);
        Assert.InRange(dialogs.ScansAtOrAfterReady, 0, 1);
        Assert.Equal(LaunchLifecycle.Ready, rig.Cell.CurrentAttempt!.Lifecycle);
        Assert.Equal(0, dialogs.Dismissals);
    }

    // T11b (Ready during the scan). A scan that began in the launch phase is held, the attempt
    // becomes Ready, the scan is released: that very scan reports. Mutation caught: no
    // revalidation after the scan (the held scan would suppress, and only a LATER scan report).
    [Fact]
    public async Task AScanHeldAcrossTheReadyTransitionIsNotSuppressed()
    {
        var rig = new LauncherRig();
        var dialogs = new LicenceDialogSource(rig.Cell);
        var letLaunchGo = new ManualResetEventSlim(false);
        var once = 0;
        rig.Windows.Dynamic = _ =>
        {
            if (Interlocked.Exchange(ref once, 1) == 0)
            {
                letLaunchGo.Signalled("the test to let the launch go on");
            }

            return [];
        };
        await using var dispatch = new LaunchDispatchRig(rig, dialogs, holdOpen: true);

        var open = dispatch.OpenAsync();
        Kit.WaitUntil(() => dialogs.ScansInLaunchPhase >= 2, "launch-phase scans");
        var held = dialogs.HoldNextScan();
        dialogs.HoldEntered.Signalled("the held scan to start");
        Assert.Equal(LaunchLifecycle.Launching, dialogs.HeldScanPhase);

        letLaunchGo.Set();
        Kit.WaitUntil(() => rig.Cell.CurrentAttempt?.Lifecycle == LaunchLifecycle.Ready, "the attempt to become Ready");
        dialogs.ReleaseHeld();
        var result = Assert.IsAssignableFrom<Result>(await open.WaitAsync(Kit.TestDeadline, TestContext.Current.CancellationToken));

        Assert.False(result.Success);
        Assert.StartsWith("[ETABS_MODAL_DIALOG] ", result.Error, StringComparison.Ordinal);
        Assert.Contains("License Message", result.Error, StringComparison.Ordinal);
        Assert.Equal(held, dialogs.Scans); // the HELD scan reported; no later scan was needed
        Assert.Equal(0, dialogs.Dismissals);
    }

    // T11c (abort). The launch is terminated while the dialog is up and its process will not
    // exit, so the attempt sits in Terminating with its pid still published. Mutation caught: the
    // phase read from a stale value (suppression would continue past the termination and the
    // command would end with the launch failure instead of the dialog).
    [Fact]
    public async Task ATerminatedLaunchNoLongerSuppressesTheLicenceDialogAndNothingIsDismissed()
    {
        var rig = new LauncherRig(
            new ManagedEtabsLauncherOptions
            {
                StartupDeadline = TimeSpan.FromMilliseconds(300),
                AttachPollInterval = TimeSpan.FromMilliseconds(10),
                ForcedExitTimeout = TimeSpan.FromMilliseconds(200),
                GracefulCleanupWait = TimeSpan.Zero
            },
            SystemManagedEtabsClock.Instance,
            new FakeSpawnedProcess(Identity) { RefusesToExit = true });
        var dialogs = new LicenceDialogSource(rig.Cell);
        rig.Attach.OnAttach = () => rig.Process.Killed.Signalled("the supervisor to end the launch");
        await using var dispatch = new LaunchDispatchRig(rig, dialogs);

        var result = Assert.IsAssignableFrom<Result>(await dispatch.OpenAsync().WaitAsync(Kit.TestDeadline, TestContext.Current.CancellationToken));

        Assert.False(result.Success);
        Assert.StartsWith("[ETABS_MODAL_DIALOG] ", result.Error, StringComparison.Ordinal);
        Assert.Contains("License Message", result.Error, StringComparison.Ordinal);
        Assert.True(dialogs.ScansInLaunchPhase >= 1, "the dialog must first have been left to the launcher");
        Assert.True(dialogs.ScansAfterLaunchPhase >= 1);
        Assert.Equal(LaunchLifecycle.Terminating, rig.Cell.CurrentAttempt!.Lifecycle);
        Assert.Equal(0, dialogs.Dismissals);
    }

    // T11d (clear), against the watchdog directly: a cleared publication leaves the dispatcher no
    // pid to scan at all, so the watched pid is given explicitly. Mutation caught: "no current
    // attempt" read as launch phase.
    [Fact]
    public void WithThePublicationClearedAndNoCurrentAttemptALicenceDialogGetsOrdinaryHandling()
    {
        var cell = new LaunchPublicationCell();
        var state = new EtabsLaunchState(new MemoryRecordStore(), cell);
        state.Publish(Identity, lease: null);
        state.ClearPublication();
        Assert.Null(cell.CurrentAttempt);
        var dialogs = new LicenceDialogSource(cell);

        var result = Guard(dialogs, cell, () => Task.FromResult<object>(Result.Ok()));

        Assert.False(result.Success);
        Assert.StartsWith("[ETABS_MODAL_DIALOG] ", result.Error, StringComparison.Ordinal);
        Assert.Contains("License Message", result.Error, StringComparison.Ordinal);
        Assert.Equal(0, dialogs.Dismissals);
    }

    // T11e (retry), against the watchdog directly over two real launch states on one cell: a
    // second attempt can only be started by a FRESH process, which the shared rig cannot give.
    // Attempt 1 ends; attempt 2 starts while a scan that began under attempt 1 is held: that scan
    // does not suppress; the next scan under attempt 2 does. Mutation caught: the phase checked
    // without the attempt identity.
    [Fact]
    public void AScanThatSpansAnAttemptChangeIsNotSuppressedButTheNextOneIs()
    {
        var cell = new LaunchPublicationCell();
        var records = new MemoryRecordStore();
        var first = new EtabsLaunchState(records, cell);
        first.Publish(Identity, lease: null);
        var dialogs = new LicenceDialogSource(cell);
        var held = dialogs.HoldNextScan();
        var watchdog = Watchdog(dialogs, cell);

        var guarded = watchdog.GuardAsync(() => Identity.Pid, () => new TaskCompletionSource<object>().Task, CancellationToken.None);
        dialogs.HoldEntered.Signalled("the held scan under attempt 1");

        // Attempt 1 fails and ends; attempt 2 starts and is launching.
        Assert.NotNull(first.TerminateLaunch(TimeSpan.FromSeconds(1)));
        var second = new EtabsLaunchState(records, cell);
        second.Publish(Identity, lease: null);
        dialogs.ReleaseHeld();
        var spanning = Assert.IsAssignableFrom<Result>(guarded.Within("the spanning scan to report"));

        Assert.False(spanning.Success);
        Assert.Contains("License Message", spanning.Error, StringComparison.Ordinal);
        Assert.Equal(held, dialogs.Scans);

        // The next scan, wholly under attempt 2's launch phase, leaves it to the launcher.
        var next = Guard(dialogs, cell, () => Task.FromResult<object>(Result.Ok()));
        Assert.True(next.Success, next.Error);
        Assert.Equal(2, dialogs.AttemptsSeen.Distinct().Count());
        Assert.Contains(first, dialogs.AttemptsSeen);
        Assert.Contains(second, dialogs.AttemptsSeen);
        Assert.Equal(0, dialogs.Dismissals);
    }

    // T11f. Every situation of T11a-T11e also plants one ordinary #32770, and it is reported in
    // all five (count asserted). Mutation caught: ordinary-modal detection lost in any phase.
    [Fact]
    public void AnOrdinaryDialogIsReportedInEverySituationOfT11aToT11e()
    {
        var situations = new (string Name, Func<LaunchPublicationCell, LicenceDialogSource, Result> Run)[]
        {
            ("a: Ready", (cell, dialogs) =>
            {
                var state = new EtabsLaunchState(new MemoryRecordStore(), cell);
                state.Publish(Identity, lease: null);
                Assert.True(state.TryTransition(LaunchLifecycle.Launching, LaunchLifecycle.Committing));
                Assert.True(state.TryTransition(LaunchLifecycle.Committing, LaunchLifecycle.Ready));
                return Guard(dialogs, cell, () => Task.FromResult<object>(Result.Ok()));
            }),
            ("b: Ready during the scan", (cell, dialogs) =>
            {
                var state = new EtabsLaunchState(new MemoryRecordStore(), cell);
                state.Publish(Identity, lease: null);
                _ = dialogs.HoldNextScan();
                var guarded = Watchdog(dialogs, cell).GuardAsync(
                    () => Identity.Pid, () => new TaskCompletionSource<object>().Task, CancellationToken.None);
                dialogs.HoldEntered.Signalled("the held scan");
                Assert.True(state.TryTransition(LaunchLifecycle.Launching, LaunchLifecycle.Committing));
                Assert.True(state.TryTransition(LaunchLifecycle.Committing, LaunchLifecycle.Ready));
                dialogs.ReleaseHeld();
                return Assert.IsAssignableFrom<Result>(guarded.Within("the held scan to report"));
            }),
            ("c: Terminating", (cell, dialogs) =>
            {
                var state = new EtabsLaunchState(new MemoryRecordStore(), cell);
                state.Publish(Identity, lease: null);
                Assert.True(state.TryTransition(LaunchLifecycle.Launching, LaunchLifecycle.Terminating));
                return Guard(dialogs, cell, () => Task.FromResult<object>(Result.Ok()));
            }),
            ("d: cleared", (cell, dialogs) =>
            {
                var state = new EtabsLaunchState(new MemoryRecordStore(), cell);
                state.ClearPublication();
                return Guard(dialogs, cell, () => Task.FromResult<object>(Result.Ok()));
            }),
            ("e: attempt changed", (cell, dialogs) =>
            {
                var records = new MemoryRecordStore();
                var first = new EtabsLaunchState(records, cell);
                _ = dialogs.HoldNextScan();
                var guarded = Watchdog(dialogs, cell).GuardAsync(
                    () => Identity.Pid, () => new TaskCompletionSource<object>().Task, CancellationToken.None);
                dialogs.HoldEntered.Signalled("the held scan");
                _ = first.TerminateLaunch(TimeSpan.FromSeconds(1));
                _ = new EtabsLaunchState(records, cell);
                dialogs.ReleaseHeld();
                return Assert.IsAssignableFrom<Result>(guarded.Within("the held scan to report"));
            })
        };

        var reported = 0;
        foreach (var (name, run) in situations)
        {
            var cell = new LaunchPublicationCell();
            var dialogs = new LicenceDialogSource(cell) { OrdinaryUp = true };
            var result = run(cell, dialogs);

            Assert.False(result.Success, name);
            Assert.StartsWith("[ETABS_MODAL_DIALOG] ", result.Error, StringComparison.Ordinal);
            if (result.Error!.Contains(LicenceDialogSource.Ordinary.Title, StringComparison.Ordinal))
            {
                reported++;
            }

            Assert.Equal(0, dialogs.Dismissals);
        }

        Assert.Equal(5, reported);
    }

    // R6.3 directly: in the launch phase of one attempt, the licence dialog is dropped and the
    // ordinary one kept - and the drop happens only for a licence/auth title.
    [Fact]
    public void OnlyLicenceTitledDialogsAreLeftToTheLauncherAndOnlyInOneAttemptsLaunchPhase()
    {
        var cell = new LaunchPublicationCell();
        var state = new EtabsLaunchState(new MemoryRecordStore(), cell);
        var reading = cell.ReadLaunchPhase();
        IReadOnlyList<EtabsDialogWindow> both = [LicenceDialogSource.Licence, LicenceDialogSource.Ordinary];
        Assert.NotNull(state);

        var kept = EtabsModalDialogWatchdog.LeaveLaunchPhaseLicenceDialogs(both, reading, reading);
        Assert.Equal([LicenceDialogSource.Ordinary], kept);

        Assert.True(state.TryTransition(LaunchLifecycle.Launching, LaunchLifecycle.Committing));
        Assert.Single(EtabsModalDialogWatchdog.LeaveLaunchPhaseLicenceDialogs(both, reading, cell.ReadLaunchPhase()));
        Assert.True(state.TryTransition(LaunchLifecycle.Committing, LaunchLifecycle.Ready));
        Assert.Equal(2, EtabsModalDialogWatchdog.LeaveLaunchPhaseLicenceDialogs(both, reading, cell.ReadLaunchPhase()).Count);
        Assert.Equal(2, EtabsModalDialogWatchdog.LeaveLaunchPhaseLicenceDialogs(both, default, default).Count);
    }

    private static EtabsModalDialogWatchdog Watchdog(LicenceDialogSource dialogs, LaunchPublicationCell cell) => new(
        dialogs,
        TimeSpan.FromMilliseconds(5),
        TimeSpan.FromMilliseconds(5),
        TimeSpan.FromSeconds(10),
        cell);

    private static Result Guard(LicenceDialogSource dialogs, LaunchPublicationCell cell, Func<Task<object>> work) =>
        Assert.IsAssignableFrom<Result>(
            Watchdog(dialogs, cell).GuardAsync(() => Identity.Pid, work, CancellationToken.None)
                .Within("the guarded command"));
}

/// <summary>
/// The window-station double for R6: one licence <c>#32770</c> (and optionally one ordinary
/// <c>#32770</c>), counting every scan, the attempt and phase each scan saw, and every dismissal.
/// A test can hold the next scan open inside the window read.
/// </summary>
internal sealed class LicenceDialogSource(LaunchPublicationCell cell) : IEtabsDialogWindowSource, IDisposable
{
    public static readonly EtabsDialogWindow Licence = new(0x701, " License Message", ["Sign in to continue."]);
    public static readonly EtabsDialogWindow Ordinary = new(0x702, "Recover autosave?", ["Recover the autosaved model?"]);

    private int _scans;
    private int _scansWhileLicenceUp;
    private int _launchPhase;
    private int _afterLaunchPhase;
    private int _atOrAfterReady;
    private int _dismissals;
    private int _holdAt;
    private readonly ManualResetEventSlim _release = new(false);

    public volatile bool LicenceUp = true;

    public volatile bool OrdinaryUp;

    public void Dispose() => _release.Dispose();

    public int Scans => Volatile.Read(ref _scans);

    public int ScansWhileLicenceUp => Volatile.Read(ref _scansWhileLicenceUp);

    public int ScansInLaunchPhase => Volatile.Read(ref _launchPhase);

    public int ScansAfterLaunchPhase => Volatile.Read(ref _afterLaunchPhase);

    public int ScansAtOrAfterReady => Volatile.Read(ref _atOrAfterReady);

    public int Dismissals => Volatile.Read(ref _dismissals);

    public ConcurrentQueue<EtabsLaunchState> AttemptsSeen { get; } = new();

    public ManualResetEventSlim HoldEntered { get; } = new(false);

    public LaunchLifecycle? HeldScanPhase { get; private set; }

    /// <summary>Holds the NEXT scan inside the window read; returns that scan's number.</summary>
    public int HoldNextScan()
    {
        var at = Scans + 1;
        Volatile.Write(ref _holdAt, at);
        return at;
    }

    public void ReleaseHeld() => _release.Set();

    public IReadOnlyList<EtabsDialogWindow> FindModalDialogs(int pid)
    {
        var scan = Interlocked.Increment(ref _scans);
        var reading = cell.ReadLaunchPhase();
        if (reading.Attempt is { } attempt)
        {
            AttemptsSeen.Enqueue(attempt);
        }

        if (reading.InLaunchPhase)
        {
            Interlocked.Increment(ref _launchPhase);
        }
        else if (reading.Attempt is not null)
        {
            Interlocked.Increment(ref _afterLaunchPhase);
        }

        if (reading.Attempt?.Lifecycle is LaunchLifecycle.Ready)
        {
            Interlocked.Increment(ref _atOrAfterReady);
        }

        if (scan == Volatile.Read(ref _holdAt))
        {
            HeldScanPhase = reading.Attempt?.Lifecycle;
            HoldEntered.Set();
            _release.Signalled("the test to release the held scan");
        }

        // The ordinary dialog first: where both are reportable, the report names it.
        var found = new List<EtabsDialogWindow>();
        if (OrdinaryUp)
        {
            found.Add(Ordinary);
        }

        if (LicenceUp)
        {
            Interlocked.Increment(ref _scansWhileLicenceUp);
            found.Add(Licence);
        }

        return found;
    }

    public bool TryDismiss(EtabsDialogWindow dialog)
    {
        Interlocked.Increment(ref _dismissals);
        return false;
    }
}

/// <summary>A monotonic test clock that advances by each wait and sleeps a small real interval.</summary>
internal sealed class ScaledClock(TimeSpan realPerWait) : IManagedEtabsClock
{
    private long _ticks;

    public TimeSpan Elapsed => TimeSpan.FromTicks(Interlocked.Read(ref _ticks));

    public long Timestamp => Interlocked.Read(ref _ticks);

    public TimeSpan ElapsedSince(long timestamp) => TimeSpan.FromTicks(Interlocked.Read(ref _ticks) - timestamp);

    public void Wait(TimeSpan interval)
    {
        if (realPerWait > TimeSpan.Zero)
        {
            Thread.Sleep(realPerWait);
        }

        Interlocked.Add(ref _ticks, interval.Ticks);
    }
}

/// <summary>
/// The serve dispatcher with the REAL watchdog over the REAL session and launcher: an
/// <c>open-model</c> (background, so nothing is revealed) cold-starts ETABS through
/// <c>EtabsSession.GetOrStartOwned</c> under <c>_watchdog.GuardAsync(() =&gt; _session.ProcessId, ...)</c>,
/// exactly as in production. Only the COM wrapper is stood in for: the fake API has no
/// <c>ETABSApplication</c>, so the session adapter hands the open a null application.
/// </summary>
internal sealed class LaunchDispatchRig : IAsyncDisposable
{
    private readonly TaskCompletionSource _releaseOpen = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public LaunchDispatchRig(LauncherRig launcher, LicenceDialogSource dialogs, bool holdOpen = false)
    {
        Session = new SessionRig(launcher);
        Watchdog = new EtabsModalDialogWatchdog(
            dialogs,
            TimeSpan.FromMilliseconds(5),
            TimeSpan.FromMilliseconds(5),
            TimeSpan.FromSeconds(10),
            launcher.Cell);
        var session = new LaunchingSession(Session.Session);
        var declared = new ManagedEtabsStartIntentScope();
        _ = declared.Publish(ManagedEtabsStartIntent.VisibleByConsent);
        Dispatcher = new ServeDispatcher(
            session,
            null!,
            new HeldOpen(holdOpen ? _releaseOpen.Task : Task.CompletedTask),
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            new PassThroughOperations(),
            new CachedSessionStatus(),
            launcher.Census,
            null!,
            new EtabsWorkEnvelope(declared, new EtabsWorkScope(), session),
            Watchdog,
            new FixedVersion());
    }

    public SessionRig Session { get; }

    public EtabsModalDialogWatchdog Watchdog { get; }

    public ServeDispatcher Dispatcher { get; }

    private Task<object>? _launch;

    /// <summary>One background <c>open-model</c>; it cold-starts the session.</summary>
    public Task<object> OpenAsync()
    {
        _launch = Dispatcher.DispatchAsync(
            "open-model",
            JsonSerializer.Deserialize<JsonElement>("""{"filePath":"C:/cloud-licence/model.edb","background":true}"""),
            CancellationToken.None);
        return _launch;
    }

    /// <summary>Lets an abandoned launch finish, so nothing is left running behind the test.</summary>
    public void FinishLaunch() => Kit.WaitUntil(
        () => Session.L.Cell.CurrentAttempt?.Lifecycle is not (LaunchLifecycle.Launching or LaunchLifecycle.Committing),
        "the abandoned launch to finish");

    public ValueTask DisposeAsync()
    {
        _releaseOpen.TrySetResult();
        return ValueTask.CompletedTask;
    }

    private sealed class FixedVersion : IEtabsInstalledVersion
    {
        public string Read() => "23.3.0";
    }

    private sealed class HeldOpen(Task gate) : IOpenModelService
    {
        public Task<Result<OpenModelData>> OpenModelAsync(string filePath, bool save, bool newInstance) =>
            throw new NotSupportedException();

        public async Task<Result<OpenModelData>> OpenModelOnAppAsync(ETABSApplication app, string filePath, bool save)
        {
            await gate.ConfigureAwait(false);
            return Result.Ok(new OpenModelData { FilePath = filePath });
        }
    }

    /// <summary>The real session; <c>GetOrStart</c> runs the real launch and returns no COM wrapper.</summary>
    private sealed class LaunchingSession(EtabsSession inner) : IEtabsSession
    {
        public ETABSApplication GetOrStart()
        {
            _ = inner.GetOrStartOwned();
            return null!;
        }

        public IManagedEtabsApplication GetOrStartOwned() => inner.GetOrStartOwned();

        public bool IsStarted => inner.IsStarted;

        public int? ProcessId => inner.ProcessId;

        public Result RevealForExplicitUserRequest() => throw new NotSupportedException("background opens only");

        public Result CertifyNoUnconsentedExposure() => inner.CertifyNoUnconsentedExposure();

        public void MarkVisibilityStage(string stage) => inner.MarkVisibilityStage(stage);

        public ManagedEtabsShutdownResult Shutdown() => inner.Shutdown();

        public ManagedEtabsShutdownResult ShutdownWhileWorkerBlocked() => inner.ShutdownWhileWorkerBlocked();

        public void Dispose()
        {
        }
    }
}
