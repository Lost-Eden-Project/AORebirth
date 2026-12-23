namespace ZoneEngine_New.Core.MessageHandlers
{
    using System;

    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.PlayerShops;

    /// <summary>
    /// A travel to a shop from an updated client (<see cref="PlayerMarketTravelMessage"/>), on the player's playfield
    /// tick. Only the sender's own character goes, in play, with its session current.
    /// </summary>
    public sealed class PlayerMarketTravelMessageHandler(PlayerShopService shops) : IMessageHandler<PlayerMarketTravelMessage>
    {
        public Type MessageBodyType => typeof(PlayerMarketTravelMessage);

        public void Handle(MessageBody body, IZoneSession session) => Handle((PlayerMarketTravelMessage)body, session);

        public void Handle(PlayerMarketTravelMessage message, IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(session);
            if (session.State != SessionState.InPlay || session.Player is not Player player || !ReferenceEquals(player.Session, session)
                || message.Identity != player.Identity || player.IsFeared)
                return;
            shops.Travel(player, message);
        }
    }
}
