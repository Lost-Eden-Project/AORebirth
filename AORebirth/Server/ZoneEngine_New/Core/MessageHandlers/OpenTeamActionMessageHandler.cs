namespace ZoneEngine_New.Core.MessageHandlers
{
    using System;

    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Teams;

    /// <summary>
    /// An Open Teams action from an updated client (<see cref="OpenTeamActionMessage"/>), on the player's playfield tick.
    /// Only the sender's own character acts, in play, with its session current.
    /// </summary>
    public sealed class OpenTeamActionMessageHandler(TeamService teams) : IMessageHandler<OpenTeamActionMessage>
    {
        public Type MessageBodyType => typeof(OpenTeamActionMessage);

        public void Handle(MessageBody body, IZoneSession session) => Handle((OpenTeamActionMessage)body, session);

        public void Handle(OpenTeamActionMessage message, IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(session);
            if (session.State != SessionState.InPlay || session.Player is not Player player || !ReferenceEquals(player.Session, session)
                || message.Identity != player.Identity)
                return;
            teams.HandleOpenTeam(player, message);
        }
    }
}
