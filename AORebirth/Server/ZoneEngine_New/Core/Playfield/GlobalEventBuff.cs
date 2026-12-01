namespace ZoneEngine_New.Core.Playfield
{
    using System;
    using System.Globalization;
    using System.Threading;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Nanos;

    /// <summary>
    /// The server-wide event buff (Gameplay.json <see cref="GameplayGlobalBuff"/>): while the event runs, a player entering
    /// the world (login, zone change, reconnect) who does not hold the buff gets it. One already held is left alone, so
    /// entering again never stacks it or resets its timer. NCU and nano-line rules still apply; combat rules do not, so it
    /// lands in no-fight zones too.
    /// </summary>
    public static class GlobalEventBuff
    {
        static int _reportedMissingNano;

        /// <summary>True when the buff landed on <paramref name="player"/> now.</summary>
        public static bool Run(Player player, IZoneLogger logger, DateTime nowUtc)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(logger);
            Playfield? playfield = player.Playfield;
            if (playfield?.GetService<GameplaySettings>()?.Events.GlobalBuff is not GameplayGlobalBuff settings
                || !settings.IsActive(nowUtc)
                || player.IsDead
                || player.TryGetBuff(settings.NanoId, out _))
                return false;

            int nanoId = settings.NanoId;
            if (playfield.GetService<IItemTemplateCatalog>() is not IItemTemplateCatalog catalog
                || !catalog.TryGet(nanoId, out ItemTemplate template)
                || !NanoSpell.From(template).IsBuff)
            {
                // A server without the nano (a dev items.dat) runs no event; said once, not on every entry.
                if (Interlocked.Exchange(ref _reportedMissingNano, nanoId) != nanoId)
                    logger.Warn(string.Format(CultureInfo.InvariantCulture,
                        "Global event buff {0} is not a buff in the item catalog; nothing lands on entry", nanoId));
                return false;
            }

            if (playfield.GetService<IInventoryRepository>() is not IInventoryRepository inventory
                || playfield.GetService<IItemBuilder>() is not IItemBuilder items)
                return false;

            bool landed;
            try
            {
                // No cast happens, so none is announced (as .give buff): the buff arrives as its duration and stats.
                landed = NanoRuntime.TryApplyImmediate(player, player, nanoId, items, inventory, nowUtc, gmApply: true,
                    announceLand: false);
            }
            catch (Exception exception)
            {
                // The event buff never costs the player the zone-in.
                logger.Error(exception, string.Format(CultureInfo.InvariantCulture,
                    "Global event buff {0} failed on entry character={1} playfield={2}",
                    nanoId, player.Identity.Instance, playfield.Identity.Instance));
                return false;
            }

            if (landed)
                player.FlushDirtyStats();
            return landed;
        }
    }
}
