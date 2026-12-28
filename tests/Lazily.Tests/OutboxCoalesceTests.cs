using Lazily;
using Xunit;

namespace Lazily.Tests;

/// <summary>
/// A covering snapshot replaces exactly the state frames it covers (lazily-spec protocol.md,
/// "Backpressure &amp; outbox coalescing").
/// </summary>
public sealed class OutboxCoalesceTests
{
    private static readonly string[] Stores = ["memory", "file"];

    public static TheoryData<string> StoreKinds => new(Stores);

    public static TheoryData<string, DeltaOp> UncoalescibleOps
    {
        get
        {
            var data = new TheoryData<string, DeltaOp>();
            foreach (var store in Stores)
            {
                data.Add(store, new DeltaOp.QueuePush(7, new IpcValue.Inline([1])));
                data.Add(store, new DeltaOp.QueuePop(7));
                data.Add(store, new DeltaOp.QueueClose(7));
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public void A_snapshot_keeps_the_frames_after_its_epoch(string store)
    {
        using var peer = new Peer(store);
        peer.Append(State(0, 1), State(1, 2), State(2, 3));

        Assert.True(peer.Outbox.CoalesceToSnapshot(2, Covering(2)));

        Assert.Equal([2UL, 3UL], peer.Outbox.RetainedEpochs);
        // A stalled receiver gets the snapshot and then the later write, so it loses nothing.
        var receiver = new ResyncCoordinator(0);
        foreach (var entry in peer.Reopen().ReplayFrom(0))
        {
            Assert.Equal(ResyncAction.Apply, receiver.Ingest(entry.Message).Action);
        }

        Assert.Equal(3UL, receiver.LastEpoch);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public void A_snapshot_of_the_first_epoch_replaces_that_frame(string store)
    {
        using var peer = new Peer(store);
        peer.Append(State(0, 1), State(1, 2));

        Assert.True(peer.Outbox.CoalesceToSnapshot(1, Covering(1)));

        var replay = peer.Reopen().ReplayFrom(0);
        Assert.Equal([1UL, 2UL], replay.Select(entry => entry.Epoch));
        Assert.IsType<SnapshotMessage>(replay[0].Message);
    }

    [Theory]
    [MemberData(nameof(UncoalescibleOps))]
    public void A_covered_queue_frame_declines(string store, DeltaOp operation)
    {
        using var peer = new Peer(store);
        peer.Append(State(0, 1), new DeltaMessage(1, 2, [operation]));

        AssertDeclines(peer, 2, Covering(2));
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public void A_queue_frame_after_the_snapshot_is_kept(string store)
    {
        using var peer = new Peer(store);
        peer.Append(
            State(0, 1),
            State(1, 2),
            new DeltaMessage(2, 3, [new DeltaOp.QueuePush(7, new IpcValue.Inline([1]))]));

        Assert.True(peer.Outbox.CoalesceToSnapshot(2, Covering(2)));

        Assert.Equal([2UL, 3UL], peer.Reopen().RetainedEpochs);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public void A_covered_crdt_frame_declines(string store)
    {
        using var peer = new Peer(store);
        peer.Outbox.Append(1, new CrdtSyncMessage([]));

        AssertDeclines(peer, 1, Covering(1));
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public void An_epoch_inside_a_retained_delta_declines(string store)
    {
        using var peer = new Peer(store);
        // A receiver at 3 would ignore the delta 1 -> 4 as already applied and lose its ops.
        peer.Append(State(0, 1), State(1, 4));

        AssertDeclines(peer, 3, Covering(3));
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public void A_snapshot_that_covers_no_retained_frame_declines(string store)
    {
        using var peer = new Peer(store);
        AssertDeclines(peer, 1, Covering(1));

        peer.Append(State(0, 1), State(1, 2));
        peer.Outbox.AckThrough(1);
        AssertDeclines(peer, 1, Covering(1));
        AssertDeclines(peer, 2, Covering(3));
    }

    private static void AssertDeclines(Peer peer, ulong epoch, SnapshotMessage snapshot)
    {
        var before = Frames(peer.Outbox);
        Assert.False(peer.Outbox.CoalesceToSnapshot(epoch, snapshot));
        Assert.Equal(before, Frames(peer.Outbox));
    }

    private static string[] Frames(IDurableOutbox outbox) =>
        outbox.ReplayFrom(0)
            .Select(entry => $"{entry.Epoch}:{IpcWire.Serialize(entry.Message)}")
            .ToArray();

    private static DeltaMessage State(ulong baseEpoch, ulong epoch) =>
        new(baseEpoch, epoch, [new DeltaOp.CellSet(1, new IpcValue.Inline([(byte)epoch]))]);

    private static SnapshotMessage Covering(ulong epoch) => new(epoch, [], [], []);

    private sealed class Peer : IDisposable
    {
        private readonly string? _directory;

        public Peer(string store)
        {
            if (store == "file") _directory = Directory.CreateTempSubdirectory("lazily-cs-coalesce-").FullName;
            Outbox = _directory is null
                ? new DurableOutbox<InMemoryOutboxStore>(new InMemoryOutboxStore())
                : Reopen();
        }

        public IDurableOutbox Outbox { get; }

        /// <summary>The outbox as the journal alone restores it; the same one in memory.</summary>
        public IDurableOutbox Reopen() =>
            _directory is null
                ? Outbox
                : new DurableOutbox<FileOutboxStore>(
                    new FileOutboxStore(Path.Combine(_directory, "outbox.jsonl")));

        public void Append(params DeltaMessage[] deltas)
        {
            foreach (var delta in deltas) Outbox.Append(delta.Epoch, delta);
        }

        public void Dispose()
        {
            if (_directory is not null) Directory.Delete(_directory, recursive: true);
        }
    }
}
