namespace ZoneEngine_New.Core.Playfield.Phases
{
    using System;
    using System.Collections.Generic;
    using System.Threading;

    /// <summary>
    /// The spawn points with a long respawn time of each split playfield, one clock for all of its phases: what such a point
    /// spawns is in one phase at a time, and its death starts the timer everywhere. Without it every phase more would be a
    /// boss more, and a new phase would stand there with all of them fresh.
    /// <para>
    /// A point is held by the phase (its <see cref="HashSpawnSystem"/>) that has it spawned. When one that nobody holds is
    /// due, the phases where somebody is near it ask for it for <see cref="AskingTime"/>, and one of them gets it, each
    /// phase as likely as it has players: waiting in an emptier phase is no better than waiting in the full one.
    /// </para>
    /// Called from the ticks of all phases.
    /// </summary>
    internal sealed class SharedRespawns
    {
        /// <summary>How long phases can ask for a point that is due before one is picked: a cell with nobody very near ticks once a second.</summary>
        internal static readonly TimeSpan AskingTime = TimeSpan.FromSeconds(2.5);

        /// <summary>How long the phase that was picked has to take it.</summary>
        static readonly TimeSpan TakingTime = TimeSpan.FromSeconds(5);

        /// <summary>A point as a phase gets it.</summary>
        /// <param name="NextSpawnTime">Since when it has been due.</param>
        /// <param name="HasSpawned">It has spawned before in some phase, so its respawn chance counts.</param>
        /// <param name="Held">What it held when the phase that had it alive went away; null for a fresh roll.</param>
        internal readonly record struct Grant(DateTime NextSpawnTime, bool HasSpawned, RememberedSpawnPoint? Held);

        sealed class Point
        {
            internal object? Holder;
            internal DateTime Next = DateTime.MinValue;
            internal bool HasSpawned;
            internal RememberedSpawnPoint? Held;
            internal Dictionary<object, int>? Asking;
            internal DateTime Until;
            internal object? Picked;
        }

        sealed class Place(int respawnSeconds)
        {
            internal readonly int RespawnSeconds = respawnSeconds;
            internal readonly Dictionary<string, Point> Points = new(StringComparer.Ordinal);
        }

        readonly Lock _sync = new();
        readonly Dictionary<int, Place> _places = new();
        readonly Func<int, int> _pick;

        /// <param name="pick">A random number below its argument; tests pass their own.</param>
        internal SharedRespawns(Func<int, int>? pick = null) => _pick = pick ?? Random.Shared.Next;

        /// <summary>
        /// <paramref name="place"/> shares its points with a respawn time of <paramref name="respawnSeconds"/> or more from
        /// now on, for as long as the server runs: every phase has to agree on which those are, so the first value stays.
        /// </summary>
        internal void Begin(int place, int respawnSeconds)
        {
            lock (_sync)
                _places.TryAdd(place, new Place(respawnSeconds));
        }

        /// <summary>The respawn time from which <paramref name="place"/>'s points are shared; 0 when it shares none.</summary>
        internal int RespawnSecondsOf(int place)
        {
            lock (_sync)
                return _places.TryGetValue(place, out Place? shared) ? shared.RespawnSeconds : 0;
        }

        internal bool IsShared(int place)
        {
            lock (_sync)
                return _places.ContainsKey(place);
        }

        /// <summary>The point is spawned in <paramref name="holder"/>'s phase, which starts to share it. False when another has it.</summary>
        internal bool TryHold(int place, string key, object holder)
        {
            lock (_sync)
            {
                if (Of(place, key) is not { } point || (point.Holder != null && !ReferenceEquals(point.Holder, holder)))
                    return false;
                Take(point, holder);
                return true;
            }
        }

        /// <summary>
        /// May <paramref name="holder"/>, a phase with <paramref name="players"/> players, spawn the point now? Asked on
        /// each tick of its cell. When it may, the point is its own until <see cref="Free"/>. <paramref name="alone"/>:
        /// no other phase could ask for it.
        /// </summary>
        internal bool TryTake(int place, string key, object holder, int players, bool alone, DateTime nowUtc, out Grant grant)
        {
            grant = default;
            lock (_sync)
            {
                if (Of(place, key) is not { } point)
                    return false;
                if (point.Holder != null)
                {
                    if (!ReferenceEquals(point.Holder, holder))
                        return false;
                    grant = new Grant(point.Next, point.HasSpawned, point.Held);
                    return true;
                }

                if (nowUtc < point.Next)
                    return false;

                if (!alone && !ReferenceEquals(point.Picked, holder))
                {
                    if (point.Picked != null)
                    {
                        if (nowUtc < point.Until)
                            return false;
                        // It did not come for it: everyone asks again.
                        point.Picked = null;
                    }

                    if (point.Asking == null)
                    {
                        point.Asking = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
                        point.Until = nowUtc + AskingTime;
                    }

                    point.Asking[holder] = Math.Max(1, players);
                    if (nowUtc < point.Until)
                        return false;
                    point.Picked = Pick(point.Asking);
                    point.Asking = null;
                    point.Until = nowUtc + TakingTime;
                    if (!ReferenceEquals(point.Picked, holder))
                        return false;
                }

                grant = new Grant(point.Next, point.HasSpawned, point.Held);
                Take(point, holder);
                return true;
            }
        }

        /// <summary>
        /// <paramref name="holder"/> no longer has the point: what it spawned died, or its respawn chance failed. Nobody
        /// spawns it before <paramref name="next"/>.
        /// </summary>
        internal void Free(int place, string key, object holder, DateTime next)
        {
            lock (_sync)
            {
                if (Of(place, key) is not { } point || !ReferenceEquals(point.Holder, holder))
                    return;
                point.Holder = null;
                point.Held = null;
                point.HasSpawned = true;
                point.Next = next;
            }
        }

        /// <summary>
        /// <paramref name="holder"/> gives the point up alive: its phase closes or is being emptied. The next phase gets it
        /// with the same roll (<paramref name="held"/>), at once. <paramref name="spawned"/>: it had been spawned at all.
        /// </summary>
        internal void GiveUp(int place, string key, object holder, bool spawned, RememberedSpawnPoint? held, DateTime nowUtc)
        {
            lock (_sync)
            {
                if (Of(place, key) is not { } point || !ReferenceEquals(point.Holder, holder))
                    return;
                point.Holder = null;
                point.Held = held ?? point.Held;
                point.HasSpawned |= spawned;
                if (point.Next > nowUtc)
                    point.Next = nowUtc;
            }
        }

        /// <summary>
        /// What a phase that starts to share, or another zone instance (a zone swap), knows of the point: it was killed and
        /// does not come back before <paramref name="next"/>. The latest word counts.
        /// </summary>
        internal void NoteKilled(int place, string key, DateTime next)
        {
            lock (_sync)
            {
                if (Of(place, key) is not { Holder: null } point)
                    return;
                point.HasSpawned = true;
                if (next > point.Next)
                    point.Next = next;
            }
        }

        /// <summary>When the killed point may spawn again; false while a phase has it or it never spawned.</summary>
        internal bool TryGetKilled(int place, string key, out DateTime next)
        {
            lock (_sync)
            {
                next = default;
                if (Of(place, key) is not { Holder: null, HasSpawned: true, Held: null } point)
                    return false;
                next = point.Next;
                return true;
            }
        }

        Point? Of(int place, string key)
        {
            if (!_places.TryGetValue(place, out Place? shared))
                return null;
            if (!shared.Points.TryGetValue(key, out Point? point))
                shared.Points[key] = point = new Point();
            return point;
        }

        static void Take(Point point, object holder)
        {
            point.Holder = holder;
            point.Picked = null;
            point.Asking = null;
        }

        object Pick(Dictionary<object, int> asking)
        {
            int total = 0;
            foreach (int players in asking.Values)
                total += players;
            int roll = _pick(total);
            object last = null!;
            foreach ((object holder, int players) in asking)
            {
                last = holder;
                if (roll < players)
                    break;
                roll -= players;
            }

            return last;
        }
    }
}
