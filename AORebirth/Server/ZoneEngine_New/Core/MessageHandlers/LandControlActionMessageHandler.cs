namespace ZoneEngine_New.Core.MessageHandlers
{
    using System;

    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.LandControl;
    using ZoneEngine_New.Core.Network;

    /// <summary>
    /// A land control action from an updated client (<see cref="LandControlActionMessage"/>: terminate the organization's
    /// Control Tower), on the player's playfield tick. Only the sender's own character acts, in play, with its session current.
    /// </summary>
    public sealed class LandControlActionMessageHandler(LandControlService landControl) : IMessageHandler<LandControlActionMessage>
    {
        public Type MessageBodyType => typeof(LandControlActionMessage);

        public void Handle(MessageBody body, IZoneSession session) => Handle((LandControlActionMessage)body, session);

        public void Handle(LandControlActionMessage message, IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(session);
            if (session.State != SessionState.InPlay || session.Player is not Player player || !ReferenceEquals(player.Session, session)
                || message.Identity != player.Identity || player.IsPersistenceQuarantined || player.IsFeared)
                return;
            landControl.HandleAction(player, message);
        }
    }
}
