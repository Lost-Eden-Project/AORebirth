namespace ZoneEngine_New.Core.MessageHandlers
{
    using System;

    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.PlayerShops;

    /// <summary>
    /// A market search from an updated client (<see cref="PlayerMarketSearchMessage"/>), on the player's playfield tick.
    /// Only the sender's own character searches, in play, with its session current.
    /// </summary>
    public sealed class PlayerMarketSearchMessageHandler(PlayerShopService shops) : IMessageHandler<PlayerMarketSearchMessage>
    {
        public Type MessageBodyType => typeof(PlayerMarketSearchMessage);

        public void Handle(MessageBody body, IZoneSession session) => Handle((PlayerMarketSearchMessage)body, session);

        public void Handle(PlayerMarketSearchMessage message, IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(session);
            if (session.State != SessionState.InPlay || session.Player is not Player player || !ReferenceEquals(player.Session, session)
                || message.Identity != player.Identity)
                return;
            shops.Search(player, message);
        }
    }
}
