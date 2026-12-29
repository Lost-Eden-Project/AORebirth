namespace ZoneEngine_New.Core.MessageHandlers
{
    using System;

    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Network;

    /// <summary>
    /// GOES BEFORE THE RELEASE, with its message: the client's test builds still say by it what a ClientHello of
    /// <see cref="ClientHelloMessage.MovementVersion"/> says.
    /// </summary>
    public sealed class MovementHelloMessageHandler : IMessageHandler<MovementHelloMessage>
    {
        public Type MessageBodyType => typeof(MovementHelloMessage);

        public void Handle(MessageBody body, IZoneSession session) => Handle((MovementHelloMessage)body, session);

        public void Handle(MovementHelloMessage message, IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(session);
            if (session.State != SessionState.InPlay || session.Player is not Player player || !ReferenceEquals(player.Session, session)
                || message.Identity != player.Identity || message.Version != LostEden.Protocol.Netcode.MovementNetcode.Version)
                return;
            ClientHelloMessageHandler.StartMovement(player, session);
        }
    }
}
