namespace ZoneEngine_New.Core.MessageHandlers
{
    using System;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Network;

    /// <summary>
    /// Client stat requests. Writes only <see cref="CharacterStat.AggDef"/> (the agg/def slider, whose base value is
    /// clamped to <see cref="NanoDelayCalculator.AggDefMin"/>..<see cref="NanoDelayCalculator.AggDefMax"/>; only item
    /// bonuses take the full stat past that) and the personal
    /// research slider and goal (<see cref="CharacterStat.PersonalResearchLevel"/>, <see cref="CharacterStat.PersonalResearchGoal"/>),
    /// which the player validates, and the Lost Eden client's privacy settings (<see cref="CharacterStat.PrivacyFlags"/>).
    /// </summary>
    public sealed class SetStatMessageHandler : IMessageHandler<SetStatMessage>
    {
        public Type MessageBodyType => typeof(SetStatMessage);

        public void Handle(MessageBody body, IZoneSession session)
        {
            Handle((SetStatMessage)body, session);
        }

        public void Handle(SetStatMessage message, IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(session);

            if (session.State != SessionState.InPlay)
                return;

            Player? player = session.Player;
            if (player == null || !ReferenceEquals(player.Session, session) || player.IsPersistenceQuarantined
                || message.Identity != player.Identity)
                return;

            switch ((CharacterStat)message.Stat)
            {
                case CharacterStat.PersonalResearchLevel:
                    player.SetPersonalResearchShare(message.Value);
                    return;
                case CharacterStat.PersonalResearchGoal:
                    player.TrySelectPersonalResearch(message.Value);
                    return;
                case CharacterStat.PrivacyFlags:
                    // Server-only stat: never broadcast, so the owner alone hears the stored word back, and only
                    // because its own client asked (a client without the setting never sees this stat id).
                    session.Send(new StatMessage
                    {
                        Identity = player.Identity,
                        Stats = { StatMessages.Pair(CharacterStat.PrivacyFlags, player.SetPrivacyFlags(message.Value)) }
                    });
                    return;
                case CharacterStat.AggDef:
                    break;
                default:
                    return;
            }

            int clamped = Math.Clamp(message.Value, NanoDelayCalculator.AggDefMin, NanoDelayCalculator.AggDefMax);
            int before = player.Stats.GetOrZero(CharacterStat.AggDef, StatDetail.Base);
            bool changed = before != clamped;
            if (changed)
                player.Stats.Set(CharacterStat.AggDef, clamped, StatDetail.Base, dirty: true);

            if (player.Playfield != null)
                player.FlushDirtyStats();

            // Owner still needs the clamped value when locality did not announce it.
            if ((changed && player.Playfield == null) || (!changed && message.Value != clamped))
                session.Send(AggDefStat(player, clamped));
        }

        static StatMessage AggDefStat(Player player, int value)
            => new()
            {
                Identity = player.Identity,
                Stats = { StatMessages.Pair(CharacterStat.AggDef, value) }
            };
    }
}
