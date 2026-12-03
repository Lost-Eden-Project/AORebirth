namespace ZoneEngine_New.Core.MessageHandlers;

using System;
using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Pets;

/// <summary>
/// PetCommand from the pet window or /pet (Gamecode.dll PetCommandIIR_c 0x100763de): Unknown2 is the command
/// code, Unknown3 its argument, Identities the pets it is for, Name the new name for rename. The owner's own pets on its
/// playfield obey follow, wait, guard, attack (at the owner's target), heal, terminate, report and rename; everything
/// else is ignored.
/// </summary>
public sealed class PetCommandMessageHandler : IMessageHandler<PetCommandMessage>
{
    public Type MessageBodyType => typeof(PetCommandMessage);

    public void Handle(MessageBody body, IZoneSession session) => Handle((PetCommandMessage)body, session);

    public void Handle(PetCommandMessage message, IZoneSession session)
    {
        var player = session.Player;
        if (session.State != SessionState.InPlay || player == null || player.IsDead || player.Playfield == null
            || player.IsPersistenceQuarantined || !message.Identity.Equals(player.Identity))
            return;
        if (!Enum.IsDefined(typeof(PetCommandCode), (int)message.Command))
            return;

        Identity[] pets = message.Pets == null ? [] : Array.ConvertAll(message.Pets, static pet => pet.Identity);
        // IsPetTower: /tower (1) commands the service towers, /pet and the pet window (0) the other pets.
        player.Playfield.GetRequiredService<PetService>().Command(player, (PetCommandCode)(int)message.Command, pets, message.Text,
            towers: message.IsPetTower);
    }
}
