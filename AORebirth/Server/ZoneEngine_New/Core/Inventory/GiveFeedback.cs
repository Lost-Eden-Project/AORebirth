namespace ZoneEngine_New.Core.Inventory
{
    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;

    /// <summary>
    /// The healer's and the healed one's combat-window lines for health or nano one character gives another. The client
    /// prints them from CharacterAction (Gamecode CharacterActionIIR_t 1005d61f): the message's character is the
    /// receiving client's own, Target the other character, Parameter2 the amount. The line always speaks as "you", so each
    /// goes only to that player's session, never to the cell. A self-heal sends none (its line is HealthDamage's). Nano a
    /// player's own item or nano gives them has its own line, 0x8C (see <see cref="NanoGainedSelf"/>).
    /// </summary>
    internal static class GiveFeedback
    {
        /// <summary>
        /// "You increased your nanopool with %d points." (client CharacterAction 0x8C): Target a character the client
        /// knows, Parameter2 the amount, &gt; 0. Not in LostEden.Protocol's CharacterActionType.
        /// </summary>
        internal const CharacterActionType NanoPoolIncreasedAction = (CharacterActionType)0x8C;

        /// <summary>Health <paramref name="amount"/> a player actually raised on <paramref name="receiver"/>.</summary>
        internal static void HealthGiven(Character giver, Character receiver, int amount)
            => Send(giver, receiver, amount, CharacterActionType.Healed, CharacterActionType.HealedBy);

        /// <summary>CurrentNano <paramref name="amount"/> a player actually raised on <paramref name="receiver"/>.</summary>
        internal static void NanoGiven(Character giver, Character receiver, int amount)
            => Send(giver, receiver, amount, CharacterActionType.NanoIncreased, CharacterActionType.NanoIncreasedBy);

        /// <summary>
        /// CurrentNano <paramref name="amount"/> a player's own item or nano actually raised on them (Neleb's Nightmare
        /// Battlerod 274955 OnHit [CurrentNano, 10, 10], a nano recharger or kit used on oneself). Identity and Target are
        /// both the player; only that player's session gets it, and only a player.
        /// </summary>
        internal static void NanoGainedSelf(Character receiver, int amount)
        {
            if (amount <= 0 || receiver is not Player player)
                return;

            player.Session?.Send(Message(player, player, NanoPoolIncreasedAction, amount));
        }

        static void Send(Character giver, Character receiver, int amount, CharacterActionType gave, CharacterActionType got)
        {
            if (amount <= 0 || ReferenceEquals(giver, receiver) || giver is not Player giverPlayer)
                return;

            giverPlayer.Session?.Send(Message(giverPlayer, receiver, gave, amount));
            if (receiver is Player receiverPlayer)
                receiverPlayer.Session?.Send(Message(receiverPlayer, giverPlayer, got, amount));
        }

        static CharacterActionMessage Message(Player owner, Character other, CharacterActionType action, int amount) => new()
        {
            Identity = owner.Identity,
            Action = action,
            Target = other.Identity,
            Parameter1 = 0,
            Parameter2 = amount
        };
    }
}
