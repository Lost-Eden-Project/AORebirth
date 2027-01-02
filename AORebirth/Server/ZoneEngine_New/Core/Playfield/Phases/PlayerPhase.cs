namespace ZoneEngine_New.Core.Playfield.Phases
{
    using System;
    using System.Collections.Generic;
    using System.Threading;

    using ZoneEngine_New.Core.Entities;

    /// <summary>
    /// One player and the phases of split playfields (<see cref="PhaseService"/>): what their client sends while they are
    /// moved, and the seconds after a move in which nobody can take advantage of it.
    /// </summary>
    internal sealed class PlayerPhase(Player player)
    {
        /// <summary>How long after a move NPCs leave the player alone, until the player attacks.</summary>
        internal static readonly TimeSpan ProtectionTime = TimeSpan.FromSeconds(6);

        /// <summary>How long after a move players can neither attack nor be attacked by players, whatever they do.</summary>
        internal static readonly TimeSpan SettlingTime = TimeSpan.FromSeconds(6);

        /// <summary>A move takes a few ticks. A client that sends more than this meanwhile is not playing.</summary>
        const int MostHeldInput = 2048;

        readonly Lock _inputSync = new();
        List<PlayfieldInboundItem>? _held;
        long _protectedUntilTicks;
        long _settlingUntilTicks;

        /// <summary>Since when every check found the player free to be moved; null while they are not (<see cref="PhaseEligibility"/>).</summary>
        internal DateTime? FreeSinceUtc { get; set; }

        /// <summary>
        /// Queues what the client sent to the player's playfield, or behind the move while one is under way: the new phase
        /// gets it in order, after the player. From any thread.
        /// </summary>
        internal bool EnqueueInput(PlayfieldInboundItem item)
        {
            lock (_inputSync)
            {
                if (_held == null)
                    return player.Playfield?.TryEnqueue(item) == true;
                if (_held.Count >= MostHeldInput)
                    return false;
                _held.Add(item);
                return true;
            }
        }

        /// <summary>From here on the client's messages wait for <see cref="ReleaseInput"/>.</summary>
        internal void HoldInput()
        {
            lock (_inputSync)
                _held ??= new List<PlayfieldInboundItem>();
        }

        /// <summary>
        /// Hands what was held to the playfield the player is on now, in order, before anything newer.
        /// EXPLOIT guard: nothing, when the player is changing playfield after all. It would run there after they had left,
        /// on a tick that no longer owns them; a client's messages are dropped from the moment a zone change is accepted.
        /// </summary>
        internal void ReleaseInput()
        {
            lock (_inputSync)
            {
                List<PlayfieldInboundItem>? held = _held;
                _held = null;
                if (held == null || player.Playfield is not { } playfield || player.Session is not { IsTransferring: false })
                    return;
                foreach (PlayfieldInboundItem item in held)
                    playfield.TryEnqueue(item);
            }
        }

        internal void StartProtection(DateTime nowUtc)
        {
            Volatile.Write(ref _protectedUntilTicks, (nowUtc + ProtectionTime).Ticks);
            Volatile.Write(ref _settlingUntilTicks, (nowUtc + SettlingTime).Ticks);
        }

        /// <summary>
        /// EXPLOIT guard: the player attacked something. NPCs may fight back at once; the ban on fights between players
        /// (<see cref="IsSettling"/>) stays, or the first blow would lift it.
        /// </summary>
        internal void EndProtection() => Volatile.Write(ref _protectedUntilTicks, 0);

        /// <summary>NPCs neither notice nor attack the player.</summary>
        internal bool IsProtected(DateTime nowUtc) => nowUtc.Ticks < Volatile.Read(ref _protectedUntilTicks);

        /// <summary>Players neither attack the player nor are attacked by them.</summary>
        internal bool IsSettling(DateTime nowUtc) => nowUtc.Ticks < Volatile.Read(ref _settlingUntilTicks);
    }
}
