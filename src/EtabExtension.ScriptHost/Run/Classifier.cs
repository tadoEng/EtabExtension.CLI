// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Run;

/// <summary>The host facts the class is decided from (never the script's claims, I-6).</summary>
public sealed record RunFacts
{
    /// <summary>Steps 1-6 rejected the script (a compile error, a denied item, a size cap, an instrumentation refusal).</summary>
    public bool RejectedBeforeAttach { get; init; }

    /// <summary>The <c>attaching</c> line was flushed (step 8 began).</summary>
    public bool Attached { get; init; }

    /// <summary>Every uncertain reason the pipeline detected, in any order.</summary>
    public IReadOnlySet<UncertainReason> Reasons { get; init; } = new HashSet<UncertainReason>();

    /// <summary>The receipt counts (null when the script never ran).</summary>
    public CallCounts? Calls { get; init; }

    /// <summary>The run-time table guard trip, if any (CM1-M1: <c>hostFailure</c>).</summary>
    public TableGuardTrip? TableGuard { get; init; }
}

/// <summary>
/// §6.5, first matching row wins: <c>compileFailed</c> (before attach only), <c>uncertain</c>, <c>mutated</c>,
/// <c>readOnly</c>. Classes come from EXECUTED calls (D-CM1-1): entered calls and their completion receipts.
/// <para>
/// One run can hold several uncertain causes; the contract reports ONE. The host reports the first of
/// <see cref="ReasonPrecedence"/> (the order in which the pipeline meets them, the run-time causes before the
/// after-run checks). The card does not fix this order: it is an open point for review.
/// </para>
/// </summary>
public static class Classifier
{
    public static readonly UncertainReason[] ReasonPrecedence =
    [
        UncertainReason.TargetChanged,
        UncertainReason.ComFailure,
        UncertainReason.ModelFileChanged,
        UncertainReason.DialogBeforeRun,
        UncertainReason.UnitsNotSet,
        UncertainReason.Timeout,
        UncertainReason.Dialog,
        UncertainReason.HostFailure,
        UncertainReason.IncompleteCall,
        UncertainReason.UnitsNotRestored,
    ];

    public static (RunClass Class, UncertainReason? Reason) Classify(RunFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.RejectedBeforeAttach)
        {
            return facts.Attached
                ? throw new InvalidOperationException("compileFailed is reserved for rejection before attach (CM1-M1)")
                : (RunClass.CompileFailed, null);
        }

        var reasons = new HashSet<UncertainReason>(facts.Reasons);
        if (facts.TableGuard is not null)
        {
            reasons.Add(UncertainReason.HostFailure); // a run-time guard trip is a host fact, never compileFailed
        }
        if (facts.Calls is { } c && (c.Threw > 0 || c.Incomplete > 0))
        {
            reasons.Add(UncertainReason.IncompleteCall); // an entered call with no trustworthy completion (CM1-L3)
        }
        foreach (var r in ReasonPrecedence)
        {
            if (reasons.Contains(r))
            {
                return (RunClass.Uncertain, r);
            }
        }
        if (reasons.Count > 0)
        {
            throw new InvalidOperationException($"uncertain reason {reasons.First()} has no precedence");
        }
        return facts.Calls is { Write: > 0 } ? (RunClass.Mutated, null) : (RunClass.ReadOnly, null);
    }
}
