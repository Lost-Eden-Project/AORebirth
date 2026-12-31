namespace ZoneEngine_New.Tests;

using System;
using System.Linq;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Pets;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug #1209: a pet rooted by a monster stayed rooted on its owner's screen, the icon at 00:00:00, until it was spawned
/// again. The end of a buff went to the players in the cells around the pet, and an owner who had run on, whose client keeps
/// the pet however far off it is, was not among them.
/// </summary>
[TestClass]
public sealed class PetBuffEndTests
{
    const int Root = 920101;
    const int PlayfieldId = 4582;

    [DataTestMethod]
    [DataRow(4, DisplayName = "owner beside the pet")]
    [DataRow(900, DisplayName = "owner far off")]
    public void TheOwnerLearnsOnceThatThePetsRootLandedAndEnded(int ownerAway)
    {
        using var zone = new Zone();
        Player owner = zone.Player(1, new Vector3(1000, 0, 1000));
        Player bystander = zone.Player(2, new Vector3(1002, 0, 1000));
        NpcCharacter pet = zone.Pet(11, owner, new Vector3(1001, 0, 1000));
        NpcCharacter cat = zone.Npc(21, new Vector3(1003, 0, 1000));
        zone.Show();
        Assert.IsTrue(zone.Locality.IsVisibleTo(pet, owner) && zone.Locality.IsVisibleTo(pet, bystander), "fixture: both see the pet");

        zone.Move(owner, new Vector3(1000 + ownerAway, 0, 1000));
        Assert.IsTrue(zone.Locality.IsVisibleTo(pet, owner), "fixture: the owner's client keeps the pet");
        DateTime start = DateTime.UtcNow;

        Assert.IsTrue(NanoRuntime.TryApplyImmediate(cat, pet, Root, zone.Items, new StubInventoryRepository(), start));
        Assert.AreEqual(1, Landed(owner, pet), "the owner sees the root land once");
        Assert.AreEqual(1, Landed(bystander, pet));

        NanoRuntime.Tick(pet, start.AddSeconds(60));

        Assert.AreEqual(0, pet.Buffs.Count, "fixture: the root ran out");
        Assert.AreEqual(1, Ended(owner, pet), "the owner learns once that it ended");
        Assert.AreEqual(1, Ended(bystander, pet));
    }

    /// <summary>The caster has its own copy: an owner far off who buffs the pet gets the buff once, not twice.</summary>
    [TestMethod]
    public void AnOwnerWhoCastsOnThePetIsToldOnce()
    {
        using var zone = new Zone();
        Player owner = zone.Player(1, new Vector3(1000, 0, 1000));
        NpcCharacter pet = zone.Pet(11, owner, new Vector3(1001, 0, 1000));
        zone.Show();

        Assert.IsTrue(NanoRuntime.TryApplyImmediate(owner, pet, Root, zone.Items, new StubInventoryRepository(), DateTime.UtcNow));

        Assert.AreEqual(1, Landed(owner, pet));
    }

    /// <summary>An ordinary monster's buffs still go to the cells around it only.</summary>
    [TestMethod]
    public void AMonstersBuffIsNotSentAcrossThePlayfield()
    {
        using var zone = new Zone();
        Player far = zone.Player(1, new Vector3(3000, 0, 3000));
        NpcCharacter cat = zone.Npc(21, new Vector3(1003, 0, 1000));
        zone.Show();
        DateTime start = DateTime.UtcNow;

        NanoRuntime.TryApplyImmediate(cat, cat, Root, zone.Items, new StubInventoryRepository(), start);
        NanoRuntime.Tick(cat, start.AddSeconds(60));

        Assert.AreEqual(0, Landed(far, cat) + Ended(far, cat));
    }

    static int Landed(Player player, NpcCharacter on) => ((RecordingZoneSession)player.Session!).Sent.OfType<CharacterActionMessage>()
        .Count(m => m.Action == CharacterActionType.SetNanoDuration && m.Identity == on.Identity && m.Target.Instance == Root);

    static int Ended(Player player, NpcCharacter on) => ((RecordingZoneSession)player.Session!).Sent.OfType<BuffMessage>()
        .Count(m => m.Identity == on.Identity && m.Buff.Instance == Root);

    sealed class Zone : IDisposable
    {
        readonly DynelRegistry _registry = new();
        readonly ServiceProvider _services;
        readonly Playfield _playfield;
        readonly System.Collections.Generic.List<Player> _players = new();

        internal Zone()
        {
            Items = new StubItemBuilder().Add(TestNanos.Create(Root, durationCentiseconds: 3000, ncuCost: 1));
            Locality = new PlayfieldLocality(PlayfieldId, new PlayfieldMetaData
            {
                SchemaVersion = 1, TilemapFormat = PlayfieldMetaData.ChunkedGroundFormat, TilemapResource = 1,
                Width = 4000, Height = 4000, TileSize = 1f
            });
            _services = new ServiceCollection().AddSingleton(_registry).AddSingleton(Locality).AddSingleton(new WorldSimulationAccess())
                .AddSingleton<IItemBuilder>(Items)
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository()).BuildServiceProvider();
            _playfield = BarePlayfield.Create(PlayfieldId, _services);
        }

        internal StubItemBuilder Items { get; }

        internal PlayfieldLocality Locality { get; }

        internal Player Player(int id, Vector3 at)
        {
            Player player = TestWorld.CreatePlayer(id);
            Ready(player, at);
            var session = new RecordingZoneSession { State = SessionState.InPlay };
            session.BindPlayer(player);
            player.Session = session;
            _players.Add(player);
            return player;
        }

        internal NpcCharacter Npc(int id, Vector3 at)
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = id }, Items) { Attackable = true };
            Ready(npc, at);
            return npc;
        }

        internal NpcCharacter Pet(int id, Player owner, Vector3 at)
        {
            NpcCharacter pet = Npc(id, at);
            pet.BindPet(new PetController(owner, PetTypes.Attack, "rooted-pet", 60, expiresUtc: null));
            pet.Stats.Set(CharacterStat.PetMaster, owner.Identity.Instance);
            owner.OwnedPets.Add(pet);
            return pet;
        }

        void Ready(Character character, Vector3 at)
        {
            character.Playfield = _playfield;
            character.Position = at;
            character.Stats.Set(CharacterStat.Level, 60);
            character.Stats.Set(CharacterStat.MaxHealth, 100);
            character.Stats.Set(CharacterStat.Health, 100);
            character.Stats.Set(CharacterStat.MaxNCU, 100);
            _registry.Register(character);
            Locality.RegisterDynel(character);
        }

        internal void Show()
        {
            foreach (Player player in _players)
                Locality.ActivatePlayerVisibility(player);
        }

        internal void Move(Player player, Vector3 to)
        {
            player.Position = to;
            Locality.Tick(0.1);
        }

        public void Dispose() => _services.Dispose();
    }
}
