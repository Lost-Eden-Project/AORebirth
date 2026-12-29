namespace ZoneEngine_New.Core.Movement.Net
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;

    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Configuration;

    /// <summary>
    /// The movement netcode's settings, clock and figures, one for the whole engine (docs/architecture/MOVEMENT_NETCODE.md).
    /// The modes can be changed while it runs; a restart reads Gameplay.json again.
    /// </summary>
    public sealed class MovementService
    {
        readonly Func<double> _clock;
        readonly ConcurrentDictionary<int, MovementMode> _playfieldModes = new();
        volatile int _mode;

        /// <param name="clock">Milliseconds that only ever count up; the machine's when left out.</param>
        public MovementService(GameplayMovement? settings = null, Func<double>? clock = null)
        {
            Settings = settings ?? new GameplayMovement();
            _clock = clock ?? (static () => Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency));
            _mode = (int)Settings.Mode;
            foreach ((int playfield, GameplayMovementMode mode) in Settings.Playfields)
                _playfieldModes[playfield] = (MovementMode)mode;
        }

        public GameplayMovement Settings { get; }

        public MovementMetrics Metrics { get; } = new();

        /// <summary>UDP beside the TCP connections; null when Gameplay.json names no port.</summary>
        public MovementDatagramHost? Datagrams { get; internal set; }

        internal double NowMs => _clock();

        internal uint ServerTime => unchecked((uint)(long)_clock());

        /// <summary>The mode of every playfield without one of its own.</summary>
        public MovementMode DefaultMode => (MovementMode)_mode;

        public IReadOnlyDictionary<int, MovementMode> PlayfieldModes => _playfieldModes;

        internal MovementMode ModeOf(int playfield, int resource)
            => _playfieldModes.TryGetValue(playfield, out MovementMode mode) || _playfieldModes.TryGetValue(resource, out mode)
                ? mode
                : DefaultMode;

        /// <summary>
        /// Takes effect on the playfield's next tick, for the players on it too. <paramref name="playfield"/> 0: every
        /// playfield without a mode of its own. <paramref name="mode"/> null: the playfield goes back to the common one.
        /// </summary>
        public void SetMode(int playfield, MovementMode? mode)
        {
            if (mode is { } known && !Enum.IsDefined(known))
                throw new ArgumentOutOfRangeException(nameof(mode));
            if (playfield <= 0)
                _mode = (int)(mode ?? (MovementMode)Settings.Mode);
            else if (mode is { } own)
                _playfieldModes[playfield] = own;
            else
                _playfieldModes.TryRemove(playfield, out _);
        }
    }
}
