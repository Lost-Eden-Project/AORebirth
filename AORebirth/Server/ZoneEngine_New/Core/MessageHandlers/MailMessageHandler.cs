namespace ZoneEngine_New.Core.MessageHandlers
{
    using System;

    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Mail;
    using ZoneEngine_New.Core.Network;

    /// <summary>
    /// A mail terminal message (<see cref="MailMessage"/>), on the player's playfield tick. Only the sender's own
    /// character acts, in play, with its session current.
    /// </summary>
    public sealed class MailMessageHandler(MailService mail) : IMessageHandler<MailMessage>
    {
        public Type MessageBodyType => typeof(MailMessage);

        public void Handle(MessageBody body, IZoneSession session) => Handle((MailMessage)body, session);

        public void Handle(MailMessage message, IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(session);
            if (session.State != SessionState.InPlay || session.Player is not Player player || !ReferenceEquals(player.Session, session)
                || message.Identity != player.Identity)
                return;
            mail.Handle(player, message);
        }
    }
}
