namespace ZoneEngine_New.Core.MessageHandlers
{
    using System;

    using LostEden.Protocol.Messages;

    using ZoneEngine_New.Core.Chat;
    using ZoneEngine_New.Core.Commands;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Network;

    public sealed class TextMessageHandler : IMessageHandler<TextMessage>
    {
        private readonly GmCommandDispatcher _commands;
        private readonly VicinityChatRelay _vicinity;

        public TextMessageHandler(GmCommandDispatcher commands, VicinityChatRelay vicinity)
        {
            ArgumentNullException.ThrowIfNull(commands);
            ArgumentNullException.ThrowIfNull(vicinity);
            _commands = commands;
            _vicinity = vicinity;
        }

        public Type MessageBodyType => typeof(TextMessage);

        public void Handle(MessageBody body, IZoneSession session)
        {
            Handle((TextMessage)body, session);
        }

        public void Handle(TextMessage message, IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(session);

            if (session.State != SessionState.InPlay)
                return;

            Player? player = session.Player;
            if (player == null)
                return;

            string? text = message.Text;
            if (string.IsNullOrEmpty(text))
                return;

            bool pin = AORebirth.Core.Security.StaffPin.TryReadCommand(text, out _);
            // A PIN typed without its dot, or misspelt, is not said to everyone nearby.
            if (!pin && (player.Access.Locked || player.Access.Roles.Count > 0) && AORebirth.Core.Security.StaffPin.LooksLikePin(text))
            {
                GmCommandFeedback.SendError(session, player, "Not said: that looked like your PIN. Type .pin and your PIN.");
                return;
            }

            // A .pin line runs with a space before it too; any other such line is speech.
            if (_commands.TryExecuteText(session, player, pin ? text.TrimStart() : text))
                return;

            _vicinity.Relay(player, message);
        }
    }
}
