namespace ZoneEngine_New.Core.Movement.Net
{
    using System;
    using System.Collections.Generic;

    using LostEden.Protocol.Messages.N3Messages;

    /// <summary>What one client's snapshots have told it, so that only what is new to it goes out.</summary>
    internal sealed class SnapshotViewer
    {
        /// <summary>One character as this client last heard of it.</summary>
        internal sealed class Shown
        {
            internal SnapshotEntry Entry;
            internal bool Sent;
            internal double SentMs;

            /// <summary>How often the same entry has gone out again: a lost packet must not leave a character running.</summary>
            internal int Repeats;
            internal int Round;
        }

        readonly Dictionary<int, Shown> _shown = new();
        readonly List<int> _gone = new();
        int _round;
        double _bytes;
        double _bytesMs;

        internal double NextMs { get; set; }

        /// <summary>The command last acknowledged, and when the last snapshot went out.</summary>
        internal uint Acknowledged { get; set; }

        internal double SentMs { get; set; } = double.NegativeInfinity;

        internal Shown For(int character)
        {
            if (!_shown.TryGetValue(character, out Shown? shown))
                _shown[character] = shown = new Shown();
            shown.Round = _round;
            return shown;
        }

        /// <summary>The character was just spawned on the client: whatever it knew of it is gone.</summary>
        internal void Forget(int character) => _shown.Remove(character);

        /// <summary>A new look around; now and then those no longer seen are dropped.</summary>
        internal void BeginRound()
        {
            if ((++_round & 63) != 0)
                return;
            _gone.Clear();
            foreach ((int character, Shown shown) in _shown)
                if (_round - shown.Round > 64)
                    _gone.Add(character);
            foreach (int character in _gone)
                _shown.Remove(character);
        }

        /// <summary>The bytes the client may be sent now: a quarter of a second's worth is saved up at most.</summary>
        internal double Allowance(double nowMs, double bytesPerSecond)
        {
            _bytes = _bytesMs == 0.0
                ? bytesPerSecond / 4.0
                : Math.Min(bytesPerSecond / 4.0, _bytes + (Math.Max(0.0, nowMs - _bytesMs) / 1000.0 * bytesPerSecond));
            _bytesMs = nowMs;
            return _bytes;
        }

        internal void Spend(int bytes) => _bytes -= bytes;
    }
}
