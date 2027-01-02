namespace ZoneEngine_New.Core.Entities
{
    using System;
    using System.Collections.Generic;

    using ZoneEngine_New.Core.Data;

    /// <summary>
    /// The raids a character is locked to (PlayfieldRules.json RaidLockHours): per playfield the one raid it may be in until
    /// an absolute UTC expiry (<see cref="Playfield.RaidLockGuard"/>). Changed on the playfield tick; the flush writer only
    /// ever sees a copied snapshot (characterraidlocks).
    /// </summary>
    public sealed class RaidLocks
    {
        readonly object _gate = new();
        readonly Dictionary<int, RaidLockRecord> _byPlayfield = new();
        DateTime _quietUntilUtc;
        DateTime _putOutAgainUtc;
        bool _dirty;

        public bool IsDirty
        {
            get
            {
                lock (_gate)
                    return _dirty;
            }
        }

        /// <summary>The lock on <paramref name="playfieldId"/> that has not run out.</summary>
        public bool TryGet(int playfieldId, DateTime nowUtc, out RaidLockRecord held)
        {
            lock (_gate)
                return _byPlayfield.TryGetValue(playfieldId, out held!) && held.ExpiresAtUtcTicks > nowUtc.Ticks;
        }

        /// <summary>Locks the character to raid <paramref name="raidId"/>. False when it already is, until the same time.</summary>
        public bool Set(int playfieldId, int raidId, DateTime expiresAtUtc)
        {
            var record = new RaidLockRecord(playfieldId, raidId, expiresAtUtc.Ticks);
            lock (_gate)
            {
                if (_byPlayfield.TryGetValue(playfieldId, out RaidLockRecord? held) && held == record)
                    return false;
                _byPlayfield[playfieldId] = record;
                _dirty = true;
                return true;
            }
        }

        /// <summary>Staff: takes every lock off. The number that had not run out.</summary>
        public int Clear(DateTime nowUtc)
        {
            lock (_gate)
            {
                int running = 0;
                foreach (RaidLockRecord held in _byPlayfield.Values)
                    if (held.ExpiresAtUtcTicks > nowUtc.Ticks)
                        running++;
                _dirty |= _byPlayfield.Count > 0;
                _byPlayfield.Clear();
                return running;
            }
        }

        /// <summary>Every lock that has not run out, by playfield.</summary>
        public List<RaidLockRecord> Active(DateTime nowUtc)
        {
            lock (_gate)
            {
                var active = new List<RaidLockRecord>(_byPlayfield.Count);
                foreach (RaidLockRecord held in _byPlayfield.Values)
                    if (held.ExpiresAtUtcTicks > nowUtc.Ticks)
                        active.Add(held);
                active.Sort((a, b) => a.PlayfieldId.CompareTo(b.PlayfieldId));
                return active;
            }
        }

        /// <summary>
        /// True at most once every <paramref name="quiet"/>: somebody standing in a door that refuses them is told once and
        /// not on every tick.
        /// </summary>
        public bool TryNotice(DateTime nowUtc, TimeSpan quiet)
        {
            lock (_gate)
            {
                if (nowUtc < _quietUntilUtc)
                    return false;
                _quietUntilUtc = nowUtc + quiet;
                return true;
            }
        }

        /// <summary>
        /// As <see cref="TryNotice"/>, for somebody being put out of a copy: on its own clock, so what a door just told them
        /// does not keep them in.
        /// </summary>
        public bool TryPutOut(DateTime nowUtc, TimeSpan again)
        {
            lock (_gate)
            {
                if (nowUtc < _putOutAgainUtc)
                    return false;
                _putOutAgainUtc = nowUtc + again;
                return true;
            }
        }

        /// <summary>Hydration: puts the stored locks back without marking them dirty. Those that ran out are left out.</summary>
        public void Restore(IEnumerable<RaidLockRecord> stored, DateTime nowUtc)
        {
            ArgumentNullException.ThrowIfNull(stored);
            lock (_gate)
            {
                _byPlayfield.Clear();
                foreach (RaidLockRecord record in stored)
                    if (record.ExpiresAtUtcTicks > nowUtc.Ticks)
                        _byPlayfield[record.PlayfieldId] = record;
            }
        }

        /// <summary>The locks to store, or null when nothing changed since the last take.</summary>
        public List<RaidLockRecord>? TakeDirty(DateTime nowUtc)
        {
            lock (_gate)
            {
                if (!_dirty)
                    return null;
                _dirty = false;
                return Active(nowUtc);
            }
        }

        /// <summary>A failed write leaves the locks dirty; the next take reads them again.</summary>
        public void RestoreDirty(List<RaidLockRecord>? snapshot)
        {
            if (snapshot == null)
                return;
            lock (_gate)
                _dirty = true;
        }
    }
}
