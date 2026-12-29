namespace ZoneEngine_New.Core.MessageHandlers
{
    using System;
    using System.Globalization;

    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using Utility;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Network;

    public sealed class CharDCMoveMessageHandler : IMessageHandler<CharDCMoveMessage>
    {
        public Type MessageBodyType => typeof(CharDCMoveMessage);

        public void Handle(MessageBody body, IZoneSession session)
        {
            Handle((CharDCMoveMessage)body, session);
        }

        public void Handle(CharDCMoveMessage message, IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(session);

            if (session.State != SessionState.InPlay)
                return;

            Player? player = session.Player;
            if (player == null)
                return;

            // A neighbor's announced move can come back on this session. That packet still
            // names the other character; applying it here is what makes the two clients bounce.
            if (message.Identity.Instance != 0
                && (message.Identity.Type != player.Identity.Type
                    || message.Identity.Instance != player.Identity.Instance))
                return;

            if (message.Position != null && LogUtil.HasDetail(DebugInfoDetail.Network))
            {
                LogUtil.Debug(
                    DebugInfoDetail.Network,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "CharDCMove character={0} playfield={1} action={2} position=({3:R},{4:R},{5:R})",
                        player.Identity.Instance,
                        player.Playfield?.Identity.Instance,
                        message.MoveType,
                        message.Position.X,
                        message.Position.Y,
                        message.Position.Z));
            }

            // The server decides from the client's commands: neither a position nor a key the client names here is
            // anything to go by.
            if (player.Movement is { Decides: true })
                return;

            // Only once the client says it is in play (CharInPlay): a client still loading a zone reports where it
            // was, not where it landed. The keys it presses meanwhile are down all the same.
            if (!player.AcceptsClientMoves(DateTime.UtcNow))
            {
                player.Motor.NoteMoveWhileLoading((Movement.MovementAction)message.MoveType);
                return;
            }

            // A rooted move is rewritten to the held position: keep what the client reported for a correction event.
            LostEden.Protocol.GameData.Vector3 reported = message.Position;
            bool accepted = player.Motor.Consume(message);

            // Rooted but the client moved, or farther than the character could have travelled: snap it back in place
            // with a soft intrazone teleport; heading is kept.
            if ((player.Motor.RootCorrectionDue || player.Motor.JumpCorrectionDue) && player.Playfield != null)
            {
                session.SendIntrazoneTeleport(player.Position, player.Rotation, player.Playfield.ClientPlayfieldId);
                player.Movement?.ClientPulledBack();
                {
                    AORebirth.Modules.Events.MovementCorrection reason = player.Motor.RootCorrectionDue
                        ? AORebirth.Modules.Events.MovementCorrection.Rooted
                        : player.Motor.CorrectionRefusal switch
                        {
                            Movement.ClientMoveRefusal.Hop or Movement.ClientMoveRefusal.LockedDoor => AORebirth.Modules.Events.MovementCorrection.Jump,
                            // A floor crossing is a vertical refusal too; modules keep their existing reasons.
                            Movement.ClientMoveRefusal.Height or Movement.ClientMoveRefusal.Floor
                                => AORebirth.Modules.Events.MovementCorrection.Height,
                            _ => AORebirth.Modules.Events.MovementCorrection.Speed
                        };
                    Modules.ModuleHooks.MovementCorrected(player,
                        new AORebirth.Core.Vector.Vector3(reported.X, reported.Y, reported.Z), player.Position, reason,
                        player.Motor.LastMoveCheck,
                        player.Motor.RootCorrectionDue ? 0 : player.Motor.TakeRefusedMoves());
                }
            }
            else if (player.Motor.BoundsRefusalDue)
            {
                // Outside the playfield: refused, not pulled back, but a module tracking violations is told.
                Modules.ModuleHooks.MovementCorrected(player,
                    new AORebirth.Core.Vector.Vector3(reported.X, reported.Y, reported.Z), player.Position,
                    AORebirth.Modules.Events.MovementCorrection.Bounds, player.Motor.LastMoveCheck);
            }
            if (!accepted)
                return;

            message.Identity = player.Identity;
            // S2C CharDCMove uses unknown 0. The client default of 1 is a local direct-control
            // command, and forwarding it makes the other client apply the move to itself.
            message.Unknown = 0;
            player.Cell?.Announce(message, player);
        }
    }
}
