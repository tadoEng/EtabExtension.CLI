using System.Runtime.InteropServices;
using EtabExtension.CLI.Shared.Infrastructure.Etabs.Session;
using Xunit;

namespace EtabExtension.CLI.Tests;

/// <summary>
/// Cloud-licence start card, slice S1, rules R1-R3 and R8: an attached object is used only after
/// a read-only readiness probe passes, the Hide is retried only on the structured null-reference
/// identity (ruling LR1), the probe and Hide sit between the lifecycle fences, and an object that
/// never passed the probe is never asked to exit. ETABS-free.
/// </summary>
public sealed class LaunchReadinessProbeTests
{
    private const int EPointer = unchecked((int)0x80004003);

    private static ManagedEtabsLauncherOptions RealTime(int deadlineMs = 300) => new()
    {
        StartupDeadline = TimeSpan.FromMilliseconds(deadlineMs),
        AttachPollInterval = TimeSpan.FromMilliseconds(10),
        ForcedExitTimeout = TimeSpan.FromSeconds(5),
        GracefulCleanupWait = TimeSpan.Zero
    };

    // T1. Mutation caught: the readiness probe removed (an object whose Visible() throws is used
    // and hidden at once - one attach instead of four).
    [Fact]
    public void AProbeThatThrowsThreeTimesIsRetriedFourAttachesThenOneHide()
    {
        var rig = new LauncherRig();
        rig.Api.VisibleFault = call => call <= 3 ? new COMException("not ready", unchecked((int)0x80010001)) : null;

        var managed = rig.Launcher.Launch(rig.NewState());

        Assert.NotNull(managed);
        Assert.Equal(4, rig.Attach.AttachCalls);
        Assert.Equal(1, rig.Api.HideCalls);
        Assert.Equal(1, rig.Api.CompletedHides);
        Assert.Equal(3, rig.Clock.Waits.Count);
        Assert.Equal(0, rig.Api.ExitCount);
        Assert.Equal(0, rig.Process.KillCount);
    }

    // T2, two cases asserted. Mutation caught: a half probe (only Visible() checked, or a
    // SapModel that throws counted as usable) - the object would be hidden after one attach.
    [Theory]
    [InlineData("null")]
    [InlineData("throws")]
    public void ASapModelThatIsNullOrThrowsIsRetried(string sapModel)
    {
        var rig = new LauncherRig();
        if (sapModel == "null")
        {
            rig.Api.SapModelAvailable = read => read > 2;
        }
        else
        {
            rig.Api.SapModelFault = read => read <= 2 ? new COMException("no model yet") : null;
        }

        var managed = rig.Launcher.Launch(rig.NewState());

        Assert.NotNull(managed);
        Assert.Equal(3, rig.Attach.AttachCalls);
        Assert.Equal(1, rig.Api.HideCalls);
        Assert.Equal(0, rig.Api.ExitCount);
    }

    // T3, two cases asserted: NullReferenceException, and an E_POINTER COMException (HRESULT
    // only). Mutations caught: the LR1 retry removed (the first Hide throw would be fatal), and
    // success without a completed Hide (the always-failing companion must time out with no
    // certification).
    [Theory]
    [InlineData("NullReferenceException")]
    [InlineData("E_POINTER")]
    public void AHideFailingWithTheNullReferenceIdentityIsRetriedThenOneCompletedHideCertifies(string identity)
    {
        Exception NotReady() => identity == "E_POINTER"
            ? new COMException("Invalid pointer", EPointer)
            : new NullReferenceException("Object reference not set to an instance of an object.");

        var rig = new LauncherRig();
        rig.Api.HideFault = call => call == 1 ? NotReady() : null;

        var managed = rig.Launcher.Launch(rig.NewState());

        Assert.NotNull(managed);
        Assert.Equal(2, rig.Api.HideCalls);
        Assert.Equal(1, rig.Api.CompletedHides);
        Assert.Equal(2, rig.Attach.AttachCalls);
        Assert.Equal(1, rig.Guards.Activated[0].SuppressionConfirmations);
        Assert.Equal(1, rig.Guards.Activated[0].EnterBackgroundHiddenCalls);

        // The companion: a Hide that NEVER completes can never be a success.
        var never = new LauncherRig();
        never.Api.HideFault = _ => NotReady();

        var error = Assert.Throws<EtabsLaunchException>(() => never.Launcher.Launch(never.NewState()));

        Assert.Equal(EtabsLaunchErrorCodes.StartTimeout, error.Code);
        Assert.Equal(0, never.Api.CompletedHides);
        Assert.Equal(0, never.Guards.Activated[0].SuppressionConfirmations);
        Assert.Equal(0, never.Api.ExitCount);
        Assert.Equal(1, never.Process.KillCount);
    }

    // T4. Mutation caught: the LR1 retry widened to every Hide throw.
    [Fact]
    public void AHideThrowingAnyOtherExceptionIsFatalAfterOneAttempt()
    {
        var rig = new LauncherRig();
        rig.Api.HideFault = _ => new InvalidOperationException("Hide refused");

        var error = Assert.Throws<EtabsLaunchException>(() => rig.Launcher.Launch(rig.NewState()));

        Assert.Equal(EtabsLaunchErrorCodes.HiddenStateNotEstablished, error.Code);
        Assert.Equal(1, rig.Api.HideCalls);
        Assert.Equal(1, rig.Attach.AttachCalls);

        // The object passed the probe, so it may be asked to exit (R8); then our handle is killed.
        Assert.Equal(1, rig.Api.ExitCount);
        Assert.Equal(1, rig.Process.KillCount);
        Assert.Contains(
            "launch failed: code=ETABS_HIDDEN_STATE_NOT_ESTABLISHED; stage=cOAPI.Hide;",
            rig.Diagnostics.ToString(),
            StringComparison.Ordinal);
        Assert.Contains("exceptionType=System.InvalidOperationException;", rig.Diagnostics.ToString(), StringComparison.Ordinal);
    }

    // T5. Mutation caught: the fence after the probe dropped (a probe that completes after a
    // shutdown took the launch would go on to Hide and publish).
    [Fact]
    public void AProbeThatCompletesAfterTheFenceClosedIsDiscardedNoHideNoPublish()
    {
        var rig = new LauncherRig();
        var state = rig.NewState();
        var probeEntered = new ManualResetEventSlim(false);
        var releaseProbe = new ManualResetEventSlim(false);
        rig.Api.OnVisible = () =>
        {
            if (rig.Api.VisibleCalls == 1)
            {
                probeEntered.Set();
                releaseProbe.Signalled("the test to release the probe");
            }
        };

        var launch = Task.Run(() => Record.Exception(() => rig.Launcher.Launch(state)));
        probeEntered.Signalled("the launch to reach the probe");

        // A shutdown takes the launch while the probe is in flight.
        var shutdown = state.TerminateLaunch(TimeSpan.FromSeconds(5));
        releaseProbe.Set();
        var error = Assert.IsType<EtabsLaunchException>(launch.Within("the launch to end"));

        Assert.True(shutdown!.Success);
        Assert.Equal(EtabsLaunchErrorCodes.LaunchAborted, error.Code);
        Assert.Equal(0, rig.Api.HideCalls);
        Assert.Equal(0, rig.Api.ExitCount);
        Assert.DoesNotContain("window-guard-confirm-suppressed", rig.Events);
        Assert.DoesNotContain("startup readiness:", rig.Diagnostics.ToString(), StringComparison.Ordinal);
        Assert.Null(rig.Cell.Identity);
        Assert.Equal(LaunchLifecycle.Ended, state.Lifecycle);
    }

    // T6. Mutation caught: the probe outside the supervisor (a blocked probe would hang the
    // launch instead of ending as START_TIMEOUT with our own handle killed).
    [Fact]
    public void AProbeBlockedPastTheDeadlineIsReleasedByTheSupervisorKillingOurHandle()
    {
        var rig = new LauncherRig(RealTime(), SystemManagedEtabsClock.Instance);
        rig.Api.OnVisible = () => rig.Process.Killed.Signalled("the supervisor to end our handle");

        var launch = Task.Run(() => Assert.Throws<EtabsLaunchException>(() => rig.Launcher.Launch(rig.NewState())));
        var error = launch.Within("the launch to fail with ETABS_START_TIMEOUT");

        Assert.Equal(EtabsLaunchErrorCodes.StartTimeout, error.Code);
        Assert.Equal(1, rig.Process.KillCount);
        Assert.Equal(0, rig.Census.TerminateExactCalls);
        Assert.Equal(0, rig.Api.HideCalls);
        Assert.Equal(0, rig.Api.ExitCount);
        Assert.Null(rig.Records.Record);
    }

    // Two partial-preflight cases asserted. Mutation caught: restore the supervisor's timer
    // argument to _options.StartupDeadline, giving a blocked probe a fresh full budget.
    [Fact]
    public void APartiallyConsumedPreflightBudgetShortensTheBlockedProbeSupervisor()
    {
        var examined = 0;
        foreach (var consumed in new[] { TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(7) })
        {
            var options = RealTime(deadlineMs: 8000);
            var remaining = options.StartupDeadline - consumed;
            var clock = new FakeClock();
            var rig = new LauncherRig(options, clock, resolver: new SlowResolver(clock, consumed));
            var state = rig.NewState();
            using var probeEntered = new ManualResetEventSlim(false);
            rig.Api.OnVisible = () =>
            {
                probeEntered.Set();
                rig.Process.Killed.Signalled("the supervisor to release the blocked readiness probe");
            };

            var launch = Kit.OnDedicatedThread(() => Record.Exception(() => rig.Launcher.Launch(state)));
            var killedWithinRemaining = false;
            try
            {
                probeEntered.Signalled("the launch to block in the readiness probe");
                // The supervisor is a real timer. Allow scheduling slack, still well short of
                // a fresh eight-second deadline; preflight itself advances only the fake clock.
                killedWithinRemaining = rig.Process.Killed.Wait(remaining + TimeSpan.FromSeconds(1));
            }
            finally
            {
                // Drain the blocked launch even when the timer mutation misses our bound.
                if (!killedWithinRemaining)
                {
                    state.TerminateLaunch(options.ForcedExitTimeout);
                }
            }

            var failure = launch.Within("the timed-out launch to finish");
            Assert.True(killedWithinRemaining,
                $"The supervisor exceeded the remaining {remaining} after preflight consumed {consumed}.");
            var error = Assert.IsType<EtabsLaunchException>(failure);
            Assert.Equal(EtabsLaunchErrorCodes.StartTimeout, error.Code);
            Assert.Equal(consumed, clock.Elapsed);
            Assert.Equal(consumed, Assert.Single(clock.Waits));
            Assert.Equal(1, rig.Spawner.StartCount);
            Assert.Equal(1, rig.Attach.AttachCalls);
            Assert.Equal(1, rig.Api.VisibleCalls);
            Assert.Equal(1, rig.Process.KillCount);
            Assert.Equal(0, rig.Census.TerminateExactCalls);
            Assert.Equal(0, rig.Api.HideCalls);
            Assert.Equal(0, rig.Api.ExitCount);
            Assert.Null(rig.Cell.Identity);
            Assert.Null(rig.Records.Record);
            Assert.Equal(LaunchLifecycle.Ended, state.Lifecycle);
            examined++;
        }

        Assert.Equal(2, examined);
    }

    // R3: consuming the whole startup budget in preflight must not queue Process.Start.
    // The unrelated record fact is reported without clearing or interpreting that record.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADeadlineConsumedInPreflightNeverStartsAProcess(bool hasUnreadableRecord)
    {
        var options = new ManagedEtabsLauncherOptions();
        var clock = new FakeClock();
        var resolver = new SlowResolver(clock, options.StartupDeadline);
        var rig = new LauncherRig(options, clock, resolver: resolver);
        rig.Records.Unreadable = hasUnreadableRecord;

        var error = Assert.Throws<EtabsLaunchException>(() => rig.Launcher.Launch(rig.NewState()));

        Assert.Equal(EtabsLaunchErrorCodes.StartTimeout, error.Code);
        Assert.Equal(options.StartupDeadline, clock.Elapsed);
        Assert.Equal(0, rig.Spawner.StartCount);
        Assert.Equal(0, rig.Attach.AttachCalls);
        Assert.Equal(0, rig.Process.KillCount);
        Assert.Equal(0, rig.Records.ClearCount);
        var (_, detail) = LaunchFailureFinalizer.SplitDetail(error.Message);
        Assert.NotNull(detail);
        Assert.Equal("notCreated", (string?)detail["processCreated"]);
        Assert.Null(detail["ownedPid"]);
        Assert.Equal(hasUnreadableRecord, (bool)detail["recordRetained"]!);
    }

    private sealed class SlowResolver(FakeClock clock, TimeSpan delay) : IEtabsExecutableResolver
    {
        public string Resolve()
        {
            clock.Wait(delay);
            return Kit.Identity.ExecutablePath;
        }
    }

    // T12. Mutation caught: ApplicationExit on an object that never passed the probe (R8).
    [Fact]
    public void AFailedStartWithNoUsableObjectNeverCallsApplicationExitAndKillsOnlyItsOwnHandle()
    {
        var rig = new LauncherRig();
        rig.Api.VisibleFault = _ => new COMException("never ready");

        var error = Assert.Throws<EtabsLaunchException>(() => rig.Launcher.Launch(rig.NewState()));

        Assert.Equal(EtabsLaunchErrorCodes.StartTimeout, error.Code);
        Assert.True(rig.Attach.AttachCalls > 1, "the probe must have been retried");
        Assert.Equal(0, rig.Api.ExitCount);
        Assert.Equal(1, rig.Process.KillCount);
        Assert.Equal(0, rig.Census.TerminateExactCalls);
        Assert.True(error.Cleanup!.Data.ProcessExitConfirmed);
        Assert.Contains("Last failure:", error.Message, StringComparison.Ordinal);
        Assert.Contains("never ready", error.Message, StringComparison.Ordinal);
    }

    // LR1 identity is read from FIELDS: a Hide exception whose MESSAGE mentions a null reference
    // but whose type and HRESULT do not is fatal. Mutation caught: classifying by text.
    [Fact]
    public void TheNotReadyIdentityIsReadFromTheStructuredFieldsNeverFromTheText()
    {
        var outcome = ManagedEtabsVisibility.ApplyHidden(new ThrowingHide(
            new InvalidOperationException("Object reference not set to an instance of an object.")));

        Assert.False(outcome.Issued);
        Assert.Equal("System.InvalidOperationException", outcome.FailureType);
        Assert.Equal(new InvalidOperationException().HResult, outcome.FailureHResult);
        Assert.False(ManagedEtabsLauncher.IsNotReadyYet(outcome));

        var pointer = ManagedEtabsVisibility.ApplyHidden(new ThrowingHide(new COMException("x", EPointer)));
        Assert.Equal(EPointer, pointer.FailureHResult);
        Assert.True(ManagedEtabsLauncher.IsNotReadyYet(pointer));
    }

    private sealed class ThrowingHide(Exception failure) : IEtabsVisibilityApi
    {
        public bool Visible() => true;

        public int Hide() => throw failure;

        public int Unhide() => 0;
    }
}
