namespace ZoneEngine_New.Core.Movement.Net
{
    using LostEden.Protocol.Netcode;

    using CharMovement = N3Lite.AORules.CharMovement;
    using MsgVector3 = LostEden.Protocol.GameData.Vector3;

    /// <summary>
    /// A second body beside a player whose client still decides its position: it takes the client's commands, and how far
    /// it ends from the client shows what the server's authority would have corrected.
    /// </summary>
    internal sealed class ShadowBody
    {
        readonly CharMovement _move = new(isNpc: false, MovementConfig.Mass, MovementConfig.BodyRadius);
        MoveAxes _axes;
        bool _overVoid;

        internal byte Mode => (byte)_move.State;

        internal bool Airborne => _move.Core.Vehicle.Airborne;

        internal (float X, float Y, float Z) Position
            => (_move.Core.Vehicle.Position.X, _move.Core.Vehicle.Position.Y, _move.Core.Vehicle.Position.Z);

        /// <summary>Takes over the character's body as it is.</summary>
        internal void Follow(CharacterMotor motor)
        {
            _move.Core.Surface = motor.Vehicle.Surface;
            MovementBodyState body = motor.CaptureBody();
            MovementBody.Restore(_move, body, motor.CommandValues);
            _axes = body.Axes;
            _overVoid = false;
        }

        internal void Step(in MoveCommand command, CharacterMotor motor)
        {
            _move.Core.Surface = motor.Vehicle.Surface;
            MovementBody.Step(_move, motor, ref _axes, ref _overVoid, command);
        }

        /// <summary>To where the client says it is: the next difference is a new one.</summary>
        internal void MoveTo(MsgVector3 position) => _move.Core.Vehicle.Position = new N3Lite.Vec3(position.X, position.Y, position.Z);
    }
}
