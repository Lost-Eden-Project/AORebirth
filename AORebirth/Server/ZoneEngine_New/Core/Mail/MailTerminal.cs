namespace ZoneEngine_New.Core.Mail
{
    using System;
    using System.Runtime.CompilerServices;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;

    /// <summary>
    /// A Mail Terminal: a Dynels.dat static of identity type 0xC773. Using it acknowledges the use, which opens the
    /// client's mail window; the client then asks for the mailbox (<see cref="MailService"/>). The terminal the player
    /// last used is remembered, and every mail action is checked against it: on the same playfield and within reach.
    /// </summary>
    public sealed class MailTerminal : StaticDynel
    {
        public const IdentityType TerminalType = IdentityType.MailTerminal;

        /// <summary>Player → the mail terminal they last opened. Weak: a player gone takes their entry with them.</summary>
        static readonly ConditionalWeakTable<Player, MailTerminal> Opened = new();

        public MailTerminal(Identity identity, ItemTemplate template)
            : base(identity, template)
        {
        }

        public static bool IsMailTerminalType(IdentityType type) => type == TerminalType;

        /// <summary>Opening the mail window is immediate.</summary>
        protected override bool DelaysUse => false;

        protected override bool OnUse(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (Playfield == null || player.Session == null)
                return false;
            Opened.AddOrUpdate(player, this);
            return true;
        }

        /// <summary>The terminal the player opened, while they can still use it (same playfield, within reach).</summary>
        public static bool TryGetOpened(Player player, out MailTerminal terminal)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (Opened.TryGetValue(player, out terminal!) && terminal.Playfield != null && !terminal.IsDisposedFromPlayfield()
                && terminal.CanBeginUse(player))
                return true;
            terminal = null!;
            return false;
        }

        /// <summary>For tests: the player stands at this terminal as if they had used it.</summary>
        internal static void MarkOpened(Player player, MailTerminal terminal) => Opened.AddOrUpdate(player, terminal);

        bool IsDisposedFromPlayfield() => Playfield!.IsDisposed;
    }
}
