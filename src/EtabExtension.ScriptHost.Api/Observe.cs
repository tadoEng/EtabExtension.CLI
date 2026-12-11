// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System;
using System.ComponentModel;
using System.Threading;

namespace EtabExtension.ScriptHost.Api;

/// <summary>
/// The hook the host's call rewriter emits calls to (CM-1b; card §6.4, amendment CM1-A1.2). It is NOT one of
/// the four host types a script may name: the symbol walk runs on the script's original text and denies this
/// name there, and the generated wrappers name it fully qualified (<c>global::</c>), so a user type of the
/// same name cannot capture the calls. Every member forwards to the receipt sink the host installed for the
/// current run; with no sink installed, <see cref="Enter"/> throws, so no ETABS call can run unobserved.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
#pragma warning disable CA1707, IDE1006 // the leading underscores keep the name out of any script's reach
public static class __Observe
#pragma warning restore CA1707, IDE1006
{
    private static readonly AsyncLocal<IObserveSink?> Current = new();

    /// <summary>Installs the host's sink for the calling flow; dispose the result to remove it.</summary>
    internal static IDisposable Install(IObserveSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        var previous = Current.Value;
        Current.Value = sink;
        return new Restore(previous);
    }

    private static IObserveSink Sink => Current.Value ?? throw new InvalidOperationException("no receipt sink is installed: an ETABS call cannot run unobserved");

    /// <summary>Entry receipt for call site <paramref name="site"/>; returns the ticket. Throws when the host refuses the call.</summary>
    public static int Enter(int site) => Sink.Enter(site);

    /// <summary>Host validation of a restricted setter, before its entry receipt and dispatch.</summary>
    public static int EnterChecked(int site, object receiver, object?[] arguments) => Sink.EnterChecked(site, receiver, arguments);

    public static int EnterTargeted(int site, bool invalidItemType, string? proposedGuid) => Sink.EnterTargeted(site, invalidItemType, proposedGuid);

    /// <summary>Entry receipt for a table READ: the host records the key for <c>readBackObserved</c>.</summary>
    public static int EnterTableRead(int site, string? tableKey) => Sink.EnterTableRead(site, tableKey);

    /// <summary>Completion receipt of a member whose return class is <c>csiStatus</c>.</summary>
    public static void Status(int ticket, int code) => Sink.Status(ticket, code);

    public static void TableApplyStatus(int ticket, int code, int fatalErrors, int errors) =>
        Sink.TableApplyStatus(ticket, code, fatalErrors, errors);

    /// <summary>Completion receipt of a member whose return class is <c>data</c> or <c>void</c>.</summary>
    public static void Done(int ticket) => Sink.Done(ticket);

    /// <summary>Completion receipt of a call that threw; the wrapper rethrows the same exception unchanged.</summary>
    public static void Threw(int ticket, Exception exception) => Sink.Threw(ticket, exception);

    private sealed class Restore(IObserveSink? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

/// <summary>The host side of <see cref="__Observe"/> (implemented by the ScriptHost receipts).</summary>
internal interface IObserveSink
{
    int Enter(int site);

    int EnterChecked(int site, object receiver, object?[] arguments);

    int EnterTargeted(int site, bool invalidItemType, string? proposedGuid);
    int EnterTableRead(int site, string? tableKey);

    void Status(int ticket, int code);

    void TableApplyStatus(int ticket, int code, int fatalErrors, int errors);
    void Done(int ticket);

    void Threw(int ticket, Exception exception);
}

/// <summary>
/// Thrown by the host INSTEAD of dispatching an ETABS call: an edit scope guard tripped, or the run hit
/// <c>limits.maxReceipts</c>. The refusal latches: every later ETABS call of the run is refused too.
/// </summary>
#pragma warning disable CA1032, CA1064 // host-only exception: the script cannot name it and never constructs it
internal sealed class EtabsCallRefusedException(string message) : Exception(message)
#pragma warning restore CA1032, CA1064
{
}
