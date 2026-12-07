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
/// <c>#32770</c> in every phase. T11 and T11a-T11f run through the dispatcher with the real
/// watchdog, wired as the daemon wires it, over the real session and launcher; T11d, T11e and
/// T11f are also kept as direct watchdog tests over real launch states (the spanning scan of
/// T11e exists only there).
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
        var (result, rig, dialogs) = await ReadyScenario(ordinary: false);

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
        var (result, _, dialogs, held) = await ReadyDuringScanScenario(ordinary: false);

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
        var (result, rig, dialogs) = await AbortScenario(ordinary: false);

        Assert.False(result.Success);
        Assert.StartsWith("[ETABS_MODAL_DIALOG] ", result.Error, StringComparison.Ordinal);
        Assert.Contains("License Message", result.Error, StringComparison.Ordinal);
        Assert.True(dialogs.ScansInLaunchPhase >= 1, "the dialog must first have been left to the launcher");
        // The reporting scan may have begun in the launch phase and been revalidated after it
        // (R6), so no count of after-phase scans is asserted; the report itself is the proof.
        // Card T11c: Terminating or, once the unconfirmed answer is in, Ended.
        Assert.Contains(rig.Cell.CurrentAttempt!.Lifecycle, new[] { LaunchLifecycle.Terminating, LaunchLifecycle.Ended });
        Assert.Equal(0, dialogs.Dismissals);
    }

    // T11d (clear) THROUGH THE DISPATCHER (Sol r1 F4). The dispatcher scans only a published pid,
    // so "cleared" is reached inside a scan: it begins in the launch phase, the launch is ended
    // with a confirmed exit (publication cleared, no attempt current) while the scan is held, and
    // the released scan reports the licence dialog. Mutation caught: "no attempt" read as launch
    // phase (the scan would suppress and the command keep waiting).
    [Fact]
    public async Task ThroughTheDispatcherAScanThatEndsWithThePublicationClearedGivesOrdinaryHandling()
    {
        var (result, rig, dialogs) = await ClearedScenario(ordinary: false);

        Assert.False(result.Success);
        Assert.StartsWith("[ETABS_MODAL_DIALOG] ", result.Error, StringComparison.Ordinal);
        Assert.Contains("License Message", result.Error, StringComparison.Ordinal);
        Assert.Null(rig.Cell.CurrentAttempt);
        Assert.Null(rig.Cell.Identity);
        Assert.True(dialogs.ScansInLaunchPhase >= 1, "the dialog must first have been left to the launcher");
        Assert.Equal(0, dialogs.Dismissals);
    }

    // T11e (retry) THROUGH THE DISPATCHER (Sol r1 F4), with a fresh process for attempt 2. Attempt
    // 1 is blocked by the licence window and ends START_BLOCKED (the dialog was left to the
    // launcher, not reported); the session's next open starts attempt 2, whose launch phase also
    // leaves it to the launcher, and succeeds. Two attempt identities seen. Mutation caught: a
    // suppression keyed to the first attempt (or to no attempt) - attempt 2's open would end with
    // ETABS_MODAL_DIALOG. The scan that SPANS the attempt change cannot be built through the
    // dispatcher (a cleared publication gives it no pid to scan); the direct test below keeps it.
    [Fact]
    public async Task ThroughTheDispatcherARetriedLaunchIsANewAttemptWhoseLaunchPhaseIsLeftToTheLauncher()
    {
        var (first, second, rig, dialogs) = await RetryScenario(ordinary: false);

        Assert.Equal(EtabsLaunchErrorCodes.StartBlocked, Assert.IsType<EtabsLaunchException>(first).Code);
        Assert.True(Assert.IsAssignableFrom<Result>(second).Success, ((Result)second!).Error);
        Assert.Equal(2, rig.Spawner.StartCount);
        Assert.Equal(2, rig.Spawner.Spawned.Distinct().Count());
        var attempts = dialogs.AttemptsSeen.Distinct().ToList();
        Assert.Equal(2, attempts.Count);
        Assert.All(attempts, attempt => Assert.True(dialogs.LaunchPhaseScansOf(attempt) >= 2));
        Assert.Equal(0, dialogs.Dismissals);
    }

    // T11f THROUGH THE DISPATCHER (Sol r1 F4): each of the five situations above, with an ordinary
    // #32770 raised once the situation is reached; it is reported in all five (count asserted).
    // Mutation caught: ordinary-modal detection lost in any phase.
    [Fact]
    public async Task ThroughTheDispatcherAnOrdinaryDialogIsReportedInEverySituation()
    {
        var results = new List<(string Name, Result Result, int Dismissals)>();
        var (ready, _, readyDialogs) = await ReadyScenario(ordinary: true);
        results.Add(("a: Ready", ready, readyDialogs.Dismissals));
        var (duringScan, _, scanDialogs, _) = await ReadyDuringScanScenario(ordinary: true);
        results.Add(("b: Ready during the scan", duringScan, scanDialogs.Dismissals));
        var (aborted, _, abortDialogs) = await AbortScenario(ordinary: true);
        results.Add(("c: Terminating", aborted, abortDialogs.Dismissals));
        var (cleared, _, clearDialogs) = await ClearedScenario(ordinary: true);
        results.Add(("d: cleared", cleared, clearDialogs.Dismissals));
        var (_, retried, _, retryDialogs) = await RetryScenario(ordinary: true);
        results.Add(("e: retried attempt", Assert.IsAssignableFrom<Result>(retried), retryDialogs.Dismissals));

        var reported = 0;
        foreach (var (name, result, dismissals) in results)
        {
            Assert.False(result.Success, name);
            Assert.StartsWith("[ETABS_MODAL_DIALOG] ", result.Error, StringComparison.Ordinal);
            if (result.Error!.Contains(LicenceDialogSource.Ordinary.Title, StringComparison.Ordinal))
            {
                reported++;
            }

            Assert.Equal(0, dismissals);
        }

        Assert.Equal(5, reported);
    }

    private static async Task<(Result Result, LauncherRig Rig, LicenceDialogSource Dialogs)> ReadyScenario(bool ordinary)
    {
        var rig = new LauncherRig();
        var dialogs = new LicenceDialogSource(rig.Cell);
        if (ordinary)
        {
            dialogs.OrdinaryWhen = attempt => attempt?.Lifecycle == LaunchLifecycle.Ready;
        }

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
        return (result, rig, dialogs);
    }

    private static async Task<(Result Result, LauncherRig Rig, LicenceDialogSource Dialogs, int Held)> ReadyDuringScanScenario(bool ordinary)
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
        dialogs.OrdinaryUp = ordinary;
        dialogs.ReleaseHeld();
        var result = Assert.IsAssignableFrom<Result>(await open.WaitAsync(Kit.TestDeadline, TestContext.Current.CancellationToken));
        return (result, rig, dialogs, held);
    }

    private static async Task<(Result Result, LauncherRig Rig, LicenceDialogSource Dialogs)> AbortScenario(bool ordinary)
    {
        var rig = new LauncherRig(
            new ManagedEtabsLauncherOptions
            {
                StartupDeadline = TimeSpan.FromMilliseconds(1500),
                AttachPollInterval = TimeSpan.FromMilliseconds(10),
                ForcedExitTimeout = TimeSpan.FromMilliseconds(200),
                GracefulCleanupWait = TimeSpan.Zero
            },
            SystemManagedEtabsClock.Instance,
            new FakeSpawnedProcess(Identity) { RefusesToExit = true });
        var dialogs = new LicenceDialogSource(rig.Cell);
        if (ordinary)
        {
            dialogs.OrdinaryWhen = attempt => attempt?.Lifecycle is LaunchLifecycle.Terminating or LaunchLifecycle.Ended;
        }

        rig.Attach.OnAttach = () =>
        {
            // The dialog is first left to the launcher (one launch-phase scan), then the
            // supervisor ends the launch at the deadline.
            Kit.WaitUntil(() => dialogs.ScansInLaunchPhase >= 1, "a launch-phase scan");
            rig.Process.Killed.Signalled("the supervisor to end the launch");
        };
        await using var dispatch = new LaunchDispatchRig(rig, dialogs);

        var result = Assert.IsAssignableFrom<Result>(await dispatch.OpenAsync().WaitAsync(Kit.TestDeadline, TestContext.Current.CancellationToken));
        return (result, rig, dialogs);
    }

    private static async Task<(Result Result, LauncherRig Rig, LicenceDialogSource Dialogs)> ClearedScenario(bool ordinary)
    {
        var rig = new LauncherRig();
        var dialogs = new LicenceDialogSource(rig.Cell);
        var attachEntered = new ManualResetEventSlim(false);
        var releaseAttach = new ManualResetEventSlim(false);
        var attachReturned = new ManualResetEventSlim(false);
        var once = 0;
        rig.Attach.OnAttach = () =>
        {
            if (Interlocked.Exchange(ref once, 1) == 0)
            {
                attachEntered.Set();
                releaseAttach.Signalled("the test to release the attach");
                attachReturned.Set();
            }
        };
        await using var dispatch = new LaunchDispatchRig(rig, dialogs);

        var open = dispatch.OpenAsync();
        attachEntered.Signalled("the launch to reach the attach");
        var attempt = rig.Cell.CurrentAttempt!;
        Kit.WaitUntil(() => dialogs.ScansInLaunchPhase >= 1, "a launch-phase scan");
        _ = dialogs.HoldNextScan();
        dialogs.HoldEntered.Signalled("the held scan to start");
        Assert.Equal(LaunchLifecycle.Launching, dialogs.HeldScanPhase);

        // The launch is ended with a confirmed exit: the publication is cleared.
        var shutdown = attempt.TerminateLaunch(TimeSpan.FromSeconds(5));
        Assert.True(shutdown!.Success);
        Assert.Null(rig.Cell.CurrentAttempt);
        dialogs.OrdinaryUp = ordinary;
        dialogs.ReleaseHeld();
        var result = Assert.IsAssignableFrom<Result>(await open.WaitAsync(Kit.TestDeadline, TestContext.Current.CancellationToken));

        // Let the abandoned launch see its abort, so nothing runs on behind the test.
        releaseAttach.Set();
        attachReturned.Signalled("the abandoned launch to leave the attach");
        return (result, rig, dialogs);
    }

    private static async Task<(object? First, object? Second, LauncherRig Rig, LicenceDialogSource Dialogs)> RetryScenario(bool ordinary)
    {
        var rig = new LauncherRig();
        rig.Spawner.Fresh = () => new FakeSpawnedProcess(Identity);
        var dialogs = new LicenceDialogSource(rig.Cell);
        EtabsLaunchState? firstAttempt = null;
        if (ordinary)
        {
            dialogs.OrdinaryWhen = attempt => attempt is not null
                && Volatile.Read(ref firstAttempt) is { } first
                && !ReferenceEquals(attempt, first);
        }

        var licence = new StartupWindow(LicenceDialogSource.Licence.Handle, LicenceDialogSource.Licence.Title, "#32770");
        var secondGone = false;
        rig.Windows.Dynamic = _ =>
        {
            var attempt = rig.Cell.CurrentAttempt;
            if (attempt is null)
            {
                return [];
            }

            if (Interlocked.CompareExchange(ref firstAttempt, attempt, null) is null)
            {
                // Attempt 1: seen by the watchdog in its launch phase, then blocked to the grace.
                Kit.WaitUntil(() => dialogs.LaunchPhaseScansOf(attempt) >= 2, "attempt 1 launch-phase scans");
                return [licence];
            }

            if (ReferenceEquals(attempt, firstAttempt))
            {
                return [licence];
            }

            if (!secondGone)
            {
                Kit.WaitUntil(() => dialogs.LaunchPhaseScansOf(attempt) >= (ordinary ? 1 : 2), "attempt 2 launch-phase scans");
                secondGone = true;
                dialogs.LicenceUp = ordinary;
                return [licence];
            }

            return [];
        };
        await using var dispatch = new LaunchDispatchRig(rig, dialogs);

        var first = await Record.ExceptionAsync(dispatch.OpenAsync);
        var second = await dispatch.OpenAsync().WaitAsync(Kit.TestDeadline, TestContext.Current.CancellationToken);
        if (ordinary)
        {
            dispatch.FinishLaunch();
        }

        return (first, second, rig, dialogs);
    }

    // T11d (clear), against the watchdog directly (kept beside the dispatcher scenario above): a
    // cleared publication leaves the dispatcher no pid to scan at all, so the watched pid is given
    // explicitly. Mutation caught: "no current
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

    /// <summary>Raises the ordinary dialog for the scans whose current attempt satisfies it.</summary>
    public Func<EtabsLaunchState?, bool>? OrdinaryWhen { get; set; }

    private readonly ConcurrentDictionary<EtabsLaunchState, int> _launchPhaseByAttempt = new();

    /// <summary>Scans taken in <paramref name="attempt"/>'s launch phase.</summary>
    public int LaunchPhaseScansOf(EtabsLaunchState attempt) =>
        _launchPhaseByAttempt.TryGetValue(attempt, out var scans) ? scans : 0;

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
            _ = _launchPhaseByAttempt.AddOrUpdate(reading.Attempt!, 1, (_, scans) => scans + 1);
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
        if (OrdinaryUp || OrdinaryWhen?.Invoke(reading.Attempt) == true)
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
        // The daemon's wiring (EtabsModalDialogWatchdog(LaunchPublicationCell)): the default scan
        // timeout, the session's cell, and the SAME window source for the startup-blocker branch
        // as for the launcher. Only the poll and settle are shortened.
        Watchdog = new EtabsModalDialogWatchdog(
            dialogs,
            TimeSpan.FromMilliseconds(5),
            TimeSpan.FromMilliseconds(5),
            scanTimeout: null,
            launcher.Cell,
            launcher.Windows);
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
