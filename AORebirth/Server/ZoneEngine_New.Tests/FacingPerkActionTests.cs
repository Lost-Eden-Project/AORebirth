namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;

using Quaternion = AORebirth.Core.Vector.Quaternion;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug #1136: Groin Kick (227807) and Headbutt (227809-227814) need TargetFacing EqualTo 2, the user in front of the
/// target. TargetFacing was only ever 1 (behind) or 0, so they were refused from every position. Stab needs 1.
/// </summary>
[TestClass]
public sealed class FacingPerkActionTests
{
    const int Hash = 0x4752494B;
    const string RequirementsFailure = "use requirements failed";
    const int InFrontText = 266000116, BehindText = 164102084;

    [DataTestMethod]
    [DataRow(2, 3, true)]
    [DataRow(2, -3, false)]
    [DataRow(1, -3, true)]
    [DataRow(1, 3, false)]
    public void AFacingPerkIsAllowedOnlyFromItsSideOfTheTarget(int required, int offset, bool allowed)
    {
        (Player player, ItemTemplate template) = PerkUser(required);
        var target = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 2 }, new Items())
        {
            Attackable = true,
            Position = new Vector3(10, 0, 10),
            Rotation = new Quaternion(0, 0, 0, 1) // looks along +Z
        };
        player.Position = new Vector3(10, 0, 10 + offset);

        string? failure = player.RevalidatePerkAction(new Player.PerkActionUse(Hash, template, 1, 1, 1, target), starting: true);

        Assert.AreEqual(allowed, failure != RequirementsFailure, "failure: " + failure);
    }

    [TestMethod]
    public void AFacingPerkOnOneselfIsRefusedEitherWay()
    {
        foreach (int required in new[] { 1, 2 })
        {
            (Player player, ItemTemplate template) = PerkUser(required);
            Assert.AreEqual(RequirementsFailure,
                player.RevalidatePerkAction(new Player.PerkActionUse(Hash, template, 1, 1, 1, player), starting: true));
        }
    }

    [DataTestMethod]
    [DataRow(2, InFrontText)]
    [DataRow(1, BehindText)]
    public void TheRefusalNamesTheSideToStandOn(int required, int text)
    {
        (Player player, ItemTemplate template) = PerkUser(required);
        var session = new Session();
        player.EnterOnline(session);
        session.Sent.Clear();
        RequirementFeedback.SendIfUnmet(player, template, ActionType.ToUse, _ => 0);
        string refusal = session.Sent.OfType<FormatFeedbackMessage>().Single().Message;
        session.Sent.Clear();
        ClientFeedback.SendFormatted(player, text);
        Assert.AreEqual(session.Sent.OfType<FormatFeedbackMessage>().Single().Message, refusal);
    }

    static (Player, ItemTemplate) PerkUser(int required)
    {
        var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 1 }, new Logger(), new Items());
        FieldInfo held = typeof(Player).GetField("_perkActions", BindingFlags.Instance | BindingFlags.NonPublic)!;
        held.SetValue(player, new[] { new Player.PerkAction(1, 1, Hash) });
        var template = new ItemTemplate { Id = 1, Quality = 1 };
        template.Actions.Add(new ItemAction
        {
            ActionType = (int)ActionType.ToUse,
            Requirements = [new ItemRequirement { StatNumber = (int)CharacterStat.TargetFacing, Operator = (int)Operator.EqualTo, Value = required }]
        });
        return (player, template);
    }

    sealed class Session : IZoneSession
    {
        internal readonly List<MessageBody> Sent = [];
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) => Sent.Add(body);
        public void Send(MessageBody body, int sender, int receiver) => Send(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    sealed class Logger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) => throw new AssertFailedException("ERROR " + message);
        public void Error(Exception exception, string message) => throw new AssertFailedException("ERROR " + message + " " + exception);
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Items : IItemBuilder
    {
        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => throw new NotSupportedException();
        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
            => throw new NotSupportedException();
        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };
        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }
}
