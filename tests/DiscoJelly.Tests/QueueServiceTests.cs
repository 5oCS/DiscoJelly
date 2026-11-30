using Jellyfin.Plugin.DiscoJelly.Music;

namespace DiscoJelly.Tests;

/// <summary>
/// M4.4 (#42): queue semantics — promotion is explicit, order preserved
/// everywhere except Shuffle, duplicates allowed, stops keep the queue,
/// remove/move are 1-based like the commands that use them.
/// </summary>
public sealed class QueueServiceTests
{
    private const ulong G1 = 100;

    [Fact]
    public void Enqueue_PreservesOrder_AndDuplices()
    {
        var q = new QueueService();
        q.Enqueue(G1, new[] { T("a"), T("b"), T("a"), T("c") });

        var snap = q.Snapshot(G1);
        Assert.Equal(4, snap.Upcoming.Count);
        Assert.Equal(new[] { "a", "b", "a", "c" }, snap.Upcoming.Select(t => t.ItemId));
        Assert.Null(snap.Current); // promotion is explicit
    }

    [Fact]
    public void StartNext_PromotesHead_AndPreservesRest()
    {
        var q = new QueueService();
        QueueTrack? started = null;
        q.TrackStarted += (_, t) => started = t;
        q.Enqueue(G1, new[] { T("a"), T("b") });

        var current = q.StartNext(G1);

        Assert.Equal("a", current!.ItemId);
        Assert.Equal("a", started!.ItemId);
        Assert.Equal("b", q.Snapshot(G1).Upcoming.Single().ItemId);
        Assert.Equal("a", q.Current(G1)!.ItemId);
    }

    [Fact]
    public void StartNext_WhilePlaying_ReturnsNull_NoDoublePlay()
    {
        var q = new QueueService();
        q.Enqueue(G1, new[] { T("a"), T("b") });
        _ = q.StartNext(G1);

        Assert.Null(q.StartNext(G1)); // guarded
        Assert.Equal("a", q.Current(G1)!.ItemId);
        Assert.Single(q.Snapshot(G1).Upcoming);
    }

    [Fact]
    public void StartNext_EmptyQueue_ReturnsNull()
        => Assert.Null(new QueueService().StartNext(G1));

    [Fact]
    public void RecordEnd_Completed_Promotes_AndRaisesEnded()
    {
        var q = new QueueService();
        q.Enqueue(G1, new[] { T("a"), T("b"), T("c") });
        _ = q.StartNext(G1);

        (QueueTrack ended, TrackEndReason reason)? got = null;
        q.TrackEnded += (g, t, r) => got = (t, r);

        var next = q.RecordEnd(G1, TrackEndReason.Completed);

        Assert.Equal("b", next!.ItemId);
        Assert.Equal("a", got!.Value.ended.ItemId);
        Assert.Equal(TrackEndReason.Completed, got.Value.reason);
        Assert.Equal("c", q.Snapshot(G1).Upcoming.Single().ItemId);
        Assert.Null(q.Snapshot(G1).LastEndReason); // cleared by promotion
    }

    [Fact]
    public void RecordEnd_Stopped_ClearsCurrent_KeepsQueue()
    {
        var q = new QueueService();
        q.Enqueue(G1, new[] { T("a"), T("b") });
        _ = q.StartNext(G1);

        var promoted = q.RecordEnd(G1, TrackEndReason.Stopped);

        Assert.Null(promoted); // no auto-resume
        Assert.Null(q.Current(G1));
        Assert.Equal(TrackEndReason.Stopped, q.Snapshot(G1).LastEndReason);
        Assert.Single(q.Snapshot(G1).Upcoming); // queue survives (JMusic)

        // a later StartNext resumes where the party left off
        Assert.Equal("b", q.StartNext(G1)!.ItemId);
    }

    [Fact]
    public void RecordEnd_Disconnected_SameAsStopped()
    {
        var q = new QueueService();
        q.Enqueue(G1, new[] { T("a"), T("b") });
        _ = q.StartNext(G1);

        Assert.Null(q.RecordEnd(G1, TrackEndReason.Disconnected));
        Assert.Single(q.Snapshot(G1).Upcoming);
    }

    [Fact]
    public void RecordEnd_NoCurrent_IsNoOp()
        => Assert.Null(new QueueService().RecordEnd(G1, TrackEndReason.Completed));

    [Fact]
    public void Remove_IsOneBased_AndOutOfRangeSafe()
    {
        var q = new QueueService();
        q.Enqueue(G1, new[] { T("a"), T("b"), T("c") });

        Assert.False(q.Remove(G1, 0));
        Assert.False(q.Remove(G1, 4));
        Assert.True(q.Remove(G1, 2));
        Assert.Equal(new[] { "a", "c" }, q.Snapshot(G1).Upcoming.Select(t => t.ItemId));
    }

    [Fact]
    public void Move_RewritesOrder_PreservingMembership()
    {
        var q = new QueueService();
        q.Enqueue(G1, new[] { T("a"), T("b"), T("c"), T("d") });

        Assert.True(q.Move(G1, 4, 1)); // d to the front
        Assert.False(q.Move(G1, 1, 5));
        Assert.False(q.Move(G1, 2, 2)); // no-op is rejected
        Assert.Equal(
            new[] { "d", "a", "b", "c" },
            q.Snapshot(G1).Upcoming.Select(t => t.ItemId));
    }

    [Fact]
    public void Jump_SwapsNthUpcomingToCurrent_RaisingBothEvents()
    {
        var q = new QueueService();
        q.Enqueue(G1, new[] { T("a"), T("b"), T("c") });
        _ = q.StartNext(G1); // current = a

        QueueTrack? ended = null;
        var endedReason = (TrackEndReason)(-1);
        q.TrackEnded += (_, t, r) => (ended, endedReason) = (t, r);

        var swap = q.Jump(G1, 1); // upcoming = [b, c]; jump to 'b'

        Assert.NotNull(swap);
        Assert.Equal("b", swap!.Value.Jumped.ItemId);
        Assert.Equal("a", swap.Value.Skipped!.ItemId);
        Assert.Equal("a", ended!.ItemId);
        Assert.Equal(TrackEndReason.Skipped, endedReason);
        Assert.Equal("b", q.Current(G1)!.ItemId);
        // upcoming order after pulling index 1 out: c
        Assert.Equal(new[] { "c" }, q.Snapshot(G1).Upcoming.Select(t => t.ItemId));
        Assert.Null(q.Jump(G1, 9));
    }

    [Fact]
    public void Shuffle_OnlyReordersUpcoming_CurrentUntouched()
    {
        var q = new QueueService();
        var items = Enumerable.Range(0, 10).Select(i => T($"t{i}")).ToArray();
        q.Enqueue(G1, items);
        _ = q.StartNext(G1); // current = t0

        q.Shuffle(G1, new Random(42));

        Assert.Equal("t0", q.Current(G1)!.ItemId);
        var order = q.Snapshot(G1).Upcoming.Select(t => t.ItemId).ToArray();
        Assert.Equal(9, order.Length);

        // same membership as before the shuffle…
        var expected = Enumerable.Range(1, 9).Select(i => $"t{i}").ToArray();
        Assert.Equal(
            expected.OrderBy(x => x, StringComparer.Ordinal),
            order.OrderBy(x => x, StringComparer.Ordinal));

        // …but the seeded shuffle actually reordered (not identity)
        Assert.NotEqual(expected, order);
    }

    [Fact]
    public void Clear_DropsUpcoming_KeepsCurrent()
    {
        var q = new QueueService();
        q.Enqueue(G1, new[] { T("a"), T("b") });
        _ = q.StartNext(G1);

        q.Clear(G1);

        Assert.Equal("a", q.Current(G1)!.ItemId);
        Assert.Equal(0, q.Count(G1));
    }

    [Fact]
    public void Guilds_AreIsolated()
    {
        var q = new QueueService();
        q.Enqueue(1, new[] { T("x") });
        q.Enqueue(2, new[] { T("y") });

        Assert.Equal(1, q.Count(1));
        Assert.Equal(1, q.Count(2));
        Assert.Equal("x", q.StartNext(1)!.ItemId);
        Assert.Null(q.Current(2));
        Assert.Null(q.Snapshot(999).Current);
        Assert.Equal(0, q.Count(999));
    }

    private static QueueTrack T(string id) => new()
    {
        ItemId = id,
        Title = $"Title {id}",
        RequestedBy = "malachi",
        EnqueuedAt = DateTimeOffset.UtcNow
    };
}
