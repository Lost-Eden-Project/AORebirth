namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Movement;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Pets;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using CharacterStat = ZoneEngine_New.Core.Characters.CharacterStat;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Whoever hurts a player can be hurt back: a special attack and a pet sent at a player put the PvP flag on the attacker, as
/// an ordinary attack does, and an area nano or an item's area hit reaches only players who could attack its user. None did,
/// so a player could kill a flagged one without ever being attackable. And a player hidden from a client (sneaking out of its perception, or a hidden GM) is
/// nobody there: a request naming their identity attacks, casts on and sends a pet at no one.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class PvpAttackerFlagTests
{
    const int FlagNano = 33001;
    const int AreaNano = 33002;

    static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public void ASpecialAttackFlagsTheAttacker()
    {
        using var world = new World();
        Player attacker = world.Player(1, CanFlags.Brawl);
        Player victim = world.Victim(2);

        world.Special(attacker, victim);

        Assert.AreEqual(victim.Identity, attacker.FightingTarget, "the special went off at the victim");
        Assert.IsTrue(Flagged(attacker), "the attacker can be attacked back");
    }

    [TestMethod]
    public void APetSentAtAPlayerFlagsItsOwner()
    {
        using var world = new World();
        Player owner = world.Player(1);
        Player victim = world.Victim(2);
        NpcCharacter pet = world.Pet(owner);

        world.SendPet(owner, victim);

        Assert.AreEqual(victim.Identity, ((PetController)pet.Pet!).AttackTarget, "the pet took the order");
        Assert.IsTrue(Flagged(owner), "the owner can be attacked back");
    }

    /// <summary>
    /// Healing a PvP-enabled player flags the healer; a healing pet's owner did it unflagged and could not be attacked.
    /// </summary>
    [TestMethod]
    public void AHealingPetSentAtAPvpEnabledPlayerFlagsItsOwner()
    {
        using var world = new World();
        Player owner = world.Player(1);
        Player bystander = world.Player(3);
        Player victim = world.Victim(2);
        NpcCharacter pet = world.Pet(owner, PetTypes.Heal);

        world.OrderHeal(owner, owner);
        world.OrderHeal(owner, bystander);
        Assert.AreSame(bystander, world.Charge(pet));
        Assert.IsFalse(Flagged(owner), "healing its owner or a player out of PvP flags nobody");

        world.OrderHeal(owner, victim);
        Assert.AreSame(victim, world.Charge(pet), "the pet heals at once, before the flag's stats are in");
        Assert.IsTrue(Flagged(owner), "the owner helped a player who is in PvP");
        Assert.AreSame(victim, world.Charge(pet), "and goes on healing");
    }

    /// <summary>
    /// A heal order stands until changed: its charge entering PvP later is neither healed by an owner nobody can attack, nor
    /// a trick to get the owner flagged.
    /// </summary>
    [TestMethod]
    public void AChargeWhoEntersPvpLaterIsGivenUpAndDoesNotFlagTheOwner()
    {
        using var world = new World();
        Player owner = world.Player(1);
        Player friend = world.Player(3);
        NpcCharacter pet = world.Pet(owner, PetTypes.Heal);
        world.OrderHeal(owner, friend);
        Assert.AreSame(friend, world.Charge(pet));

        PvpAttackerFlag.OnHostileAction(friend, world.Victim(2));
        Assert.IsTrue(Flagged(friend));

        Assert.AreSame(owner, world.Charge(pet), "the pet goes back to its owner");
        Assert.IsFalse(Flagged(owner), "who did nothing");
        world.OrderHeal(owner, friend);
        Assert.AreSame(friend, world.Charge(pet));
        Assert.IsTrue(Flagged(owner), "a new order is the owner's choice");
    }

    /// <summary>
    /// Neither a free hit on a flagged player, nor a way for a flagged one to step into an area meant for monsters and get
    /// its caster flagged.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AnAreaNanoReachesOnlyPlayersWhoCouldAttackItsCaster(bool byPet)
    {
        using var world = new World();
        Player caster = world.Player(1);
        Player victim = world.Victim(2);
        Character source = byPet ? world.Pet(caster) : caster;
        int health = victim.Stats.GetOrZero(CharacterStat.Health);

        Assert.IsFalse(NanoRuntime.TryApplyImmediate(source, victim, AreaNano, world.Items, world.Inventory, Now, areaSpread: true));
        Assert.AreEqual(health, victim.Stats.GetOrZero(CharacterStat.Health), "nobody is hurt by someone they may not attack");
        Assert.IsFalse(Flagged(caster), "and stepping into an area flags nobody");

        PvpAttackerFlag.OnHostileAction(caster, victim);
        Assert.IsTrue(NanoRuntime.TryApplyImmediate(source, victim, AreaNano, world.Items, world.Inventory, Now, areaSpread: true),
            "aimed at the victim first, it counts at once");
        Assert.IsTrue(victim.Stats.GetOrZero(CharacterStat.Health) < health);
        Assert.IsTrue(Flagged(caster));
    }

    [TestMethod]
    public void AnAreaNeverReachesAPlayerHiddenFromItsUser()
    {
        using var world = new World();
        Player caster = world.Player(1);
        Player victim = world.Victim(2);
        PvpAttackerFlag.OnHostileAction(caster, victim);
        victim.HiddenFromPlayers = true;
        try
        {
            Assert.IsFalse(NanoRuntime.TryApplyImmediate(caster, victim, AreaNano, world.Items, world.Inventory, Now, areaSpread: true));
        }
        finally
        {
            victim.HiddenFromPlayers = false;
        }
    }

    [TestMethod]
    public void ASneakingOwnersPetCanBeFoughtThoughTheOwnerCannotBeSeen()
    {
        using var world = new World();
        Player caster = world.Player(1);
        Player victim = world.Victim(2);
        NpcCharacter pet = world.Pet(victim);
        PvpAttackerFlag.OnHostileAction(caster, victim);
        victim.HiddenFromPlayers = true;
        try
        {
            Assert.IsFalse(CombatRules.IsAreaFairGame(caster, victim));
            Assert.IsTrue(CombatRules.IsAreaFairGame(caster, pet), "the pet is in plain sight");
        }
        finally
        {
            victim.HiddenFromPlayers = false;
        }
    }

    [TestMethod]
    public void AnAreaHitReachesOnlyPlayersWhoCouldAttackItsUser()
    {
        using var world = new World();
        Player user = world.Player(1);
        Player victim = world.Victim(2);
        var blast = new ItemSpell
        {
            FunctionType = (int)FunctionType.AreaHit, Target = (int)ItemTarget.User,
            Arguments = [(int)CharacterStat.Health, -40, -40, 0, 10], Requirements = []
        };

        NpcCharacter mob = world.Npc(5);
        int health = victim.Stats.GetOrZero(CharacterStat.Health);
        Assert.IsTrue(ItemUseFunctions.TryExecute(1, user, user, blast, world.Inventory, world.Items));
        Assert.IsTrue(mob.Stats.GetOrZero(CharacterStat.Health) < 1000, "the blast hurts monsters");
        Assert.AreEqual(health, victim.Stats.GetOrZero(CharacterStat.Health), "but not a player who may not hit back");
        Assert.IsFalse(Flagged(user));

        PvpAttackerFlag.OnHostileAction(user, victim);
        Assert.IsTrue(ItemUseFunctions.TryExecute(1, user, user, blast, world.Inventory, world.Items));
        Assert.IsTrue(victim.Stats.GetOrZero(CharacterStat.Health) < health);
    }

    [TestMethod]
    public void NothingFlagsAPlayerWhoHurtsOnlyMonsters()
    {
        using var world = new World();
        Player player = world.Player(1, CanFlags.Brawl);
        NpcCharacter mob = world.Npc(5);
        world.Pet(player);

        world.Special(player, mob);
        world.SendPet(player, mob);
        Assert.IsTrue(NanoRuntime.TryApplyImmediate(player, mob, AreaNano, world.Items, world.Inventory, Now, areaSpread: true));

        Assert.IsFalse(Flagged(player));
    }

    /// <summary>The same requests against a player in plain sight, so the hidden case below refuses for being hidden.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AHiddenPlayerIsNobodyToAttackAimAtOrSendAPetAt(bool hidden)
    {
        using var world = new World();
        Player attacker = world.Player(1, CanFlags.Brawl);
        Player victim = world.Victim(2);
        NpcCharacter pet = world.Pet(attacker);
        Assert.IsTrue(attacker.TryAddUploadedNano(AreaNano));
        victim.HiddenFromPlayers = hidden;
        try
        {
            Assert.AreEqual(hidden, NanoRuntime.TryStartCast(attacker, AreaNano, victim.Identity, Now) != NanoCastRefusal.None, "a nano");
            NanoRuntime.InterruptCast(attacker);

            world.SendPet(attacker, victim);
            Assert.AreEqual(hidden, ((PetController)pet.Pet!).AttackTarget != victim.Identity, "a pet order");

            new AttackMessageHandler().Handle(new AttackMessage { Identity = attacker.Identity, Target = victim.Identity }, attacker.Session!);
            Assert.AreEqual(hidden, attacker.FightingTarget.Instance == 0, "an attack");
            attacker.SetFightingTarget(Identity.None);

            world.Special(attacker, victim);
            Assert.AreEqual(hidden, attacker.FightingTarget.Instance == 0, "a special");
            Assert.AreEqual(!hidden, Flagged(attacker), "and a refused request costs the attacker nothing");
        }
        finally
        {
            victim.HiddenFromPlayers = false;
        }
    }

    static bool Flagged(Player player)
    {
        // The engine rebases a buffed player at the end of the tick.
        player.Rebase();
        return player.TryGetBuff(FlagNano, out _) && CombatRules.IsPvpEnabled(player);
    }

    static ItemSpell PvpEnabled() => new()
    {
        FunctionType = (int)FunctionType.ChangeActionRestriction, Arguments = [(int)ActionRestrictionFlags.PvPEnabled, 0], Requirements = []
    };

    static NanoSpell Nuke(int id) => TestNanos.Create(id, durationCentiseconds: 0, can: CanFlags.ApplyOnHostile | CanFlags.ApplyOnFriendly,
        flags: NanoFlags.IsHostile,
        modifiers:
        [
            new ItemSpell
            {
                FunctionType = (int)FunctionType.Hit, Target = (int)ItemTarget.Target,
                Arguments = [(int)CharacterStat.Health, -10, -10, 0], Requirements = []
            }
        ]);

    sealed class World : IDisposable
    {
        readonly DynelRegistry _registry = new();
        readonly ServiceProvider _services;
        readonly Playfield _playfield;
        readonly PetService _pets;
        readonly string _root = Path.Combine(Path.GetTempPath(), "PvpAttackerFlagTests-" + Guid.NewGuid().ToString("N"));

        internal readonly StubItemBuilder Items = new StubItemBuilder()
            .Add(TestNanos.Create(FlagNano, modifiers: [PvpEnabled()])).Add(Nuke(AreaNano));
        internal readonly StubInventoryRepository Inventory = new();

        internal World()
        {
            Directory.CreateDirectory(_root);
            _services = new ServiceCollection()
                .AddSingleton(_registry)
                .AddSingleton(new PlayfieldLocality(4582, null))
                .AddSingleton(new WorldSimulationAccess())
                .AddSingleton(new GameplaySettings { Pvp = new GameplayPvp { AttackerFlagNano = FlagNano } })
                .AddSingleton(RootOnly.For(_root))
                .AddSingleton<IItemTemplateCatalog>(new NoTemplates())
                .AddSingleton<IItemBuilder>(Items)
                .AddSingleton<IInventoryRepository>(Inventory)
                .BuildServiceProvider();
            _playfield = BarePlayfield.Create(4582, _services);
            _pets = new PetService(_playfield, RootOnly.For(_root), new StubLogger());
        }

        internal Player Player(int id, CanFlags weaponCan = 0)
        {
            Player player = TestWorld.CreatePlayer(id);
            player.Playfield = _playfield;
            player.Position = new Vector3(id, 0, 0);
            player.Stats.Set(CharacterStat.Level, 60);
            player.Stats.Set(CharacterStat.Profession, 3);
            player.Stats.Set(CharacterStat.MaxHealth, 1000);
            player.Stats.Set(CharacterStat.Health, 1000);
            player.Stats.Set(CharacterStat.MaxNCU, 60);
            player.Stats.Set(CharacterStat.MaxNanoEnergy, 500);
            player.Stats.Set(CharacterStat.CurrentNano, 500);
            var session = new RecordingZoneSession { State = SessionState.InPlay };
            session.BindPlayer(player);
            player.Session = session;
            if (weaponCan != 0)
                player.SetWeapon(WeaponSlot.MainHand, new CharacterWeapon
                {
                    Item = TestWorld.CreateItem(lowId: 2001, highId: 2001, name: "Starter Sword", can: weaponCan)
                });
            // This playfield has no floor to land on: stand the body where it is, or it falls and may not cast.
            object body = typeof(CharacterMotor).GetField("_sim", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player.Motor)!;
            body.GetType().GetMethod("LandNow")!.Invoke(body, [0f]);
            Assert.IsFalse(player.Motor.IsFalling, "fixture: standing");
            _registry.Register(player);
            return player;
        }

        /// <summary>A player others may attack (a tower fight's PvP buff), one metre away.</summary>
        internal Player Victim(int id)
        {
            Player victim = Player(id);
            Assert.AreEqual(BuffApplyDecision.Apply, victim.TryApplyBuff(TestNanos.Create(33900, modifiers: [PvpEnabled()]), victim.Identity, Now, out _, out _));
            victim.Rebase();
            Assert.IsTrue(CombatRules.IsPvpEnabled(victim), "fixture: the victim is attackable");
            return victim;
        }

        internal NpcCharacter Npc(int id)
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = id }, Items)
            {
                Playfield = _playfield, Attackable = true, Position = new Vector3(2, 0, 0)
            };
            npc.Stats.Set(CharacterStat.Level, 60);
            npc.Stats.Set(CharacterStat.MaxHealth, 1000);
            npc.Stats.Set(CharacterStat.Health, 1000);
            npc.Stats.Set(CharacterStat.MaxNCU, 60);
            _registry.Register(npc);
            return npc;
        }

        internal NpcCharacter Pet(Player owner, int type = PetTypes.Attack)
        {
            NpcCharacter pet = Npc(900 + owner.Identity.Instance);
            pet.BindPet(new PetController(owner, type, "TEST", 60, expiresUtc: null));
            owner.OwnedPets.Add(pet);
            return pet;
        }

        internal void Special(Player attacker, Character target)
            => new CharSecSpecAttackMessageHandler().Handle(
                new CharSecSpecAttackMessage { Identity = attacker.Identity, Target = target.Identity, Stat = (Stat)(int)CharacterStat.Brawl }, attacker.Session!);

        internal void OrderHeal(Player owner, Character target)
        {
            owner.SetTarget(target.Identity);
            _pets.Command(owner, PetCommandCode.Heal, []);
        }

        /// <summary>Who the pet's behaviour looks after now.</summary>
        internal Character? Charge(NpcCharacter pet)
            => ZoneEngine_New.Core.Ai.PetAi.Charge(ZoneEngine_New.Core.Ai.NpcBrain.CreatePet(pet, pet.Pet!));

        internal void SendPet(Player owner, Character target)
        {
            owner.SetTarget(target.Identity);
            _pets.Command(owner, PetCommandCode.Attack, []);
        }

        public void Dispose()
        {
            _services.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }

    sealed class NoTemplates : IItemTemplateCatalog
    {
        public bool TryGet(int aoid, out ItemTemplate template) { template = null!; return false; }
        public ItemTemplate Require(int aoid) => throw new NotSupportedException();
    }

    /// <summary>Game data that knows only its (empty) root: the pet service reads its catalogs from there.</summary>
    public class RootOnly : DispatchProxy
    {
        string _root = string.Empty;

        internal static IGameData For(string root)
        {
            IGameData data = Create<IGameData, RootOnly>();
            ((RootOnly)(object)data)._root = root;
            return data;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_RootPath" => _root,
            nameof(IGameData.TryGetXpLevel) => false,
            _ => throw new NotSupportedException(targetMethod?.Name)
        };
    }
}
