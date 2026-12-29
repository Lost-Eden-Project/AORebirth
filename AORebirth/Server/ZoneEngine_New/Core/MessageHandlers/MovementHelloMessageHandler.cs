namespace ZoneEngine_New.Core.MessageHandlers
{
    using System;

    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Network;

    /// <summary>
    /// The client speaks the movement messages (docs/architecture/MOVEMENT_NETCODE.md): the answer says how movement works
    /// here and where its character begins. A client that never says so moves as stock's does.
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
                || message.Identity != player.Identity || player.Playfield?.Movement is not { } movement
                || !player.MovementHelloLimit.TryTake())
                return;
            movement.OnHello(player, session, message);
        }
    }
}
