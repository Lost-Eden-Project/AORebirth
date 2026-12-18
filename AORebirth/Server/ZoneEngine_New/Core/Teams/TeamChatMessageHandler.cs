namespace ZoneEngine_New.Core.Teams
{
    using System;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.MessageHandlers;
    using ZoneEngine_New.Core.Network;

    /// <summary>The N3 ChatCmd route: /team, /invite, /stuck, /terminate, /list and /tower terminate; never consumes ordinary vicinity text.</summary>
    public sealed class TeamChatMessageHandler(TeamService teams, Characters.StuckService stuck,
        Commands.PlayfieldListCommand playfieldList) : IMessageHandler<ChatCmdMessage>
    {
        public Type MessageBodyType => typeof(ChatCmdMessage);
        public void Handle(MessageBody body, IZoneSession session) => Handle((ChatCmdMessage)body, session);

        public void Handle(ChatCmdMessage message, IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(session);
            Player? player = session.Player;
            if (session.State != SessionState.InPlay || player == null || !ReferenceEquals(player.Session, session)
                || message.Identity != player.Identity || player.IsPersistenceQuarantined) return;
            string[] args = CommandInput.Tokenize(message.Command);
            if (args.Length == 0) return;
            if (args[0].Equals("team", StringComparison.OrdinalIgnoreCase))
                teams.TryHandleChatCommand(player, args);
            else if (args[0].Equals("invite", StringComparison.OrdinalIgnoreCase) && args.Length == 2)
                teams.TryHandleChatCommand(player, ["team", "invite", args[1]]);
            else if (args[0].Equals("loot", StringComparison.OrdinalIgnoreCase))
                player.Playfield?.GetService<Loot.LootRollService>()?.HandleCommand(player, args);
            else if (args[0].Equals("stuck", StringComparison.OrdinalIgnoreCase))
                stuck.TryUnstick(player);
            else if (args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
                playfieldList.Execute(player, session);
            else if (args[0].Equals("terminate", StringComparison.OrdinalIgnoreCase))
            {
                // Retail: this line, then the death a minute later (capture 2026-10-20T18:11:17Z).
                if (player.BeginSelfTermination(DateTime.UtcNow))
                    session.Send(new ChatTextMessage
                    {
                        Identity = player.Identity,
                        Text = "Self termination started. Termination will activate in 1 minute."
                    });
            }
            else if (args[0].Equals("tower", StringComparison.OrdinalIgnoreCase))
            {
                // The client sends "tower terminate" with the selected tower as Target, and "tower create"; create has
                // nothing to do here (towers are planted by using the tower item).
                if (args.Length == 2 && args[1].Equals("terminate", StringComparison.OrdinalIgnoreCase))
                    player.Playfield?.GetService<LandControl.LandControlService>()?.TerminateTarget(player, message.Target);
            }
            else
                player.Logger.Warn("Unsupported ChatCmd command=" + args[0]);
        }
    }
}
