namespace ZoneEngine_New.Core.Network
{
    using LostEden.Protocol.Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Playfield;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    public interface IZoneSession
    {
        SessionState State { get; set; }

        Player? Player { get; }

        /// <summary>Account established by the authenticated zone handoff; browser fields are never authority.</summary>
        string AccountName => string.Empty;

        /// <summary>
        /// Names this login (<see cref="AORebirth.Core.Security.StaffPin.LoginKey"/>): the same through every zone change, on every
        /// zone instance, and different at the next login. Empty before the handoff.
        /// </summary>
        string LoginKey => string.Empty;

        bool IsClosed => State == SessionState.Closed;

        void BindPlayer(Player player);

        /// <summary>Clears session→player without world teardown (used after LinkDead / steal / despawn).</summary>
        void UnbindPlayer();

        /// <summary>
        /// A move is on its way, or the session is not in play. Checked by every mover before it starts a move, so two
        /// systems (a door used and walked into in the same tick) cannot both move the character.
        /// </summary>
        bool IsTransferring => State != SessionState.InPlay;

        /// <summary>
        /// A move to another playfield was accepted and has neither finished nor failed. Unlike <see cref="IsTransferring"/>
        /// it is false while a client loads in, and while a destination is still being built.
        /// </summary>
        bool IsMoveAccepted => false;

        /// <summary>Schedules the move. False when a move is already on its way: the first move stands.</summary>
        bool TransferToPlayfield(Playfield destination, Vector3 landing);

        /// <summary>Transfers with an explicit destination heading; implementations must not silently discard it.</summary>
        bool TransferToPlayfield(Playfield destination, Vector3 landing, AORebirth.Core.Vector.Quaternion heading)
            => throw new System.NotSupportedException("This session does not support an explicit transfer heading.");
        /// <summary>
        /// In-zone death respawn: N3Teleport with ChangePlayfield set to the current playfield.
        /// </summary>
        void SendSamePlayfieldRespawnTeleport(Vector3 landing)
            => throw new System.NotSupportedException("This session does not support a same-playfield respawn.");

        /// <summary>
        /// Intrazone LineTeleport: N3Teleport with ChangePlayfield instance 0, which the client
        /// applies as SetRelPosRot without unloading the playfield. Sent to the moving client only.
        /// </summary>
        void SendIntrazoneTeleport(Vector3 landing, AORebirth.Core.Vector.Quaternion heading, int destinationKey)
            => throw new System.NotSupportedException("This session does not support an intrazone teleport.");

        void Send(byte[] packet);

        void Send(MessageBody body);

        void Send(MessageBody body, int sender, int receiver);

        void SendInitiateCompression();

        void Close();
    }
}
