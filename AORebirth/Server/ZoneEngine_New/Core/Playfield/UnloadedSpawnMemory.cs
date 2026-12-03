namespace ZoneEngine_New.Core.Playfield
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;

    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Mobs;

    /// <summary>
    /// One spawn point as an idle unload left it: killed, with when it may spawn again, or alive, with the roll it holds
    /// (its NPCs or statics and level), as a cell going to sleep keeps it.
    /// </summary>
    internal sealed record RememberedSpawnPoint(
        bool Dead,
        DateTime NextSpawnTime,
        int? RolledLevel,
        MobTemplate[]? HeldTemplates,
        HashInstance[]? RolledStatics);

    /// <summary>
    /// The spawn points of one unloaded playfield that were not in their starting state. Spawns.json points by their
    /// key; Districts.json points by district and hash, since every load shuffles a district's points over its
    /// locations and the points of one district and hash are interchangeable.
    /// </summary>
    internal sealed class RememberedSpawns
    {
        readonly Dictionary<string, RememberedSpawnPoint> _byKey = new(StringComparer.Ordinal);
        readonly Dictionary<string, Queue<RememberedSpawnPoint>> _byDistrict = new(StringComparer.Ordinal);

        internal int Count { get; private set; }

        internal void Add(string key, RememberedSpawnPoint point)
        {
            _byKey[key] = point;
            Count++;
        }

        internal void AddDistrict(string group, RememberedSpawnPoint point)
        {
            if (!_byDistrict.TryGetValue(group, out Queue<RememberedSpawnPoint>? queue))
                _byDistrict[group] = queue = new Queue<RememberedSpawnPoint>();
            queue.Enqueue(point);
            Count++;
        }

        internal RememberedSpawnPoint? Take(string key)
            => _byKey.Remove(key, out RememberedSpawnPoint? point) ? point : null;

        internal RememberedSpawnPoint? TakeDistrict(string group)
            => _byDistrict.TryGetValue(group, out Queue<RememberedSpawnPoint>? queue) && queue.TryDequeue(out var point)
                ? point
                : null;
    }

    /// <summary>
    /// Zone-wide: the spawn state of each ordinary playfield this zone unloaded for being empty, until it loads here again.
    /// Without it an unload reset every killed NPC, so leaving a playfield empty for its lifetime brought back NPCs whose
    /// respawn time is longer, and re-rolled what the points still held. Kept in memory only: a zone restart starts every
    /// playfield fresh, and a zone swap hands live playfields over on its own (<see cref="HashSpawnSystem.CaptureHandOverState"/>).
    /// Bounded by the game's spawn points: one entry per point not in its starting state.
    /// </summary>
    internal sealed class UnloadedSpawnMemory
    {
        readonly ConcurrentDictionary<int, RememberedSpawns> _byPlayfield = new();

        internal int Count => _byPlayfield.Count;

        internal void Remember(int playfieldId, RememberedSpawns? spawns)
        {
            if (spawns == null || spawns.Count == 0)
                _byPlayfield.TryRemove(playfieldId, out _);
            else
                _byPlayfield[playfieldId] = spawns;
        }

        /// <summary>What the playfield's last unload kept, once; null when there is nothing.</summary>
        internal RememberedSpawns? Take(int playfieldId)
            => _byPlayfield.TryRemove(playfieldId, out RememberedSpawns? spawns) ? spawns : null;
    }
}
