using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using EtabExtension.CLI.Shared.Infrastructure.Etabs.Session;
using Xunit;

namespace EtabExtension.CLI.Tests;

/// <summary>
/// Cloud-licence start card, slice S1, rules R4, R5, R7 and R10 (L2, L3): in the launch phase a
/// licence/auth window or a disabled known main window is not a blocker at first sight; while one
/// is up nothing is attached, probed or hidden; it becomes ETABS_START_BLOCKED only after the
/// grace or at the deadline; and the startup is traced. ETABS-free.
/// </summary>
public sealed partial class LaunchStartupGraceTests
{
    private static readonly ManagedProcessIdentity Identity = Kit.Identity;
    private const string WinForms = "WindowsForms10.Window.8.app.0.1f550a4_r3_ad1";
    private static readonly TimeSpan Grace = new ManagedEtabsLauncherOptions().LicenceGrace;
    private static readonly TimeSpan Poll = new ManagedEtabsLauncherOptions().AttachPollInterval;
    private static readonly TimeSpan Deadline = new ManagedEtabsLauncherOptions().StartupDeadline;

    private static readonly StartupWindow Licence = new(0x300, " License Message", WinForms);
    private static readonly StartupWindow Main = new(0x200, "ETABS  ", WinForms);
    private static readonly StartupWindow Progress = new(0x400, "Opening", WinForms);

    private static JsonObject DetailOf(string message)
    {
        var (_, detail) = LaunchFailureFinalizer.SplitDetail(message);
        return Assert.IsType<JsonObject>(detail);
    }

    // T7, two cases asserted (a licence window; a disabled known main window behind another
    // visible window), each up for 5 s then gone. Mutations caught: blocking at first sight (the
    // launch would fail at 0 s), and R5 applied to one category only (an attach, probe or Hide
    // would happen while the other category is up).
    [Theory]
    [InlineData("licence")]
    [InlineData("disabledMain")]
    public void AGracedBlockerUpForFiveSecondsThenGoneLetsTheLaunchSucceedAndNothingTouchesItMeanwhile(string category)
    {
        var rig = new LauncherRig();
        var gone = TimeSpan.FromSeconds(5);
        rig.Windows.MainEnabled = false;
        rig.Windows.Dynamic = _ => rig.Clock.Elapsed < gone
            ? category == "licence" ? [Licence] : [Main, Progress]
            : [Main];
        var touchedWhileUp = 0;
        rig.Attach.OnAttach = () =>
        {
            if (rig.Clock.Elapsed < gone)
            {
                touchedWhileUp++;
            }
        };

        var managed = rig.Launcher.Launch(rig.NewState());

        Assert.NotNull(managed);
        Assert.Equal(0, touchedWhileUp);
        Assert.Equal(1, rig.Attach.AttachCalls);
        Assert.Equal(1, rig.Api.SapModelReads - 1); // one probe read, plus the post-Hide check
        Assert.Equal(1, rig.Api.HideCalls);
        Assert.True(rig.Windows.Scans >= gone / Poll, $"only {rig.Windows.Scans} scans");
        Assert.Equal(0, rig.Process.KillCount);
    }

    // T8. Mutation caught: the blocker assessment not repeated immediately before the Hide.
    [Fact]
    public void ABlockerAppearingBetweenTheProbeAndTheHideHoldsTheHideUntilItClears()
    {
        var rig = new LauncherRig();
        var upFrom = TimeSpan.MaxValue;
        var clearsAt = TimeSpan.MaxValue;
        rig.Api.OnVisible = () =>
        {
            if (rig.Api.VisibleCalls == 1)
            {
                upFrom = rig.Clock.Elapsed;
                clearsAt = upFrom + TimeSpan.FromSeconds(3);
            }
        };
        rig.Windows.Dynamic = _ => rig.Clock.Elapsed >= upFrom && rig.Clock.Elapsed < clearsAt ? [Licence] : [];
        var hideAt = TimeSpan.Zero;
        rig.Api.HideFault = _ =>
        {
            hideAt = rig.Clock.Elapsed;
            return null;
        };

        var managed = rig.Launcher.Launch(rig.NewState());

        Assert.NotNull(managed);
        Assert.Equal(1, rig.Api.HideCalls);
        Assert.True(hideAt >= clearsAt, $"Hide at {hideAt}, the blocker cleared at {clearsAt}");
        Assert.Equal(2, rig.Attach.AttachCalls); // the first object was dropped, never hidden
        Assert.Equal(0, rig.Api.ExitCount);
    }

    // The real guard first sees an ordinary material window. A licence window then arrives
    // during its poll. When it clears, another ordinary observation still has to pass.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALicenceWindowAppearingDuringNativeConfirmationUsesTheLaunchGrace(bool clears)
    {
        var rig = new LauncherRig();
        var surface = new LateLicenceSurface(rig.Clock, clears);
        rig.Windows.Dynamic = _ => surface.StartupWindows();
        var launcher = new ManagedEtabsLauncher(
            rig.Census,
            new FakeResolver(Identity.ExecutablePath),
            rig.Attach,
            new FakeVersionProbe(),
            rig.Diagnostics,
            surface,
            rig.Clock,
            rig.Spawner,
            rig.Windows,
            new ManagedEtabsLauncherOptions());

        var failure = Record.Exception(() => launcher.Launch(rig.NewState()));

        Assert.Equal(1, rig.Api.CompletedHides);
        Assert.Equal(1, rig.Api.HideCalls);
        Assert.Equal(1, rig.Attach.AttachCalls);
        Assert.Equal(TimeSpan.Zero, surface.FirstNativePoll);
        var firstSeen = Assert.IsType<TimeSpan>(surface.FirstLicencePoll);
        Assert.Equal(ManagedEtabsWindowPolicy.Default.PollInterval, firstSeen);
        var guard = Assert.IsType<ManagedEtabsWindowGuard>(surface.Guard);

        if (clears)
        {
            Assert.Null(failure);
            Assert.Equal(ManagedEtabsVisibilityState.BackgroundHidden, guard.State);
            Assert.Equal(3, surface.NativePolls);
            Assert.Equal(0, rig.Process.KillCount);
            Assert.True(rig.Clock.Elapsed - firstSeen > ManagedEtabsWindowPolicy.Default.ConfirmationDeadline);
            Assert.True(rig.Clock.Elapsed - firstSeen < Grace);
        }
        else
        {
            var error = Assert.IsType<EtabsLaunchException>(failure);
            Assert.Equal(EtabsLaunchErrorCodes.StartBlocked, error.Code);
            Assert.InRange(rig.Clock.Elapsed - firstSeen, Grace, Grace + ManagedEtabsWindowPolicy.Default.PollInterval);
            var detail = DetailOf(error.Message);
            Assert.Equal(LaunchFailureFinalizer.ReasonLicenceSignIn, (string?)detail["reason"]);
            Assert.False((bool)detail["dismissed"]!);
            Assert.Equal(1, surface.NativePolls);
            Assert.Equal(1, rig.Process.KillCount);
        }
    }

    private sealed class LateLicenceSurface(FakeClock clock, bool clears)
        : IManagedEtabsWindowGuardFactory, ITopLevelWindows, IVirtualDesktop
    {
        private static readonly TimeSpan NativePoll = ManagedEtabsWindowPolicy.Default.PollInterval;
        private static readonly TimeSpan LicenceDuration =
            ManagedEtabsWindowPolicy.Default.ConfirmationDeadline + TimeSpan.FromSeconds(1);
        private static readonly WindowBounds Window = new(10, 10, 120, 90);

        public TimeSpan? FirstNativePoll { get; private set; }
        public TimeSpan? FirstLicencePoll { get; private set; }
        public int NativePolls { get; private set; }
        public ManagedEtabsWindowGuard? Guard { get; private set; }
        public WindowBounds Bounds => new(0, 0, 800, 600);

        public IManagedEtabsWindowGuard Activate(IOwnedEtabsProcess ownedProcess)
        {
            var guard = new ManagedEtabsWindowGuard(
                ownedProcess,
                this,
                new ManagedEtabsWindowPolicy(
                    ManagedEtabsWindowPolicy.Default.ConfirmationDeadline,
                    NativePoll,
                    ManagedEtabsWindowPolicy.Default.BackstopSweepInterval,
                    clock),
                monitor: null,
                desktop: this);
            Guard = guard;
            return guard;
        }

        public IReadOnlyList<StartupWindow> StartupWindows()
        {
            if (!LicenceIsUp())
            {
                return [];
            }

            FirstLicencePoll ??= clock.Elapsed;
            return [Licence];
        }

        public IReadOnlyList<TopLevelWindow> Enumerate()
        {
            NativePolls++;
            FirstNativePoll ??= clock.Elapsed;
            if (LicenceIsUp())
            {
                return [new(Licence.Handle, Identity.Pid, true, Window)];
            }

            if (clock.Elapsed < FirstNativePoll.Value + LicenceDuration + NativePoll * 2)
            {
                return [new(Main.Handle, Identity.Pid, true, Window)];
            }

            return [];
        }

        private bool LicenceIsUp() =>
            FirstNativePoll is { } first
            && clock.Elapsed >= first + NativePoll
            && (!clears || clock.Elapsed < first + NativePoll + LicenceDuration);
    }

    // T9. Mutations caught: an endless grace (no START_BLOCKED), the licenceSignIn reason
    // dropped, and an auto-dismiss (the window would be gone, or a dismiss counted).
    [Fact]
    public void ALicenceWindowThatStaysIsStartBlockedAfterTheGraceWithTheReasonAndNeverDismissed()
    {
        var rig = new LauncherRig();
        rig.Windows.Windows.Add((Identity.Pid, Licence));
        // The dialog lives as long as the process does (it dies with the killed handle).
        var dialogs = new CountingDialogs(
            new EtabsDialogWindow(Licence.Handle, Licence.Title, []),
            () => !rig.Process.HasExited);
        var watchdog = new EtabsModalDialogWatchdog(
            dialogs,
            TimeSpan.FromMilliseconds(5),
            TimeSpan.FromMilliseconds(5),
            TimeSpan.FromSeconds(5),
            rig.Cell);
        var state = rig.NewState();

        var guarded = watchdog.GuardAsync(
            () => rig.Cell.Identity?.Pid,
            () => Task.Run<object>(() => Record.Exception(() => rig.Launcher.Launch(state))!),
            CancellationToken.None).Within("the guarded launch");

        var error = Assert.IsType<EtabsLaunchException>(guarded);
        Assert.Equal(EtabsLaunchErrorCodes.StartBlocked, error.Code);
        Assert.InRange(rig.Clock.Elapsed, Grace, Grace + Poll);
        var detail = DetailOf(error.Message);
        Assert.Equal(LaunchFailureFinalizer.ReasonLicenceSignIn, (string?)detail["reason"]);
        Assert.False((bool)detail["dismissed"]!);
        Assert.Equal("launch", (string?)detail["phase"]);
        Assert.Equal(0, dialogs.Dismissals);
        Assert.Single(rig.Windows.VisibleTopLevelWindows(Identity.Pid));
        Assert.Equal(0, rig.Attach.AttachCalls);
        Assert.Equal(1, rig.Process.KillCount);
    }

    // T10 (through the dispatcher, real watchdog active). A licence window flickers 10 s on / 1 s
    // off while the instance stays UNREADY. Mutation caught: a grace/deadline timer that resets on
    // flicker and hides the deadline - the launch must still end at 60 s.
    [Fact]
    public async Task AFlickeringBlockerOnAnUnreadyInstanceEndsAtTheDeadline()
    {
        var clock = new ScaledClock(TimeSpan.Zero);
        var rig = new LauncherRig(clock: clock);
        rig.Attach.NullsBeforeSuccess = int.MaxValue;
        rig.Windows.Dynamic = _ => clock.Elapsed.Ticks % TimeSpan.FromSeconds(11).Ticks < TimeSpan.FromSeconds(10).Ticks
            ? [Licence]
            : [];
        await using var dispatch = new LaunchDispatchRig(rig, new LicenceDialogSource(rig.Cell) { LicenceUp = false });

        var error = await Assert.ThrowsAsync<EtabsLaunchException>(dispatch.OpenAsync);

        Assert.InRange(clock.Elapsed, Deadline, Deadline + Poll);
        Assert.Equal(EtabsLaunchErrorCodes.StartBlocked, error.Code); // present at 60 s
        Assert.Equal(LaunchFailureFinalizer.ReasonLicenceSignIn, (string?)DetailOf(error.Message)["reason"]);
        Assert.True(rig.Attach.AttachCalls > 0, "the off-seconds must have been used to attach");
        Assert.Equal(1, rig.Process.KillCount);
    }

    // T14 (L2, L3). Mutations caught: an uncapped trace, and the readiness line missing or
    // printed more than once.
    [Fact]
    public void TheStartupWindowTraceIsCappedAtFortyLinesAndOneReadinessLineCarriesFourTimes()
    {
        var rig = new LauncherRig(process: new FakeSpawnedProcess(Identity) { NoWindowPolls = 50 });
        var scans = 0;
        rig.Windows.Dynamic = _ =>
        {
            scans++;
            return scans <= 50 ? [new StartupWindow(0x500 + scans, $"Loading {scans}", WinForms, Owner: 0x999)] : [Main];
        };
        rig.Windows.MainEnabled = true;

        _ = rig.Launcher.Launch(rig.NewState());

        var lines = rig.Diagnostics.ToString().Split(Environment.NewLine);
        Assert.Equal(StartupWindowTrace.LineCap, lines.Count(IsTraceLine));
        Assert.Single(lines, line => line.StartsWith("startup window trace capped", StringComparison.Ordinal));
        var readiness = Assert.Single(lines, line => line.StartsWith("startup readiness: ", StringComparison.Ordinal));
        var times = ReadinessTimes().Match(readiness);
        Assert.True(times.Success, readiness);
        Assert.Equal(4, times.Groups.Values.Skip(1).Count(group => long.TryParse(group.Value, out _)));
        Assert.Contains(
            "startup window: title='Loading 1' class='" + WinForms + "' owner=1 enabled=1 msSinceStart=0",
            lines);
    }

    // Sol r1 F5 (L2), three transitions asserted. Mutations caught: removals not traced (a
    // licence window that goes would leave no line), the empty-set transition not traced, and
    // either kind of line outside the cap.
    [Fact]
    public void AWindowThatLeavesAndAnEmptySetAreTracedWithinTheCap()
    {
        var writer = new StringWriter();
        var trace = new StartupWindowTrace(writer);

        trace.Observe([Licence, Main], _ => false, TimeSpan.FromMilliseconds(100));
        trace.Observe([Main], _ => false, TimeSpan.FromMilliseconds(200));
        trace.Observe([], _ => false, TimeSpan.FromMilliseconds(300));

        var lines = writer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(
            [
                "startup window: title=' License Message' class='" + WinForms + "' owner=0 enabled=0 msSinceStart=100",
                "startup window: title='ETABS  ' class='" + WinForms + "' owner=0 enabled=0 msSinceStart=100",
                "startup window gone: title=' License Message' class='" + WinForms + "' owner=0 enabled=0 msSinceStart=200",
                "startup window gone: title='ETABS  ' class='" + WinForms + "' owner=0 enabled=0 msSinceStart=300",
                "startup window set empty: msSinceStart=300",
            ],
            lines);
        Assert.Equal(5, trace.Lines);

        // Removals and the empty set take lines of the cap like any other.
        var capped = new StringWriter();
        var full = new StartupWindowTrace(capped);
        for (var n = 0; n < StartupWindowTrace.LineCap; n++)
        {
            full.Observe([new StartupWindow(0x1000 + n, $"w{n}", WinForms)], _ => true, TimeSpan.Zero);
            full.Observe([], _ => true, TimeSpan.Zero);
        }

        var cappedLines = capped.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(StartupWindowTrace.LineCap, cappedLines.Count(IsTraceLine));
        Assert.Equal(StartupWindowTrace.LineCap, full.Lines);
        Assert.Single(cappedLines, line => line.StartsWith("startup window trace capped", StringComparison.Ordinal));
    }

    private static bool IsTraceLine(string line) =>
        line.StartsWith("startup window: ", StringComparison.Ordinal)
        || line.StartsWith("startup window gone: ", StringComparison.Ordinal)
        || line.StartsWith("startup window set empty: ", StringComparison.Ordinal);

    // Sol r1 F2. The pre-Hide scan is held; a shutdown takes the launch meanwhile; the scan is
    // released with no blocker. Mutation caught: no lifecycle fence between that scan and the
    // Hide (the Hide would run on a launch that is no longer ours).
    [Fact]
    public void AShutdownDuringThePreHideScanMeansNoHide()
    {
        var rig = new LauncherRig();
        var state = rig.NewState();
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var held = 0;
        rig.Windows.Dynamic = _ =>
        {
            if (rig.Api.VisibleCalls >= 1 && Interlocked.Exchange(ref held, 1) == 0)
            {
                entered.Set();
                release.Signalled("the test to release the pre-Hide scan");
            }

            return [];
        };

        var launch = Task.Run(() => Record.Exception(() => rig.Launcher.Launch(state)));
        entered.Signalled("the launch to reach the pre-Hide scan");
        var shutdown = state.TerminateLaunch(TimeSpan.FromSeconds(5));
        release.Set();
        var error = Assert.IsType<EtabsLaunchException>(launch.Within("the launch to end"));

        Assert.True(shutdown!.Success);
        Assert.Equal(EtabsLaunchErrorCodes.LaunchAborted, error.Code);
        Assert.Equal(1, rig.Api.VisibleCalls);
        Assert.Equal(0, rig.Api.HideCalls);
        Assert.Equal(0, rig.Api.ExitCount);
    }

    // Sol r1 F2. The deadline passes during the pre-Hide scan. Mutation caught: no deadline check
    // between that scan and the Hide (a Hide after the deadline, and a launch that succeeds late).
    [Fact]
    public void TheDeadlinePassingDuringThePreHideScanMeansNoHide()
    {
        var rig = new LauncherRig();
        var once = 0;
        rig.Windows.Dynamic = _ =>
        {
            if (rig.Api.VisibleCalls >= 1 && Interlocked.Exchange(ref once, 1) == 0)
            {
                rig.Clock.Wait(Deadline);
            }

            return [];
        };

        var error = Assert.Throws<EtabsLaunchException>(() => rig.Launcher.Launch(rig.NewState()));

        Assert.Equal(EtabsLaunchErrorCodes.StartTimeout, error.Code);
        Assert.Equal(1, rig.Api.VisibleCalls);
        Assert.Equal(0, rig.Api.HideCalls);
        Assert.Equal(1, rig.Process.KillCount);
    }

    // L2: a window set that does not change writes nothing more, and a failed scan is written once.
    [Fact]
    public void AnUnchangedWindowSetIsTracedOnceAndAFailedScanIsLoggedOnce()
    {
        var writer = new StringWriter();
        var trace = new StartupWindowTrace(writer);

        for (var poll = 0; poll < 5; poll++)
        {
            trace.Observe([Main], _ => true, TimeSpan.FromMilliseconds(poll * 100));
            trace.ScanFailed(new InvalidOperationException("no desktop"));
        }

        var lines = writer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Equal(1, trace.Lines);
        Assert.Single(lines, line => line.StartsWith("startup window scan failed: ", StringComparison.Ordinal));
    }

    [GeneratedRegex(@"^startup readiness: mainWindowMs=(\d+); attachMs=(\d+); sapModelMs=(\d+); visibleMs=(\d+)$")]
    private static partial Regex ReadinessTimes();

    private sealed class CountingDialogs(EtabsDialogWindow dialog, Func<bool> up) : IEtabsDialogWindowSource
    {
        private int _dismissals;

        public int Dismissals => Volatile.Read(ref _dismissals);

        public IReadOnlyList<EtabsDialogWindow> FindModalDialogs(int pid) => up() ? [dialog] : [];

        public bool TryDismiss(EtabsDialogWindow dialog)
        {
            Interlocked.Increment(ref _dismissals);
            return false;
        }
    }
}
