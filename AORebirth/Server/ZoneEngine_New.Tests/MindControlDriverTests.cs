namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.CompilerServices;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.MessageHandlers;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.Nanos;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Pets;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.Teams;
    using ZoneEngine_New.Core.WorldSimulation;

    using MsgQuaternion = LostEden.Protocol.GameData.Quaternion;
    using MsgVector3 = LostEden.Protocol.GameData.Vector3;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Mind Control on a player as retail plays it (captures 2026-12-05 Control Leech, 2026-12-20 Father Time; team requests
    /// 195 and 108): StopFight, an Attack on a teammate, the chase, the pets, and a StopFight when the nano ends. The player
    /// has no say in any of it, and a teammate it kills is the monster's kill.
    /// </summary>
    [TestClass]
    public sealed class MindControlDriverTests
    {
        const int WarpedMindId = 288050;
        const int DebuffId = 26344;
        const int CompleteHealingId = 28650;
        const int CompleteHealingStrain = 777;

        [TestMethod]
        public void ControlledPlayerStopsItsFightAndAttacksATeammate()
        {
            using var world = new World();
            (Player player, Player mate, NpcCharacter boss) = world.Raid(mateX: 2);
            player.StartFighting(boss.Identity, 0);
            world.Sent(player).Clear();

            world.Control(player, boss);
            player.MindControl.Tick(DateTime.UtcNow);

            Assert.AreEqual(mate.Identity, player.FightingTarget);
            Assert.IsTrue(CombatRules.CanAttack(player, mate));
            Assert.IsTrue(CombatRules.IsAreaFairGame(player, mate), "its area attacks reach that teammate too");
            Assert.IsFalse(CombatRules.CanAttack(player, boss), "it no longer fights the monster");
            Assert.IsFalse(CombatRules.CanAttack(mate, player), "the teammate may still not attack it");
            List<MessageBody> sent = world.Sent(player);
            int stop = sent.FindIndex(body => body is StopFightMessage);
            int attack = sent.FindIndex(body => body is AttackMessage message && message.Target == mate.Identity);
            Assert.IsTrue(stop >= 0 && attack > stop, "StopFight, then the Attack, as retail orders them");
        }

        [TestMethod]
        public void WithNoTeammateItStandsIdleUntilOneIsThere()
        {
            using var world = new World();
            (Player player, Player mate, NpcCharacter boss) = world.Raid(mateX: 2);
            Player stranger = world.Player(13, x: 1);
            mate.Stats.Set(CharacterStat.Health, 0);
            mate.OnDeath(boss);
            DateTime now = DateTime.UtcNow;

            world.Control(player, boss);
            player.MindControl.Tick(now);
            Assert.AreEqual(Identity.None, player.FightingTarget);
            Assert.IsFalse(CombatRules.CanAttack(player, stranger), "only teammates are ever picked");

            Player late = world.Player(14, x: 3);
            world.Join(player, late);
            player.MindControl.Tick(now.AddSeconds(1));
            Assert.AreEqual(late.Identity, player.FightingTarget, "it turns on a teammate as soon as one is there");
        }

        [TestMethod]
        public void ItRunsAfterATeammateOutOfReachAndTheClientCannotSteerIt()
        {
            using var world = new World();
            (Player player, Player mate, NpcCharacter boss) = world.Raid(mateX: 20);
            world.Control(player, boss);
            world.Sent(player).Clear();

            player.MindControl.Tick(DateTime.UtcNow);

            Assert.IsTrue(player.Motor.HasPath, "it runs at the teammate");
            Assert.IsTrue(world.Sent(player).Exists(body => body is FollowTargetMessage { Path: { } path }
                && path.Waypoints.Count >= 2 && Math.Abs(path.Waypoints[^1].X - 20f) < 0.01f), "clients are shown the run");

            new CharDCMoveMessageHandler().Handle(
                new CharDCMoveMessage
                {
                    MoveType = LostEden.Protocol.GameData.MovementAction.BackwardStart,
                    Heading = new MsgQuaternion { W = 1 },
                    Position = new MsgVector3 { X = -3 }
                },
                player.Session!);
            Assert.IsTrue(player.Motor.HasPath, "the client's move does not take the body back");
            Assert.AreEqual(0d, player.Position.x, 0.001);

            player.Position = new Vector3(19, 0, 0);
            player.MindControl.Tick(DateTime.UtcNow);
            Assert.IsFalse(player.Motor.HasPath, "in reach it stops and swings");
        }

        [TestMethod]
        public void TheControlEndsWithTheNanoAndTheFightWithIt()
        {
            using var world = new World();
            (Player player, Player mate, NpcCharacter boss) = world.Raid(mateX: 20);
            DateTime now = DateTime.UtcNow;
            world.Control(player, boss, now);
            player.MindControl.Tick(now);
            world.Sent(player).Clear();

            NanoRuntime.Tick(player, now.AddSeconds(11));
            player.MindControl.Tick(now.AddSeconds(11));

            Assert.AreEqual(Identity.None, player.FightingTarget);
            Assert.AreEqual(Identity.None, player.MindControl.Target);
            Assert.IsFalse(player.Motor.HasPath);
            Assert.IsTrue(world.Sent(player).Exists(body => body is StopFightMessage));
            Assert.IsFalse(CombatRules.CanAttack(player, mate), "teammates are safe again");
            Assert.IsTrue(CombatRules.CanAttack(player, boss));
        }

        /// <summary>EXPLOIT: control must not let the player choose who is hurt, or call the attack off.</summary>
        [TestMethod]
        public void ThePlayersOwnOrdersAreRefusedWhileControlled()
        {
            using var world = new World();
            (Player player, Player mate, NpcCharacter boss) = world.Raid(mateX: 2);
            Player other = world.Player(13, x: 3);
            world.Join(player, other);
            world.Control(player, boss);
            player.MindControl.Tick(DateTime.UtcNow);
            Assert.AreEqual(mate.Identity, player.FightingTarget, "the nearest teammate");

            var attack = new AttackMessageHandler();
            attack.Handle(new AttackMessage { Identity = player.Identity, Target = other.Identity }, player.Session!);
            attack.Handle(new AttackMessage { Identity = player.Identity, Target = boss.Identity }, player.Session!);
            attack.Handle(new AttackMessage { Identity = player.Identity, Target = Identity.None }, player.Session!);
            new StopFightMessageHandler().Handle(new StopFightMessage { Identity = player.Identity }, player.Session!);

            Assert.AreEqual(mate.Identity, player.FightingTarget, "neither moved nor stopped");
            Assert.IsFalse(CombatRules.CanAttack(player, other));
            Assert.IsFalse(SpecialAttacks.Queue(player, mate, CharacterStat.Brawl), "nor may it add its own specials");
            PvpAttackerFlag.OnHostileAction(player, mate);
            Assert.AreEqual(1, player.Buffs.Count, "a forced attack never flags the player for PvP");
        }

        /// <summary>Decided 2026-12-23: a teammate killed under control is the monster's kill, not a PvP kill.</summary>
        [TestMethod]
        public void ATeammateKilledUnderControlIsTheControllersKillAndEarnsNothing()
        {
            using var world = new World();
            (Player player, Player mate, NpcCharacter boss) = world.Raid(mateX: 2);
            world.Control(player, boss);
            player.MindControl.Tick(DateTime.UtcNow);

            Assert.AreSame(player, CombatRules.MindControlledStriker(player, mate));
            Assert.AreSame(boss, player.FindMindController());
            Assert.IsTrue(mate.ApplyDamage(player, 5000, HitType.Normal), "the hit kills");
            Assert.IsTrue(mate.IsDead);
            Assert.IsFalse(mate.TryGetLootWinner(out _), "nobody has kill credit on the teammate");

            player.MindControl.Tick(DateTime.UtcNow);
            Assert.AreEqual(Identity.None, player.FightingTarget, "the dead teammate is let go");
        }

        [TestMethod]
        public void ThePlayersPetsAttackTheSameTeammateAndGoBackAfterwards()
        {
            using var world = new World();
            (Player player, Player mate, NpcCharacter boss) = world.Raid(mateX: 2);
            NpcCharacter pet = world.Pet(2001, player);
            pet.Pet!.Order(PetMode.Guard);
            DateTime now = DateTime.UtcNow;
            world.Control(player, boss, now);

            player.MindControl.Tick(now);
            Assert.AreEqual(mate.Identity, pet.Pet.AttackTarget);
            Assert.IsTrue(CombatRules.CanAttack(pet, mate));
            world.Pets.Command(player, PetCommandCode.Follow, [pet.Identity]);
            Assert.AreEqual(mate.Identity, pet.Pet.AttackTarget, "the owner cannot call it off");

            NanoRuntime.Tick(player, now.AddSeconds(11));
            player.MindControl.Tick(now.AddSeconds(11));
            Assert.AreEqual(PetMode.Guard, pet.Pet.Mode);
            Assert.IsFalse(CombatRules.CanAttack(pet, mate));
        }

        /// <summary>Retail (capture 2026-12-05, 02:26:07): pets the area nano caught kept hitting the Leech.</summary>
        [TestMethod]
        public void AControlledPetOfAFreeOwnerKeepsFightingTheMonster()
        {
            using var world = new World();
            (Player player, _, NpcCharacter boss) = world.Raid(mateX: 2);
            NpcCharacter pet = world.Pet(2001, player);
            world.Control(pet, boss);

            Assert.IsTrue(pet.IsMindControlled);
            Assert.IsTrue(CombatRules.CanAttack(pet, boss));
        }

        [TestMethod]
        public void ItCastsItsOwnHostileNanoOnTheTeammate()
        {
            using var world = new World();
            (Player player, Player mate, NpcCharacter boss) = world.Raid(mateX: 2);
            player.UploadedNanoIds.Add(DebuffId);
            DateTime now = DateTime.UtcNow;
            world.Control(player, boss, now);

            player.MindControl.Tick(now);
            Assert.IsNull(player.PendingCast, "not at once");
            // The world has no floor: a motor tick stands the body on its altitude, as it does in the engine.
            player.Motor.Tick(0.1);
            player.MindControl.Tick(now.AddSeconds(2));

            Assert.IsTrue(player.PendingCast?.Target == mate.Identity || mate.Buffs.Any(buff => buff.Id == DebuffId),
                "the player's own nano goes at the teammate");
        }

        /// <summary>Live (raid report 2026-12-23): controlled healers heal the monster, mostly with Complete Healing.</summary>
        [TestMethod]
        [DataRow(2f)]
        [DataRow(25f)]
        public void AControlledHealerFullyHealsTheHurtMonster(float mateX)
        {
            using var world = new World();
            (Player player, Player mate, NpcCharacter boss) = world.Raid(mateX);
            player.UploadedNanoIds.Add(DebuffId);
            player.UploadedNanoIds.Add(CompleteHealingId);
            boss.Stats.Set(CharacterStat.Health, 300);
            DateTime now = DateTime.UtcNow;
            world.Control(player, boss, now);
            player.MindControl.Tick(now);
            player.Motor.Tick(0.01);

            player.MindControl.Tick(now.AddSeconds(2));
            Assert.AreEqual(boss.Identity, player.PendingCast?.Target, "Complete Healing comes first, even in the middle of a run");
            NanoRuntime.Tick(player, now.AddSeconds(5));

            Assert.AreEqual(1000, boss.Stats.Get(CharacterStat.Health));
            Assert.AreEqual(1000, mate.Stats.Get(CharacterStat.Health));
        }

        [TestMethod]
        public void TheMonsterIsNotHealedWhenUnhurtOrWhenTheHealLineIsLocked()
        {
            using var world = new World();
            (Player player, _, NpcCharacter boss) = world.Raid(mateX: 2);
            player.UploadedNanoIds.Add(CompleteHealingId);
            DateTime now = DateTime.UtcNow;
            world.Control(player, boss, now);
            player.MindControl.Tick(now);
            player.Motor.Tick(0.01);
            player.MindControl.Tick(now.AddSeconds(2));
            Assert.IsNull(player.PendingCast, "nothing to heal");

            boss.Stats.Set(CharacterStat.Health, 300);
            player.LockNanoLine(CompleteHealingStrain, 60, now);
            player.MindControl.Tick(now.AddSeconds(4));
            Assert.IsNull(player.PendingCast, "a healer who locked the line beforehand spares the raid");
        }

        [TestMethod]
        public void AHealStillBeingCastEndsWithTheControl()
        {
            using var world = new World();
            (Player player, _, NpcCharacter boss) = world.Raid(mateX: 2);
            player.UploadedNanoIds.Add(CompleteHealingId);
            boss.Stats.Set(CharacterStat.Health, 300);
            DateTime now = DateTime.UtcNow;
            world.Control(player, boss, now);
            player.MindControl.Tick(now);
            player.Motor.Tick(0.01);
            player.MindControl.Tick(now.AddSeconds(9));
            Assert.IsNotNull(player.PendingCast);

            Assert.IsTrue(NanoRuntime.TryStripNano(player, WarpedMindId));
            player.MindControl.Tick(now.AddSeconds(9.5));
            NanoRuntime.Tick(player, now.AddSeconds(12));
            Assert.AreEqual(300, boss.Stats.Get(CharacterStat.Health));
        }

        /// <summary>The real Complete Healing 28650, its requirements met, does it as well as the synthetic one above.</summary>
        [TestMethod]
        public void TheRealCompleteHealingHealsTheMonster()
        {
            var catalog = new ItemTemplateCatalog(new GameDataStore(new StubLogger()), new StubLogger());
            if (!catalog.TryGet(CompleteHealingId, out ItemTemplate real))
                Assert.Inconclusive("The runtime items.dat lacks " + CompleteHealingId + ".");

            using var world = new World(real);
            (Player player, _, NpcCharacter boss) = world.Raid(mateX: 2);
            foreach (CharacterStat stat in new[] { CharacterStat.MaxNanoEnergy, CharacterStat.CurrentNano,
                CharacterStat.BiologicalMetamorphosis, CharacterStat.MaterialMetamorphosis, CharacterStat.MaterialCreation,
                CharacterStat.PsychologicalModification, CharacterStat.SensoryImprovement, CharacterStat.SpaceTime })
                player.Stats.Set(stat, 9000);
            player.Stats.Set(CharacterStat.Profession, (int)Profession.Doctor);
            player.Stats.Set(CharacterStat.VisualProfession, (int)Profession.Doctor);
            player.UploadedNanoIds.Add(CompleteHealingId);
            boss.Stats.Set(CharacterStat.Health, 300);
            DateTime now = DateTime.UtcNow;
            world.Control(player, boss, now);
            player.MindControl.Tick(now);
            player.Motor.Tick(0.01);
            player.MindControl.Tick(now.AddSeconds(2));
            if (player.PendingCast != null)
                NanoRuntime.Tick(player, now.AddSeconds(9.5));
            Assert.AreEqual(1000, boss.Stats.Get(CharacterStat.Health));
        }

        /// <summary>EXPLOIT: only the forced heal, and only of the controller: a player may never heal a monster by choice.</summary>
        [TestMethod]
        public void NobodyMayChooseToHealAMonster()
        {
            using var world = new World();
            (Player player, Player mate, NpcCharacter boss) = world.Raid(mateX: 2);
            NpcCharacter other = world.Monster(1002, x: 4);
            world.Control(player, boss);
            player.MindControl.Tick(DateTime.UtcNow);

            Assert.AreEqual(NanoCastRefusal.None, NanoRuntime.FriendlyNanoTargetRefusal(player, boss));
            Assert.AreEqual(NanoCastRefusal.FriendlyOnNpc, NanoRuntime.FriendlyNanoTargetRefusal(player, other));
            Assert.AreEqual(NanoCastRefusal.FriendlyOnNpc, NanoRuntime.FriendlyNanoTargetRefusal(mate, boss));
            player.MindControl.RunOwnOrder(() =>
            {
                Assert.AreEqual(NanoCastRefusal.FriendlyOnNpc, NanoRuntime.FriendlyNanoTargetRefusal(player, boss));
                return true;
            });
        }

        /// <summary>EXPLOIT: /follow would let the player run its body away from the teammate it is made to attack.</summary>
        [TestMethod]
        public void AFollowNeitherSteersNorOutlivesTheControl()
        {
            using var world = new World();
            (Player player, Player mate, NpcCharacter boss) = world.Raid(mateX: 20);
            Player friend = world.Player(13, x: -5);
            player.Motor.BeginFollow(friend);
            Assert.IsNotNull(player.Motor.FollowTarget);

            world.Control(player, boss);
            player.MindControl.Tick(DateTime.UtcNow);
            Assert.IsNull(player.Motor.FollowTarget, "the follow it was on ends");
            Assert.IsTrue(player.Motor.HasPath);

            new FollowTargetMessageHandler().Handle(
                new FollowTargetMessage
                {
                    Identity = player.Identity,
                    Info = new FollowTargetMessage.TargetInfo { Target = friend.Identity }
                },
                player.Session!);
            Assert.IsNull(player.Motor.FollowTarget, "a new one is refused");
            Assert.IsTrue(player.Motor.HasPath, "and leaves the forced run alone");
        }

        /// <summary>EXPLOIT: a control nano restored at login names its holder as source; the kill must not become a PvP kill.</summary>
        [TestMethod]
        public void AControlRestoredAtLoginNeverMakesThePlayerTheKiller()
        {
            using var world = new World();
            (Player player, Player mate, _) = world.Raid(mateX: 2);
            world.Control(player, player);
            player.MindControl.Tick(DateTime.UtcNow);

            Assert.AreEqual(mate.Identity, player.FightingTarget);
            Assert.IsNull(player.FindMindController());
            Assert.IsTrue(mate.ApplyDamage(player, 5000, HitType.Normal));
            Assert.IsFalse(mate.TryGetLootWinner(out _));
        }

        /// <summary>EXPLOIT: an item or a perk of the player's own must not add to the forced attack.</summary>
        [TestMethod]
        public void WhatThePlayerUsesItselfDoesNotHurtTheTeammate()
        {
            using var world = new World();
            (Player player, Player mate, NpcCharacter boss) = world.Raid(mateX: 2);
            world.Control(player, boss);
            player.MindControl.Tick(DateTime.UtcNow);

            player.MindControl.RunOwnOrder(() => mate.ApplyDamage(player, 100, HitType.Normal));
            Assert.AreEqual(1000, mate.Stats.Get(CharacterStat.Health));
            Assert.IsFalse(player.MindControl.OwnOrderRunning);
            mate.ApplyDamage(player, 100, HitType.Normal);
            Assert.AreEqual(900, mate.Stats.Get(CharacterStat.Health), "the forced attack does");
        }

        [TestMethod]
        public void ADeadTeammateReflectsNothing()
        {
            using var world = new World();
            (Player player, Player mate, NpcCharacter boss) = world.Raid(mateX: 2);
            world.Control(player, boss);
            player.MindControl.Tick(DateTime.UtcNow);

            player.ApplyDamage(mate, 50, HitType.Normal, returnedHit: true);
            Assert.AreEqual(950, player.Stats.Get(CharacterStat.Health), "a living one does");
            mate.ApplyDamage(player, 5000, HitType.Normal);
            player.ApplyDamage(mate, 50, HitType.Normal, returnedHit: true);
            Assert.AreEqual(950, player.Stats.Get(CharacterStat.Health));
        }

        /// <summary>A damage nano landed under control ticks on after it: it must neither hurt nor eat the teammate's shield.</summary>
        [TestMethod]
        public void ADamageTickAfterTheControlSpendsNoShield()
        {
            using var world = new World();
            (Player player, Player mate, NpcCharacter boss) = world.Raid(mateX: 2);
            DateTime now = DateTime.UtcNow;
            mate.Stats.Set(CharacterStat.AbsorbFireAC, 500);
            world.Control(player, boss, now);
            player.MindControl.Tick(now);

            world.Burn(player, mate);
            int left = mate.Stats.Get(CharacterStat.AbsorbFireAC);
            Assert.IsTrue(left < 500, "under control the hit lands on the shield");

            NanoRuntime.Tick(player, now.AddSeconds(11));
            player.MindControl.Tick(now.AddSeconds(11));
            world.Burn(player, mate);
            Assert.AreEqual(left, mate.Stats.Get(CharacterStat.AbsorbFireAC));
            Assert.AreEqual(1000, mate.Stats.Get(CharacterStat.Health));
        }

        static StubItemBuilder Catalog()
            => new StubItemBuilder()
                .Add(Nano(WarpedMindId, "Warped Mind", FunctionType.MindControl, attackDelay: 0))
                .Add(CompleteHealing())
                .Add(Nano(DebuffId, "Ranged Special Attacks Incompetence", FunctionType.Modify, attackDelay: 200));

        static ItemTemplate CompleteHealing()
            => new()
            {
                Id = CompleteHealingId,
                Name = "Complete Healing",
                Quality = 1,
                Stats = new Dictionary<CharacterStat, int>
                {
                    [CharacterStat.AttackRange] = 30,
                    [CharacterStat.AttackDelay] = 200,
                    [CharacterStat.MetaType] = CompleteHealingStrain,
                },
                SpellList = new Dictionary<EventType, List<ItemSpell>>
                {
                    [EventType.OnUse] =
                    [
                        new ItemSpell
                        {
                            FunctionType = (int)FunctionType.Hit,
                            Target = (int)ItemTarget.Target,
                            TickCount = 1,
                            Arguments = new List<object> { (int)CharacterStat.Health, 100, 0, 0 },
                            Requirements = new List<ItemRequirement>(),
                        },
                    ],
                },
            };

        static ItemTemplate Nano(int id, string name, FunctionType function, int attackDelay)
            => new()
            {
                Id = id,
                Name = name,
                Quality = 1,
                Flags = (int)(NanoFlags.IsHostile | NanoFlags.IsBuff),
                Stats = new Dictionary<CharacterStat, int>
                {
                    [CharacterStat.TimeExist] = 1000,
                    [CharacterStat.Level] = 1,
                    [CharacterStat.MetaType] = id,
                    [CharacterStat.Can] = 0,
                    [CharacterStat.AttackRange] = 30,
                    [CharacterStat.AttackDelay] = attackDelay,
                },
                SpellList = new Dictionary<EventType, List<ItemSpell>>
                {
                    [EventType.OnUse] =
                    [
                        new ItemSpell
                        {
                            FunctionType = (int)function,
                            Target = (int)ItemTarget.Target,
                            TickCount = 1,
                            Arguments = function == FunctionType.Modify
                                ? new List<object> { (int)CharacterStat.Burst, -20 }
                                : new List<object>(),
                            Requirements = new List<ItemRequirement>(),
                        },
                    ],
                },
            };

        sealed class World : IDisposable
        {
            const int PlayfieldId = 4321;

            readonly string _root = Path.Combine(Path.GetTempPath(), "aorebirth-mind-control-" + Guid.NewGuid().ToString("N"));
            readonly DynelRegistry _registry = new();
            readonly PlayfieldLocality _locality = new(PlayfieldId, null);
            readonly TeamService _teams = new(utcNow: () => DateTime.UtcNow, dispatchOnOwner: (_, action) => action());
            readonly ServiceProvider _services;
            readonly Playfield _playfield;

            internal World(ItemTemplate? real = null)
            {
                Directory.CreateDirectory(_root);
                _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                var gameData = new StubGameData(HashItemCatalog.Parse("{}"), rootPath: _root);
                Pets = new PetService(_playfield, gameData, new StubLogger());
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(_locality)
                    .AddSingleton(_teams)
                    .AddSingleton(Pets)
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton<IGameData>(gameData)
                    .AddSingleton<IItemBuilder>(real == null ? Catalog() : Catalog().Add(real))
                    .AddSingleton<IItemTemplateCatalog>(new StubCatalog())
                    .AddSingleton<IInventoryRepository>(new NullInventory())
                    .AddSingleton(MoveService())
                    .BuildServiceProvider();
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);
            }

            internal PetService Pets { get; }

            static InventoryMoveService MoveService()
            {
                var service = (InventoryMoveService)RuntimeHelpers.GetUninitializedObject(typeof(InventoryMoveService));
                const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
                typeof(InventoryMoveService).GetField("_gate", Private)!.SetValue(service, new object());
                FieldInfo pending = typeof(InventoryMoveService).GetField("_pending", Private)!;
                pending.SetValue(service, Activator.CreateInstance(pending.FieldType));
                return service;
            }

            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

            internal (Player Player, Player Mate, NpcCharacter Boss) Raid(float mateX)
            {
                Player player = Player(11, x: 0);
                Player mate = Player(12, mateX);
                Join(player, mate);
                return (player, mate, Monster(1001, x: 5));
            }

            internal void Join(Player leader, Player member)
            {
                Team(leader, CharacterActionType.TeamRequestInvite, member, 0);
                Team(member, CharacterActionType.TeamRequestReply, leader, 1);
                Assert.IsTrue(_teams.AreTeammates(leader, member), "teamed");
            }

            void Team(Player from, CharacterActionType action, Player to, int parameter2)
                => _teams.TryHandle(from, new CharacterActionMessage
                {
                    Identity = from.Identity, Action = action, Target = to.Identity, Parameter2 = parameter2
                });

            internal void Control(Character target, Character source, DateTime? at = null)
            {
                Assert.IsTrue(NanoRuntime.TryApplyImmediate(source, target, WarpedMindId, _services.GetRequiredService<IItemBuilder>(),
                    _services.GetRequiredService<IInventoryRepository>(), at ?? DateTime.UtcNow), "Warped Mind lands");
                Assert.IsTrue(target.IsMindControlled);
            }

            /// <summary>A Hit on Health, as a damage nano's tick runs it.</summary>
            internal void Burn(Character source, Character target)
            {
                var burn = new ItemTemplate
                {
                    Id = 1,
                    SpellList = new Dictionary<EventType, List<ItemSpell>>
                    {
                        [EventType.OnUse] =
                        [
                            new ItemSpell
                            {
                                FunctionType = (int)FunctionType.Hit,
                                Target = (int)ItemTarget.Target,
                                TickCount = 1,
                                Arguments = new List<object> { (int)CharacterStat.Health, -50, -50, (int)CharacterStat.FireAC },
                                Requirements = new List<ItemRequirement>(),
                            },
                        ],
                    },
                };
                burn.ExecuteSpells(EventType.OnUse, target, _services.GetRequiredService<IInventoryRepository>(),
                    _services.GetRequiredService<IItemBuilder>(), source: source);
            }

            internal List<MessageBody> Sent(Player player) => ((RecordingZoneSession)player.Session!).Sent;

            internal NpcCharacter Pet(int instance, Player owner)
            {
                NpcCharacter pet = Monster(instance, x: 1);
                pet.BindPet(new PetController(owner, PetTypes.Attack, "synthetic-pet", 60, expiresUtc: null));
                owner.OwnedPets.Add(pet);
                return pet;
            }

            internal NpcCharacter Monster(int instance, float x)
            {
                var at = new Vector3(x, 0, 0);
                var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new StubItemBuilder())
                {
                    Playfield = _playfield,
                    Attackable = true,
                    Position = at,
                    SpawnHash = "CNDO",
                    MobTemplate = new MobTemplate { Hash = "CNDO" }
                };
                Vitals(npc, side: 0);
                npc.SetWeapon(WeaponSlot.MainHand, new CharacterWeapon());
                _registry.Register(npc);
                _locality.RegisterDynel(npc);
                NpcBrain.Create(npc, at);
                return npc;
            }

            internal Player Player(int instance, float x)
            {
                Player player = TestWorld.CreatePlayer(instance);
                var session = new RecordingZoneSession { State = SessionState.InPlay };
                session.BindPlayer(player);
                player.Session = session;
                player.Playfield = _playfield;
                player.Position = new Vector3(x, 0, 0);
                Vitals(player, side: 1);
                _registry.Register(player);
                _locality.RegisterDynel(player);
                _teams.AttachPlayer(player);
                return player;
            }

            static void Vitals(Character character, int side)
            {
                character.Stats.Set(CharacterStat.Level, 150);
                character.Stats.Set(CharacterStat.MaxHealth, 1000);
                character.Stats.Set(CharacterStat.Health, 1000);
                character.Stats.Set(CharacterStat.MaxNanoEnergy, 1000);
                character.Stats.Set(CharacterStat.CurrentNano, 1000);
                character.Stats.Set(CharacterStat.MaxNCU, 500);
                character.Stats.Set(CharacterStat.Side, side);
            }

            public void Dispose()
            {
                _services.Dispose();
                Directory.Delete(_root, true);
            }
        }

        sealed class NullInventory : IInventoryRepository
        {
            public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int characterId) => [];

            public IReadOnlyList<ItemInstanceRecord> GetBankItems(int characterId) => [];

            public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int containerInstanceId) => [];

            public int LeaseInstanceIdBlock(int count) => 1;

            public ItemInstanceRecord Insert(ItemInstanceRecord item) => item;

            public void UpdateLocation(int instanceId, int containerType, int containerInstance, int containerPlacement)
            {
            }

            public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> locations)
            {
            }

            public void PersistNewAndUpdateLocations(
                IReadOnlyList<ItemInstanceRecord> inserts,
                IReadOnlyList<ItemLocationUpdate> updates)
            {
            }
        }
    }
}
