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

    // T9. Mutations caught: an endless grace (no START_BLOCKED), the licenceSignIn reason
    // dropped, and an auto-dismiss (the window would be gone, or a dismiss counted).
    [Fact]
    public void ALicenceWindowThatStaysIsStartBlockedAfterTheGraceWithTheReasonAndNeverDismissed()
    {
        var rig = new LauncherRig();
        rig.Windows.Windows.Add((Identity.Pid, Licence));
        var dialogs = new CountingDialogs(new EtabsDialogWindow(Licence.Handle, Licence.Title, []));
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
        Assert.Equal(StartupWindowTrace.LineCap, lines.Count(line => line.StartsWith("startup window: ", StringComparison.Ordinal)));
        Assert.Single(lines, line => line.StartsWith("startup window trace capped", StringComparison.Ordinal));
        var readiness = Assert.Single(lines, line => line.StartsWith("startup readiness: ", StringComparison.Ordinal));
        var times = ReadinessTimes().Match(readiness);
        Assert.True(times.Success, readiness);
        Assert.Equal(4, times.Groups.Values.Skip(1).Count(group => long.TryParse(group.Value, out _)));
        Assert.Contains(
            "startup window: title='Loading 1' class='" + WinForms + "' owner=1 enabled=1 msSinceStart=0",
            lines);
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

    private sealed class CountingDialogs(EtabsDialogWindow dialog) : IEtabsDialogWindowSource
    {
        private int _dismissals;

        public int Dismissals => Volatile.Read(ref _dismissals);

        public IReadOnlyList<EtabsDialogWindow> FindModalDialogs(int pid) => [dialog];

        public bool TryDismiss(EtabsDialogWindow dialog)
        {
            Interlocked.Increment(ref _dismissals);
            return false;
        }
    }
}
