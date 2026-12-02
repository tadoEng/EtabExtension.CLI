// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

namespace EtabExtension.ScriptHost.Compile;

/// <summary>
/// The ONE terminal state of a run (Sol r1 P1-1 on #50, CM1-C1 ruling 2). The watcher, the host's COM dispatch
/// admission (<c>ComSession</c>), the receipt sink (<see cref="Receipts"/>) and the pipeline's fact recording all
/// share it and its lock.
/// <para>
/// <see cref="Close"/> makes the run terminal exactly once and takes the result's snapshot under the same lock.
/// After that:
/// <list type="bullet">
///   <item>no host or script ETABS dispatch is admitted;</item>
///   <item>no phase line is written from the STA;</item>
///   <item>no late completion or fact is accepted.</item>
/// </list>
/// A call already dispatched may still finish inside ETABS; its receipt stays pending in the snapshot.
/// </para>
/// </summary>
public sealed class RunGate
{
    /// <summary>The lock shared by every party of the run.</summary>
    public object Sync { get; } = new();

    /// <summary>True once the run is closed (completed or abandoned). Read under <see cref="Sync"/>.</summary>
    public bool Terminal { get; private set; }

    /// <summary>
    /// Closes the run unless it is already closed. <paramref name="snapshot"/> runs under the lock, at the moment
    /// of closing, and only for the caller that closed it.
    /// </summary>
    public bool Close(Action snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (Sync)
        {
            if (Terminal)
            {
                return false;
            }
            Terminal = true;
            snapshot();
            return true;
        }
    }

    /// <summary>Admits one host dispatch, or throws <see cref="RunClosedException"/> once the run is closed.</summary>
    public void Admit()
    {
        lock (Sync)
        {
            if (Terminal)
            {
                throw new RunClosedException();
            }
        }
    }

    /// <summary>Applies a fact while the run is open; once closed, throws <see cref="RunClosedException"/> (the STA stops).</summary>
    public void Commit(Action apply)
    {
        ArgumentNullException.ThrowIfNull(apply);
        lock (Sync)
        {
            if (Terminal)
            {
                throw new RunClosedException();
            }
            apply();
        }
    }
}

/// <summary>The run was closed: the STA steps stop here, and nothing more is recorded.</summary>
public sealed class RunClosedException : Exception
{
    public RunClosedException()
        : base("the run is closed: no further dispatch or fact is accepted")
    {
    }

    public RunClosedException(string message)
        : base(message)
    {
    }

    public RunClosedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
