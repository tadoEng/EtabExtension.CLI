using EtabExtension.CLI.Shared.Infrastructure.Etabs.Session;
using Xunit;

namespace EtabExtension.CLI.Tests;

/// <summary>
/// Cloud-licence start card R9 (Sol round 2): the PRODUCTION record store says "absent" only
/// when the record is not found. A record that exists but is invalid, cannot be looked up, or
/// survives a failed deletion is retained. Temp directories only; no ACL changes.
/// </summary>
public sealed class RecordStoreAbsenceTests : IDisposable
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(100);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cloudlic-r2-" + Guid.NewGuid().ToString("N"));

    public RecordStoreAbsenceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private string RecordPath => Path.Combine(_root, "sidecar", "managed-etabs-session.json");

    // Genuine absence: no file (and no directory on its path). Mutation caught: a store that
    // never confirms absence (every failure would then report a record retained).
    [Fact]
    public void ANeverWrittenRecordIsConfirmedAbsent()
    {
        using var store = new JsonSessionRecordStore(RecordPath, Short, _root);

        Assert.True(store.ConfirmedAbsent());
        Assert.Null(store.Read());
    }

    // Invalid content: Read answers null, yet the record is there. Mutation caught: absence taken
    // from a null Read (the default interface answer).
    [Fact]
    public void AnInvalidRecordIsNotAbsentAlthoughReadAnswersNull()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(RecordPath)!);
        File.WriteAllText(RecordPath, "{ not json");
        using var store = new JsonSessionRecordStore(RecordPath, Short, _root);

        Assert.Null(store.Read());
        Assert.False(store.ConfirmedAbsent());
    }

    // Lookup failure, two real triggers: a path the file system rejects (the lookup throws, and
    // File.Exists/Directory.Exists both answer false), and a record path that is a directory.
    // Mutation caught: going back to File.Exists/Directory.Exists (the rejected lookup would read
    // as a confirmed absence).
    [Fact]
    public void AFailedLookupIsNotAnAbsence()
    {
        var rejected = Path.Combine(_root, "bad\0name.json");
        using var failing = new JsonSessionRecordStore(rejected, Short, _root);
        Assert.False(File.Exists(rejected));
        Assert.False(Directory.Exists(rejected));
        Assert.False(failing.ConfirmedAbsent());

        Directory.CreateDirectory(RecordPath);
        using var directory = new JsonSessionRecordStore(RecordPath, Short, _root);
        Assert.False(directory.ConfirmedAbsent());
    }

    // A failed deletion: the record file is held open without delete sharing while the launch
    // clears it after a confirmed exit. Mutation caught: a Clear assumed to have succeeded (the
    // launch would report recordRetained:false over a record still on disk).
    [Fact]
    public void ARecordWhoseDeletionFailsIsRetained()
    {
        using var store = new JsonSessionRecordStore(RecordPath, Short, _root);
        store.AcquireExclusive();
        var state = new EtabsLaunchState(store, new LaunchPublicationCell());
        state.WriteProvisionalRecord(Kit.Identity);
        Assert.NotNull(store.Read());

        bool retained;
        using (new FileStream(RecordPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            retained = state.ClearRecordAfterConfirmedExit(() => true);
        }

        Assert.True(retained);
        Assert.True(File.Exists(RecordPath));
        Assert.False(store.ConfirmedAbsent());

        // Released, the same clear succeeds and the absence is confirmed.
        Assert.False(state.ClearRecordAfterConfirmedExit(() => true));
        Assert.True(store.ConfirmedAbsent());
    }
}
