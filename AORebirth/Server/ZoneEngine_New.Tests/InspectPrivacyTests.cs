namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Teams;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Character Info → Inspect (CharacterAction 0x105, retail capture 2026-12-09) answers with the target's worn Weapons,
/// Armor, Implants and Social slots, never its bags. A player whose client set PrivacyFlags bit 0x1 (SetStat) refuses
/// other players' Inspect: the inspector gets a line and no gear. A GM inspects anyway. The setting is server-only,
/// so no other client ever hears it.
/// </summary>
[TestClass]
public sealed class InspectPrivacyTests
{
    [TestMethod]
    public void InspectSendsTheTargetsWornSlotsAndNotItsBags()
    {
        using var rig = new Rig();
        (Player viewer, Session viewerSession) = rig.Online(61, new Vector3(10, 0, 10));
        (Player target, Session targetSession) = rig.Online(62, new Vector3(14, 0, 10));
        rig.Wear(target);
        Assert.IsTrue(rig.Locality.IsVisibleTo(target, viewer), "fixture: the viewer sees the target");

        rig.Inspect(viewerSession, viewer, target.Identity);

        InspectMessage reply = viewerSession.Sent.OfType<InspectMessage>().Single();
        Assert.AreEqual(viewer.Identity, reply.Identity, "the reply is the inspector's");
        Assert.AreEqual(0, reply.Unknown, "retail sends Unknown 0");
        Assert.AreEqual(target.Identity, reply.Target);
        CollectionAssert.AreEqual(new[] { 6, 0x11 + 4, 0x21 + 1, 0x31 + 4 },
            reply.Slot.Select(s => (int)s.EquipSlot).ToArray(), "worn pages in placement order, no inventory slot");
        InspectSlotInfo armor = reply.Slot[1];
        Assert.AreEqual(Rig.ArmorLowId, armor.LowId);
        Assert.AreEqual(Rig.ArmorLowId + 1, armor.HighId);
        Assert.AreEqual(150, armor.Ql);
        Assert.AreEqual(1, armor.Unknown2, "slot count");
        Assert.AreEqual(Identity.None, armor.UniqueIdentity, "retail sends no identity for a template item");
        Assert.IsFalse(targetSession.Sent.OfType<InspectMessage>().Any(), "the target is sent nothing");
        Assert.AreEqual(4, target.Inventory.Equipment.Content.Count + target.Inventory.Armor.Content.Count
            + target.Inventory.Implant.Content.Count + target.Inventory.Social.Content.Count, "inspect changes no gear");
        Assert.AreEqual(1, target.Inventory.Inventory.Content.Count, "inspect changes no bag");
    }

    [TestMethod]
    public void InspectReplyMatchesTheRetailWireLayout()
    {
        using var rig = new Rig();
        (Player viewer, _) = rig.Online(0x71A9545B, new Vector3(10, 0, 10));
        (Player target, _) = rig.Online(0x0001331A, new Vector3(14, 0, 10));
        // Retail slot 1 (capture 2026-12-09): HUD1 268468/268468 QL 150, count 1.
        target.Inventory.Equipment.Add(1, rig.Item(268468, 268468, 150));

        byte[] packet = new ZoneMessageCodec().Serialize(Inspection.BuildMessage(viewer.Identity, target), 3507, 0x71A9545B);

        string body = Convert.ToHexString(packet.AsSpan(16));
        Assert.AreEqual(
            "5A585F65" + "0000C35071A9545B" + "00" + "0000C3500001331A" + "000007E2"
            + "00000001" + "00A1" + "0001" + "0000000000000000" + "000418B4" + "000418B4" + "00000096" + "00000000",
            body);
    }

    [TestMethod]
    public void APlayerWhoRefusesInspectIsNotInspected()
    {
        using var rig = new Rig();
        (Player viewer, Session viewerSession) = rig.Online(63, new Vector3(10, 0, 10));
        (Player target, Session targetSession) = rig.Online(64, new Vector3(14, 0, 10));
        rig.Wear(target);

        rig.SetPrivacy(targetSession, target, Player.RefuseInspectPrivacyFlag);
        rig.Inspect(viewerSession, viewer, target.Identity);

        Assert.IsFalse(viewerSession.Sent.OfType<InspectMessage>().Any(), "no gear goes to the inspector");
        FormatFeedbackMessage line = viewerSession.Sent.OfType<FormatFeedbackMessage>().Single();
        StringAssert.Contains(line.Message, "Player64 does not allow inspection.");
        Assert.IsTrue(target.RefusesInspect);
    }

    [TestMethod]
    public void AGmInspectsAPlayerWhoRefusesInspect()
    {
        using var rig = new Rig();
        (Player gm, Session gmSession) = rig.Online(65, new Vector3(10, 0, 10));
        gm.Stats.Set(CharacterStat.GmLevel, 1);
        (Player target, Session targetSession) = rig.Online(66, new Vector3(14, 0, 10));
        rig.Wear(target);
        rig.SetPrivacy(targetSession, target, Player.RefuseInspectPrivacyFlag);

        rig.Inspect(gmSession, gm, target.Identity);

        Assert.AreEqual(4, gmSession.Sent.OfType<InspectMessage>().Single().Slot.Length, "the GM sees the gear");
        Assert.IsFalse(gmSession.Sent.OfType<FormatFeedbackMessage>().Any(), "no refusal line for a GM");
    }

    [TestMethod]
    public void APlayerWhoRefusesInspectStillInspectsThemselvesAndCanTurnItOff()
    {
        using var rig = new Rig();
        (Player viewer, Session viewerSession) = rig.Online(67, new Vector3(10, 0, 10));
        (Player target, Session targetSession) = rig.Online(68, new Vector3(14, 0, 10));
        rig.Wear(target);
        rig.SetPrivacy(targetSession, target, Player.RefuseInspectPrivacyFlag);

        rig.Inspect(targetSession, target, target.Identity);
        Assert.AreEqual(1, targetSession.Sent.OfType<InspectMessage>().Count(), "a player inspects themselves");

        rig.SetPrivacy(targetSession, target, 0);
        rig.Inspect(viewerSession, viewer, target.Identity);
        Assert.AreEqual(1, viewerSession.Sent.OfType<InspectMessage>().Count(), "turned off, others inspect again");
    }

    [TestMethod]
    public void PrivacySettingGoesOnlyToItsOwnerAndDropsUnknownBits()
    {
        using var rig = new Rig();
        (Player viewer, Session viewerSession) = rig.Online(69, new Vector3(10, 0, 10));
        (Player target, Session targetSession) = rig.Online(70, new Vector3(14, 0, 10));

        rig.SetPrivacy(targetSession, target, 0x7F);
        target.FlushDirtyStats();

        Assert.AreEqual(Player.RefuseInspectPrivacyFlag, target.Stats.GetOrZero(CharacterStat.PrivacyFlags, StatDetail.Base),
            "only known bits are stored");
        StatMessage echo = targetSession.Sent.OfType<StatMessage>()
            .Single(m => m.Stats.Any(s => (int)s.Value1 == (int)CharacterStat.PrivacyFlags));
        Assert.AreEqual(target.Identity, echo.Identity);
        Assert.AreEqual(((int)CharacterStat.PrivacyFlags, Player.RefuseInspectPrivacyFlag),
            ((int)echo.Stats[0].Value1, (int)echo.Stats[0].Value2), "the owner hears the stored word back");
        Assert.IsFalse(viewerSession.Sent.OfType<StatMessage>()
            .Any(m => m.Stats.Any(s => (int)s.Value1 == (int)CharacterStat.PrivacyFlags)), "no other client hears it");
        Assert.IsTrue(StatCollection.IsServerOnly(CharacterStat.PrivacyFlags), "never broadcast with dirty stats");
    }

    [TestMethod]
    public void ASetStatForAnotherCharacterChangesNothing()
    {
        using var rig = new Rig();
        (Player viewer, Session viewerSession) = rig.Online(71, new Vector3(10, 0, 10));
        (Player target, _) = rig.Online(72, new Vector3(14, 0, 10));

        new SetStatMessageHandler().Handle(
            new SetStatMessage((Stat)(int)CharacterStat.PrivacyFlags, 1) { Identity = target.Identity }, viewerSession);

        Assert.IsFalse(target.RefusesInspect, "a client sets only its own privacy");
        Assert.IsFalse(viewer.RefusesInspect);
    }

    [TestMethod]
    public void APlayerTheClientCannotSeeIsNotInspected()
    {
        using var rig = new Rig();
        (Player viewer, Session viewerSession) = rig.Online(73, new Vector3(10, 0, 10));
        // On the playfield, but never announced to the viewer's client (as for a player it has not been sent).
        (Player far, _) = rig.Online(74, new Vector3(14, 0, 10), announce: false);
        rig.Wear(far);
        Assert.IsFalse(rig.Locality.IsVisibleTo(far, viewer), "fixture: the other player was never sent to the viewer");

        rig.Inspect(viewerSession, viewer, far.Identity);
        rig.Inspect(viewerSession, viewer, new Identity { Type = IdentityType.SimpleChar, Instance = 999 });

        Assert.IsFalse(viewerSession.Sent.OfType<InspectMessage>().Any(), "no gear for a guessed identity");
    }

    /// <summary>
    /// EXPLOIT: naming a hidden player's identity in a look or an info request told its health, level and organization, and
    /// that it was there at all.
    /// </summary>
    [TestMethod]
    public void AHiddenPlayerIsNotDescribedToSomeoneWhoGuessesTheirIdentity()
    {
        using var rig = new Rig();
        (Player viewer, Session session) = rig.Online(71, new Vector3(10, 0, 10));
        (Player target, _) = rig.Online(72, new Vector3(14, 0, 10));
        rig.Look(session, viewer, target.Identity);
        rig.RequestInfo(session, viewer, target.Identity);
        Assert.AreEqual(2, session.Sent.OfType<InfoPacketMessage>().Count(), "a player in sight is described");

        target.HiddenFromPlayers = true;
        try
        {
            rig.Locality.ReconcileVisibility(target);
            session.Sent.Clear();
            rig.Look(session, viewer, target.Identity);
            rig.RequestInfo(session, viewer, target.Identity);
            Assert.AreEqual(0, session.Sent.Count, "nothing answers for a hidden player");

            rig.RequestInfo(session, viewer, viewer.Identity);
            Assert.AreEqual(1, session.Sent.OfType<InfoPacketMessage>().Count(), "one's own info is always there");
        }
        finally
        {
            target.HiddenFromPlayers = false;
        }
    }

    /// <summary>EXPLOIT: every repeat of the client's "in play" went to everyone near, however many it sent.</summary>
    [TestMethod]
    public void RepeatedInPlayMessagesAreNotPassedOn()
    {
        using var rig = new Rig();
        (Player sender, Session session) = rig.Online(73, new Vector3(10, 0, 10));
        (_, Session observer) = rig.Online(74, new Vector3(14, 0, 10));
        observer.Sent.Clear();

        var handler = new CharInPlayMessageHandler();
        for (int i = 0; i < 500; i++)
            handler.Handle(new CharInPlayMessage { Identity = sender.Identity }, session);

        int heard = observer.Sent.OfType<CharInPlayMessage>().Count();
        Assert.IsTrue(heard is >= 1 and <= 5, "an arrival is announced, a flood is not: " + heard);

        for (int zoning = 0; zoning < 5; zoning++)
        {
            observer.Sent.Clear();
            sender.MarkServerInPlay(DateTime.UtcNow);
            handler.Handle(new CharInPlayMessage { Identity = sender.Identity }, session);
            Assert.AreEqual(1, observer.Sent.OfType<CharInPlayMessage>().Count(), "every arrival is announced, however quick");
        }
    }

    sealed class Rig : IDisposable
    {
        internal const int ArmorLowId = 246697;

        readonly ServiceProvider _services;
        readonly Playfield _playfield;
        readonly Items _items = new();
        readonly CharacterActionMessageHandler _actions = new(
            (InventoryActionService)RuntimeHelpers.GetUninitializedObject(typeof(InventoryActionService)),
            new TeamService(null, () => DateTime.UtcNow, (_, action) => action()));

        internal PlayfieldLocality Locality { get; }

        internal Rig()
        {
            Locality = new PlayfieldLocality(1, null);
            _services = new ServiceCollection()
                .AddSingleton(new DynelRegistry())
                .AddSingleton(Locality)
                .BuildServiceProvider();
            _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            typeof(Playfield).GetField("<Identity>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(_playfield, new Identity { Type = IdentityType.Playfield2, Instance = 800 });
            typeof(Playfield).GetField("_serviceProvider", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(_playfield, _services);
        }

        internal (Player Player, Session Session) Online(int id, Vector3 at, bool announce = true)
        {
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Logger(), _items)
            {
                FirstName = "Player" + id,
                Name = "Player" + id
            };
            player.Inventory.Apply(new CharacterHydrationResult(), id, _items);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Position = at;
            var session = new Session();
            player.EnterOnline(session);
            player.Playfield = _playfield;
            _services.GetRequiredService<DynelRegistry>().Register(player);
            if (!announce)
                return (player, session);
            Locality.RegisterDynel(player);
            Locality.ActivatePlayerVisibility(player);
            Locality.ReconcileVisibility(player);
            return (player, session);
        }

        internal Item Item(int lowId, int highId, int quality) => _items.Create(lowId, highId, quality, ItemSource.Command);

        /// <summary>One item on each worn page and one in the bag.</summary>
        internal void Wear(Player player)
        {
            player.Inventory.Equipment.Add(6, Item(208089, 208089, 150));
            player.Inventory.Armor.Add(0x11 + 4, Item(ArmorLowId, ArmorLowId + 1, 150));
            player.Inventory.Implant.Add(0x21 + 1, Item(278780, 278781, 200));
            player.Inventory.Social.Add(0x31 + 4, Item(304450, 304451, 1));
            player.Inventory.Inventory.Add(0x40, Item(95513, 95513, 200));
        }

        /// <summary>The inspector's client: Character Info → Inspect, as it arrives from the wire.</summary>
        internal void Inspect(Session session, Player viewer, Identity target)
            => _actions.Handle(
                new CharacterActionMessage { Identity = viewer.Identity, Action = CharacterActionType.Inspect, Target = target },
                session);

        internal void Look(Session session, Player viewer, Identity target)
            => new LookAtMessageHandler().Handle(new LookAtMessage { Identity = viewer.Identity, Target = target }, session);

        internal void RequestInfo(Session session, Player viewer, Identity target)
            => _actions.Handle(
                new CharacterActionMessage { Identity = viewer.Identity, Action = CharacterActionType.InfoRequest, Target = target }, session);

        /// <summary>The Lost Eden client's privacy setting: SetStat PrivacyFlags with the whole word.</summary>
        internal void SetPrivacy(Session session, Player player, int flags)
            => new SetStatMessageHandler().Handle(
                new SetStatMessage((Stat)(int)CharacterStat.PrivacyFlags, flags) { Identity = player.Identity }, session);

        public void Dispose() => _services.Dispose();
    }

    internal sealed class Session : IZoneSession
    {
        internal readonly List<MessageBody> Sent = [];
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => throw new NotSupportedException();
        public void Send(byte[] packet) => throw new NotSupportedException();
        public void Send(MessageBody body) => Sent.Add(body);
        public void Send(MessageBody body, int sender, int receiver) => Send(body);
        public void SendInitiateCompression() => throw new NotSupportedException();
        public void Close() => State = SessionState.Closed;
    }

    sealed class Items : IItemBuilder
    {
        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null)
            => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount, InstanceId = instanceId,
                Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
            => Create(lowId, highId, quality, source, stackCount);

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    sealed class Logger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
        public void Error(Exception exception, string message) { }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }
}
