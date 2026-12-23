namespace ZoneEngine_New.Core.MessageHandlers
{
    using System;

    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Network;

    public sealed class CharInPlayMessageHandler : IMessageHandler<CharInPlayMessage>
    {
        public Type MessageBodyType => typeof(CharInPlayMessage);

        public void Handle(MessageBody body, IZoneSession session)
        {
            Handle((CharInPlayMessage)body, session);
        }

        public void Handle(CharInPlayMessage message, IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(session);

            if (session.State != SessionState.InPlay)
                return;

            Player? player = session.Player;
            if (player == null)
                return;

            // From here on the client's positions are its own in this zone (CharDCMoveMessageHandler).
            bool repeated = player.ClientInPlay;
            player.MarkClientInPlay(DateTime.UtcNow);
            // Repeats go to everyone near: one client could make the server send thousands of packets a second.
            if (player.Cell == null || (repeated && !player.InPlayLimit.TryTake()))
                return;

            player.Cell.Announce(
                new CharInPlayMessage
                {
                    Identity = player.Identity,
                    Unknown = 0x00
                });
        }
    }
}
