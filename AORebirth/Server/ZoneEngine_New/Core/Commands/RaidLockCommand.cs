namespace ZoneEngine_New.Core.Commands
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Playfield;

    /// <summary>
    /// <c>.raidlock</c>: a player's raid locks (<see cref="RaidLockGuard"/>), and <c>.raidlock clear</c> to take them off,
    /// for a raid whose copy went down with the server.
    /// </summary>
    public sealed class RaidLockCommand : IGmCommand
    {
        public string Name => "raidlock";

        public string Usage => ".raidlock | .raidlock clear";

        public GmCommandHelp Help { get; } = new(
            "Shows or takes off a player's raid locks.",
            [
                new(".raidlock", "Your look-at player's raid locks (or yours): playfield, raid number and time left."),
                new(".raidlock clear", "Takes all of them off, so the player can enter another raid's copy."),
            ],
            [
                new(".raidlock", "What your target is locked to."),
                new(".raidlock clear", "Free your target after a server restart lost their raid."),
            ],
            "A player standing in a locked raid's copy gets its lock back at once: clear it outside.");

        public void Execute(GmCommandContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            bool clear = context.Args.Length == 1 && string.Equals(context.Args[0], "clear", StringComparison.OrdinalIgnoreCase);
            if (context.Args.Length > 0 && !clear)
            {
                context.SendUsage();
                return;
            }

            if (!context.TryResolveSubject(out Player subject, requirePlayerTarget: true) || subject.Playfield is not { } playfield)
                return;

            DateTime now = DateTime.UtcNow;
            List<RaidLockRecord> active = subject.RaidLocks.Active(now);
            string list = active.Count == 0 ? "no raid locks" : string.Join("; ", active.Select(held => string.Format(
                CultureInfo.InvariantCulture, "{0} ({1}) raid {2}, {3} left", RaidLockGuard.NameOf(playfield, held.PlayfieldId), held.PlayfieldId,
                held.RaidId, RaidLockGuard.TimeText(new DateTime(held.ExpiresAtUtcTicks, DateTimeKind.Utc) - now))));
            if (clear)
            {
                subject.RaidLocks.Clear(now);
                playfield.GetService<InventoryFlushService>()?.NotifyDirty(subject);
                list = "taken off: " + list;
            }

            GmCommandFeedback.Send(context.Session, context.Player, subject.Name + ": " + list + ".");
        }
    }
}
