namespace ZoneEngine_New.Core.MessageHandlers
{
    using System;

    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Network;

    public sealed class ClientContainerAddItemMessageHandler : IMessageHandler<ClientContainerAddItem>
    {
        private readonly InventoryMoveService _moves;
        private readonly LandControl.LandControlService? _landControl;

        public ClientContainerAddItemMessageHandler(InventoryMoveService moves, LandControl.LandControlService? landControl = null)
        {
            ArgumentNullException.ThrowIfNull(moves);
            _moves = moves;
            _landControl = landControl;
        }

        public Type MessageBodyType => typeof(ClientContainerAddItem);

        public void Handle(MessageBody body, IZoneSession session)
        {
            Handle((ClientContainerAddItem)body, session);
        }

        public void Handle(ClientContainerAddItem message, IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(session);

            if (session.State != SessionState.InPlay)
                return;

            Player? player = session.Player;
            if (player == null || player.IsDead)
                return;

            // An advantage dropped into the organization's contract container (identity 0xDEAA, the organization).
            if (_landControl != null && _landControl.InstallContract(player, message.Target, message.Source))
                return;

            _moves.Handle(player, message);
        }
    }
}
