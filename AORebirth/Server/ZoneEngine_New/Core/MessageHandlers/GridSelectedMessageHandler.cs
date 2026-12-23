namespace ZoneEngine_New.Core.MessageHandlers
{
    using System;

    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Cities;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Network;

    /// <summary>
    /// The client's answer to the Grid's destination window (<see cref="GridSelectedMessage"/>), on the player's playfield
    /// tick. Only the sender's own character answers, in play, with its session current; the city service decides the rest.
    /// </summary>
    public sealed class GridSelectedMessageHandler(CityService cities) : IMessageHandler<GridSelectedMessage>
    {
        public Type MessageBodyType => typeof(GridSelectedMessage);

        public void Handle(MessageBody body, IZoneSession session) => Handle((GridSelectedMessage)body, session);

        public void Handle(GridSelectedMessage message, IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(session);
            if (session.State != SessionState.InPlay || session.Player is not Player player || !ReferenceEquals(player.Session, session)
                || message.Identity != player.Identity || player.IsFeared)
                return;
            cities.SelectGridDestination(player, message);
        }
    }
}
