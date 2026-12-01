namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using AORebirth.Enums;
using AORebirth.World.Contracts.V1;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Pets;
using ZoneEngine_New.Core.World;

using Quaternion = AORebirth.Core.Vector.Quaternion;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Lost Eden v0.15.9 -> v0.15.10 zone swap (2026-11-30): Tidusmp (character 1043) zoned 600 -> 605 half a second before
/// the hand-over began. The hand-over met him link-dead between the two playfields and logged him out, which left his
/// two pets waiting for him on the old instance; his client reconnected 0.2 s later, was sent on to the new instance,
/// and arrived without them. A player the hand-over meets between playfields is now waited for and moved once back in
/// play, so the pets ride the move.
/// </summary>
[TestClass]
public sealed class ZoneHandOverPetTests
{
    static readonly Identity Owner = new() { Type = IdentityType.SimpleChar, Instance = 1043 };

    [TestMethod]
    public void AnOwnerBetweenPlayfieldsIsWaitedForAndMovedWithItsPetsOnceBackInPlay()
    {
        var items = new Items();
        Player owner = NewOwner(items);
        owner.OwnedPets.Add(NewPet(owner, items, 9517220, "PT55"));
        owner.OwnedPets.Add(NewPet(owner, items, 9517223, "FPJG"));

        // The zone change dropped the client's connection; it reconnects once the next playfield has loaded.
        owner.EnterLinkDead(TimeSpan.FromSeconds(30));
        Assert.AreEqual(ZoneHandOver.Step.Wait, ZoneHandOver.StepFor(owner, logout: false),
            "A logout here leaves the pets behind on the old instance.");
        Assert.AreEqual(2, owner.OwnedPets.All.Count(), "Waiting keeps the pets with their owner.");

        var session = new Session { State = SessionState.Loading };
        owner.EnterOnline(session);
        Assert.AreEqual(ZoneHandOver.Step.Wait, ZoneHandOver.StepFor(owner, logout: false), "Still loading: not moved yet.");

        session.State = SessionState.InPlay;
        Assert.AreEqual(ZoneHandOver.Step.Move, ZoneHandOver.StepFor(owner, logout: false));
        TransferEnvelope envelope = CrossInstanceTransfer.BuildEnvelope(owner, 605, new Vector3(2138.6f, 30.4f, 2318.8f),
            new Quaternion(0, 0, 0, 1), ArrivalKind.ArrivalZone, 0);
        CollectionAssert.AreEquivalent(new[] { "PT55", "FPJG" }, envelope.Pets.Select(p => p.Hash).ToArray(),
            "Both pets go with the move to the new instance.");
    }

    [TestMethod]
    public void AnOwnerInPlayMovesAtOnce()
    {
        var items = new Items();
        Player owner = NewOwner(items);
        owner.EnterOnline(new Session { State = SessionState.InPlay });

        Assert.AreEqual(ZoneHandOver.Step.Move, ZoneHandOver.StepFor(owner, logout: false));
    }

    [TestMethod]
    public void AMoveAlreadyUnderWayIsLeftAlone()
    {
        var items = new Items();
        Player owner = NewOwner(items);
        owner.EnterOnline(new Session { State = SessionState.InPlay, Transferring = true });

        Assert.AreEqual(ZoneHandOver.Step.Wait, ZoneHandOver.StepFor(owner, logout: false));
        Assert.AreEqual(ZoneHandOver.Step.Wait, ZoneHandOver.StepFor(owner, logout: true),
            "A move on its way is never logged out from under it.");
    }

    [TestMethod]
    public void TheDungeonLogoutPolicyStillLogsOutAnOwnerBetweenPlayfields()
    {
        var items = new Items();
        Player inDungeon = NewOwner(items);
        inDungeon.EnterLinkDead(TimeSpan.FromSeconds(30));
        Assert.AreEqual(ZoneHandOver.Step.LogOut, ZoneHandOver.StepFor(inDungeon, logout: true));
    }

    static Player NewOwner(Items items)
    {
        var player = new Player(Owner, new Logger(), items) { FirstName = "Tidusmp" };
        player.Inventory.Apply(new CharacterHydrationResult(), Owner.Instance, items);
        player.Stats.Set(CharacterStat.Level, 135);
        return player;
    }

    static NpcCharacter NewPet(Player owner, Items items, int instance, string hash)
    {
        var pet = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, items);
        pet.Stats.Set(CharacterStat.Level, 180, StatDetail.Base);
        pet.Stats.Set(CharacterStat.MaxHealth, 1000, StatDetail.Base);
        pet.Stats.Set(CharacterStat.Health, 1000, StatDetail.Base);
        pet.BindPet(new PetController(owner, PetTypes.Attack, hash, 180, expiresUtc: null));
        return pet;
    }

    sealed class Session : IZoneSession
    {
        public SessionState State { get; set; }

        public bool Transferring { get; set; }

        public Player? Player { get; private set; }

        public bool IsTransferring => Transferring || State != SessionState.InPlay;

        public void BindPlayer(Player player) => Player = player;

        public void UnbindPlayer() => Player = null;

        public bool TransferToPlayfield(ZoneEngine_New.Core.Playfield.Playfield destination, Vector3 landing)
            => throw new NotSupportedException();

        public void Send(byte[] packet) { }

        public void Send(MessageBody body) { }

        public void Send(MessageBody body, int sender, int receiver) { }

        public void SendInitiateCompression() { }

        public void Close() => State = SessionState.Closed;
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

    sealed class Items : IItemBuilder
    {
        int _next = 51600000;

        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
        {
            Item item = Create(lowId, highId, quality, source, stackCount);
            item.AssignInstanceId(Interlocked.Increment(ref _next));
            return item;
        }

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }
}
