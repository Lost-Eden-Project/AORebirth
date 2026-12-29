namespace ZoneEngine_New.Core.MessageHandlers
{
    using System;

    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Network;

    /// <summary>
    /// A client's movement keys, by TCP or UDP. Taken at once, before whatever the client sent next: an attack or a use
    /// that follows is made from where the player already is.
    /// </summary>
    public sealed class MovementCommandsMessageHandler : IMessageHandler<MovementCommandsMessage>
    {
        public Type MessageBodyType => typeof(MovementCommandsMessage);

        public void Handle(MessageBody body, IZoneSession session) => Handle((MovementCommandsMessage)body, session);

        public void Handle(MovementCommandsMessage message, IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(session);
            if (session.State != SessionState.InPlay || session.Player is not Player player || !ReferenceEquals(player.Session, session)
                || message.Identity != player.Identity)
                return;
            player.Movement?.Receive(message);
        }
    }
}
