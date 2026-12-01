namespace Jellyfin.Plugin.DiscoJelly.Music;

/// <summary>
/// Per-guild music queue (M4.4/#42).
///
/// Policy decisions (documented per the issue):
/// <list type="bullet">
/// <item><b>Duplicates allowed</b> — no dedup: requesting a track twice is a
/// deliberate party-playlist action (JMusic has none either); removal is by
/// queue position instead.</item>
/// <item><b>Order preserved</b> in every operation except the explicit
/// <see cref="Shuffle"/>.</item>
/// <item><b>Promotion is explicit</b> — Enqueue never promotes; the
/// orchestrator calls <see cref="StartNext"/> when autoplay is enabled and a
/// connection exists (JMusic behavior).</item>
/// <item><b>Stops keep the queue</b> — <see cref="RecordEnd"/> with
/// <see cref="TrackEndReason.Stopped"/> clears only the current slot; a
/// later StartNext resumes where the party left off. Commands that clear the
/// queue do so explicitly (<see cref="Clear"/>).</item>
/// <item>Survives voice disconnects (no auto-purge on disconnect).</item>
/// </list>
/// All operations are in-memory and synchronous under a per-guild lock —
/// fast enough to call directly from command handlers.
/// </summary>
public sealed class QueueService
{
    private readonly object _gate = new();
    private readonly Dictionary<ulong, GuildQueue> _queues = new();

    /// <summary>A track left the current slot.</summary>
    public event Action<ulong, QueueTrack, TrackEndReason>? TrackEnded;

    /// <summary>A track was promoted into the current slot.</summary>
    public event Action<ulong, QueueTrack>? TrackStarted;

    /// <summary>Append tracks to the upcoming list (order preserved).
    /// Returns the resulting snapshot.</summary>
    /// <param name="guildId">Guild.</param>
    /// <param name="tracks">Tracks to append, in order.</param>
    /// <returns>Snapshot after the append.</returns>
    public QueueSnapshot Enqueue(ulong guildId, IEnumerable<QueueTrack> tracks)
    {
        lock (_gate)
        {
            var q = GetOrCreate(guildId);
            q.Upcoming.AddRange(tracks);
            return Snapshot(q);
        }
    }

    /// <summary>Promote the next upcoming track to current. Returns null when
    /// the queue is empty (orchestrator: playback ends / idle state).
    /// Does nothing when a track is already current (returns it? no — null
    /// semantics: caller checks <see cref="Current"/> first via snapshot).</summary>
    /// <param name="guildId">Guild.</param>
    /// <returns>Promoted track, or null.</returns>
    public QueueTrack? StartNext(ulong guildId)
    {
        lock (_gate)
        {
            var q = GetOrCreate(guildId);
            if (q.Current is { } playing)
            {
                // A live track must be ended explicitly first — StartNext is
                // only for the idle state; guard against double-play bugs.
                _ = playing;
                return null;
            }

            return Promote(q, guildId);
        }
    }

    /// <summary>Record that the current track ended and promote the next one
    /// (skip/advance). Returns the promoted track or null when nothing is
    /// left. <see cref="TrackEndReason.Stopped"/> and
    /// <see cref="TrackEndReason.Disconnected"/> clear only the current slot
    /// — the upcoming queue is preserved.</summary>
    /// <param name="guildId">Guild.</param>
    /// <param name="reason">Why it ended.</param>
    /// <returns>Promoted track, or null.</returns>
    public QueueTrack? RecordEnd(ulong guildId, TrackEndReason reason)
    {
        QueueTrack? promoted = null;
        lock (_gate)
        {
            if (!_queues.TryGetValue(guildId, out var q) || q.Current is null)
            {
                return null;
            }

            var finished = q.Current;
            q.Current = null;
            q.LastEndReason = reason;

            // Stopped/Disconnected: end the current track but DO NOT
            // auto-promote — the next explicit StartNext resumes the queue.
            if (reason is not (TrackEndReason.Stopped or TrackEndReason.Disconnected))
            {
                promoted = Promote(q, guildId);
            }

            // Fire outside the lock? Events are cheap and handlers are our
            // own (status/bridge) — keep it inside for deterministic ordering
            // with concurrent mutations.
            if (finished is not null)
            {
                TrackEnded?.Invoke(guildId, finished, reason);
            }
        }

        return promoted;
    }

    /// <summary>Remove the Nth upcoming track (1-based, like
    /// <c>!remove N</c>). Returns false when out of range.</summary>
    /// <param name="guildId">Guild.</param>
    /// <param name="position">1-based position in upcoming.</param>
    /// <returns>True when removed.</returns>
    public bool Remove(ulong guildId, int position)
    {
        lock (_gate)
        {
            if (!_queues.TryGetValue(guildId, out var q))
            {
                return false;
            }

            var index = position - 1;
            if (index < 0 || index >= q.Upcoming.Count)
            {
                return false;
            }

            q.Upcoming.RemoveAt(index);
            return true;
        }
    }

    /// <summary>Move an upcoming track (1-based from → 1-based to), order
    /// otherwise preserved. Returns false when either index is out of
    /// range.</summary>
    /// <param name="guildId">Guild.</param>
    /// <param name="from">1-based source.</param>
    /// <param name="to">1-based destination.</param>
    /// <returns>True when moved.</returns>
    public bool Move(ulong guildId, int from, int to)
    {
        lock (_gate)
        {
            if (!_queues.TryGetValue(guildId, out var q))
            {
                return false;
            }

            var f = from - 1;
            var t = to - 1;
            if (f < 0 || f >= q.Upcoming.Count || t < 0 || t >= q.Upcoming.Count || f == t)
            {
                return false;
            }

            var track = q.Upcoming[f];
            q.Upcoming.RemoveAt(f);
            q.Upcoming.Insert(t, track);
            return true;
        }
    }

    /// <summary>Jump: make the Nth upcoming track become current immediately
    /// (the old current is reported as <see cref="TrackEndReason.Skipped"/>).
    /// Returns both sides of the swap, or null when out of range / idle queue
    /// empty.</summary>
    /// <param name="guildId">Guild.</param>
    /// <param name="position">1-based upcoming position.</param>
    /// <returns>Swap result or null.</returns>
    public (QueueTrack Jumped, QueueTrack? Skipped)? Jump(ulong guildId, int position)
    {
        lock (_gate)
        {
            if (!_queues.TryGetValue(guildId, out var q))
            {
                return null;
            }

            var index = position - 1;
            if (index < 0 || index >= q.Upcoming.Count)
            {
                return null;
            }

            var jumped = q.Upcoming[index];
            q.Upcoming.RemoveAt(index);

            var skipped = q.Current;
            if (skipped is not null)
            {
                q.LastEndReason = TrackEndReason.Skipped;
            }

            q.Current = jumped;
            if (skipped is not null)
            {
                TrackEnded?.Invoke(guildId, skipped, TrackEndReason.Skipped);
            }

            TrackStarted?.Invoke(guildId, jumped);
            return (jumped, skipped);
        }
    }

    /// <summary>Fisher-Yates over the upcoming list only (explicit action —
    /// the only operation that may reorder). Current is untouched.</summary>
    /// <param name="guildId">Guild.</param>
    /// <param name="random">Entropy source (tests inject seeded).</param>
    public void Shuffle(ulong guildId, Random? random = null)
    {
        lock (_gate)
        {
            if (!_queues.TryGetValue(guildId, out var q) || q.Upcoming.Count <= 1)
            {
                return;
            }

            var rng = random ?? Random.Shared;
            for (var i = q.Upcoming.Count - 1; i > 0; i--)
            {
                var j = rng.Next(i + 1);
                (q.Upcoming[i], q.Upcoming[j]) = (q.Upcoming[j], q.Upcoming[i]);
            }
        }
    }

    /// <summary>Drop all upcoming tracks (the current one keeps playing —
    /// <c>!clear</c> semantics; stopping playback is the stop command's
    /// job).</summary>
    /// <param name="guildId">Guild.</param>
    public void Clear(ulong guildId)
    {
        lock (_gate)
        {
            if (_queues.TryGetValue(guildId, out var q))
            {
                q.Upcoming.Clear();
            }
        }
    }

    /// <summary>Current track (null when idle).</summary>
    /// <param name="guildId">Guild.</param>
    /// <returns>Track or null.</returns>
    public QueueTrack? Current(ulong guildId)
    {
        lock (_gate)
        {
            return _queues.TryGetValue(guildId, out var q) ? q.Current : null;
        }
    }

    /// <summary>How many upcoming tracks (excludes current).</summary>
    /// <param name="guildId">Guild.</param>
    /// <returns>Count.</returns>
    /// <summary>Upcoming tracks across every guild queue (health probe, M6.4/#57).</summary>
    public int TotalCount
    {
        get
        {
            lock (_gate)
            {
                var total = 0;
                foreach (var queue in _queues.Values)
                {
                    total += queue.Upcoming.Count;
                }

                return total;
            }
        }
    }

    public int Count(ulong guildId)
    {
        lock (_gate)
        {
            return _queues.TryGetValue(guildId, out var q) ? q.Upcoming.Count : 0;
        }
    }

    /// <summary>Snapshot of the guild's queue state.</summary>
    /// <param name="guildId">Guild.</param>
    /// <returns>Snapshot (never null).</returns>
    public QueueSnapshot Snapshot(ulong guildId)
    {
        lock (_gate)
        {
            return _queues.TryGetValue(guildId, out var q)
                ? Snapshot(q)
                : new QueueSnapshot();
        }
    }

    private static QueueSnapshot Snapshot(GuildQueue q)
        => new()
        {
            Current = q.Current,
            Upcoming = q.Upcoming.ToArray(),
            LastEndReason = q.LastEndReason
        };

    private GuildQueue GetOrCreate(ulong guildId)
    {
        if (!_queues.TryGetValue(guildId, out var q))
        {
            q = new GuildQueue();
            _queues[guildId] = q;
        }

        return q;
    }

    private QueueTrack? Promote(GuildQueue q, ulong guildId)
    {
        if (q.Upcoming.Count == 0)
        {
            return null;
        }

        var next = q.Upcoming[0];
        q.Upcoming.RemoveAt(0);
        q.Current = next;
        q.LastEndReason = null;
        TrackStarted?.Invoke(guildId, next);
        return next;
    }

    private sealed class GuildQueue
    {
        public QueueTrack? Current;
        public List<QueueTrack> Upcoming { get; } = new();
        public TrackEndReason? LastEndReason;
    }
}
