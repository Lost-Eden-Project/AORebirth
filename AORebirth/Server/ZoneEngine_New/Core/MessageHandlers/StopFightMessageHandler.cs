namespace ZoneEngine_New.Core.MessageHandlers
{
    using System;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Network;

    public sealed class StopFightMessageHandler : IMessageHandler<StopFightMessage>
    {
        public Type MessageBodyType => typeof(StopFightMessage);

        public void Handle(MessageBody body, IZoneSession session)
        {
            Handle((StopFightMessage)body, session);
        }

        public void Handle(StopFightMessage message, IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(session);

            if (session.State != SessionState.InPlay)
                return;

            Player? player = session.Player;
            if (player == null)
                return;

            // EXPLOIT guard: a mind-controlled player cannot call off the attack; each stop would restart its swings.
            if (player.IsMindControlled)
                return;

            player.SetFightingTarget(Identity.None);
            var stopped = new StopFightMessage
            {
                Identity = player.Identity,
                Unknown1 = message.Unknown1
            };
            // A client repeating this told everyone nearby each time; past the limit only its own player hears.
            if (player.GestureLimit.TryTake())
                player.Cell?.Announce(stopped);
            else
                session.Send(stopped);
        }
    }
}
