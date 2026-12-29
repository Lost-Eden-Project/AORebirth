namespace ZoneEngine_New.Core.Movement.Net
{
    using System;
    using System.Collections.Generic;
    using System.Threading;

    /// <summary>What the movement netcode has done since the start, or since it was last reset. Any thread.</summary>
    public sealed class MovementMetrics
    {
        long _commands;
        long _late;
        long _oldPlacement;
        long _compared;
        long _corrections;
        long _unaskedSteps;
        long _snapshotPackets;
        long _snapshotEntries;
        long _snapshotBytes;
        long _pastReach;
        readonly object _sync = new();
        readonly Dictionary<string, (long Count, double Worst)> _missesByMode = new(StringComparer.Ordinal);
        readonly long[] _missBuckets = new long[5];

        /// <summary>Upper ends of the first four sizes misses are counted by, in metres; the fifth is everything larger.</summary>
        public static readonly double[] MissBucketMeters = [0.25, 1.0, 3.0, 10.0];

        internal void Commands(int count) => Interlocked.Add(ref _commands, count);

        /// <summary>Commands that got no step because their client was ahead of real time.</summary>
        internal void Late() => Interlocked.Increment(ref _late);

        internal void OldPlacement(int count) => Interlocked.Add(ref _oldPlacement, count);

        internal void UnaskedStep() => Interlocked.Increment(ref _unaskedSteps);

        internal void PastReach() => Interlocked.Increment(ref _pastReach);

        internal void Snapshot(int entries, int bytes)
        {
            Interlocked.Increment(ref _snapshotPackets);
            Interlocked.Add(ref _snapshotEntries, entries);
            Interlocked.Add(ref _snapshotBytes, bytes);
        }

        /// <summary>A client's result was compared with the server's body.</summary>
        internal void Compared() => Interlocked.Increment(ref _compared);

        /// <summary>The two were <paramref name="meters"/> apart: a correction, or in shadow what would have been one.</summary>
        internal void Missed(MovementState mode, bool airborne, double meters)
        {
            Interlocked.Increment(ref _corrections);
            string key = mode + (airborne ? "/air" : string.Empty);
            lock (_sync)
            {
                (long count, double worst) = _missesByMode.TryGetValue(key, out (long, double) known) ? known : default;
                _missesByMode[key] = (count + 1, Math.Max(worst, meters));
                int bucket = Array.FindIndex(MissBucketMeters, end => meters <= end);
                _missBuckets[bucket < 0 ? _missBuckets.Length - 1 : bucket]++;
            }
        }

        public MovementMetricsReport Read()
        {
            lock (_sync)
            {
                return new MovementMetricsReport(
                    Interlocked.Read(ref _commands), Interlocked.Read(ref _late), Interlocked.Read(ref _oldPlacement),
                    Interlocked.Read(ref _unaskedSteps), Interlocked.Read(ref _compared), Interlocked.Read(ref _corrections),
                    (long[])_missBuckets.Clone(), new Dictionary<string, (long, double)>(_missesByMode),
                    Interlocked.Read(ref _snapshotPackets), Interlocked.Read(ref _snapshotEntries), Interlocked.Read(ref _snapshotBytes),
                    Interlocked.Read(ref _pastReach));
            }
        }

        public void Reset()
        {
            foreach (ref long counter in new Span<long>(_missBuckets))
                counter = 0;
            lock (_sync)
                _missesByMode.Clear();
            Interlocked.Exchange(ref _commands, 0);
            Interlocked.Exchange(ref _late, 0);
            Interlocked.Exchange(ref _oldPlacement, 0);
            Interlocked.Exchange(ref _unaskedSteps, 0);
            Interlocked.Exchange(ref _compared, 0);
            Interlocked.Exchange(ref _corrections, 0);
            Interlocked.Exchange(ref _snapshotPackets, 0);
            Interlocked.Exchange(ref _snapshotEntries, 0);
            Interlocked.Exchange(ref _snapshotBytes, 0);
            Interlocked.Exchange(ref _pastReach, 0);
        }
    }

    /// <summary><see cref="MovementMetrics"/> at one moment.</summary>
    public sealed record MovementMetricsReport(long Commands, long CommandsWithoutTime, long CommandsFromOldPlacement,
        long UnaskedSteps, long Compared, long Missed, long[] MissesBySize,
        IReadOnlyDictionary<string, (long Count, double WorstMeters)> MissesByMode,
        long SnapshotPackets, long SnapshotEntries, long SnapshotBytes, long AttacksReachedInThePast);
}
