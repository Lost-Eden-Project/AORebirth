namespace ZoneEngine_New.Core.Inventory
{
    using System;
    using System.Runtime.CompilerServices;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Helpers;

    /// <summary>
    /// EXPLOIT guard: where the player opened the bank they are using. The bank's contents stay loaded once read, so a
    /// client could go on naming bank slots from anywhere. A bank opened at a terminal is usable while the player is at
    /// that terminal; one opened by something the player carries or casts, until they leave the playfield.
    /// </summary>
    internal static class BankAccess
    {
        sealed record Opening(Playfield.Playfield? Playfield, StaticDynel? Terminal);

        /// <summary>Weak: a player gone takes their entry with them.</summary>
        static readonly ConditionalWeakTable<Player, Opening> Opened = new();

        /// <param name="player">Whose bank window opened.</param>
        /// <param name="terminal">The world object used; null for a carried item or a nano.</param>
        public static void Open(Player player, StaticDynel? terminal)
        {
            ArgumentNullException.ThrowIfNull(player);
            Opened.AddOrUpdate(player, new Opening(player.Playfield, terminal));
        }

        /// <summary>
        /// The player went on from the same spot in another phase of the playfield: a bank opened at a terminal is open at
        /// the same terminal there, and one opened by what they carry stays open.
        /// </summary>
        public static void CarryTo(Player player, Playfield.Playfield playfield)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(playfield);
            if (!Opened.TryGetValue(player, out Opening? opening))
                return;
            StaticDynel? terminal = null;
            if (opening.Terminal != null)
            {
                if (playfield.GetService<Playfield.DynelRegistry>()?.TryGet(opening.Terminal.Identity, out Dynel? same) != true
                    || same is not StaticDynel there)
                {
                    Close(player);
                    return;
                }

                terminal = there;
            }

            Opened.AddOrUpdate(player, new Opening(playfield, terminal));
        }

        /// <summary>The player arrived somewhere, or their client is a new one: the bank window is gone with it.</summary>
        public static void Close(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            Opened.Remove(player);
        }

        public static bool IsOpen(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            return player.Inventory.Bank.IsHydrated
                && Opened.TryGetValue(player, out Opening? opening)
                && ReferenceEquals(opening.Playfield, player.Playfield)
                && (opening.Terminal == null
                    || (opening.Terminal.CanStillUse(player) && opening.Terminal.GetEdgeDistanceTo(player) <= LootableDynel.OpenRange));
        }

        /// <summary><see cref="IsOpen"/>, telling a player whose bank was read but who left it why nothing moves.</summary>
        public static bool Require(Player player)
        {
            if (IsOpen(player))
                return true;
            if (player.Inventory.Bank.IsHydrated)
                RequirementFeedback.SendText(player, "You are no longer at the bank. Open it again.");
            return false;
        }
    }
}
