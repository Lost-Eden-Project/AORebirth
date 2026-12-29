namespace ZoneEngine_New.Core.MessageHandlers
{
    using System;

    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Teams;

    /// <summary>
    /// An updated client's hello (<see cref="ClientHelloMessage"/>) after its FullCharacter: the player is sent the
    /// server's own messages from now on, beginning with its bag names, its team's loot order and every tower site of
    /// its planet.
    /// </summary>
    /// <remarks>
    /// Answered once per connection. A client that logs back in while its character is link-dead, or zones, is a new
    /// connection to the same character: its hello is answered again, since that client starts with nothing.
    ///
    /// Its version says whether it has the new movement (docs/architecture/MOVEMENT_NETCODE.md). That starts over with every
    /// hello, also a second one on the same connection: a respawn rebuilds the client's character.
    /// </remarks>
    public sealed class ClientHelloMessageHandler(TeamService teams, ZoneEngine_New.Core.PlayerShops.PlayerShopService? playerShops = null,
        ZoneEngine_New.Core.LandControl.LandControlService? landControl = null)
        : IMessageHandler<ClientHelloMessage>
    {
        public Type MessageBodyType => typeof(ClientHelloMessage);

        public void Handle(MessageBody body, IZoneSession session) => Handle((ClientHelloMessage)body, session);

        public void Handle(ClientHelloMessage message, IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(session);
            if (session.State != SessionState.InPlay || session.Player is not Player player || !ReferenceEquals(player.Session, session)
                || message.Identity != player.Identity)
                return;
            if (!player.HasHelloFrom(session))
                Greet(player, session);
            // A version this server does not know may have another movement: such a client moves as stock's does.
            if (message.Version is >= ClientHelloMessage.MovementVersion and <= ClientHelloMessage.NewestVersion)
                StartMovement(player, session);
        }

        /// <summary>
        /// The client has the new movement: the answer says how movement works here and where its character begins. A client
        /// that never says so moves as stock's does.
        /// </summary>
        internal static void StartMovement(Player player, IZoneSession session)
        {
            if (player.Playfield?.Movement is { } movement && player.MovementHelloLimit.TryTake())
                movement.OnHello(player, session);
        }

        void Greet(Player player, IZoneSession session)
        {
            player.OnClientHello(session);
            teams.SendCurrentLootOrder(player);
            teams.SendOpenStateOnHello(player);
            // The names of the player shops rented on this playfield.
            playerShops?.SendNames(player);
            // Every tower site of the player's planet, for the planet map.
            landControl?.SendSites(player);
        }
    }
}
