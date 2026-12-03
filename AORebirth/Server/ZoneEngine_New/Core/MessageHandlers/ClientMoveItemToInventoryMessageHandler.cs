namespace ZoneEngine_New.Core.MessageHandlers
{
    using System;

    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Network;

    public sealed class ClientMoveItemToInventoryMessageHandler : IMessageHandler<ClientMoveItemToInventory>
    {
        private readonly InventoryMoveService _moves;
        private readonly LandControl.LandControlService? _landControl;

        public ClientMoveItemToInventoryMessageHandler(InventoryMoveService moves, LandControl.LandControlService? landControl = null)
        {
            ArgumentNullException.ThrowIfNull(moves);
            _moves = moves;
            _landControl = landControl;
        }

        public Type MessageBodyType => typeof(ClientMoveItemToInventory);

        public void Handle(MessageBody body, IZoneSession session)
        {
            Handle((ClientMoveItemToInventory)body, session);
        }

        public void Handle(ClientMoveItemToInventory message, IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(session);

            if (session.State != SessionState.InPlay)
                return;

            Player? player = session.Player;
            if (player == null || player.IsDead)
                return;

            // An advantage dragged out of the organization's contract container (Gamecode.dll lists it as Identity(Contract, slot)).
            if (_landControl != null && _landControl.RemoveContract(player, message.SourceContainer, message.Slot))
                return;

            _moves.Handle(player, message);
        }
    }
}
