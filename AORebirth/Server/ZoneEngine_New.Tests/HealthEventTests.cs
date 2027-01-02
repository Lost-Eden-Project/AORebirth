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
    using AORebirth.Modules.Events;
    using AORebirth.Modules.World;

    using LostEden.Protocol.GameData;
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
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.Modules;
    using ZoneEngine_New.Core.Nanos;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Pets;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.Teams;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Module API 1.26, which the damage meter counts (team request 214): every hit, miss and heal is one event whose
    /// numbers are the health that really changed, named after what did it and who.
    /// </summary>
    [TestClass]
    public sealed class HealthEventTests
    {
        const int NukeId = 900101;
        const int DotId = 900102;
        const int HealId = 900103;
        const int AbsorbId = 900104;

        [TestMethod]
        public void SwingsAddUpToTheHealthLostAndTheLastOneKills()
        {
            using var world = new World();
            Player player = world.Player(11);
            NpcCharacter boss = world.Monster(1001);
            boss.Stats.Set(CharacterStat.MaxHealth, 300);
            boss.Stats.Set(CharacterStat.Health, 300);
            player.Stats.Set(CharacterStat.MinDamage, 1);
            player.SetFightingTarget(boss.Identity);
            for (int i = 0; i < 5000 && !boss.IsDead; i++)
                world.Swing(player);

            Assert.IsTrue(boss.IsDead, "the swings kill it");
            Assert.AreEqual(300, world.Health.Sum(x => x.Amount));
            Assert.IsTrue(world.Health.All(x => x.Kind == HealthKind.Damage && x.Source == HealthSource.Weapon && x.SourceId == 0));
            Assert.IsTrue(world.Health.All(x => x.Actor.Instance == 11 && x.Target.Instance == 1001 && x.ActorOwner == default));
            Assert.IsTrue(world.Health.Where(x => x.Result is HealthResult.Missed).All(x => x.Amount == 0));
            HealthResolvedEvent last = world.Health[^1];
            Assert.AreEqual((true, 0, 300), (last.Killed, last.HealthAfter, last.MaxHealth));
            Assert.AreEqual(1, world.Health.Count(x => x.Killed));
            int before = 300;
            foreach (HealthResolvedEvent e in world.Health)
                Assert.AreEqual(before -= e.Amount, e.HealthAfter);
        }

        [TestMethod]
        public void OverkillIsNotDamage()
        {
            using var world = new World();
            Player player = world.Player(11);
            NpcCharacter boss = world.Monster(1001);
            boss.Stats.Set(CharacterStat.Health, 30);
            world.Land(player, boss, NukeId);

            HealthResolvedEvent e = world.Health.Single();
            Assert.AreEqual((HealthSource.Nano, NukeId, 30, 20, true), (e.Source, e.SourceId, e.Amount, e.Over, e.Killed));
            Assert.AreEqual((int)CharacterStat.FireAC, e.DamageType);
        }

        [TestMethod]
        public void AHealOnAFullTargetIsRaisedAsOverheal()
        {
            using var world = new World();
            Player player = world.Player(11);
            Player mate = world.Player(12);
            mate.Stats.Set(CharacterStat.Health, 970);
            world.Land(player, mate, HealId);
            world.Land(player, mate, HealId);

            Assert.AreEqual(2, world.Health.Count);
            Assert.IsTrue(world.Health.All(x => x.Kind == HealthKind.Heal && x.SourceId == HealId && x.Target.Instance == 12));
            Assert.AreEqual((30, 1000), (world.Health[0].Amount, world.Health[0].HealthAfter));
            Assert.AreEqual(0, world.Health[1].Amount);
            Assert.AreEqual(world.Health[0].Amount + world.Health[0].Over, world.Health[1].Over);
        }

        [TestMethod]
        public void ADotsTicksNameItsCasterAlsoAfterTheyLeft()
        {
            using var world = new World();
            Player player = world.Player(11);
            NpcCharacter boss = world.Monster(1001);
            world.Land(player, boss, DotId);
            Assert.AreEqual(HealthSource.Nano, world.Health.Single().Source, "the landing is the nano itself");

            NanoRuntime.Tick(boss, world.Now.AddSeconds(1.5));
            world.Remove(player);
            NanoRuntime.Tick(boss, world.Now.AddSeconds(2.5));

            Assert.AreEqual(3, world.Health.Count);
            foreach (HealthResolvedEvent tick in world.Health.Skip(1))
            {
                Assert.AreEqual((HealthSource.NanoOverTime, DotId, 50), (tick.Source, tick.SourceId, tick.Amount));
                Assert.AreEqual((11, 200), (tick.Actor.Instance, tick.ActorLevel));
                Assert.AreEqual(world.Health[0].ActorName, tick.ActorName);
            }

            Assert.AreEqual(1000 - world.Health.Sum(x => x.Amount), boss.Stats.Get(CharacterStat.Health));
        }

        [TestMethod]
        public void APerksOrProcsNanoStaysThePerksThroughItsTicks()
        {
            using var world = new World();
            Player player = world.Player(11);
            NpcCharacter boss = world.Monster(1001);
            using (HitOrigin.Begin(HealthSource.Perk, 5555))
                world.Land(player, boss, DotId);
            NanoRuntime.Tick(boss, world.Now.AddSeconds(1.5));
            Assert.IsTrue(world.Health.Count == 2 && world.Health.All(x => x.Source == HealthSource.Perk && x.SourceId == 5555));

            world.Land(player, boss, NukeId);
            Assert.AreEqual((HealthSource.Nano, NukeId), (world.Health[^1].Source, world.Health[^1].SourceId), "and no further");
        }

        [TestMethod]
        public void APetsHitNamesItsOwner()
        {
            using var world = new World();
            Player player = world.Player(11);
            NpcCharacter boss = world.Monster(1001);
            NpcCharacter pet = world.Monster(1002);
            pet.Name = "Bothacar";
            pet.BindPet(new PetController(player, PetTypes.Attack, "synthetic-pet", 60, expiresUtc: null));
            player.OwnedPets.Add(pet);
            world.Land(pet, boss, DotId);
            world.Remove(pet);
            NanoRuntime.Tick(boss, world.Now.AddSeconds(1.5));

            Assert.AreEqual(2, world.Health.Count);
            foreach (HealthResolvedEvent e in world.Health)
                Assert.AreEqual((1002, 11, "Bothacar"), (e.Actor.Instance, e.ActorOwner.Instance, e.ActorName));
        }

        [TestMethod]
        public void AnAbsorbIsRaisedForItsCasterBeforeTheHitItWasSpentOn()
        {
            using var world = new World();
            Player player = world.Player(11);
            Player mate = world.Player(12);
            NpcCharacter boss = world.Monster(1001);
            world.Land(mate, player, AbsorbId);
            Assert.AreEqual(70, player.Stats.Get(CharacterStat.AbsorbFireAC), "the shield is up");
            world.Land(boss, player, NukeId);
            world.Land(boss, player, NukeId);

            Assert.AreEqual(2, world.Absorbs.Count);
            Assert.IsTrue(world.Absorbs.All(x => x.Caster.Instance == 12 && x.Wearer.Instance == 11 && x.NanoId == AbsorbId));
            CollectionAssert.AreEqual(new[] { 50, 20 }, world.Absorbs.Select(x => x.Amount).ToArray());
            CollectionAssert.AreEqual(new[] { 50, 20 }, world.Health.Select(x => x.Absorbed).ToArray());
            CollectionAssert.AreEqual(new[] { 0, 30 }, world.Health.Select(x => x.Amount).ToArray(), "a hit wholly absorbed is still one");
            CollectionAssert.AreEqual(new[] { "A", "H", "A", "H" }, world.Order);
        }

        [TestMethod]
        public void WhatComesBackIsTheReflectorsInTwoParts()
        {
            using var world = new World();
            Player player = world.Player(11);
            NpcCharacter boss = world.Monster(1001);
            boss.Stats.Set(CharacterStat.Health, 25);
            DamageReturn.Apply(boss, player, new DamageReturn.Returned(20, 30, 20, (int)CharacterStat.FireAC));

            Assert.AreEqual(2, world.Health.Count);
            Assert.IsTrue(world.Health.All(x => x.Actor.Instance == 11 && x.Target.Instance == 1001));
            Assert.AreEqual((HealthSource.Reflect, 20, 0, 5, false), Part(world.Health[0]));
            Assert.AreEqual((HealthSource.DamageShield, 5, 25, 0, true), Part(world.Health[1]));

            static (HealthSource, int, int, int, bool) Part(HealthResolvedEvent e) => (e.Source, e.Amount, e.Over, e.HealthAfter, e.Killed);
        }

        [TestMethod]
        public void AFailingHandlerDoesNotStopTheFight()
        {
            using var world = new World();
            Player player = world.Player(11);
            NpcCharacter boss = world.Monster(1001);
            world.Events.HealthResolved.Add("broken", _ => throw new InvalidOperationException("module bug"));
            world.Land(player, boss, NukeId);
            Assert.AreEqual(950, boss.Stats.Get(CharacterStat.Health));
            Assert.AreEqual(1, world.Health.Count);
        }

        [TestMethod]
        public void FightersAreReadAndMessagesSentOnlyOnThePlayfieldsTick()
        {
            using var world = new World();
            Player player = world.Player(11);
            Player mate = world.Player(12);
            world.Player(13);
            world.Join(player, mate);
            var view = new ZoneModuleWorld(() => world.Manager);
            var actions = new ZoneModuleActions(() => world.Manager);
            var fighters = new List<FighterInfo> { default };

            Assert.IsFalse(view.ReadFighters(World.PlayfieldId, fighters));
            Assert.AreEqual(0, fighters.Count);
            Assert.IsFalse(actions.SendNow(11, 0x4C45491E, [1, 2, 3, 4]));
            Assert.AreEqual(0, world.Session(player).RawPackets.Count);

            world.OnTick(() =>
            {
                Assert.IsTrue(view.ReadFighters(World.PlayfieldId, fighters));
                Assert.IsTrue(actions.SendNow(11, 0x4C45491E, [1, 2, 3, 4]));
                Assert.IsFalse(actions.SendNow(99, 0x4C45491E, [1]));
            });
            CollectionAssert.AreEquivalent(new[] { 11, 12, 13 }, fighters.Select(x => x.CharacterId).ToArray());
            FighterInfo first = fighters.Single(x => x.CharacterId == 11);
            Assert.AreEqual((200, -1, false), (first.Level, first.RaidGroup, first.IsDead));
            Assert.IsTrue(first.TeamId != 0 && first.TeamId == fighters.Single(x => x.CharacterId == 12).TeamId);
            Assert.AreEqual(0, fighters.Single(x => x.CharacterId == 13).TeamId);
            Assert.AreEqual(1, world.Session(player).RawPackets.Count);
        }

        [TestMethod]
        public void ThePulseComesOnceASecond()
        {
            using var world = new World();
            int pulses = 0;
            world.Events.PlayfieldPulse.Add("test", _ => pulses++);
            long last = 0;
            for (int i = 0; i < 50; i++)
                ModuleHooks.Pulse(world.Playfield, ref last);
            Assert.AreEqual(1, pulses);
            last -= System.Diagnostics.Stopwatch.Frequency;
            ModuleHooks.Pulse(world.Playfield, ref last);
            Assert.AreEqual(2, pulses);
        }

        static ItemSpell Hit(int low, int high, int ticks = 1, int interval = 0)
            => new()
            {
                FunctionType = (int)FunctionType.Hit,
                Target = (int)ItemTarget.Target,
                TickCount = ticks,
                TickInterval = (uint)interval,
                Arguments = new List<object> { (int)CharacterStat.Health, low, high, low < 0 ? (int)CharacterStat.FireAC : 0 },
                Requirements = new List<ItemRequirement>(),
            };

        static ItemTemplate Nano(int id, bool buff, bool hostile, ItemSpell spell)
            => new()
            {
                Id = id,
                Name = "Synthetic " + id,
                Quality = 1,
                Flags = (int)((buff ? NanoFlags.IsBuff : 0) | (hostile ? NanoFlags.IsHostile : 0)),
                Stats = new Dictionary<CharacterStat, int>
                {
                    [CharacterStat.TimeExist] = buff ? 100000 : 0,
                    [CharacterStat.Level] = 1,
                    [CharacterStat.MetaType] = id,
                    [CharacterStat.Can] = 0,
                    [CharacterStat.AttackRange] = 30,
                },
                SpellList = new Dictionary<EventType, List<ItemSpell>> { [EventType.OnUse] = [spell] },
            };

        sealed class World : IDisposable
        {
            internal const int PlayfieldId = 4321;

            readonly string _root = Path.Combine(Path.GetTempPath(), "aorebirth-health-events-" + Guid.NewGuid().ToString("N"));
            readonly DynelRegistry _registry = new();
            readonly PlayfieldLocality _locality = new(PlayfieldId, null);
            readonly TeamService _teams = new(utcNow: () => DateTime.UtcNow, dispatchOnOwner: (_, action) => action());
            readonly ServiceProvider _services;
            readonly System.Threading.Lock _tick = new();

            internal World()
            {
                Directory.CreateDirectory(_root);
                var gameData = new StubGameData(HashItemCatalog.Parse("{}"), rootPath: _root);
                Events = new ZoneModuleEvents(new StubLogger());
                Events.HealthResolved.Add("test", e =>
                {
                    Health.Add(e);
                    Order.Add("H");
                });
                Events.AbsorbSpent.Add("test", e =>
                {
                    Absorbs.Add(e);
                    Order.Add("A");
                });
                var absorb = new ItemSpell
                {
                    FunctionType = (int)FunctionType.ChangeVariable,
                    Target = (int)ItemTarget.Target,
                    TickCount = 1,
                    Arguments = new List<object> { (int)CharacterStat.AbsorbFireAC, 70 },
                    Requirements = new List<ItemRequirement>(),
                };
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(_locality)
                    .AddSingleton(_teams)
                    .AddSingleton(Events)
                    .AddSingleton(new PetService(Playfield, gameData, new StubLogger()))
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton<IGameData>(gameData)
                    .AddSingleton<IItemBuilder>(new StubItemBuilder()
                        .Add(Nano(NukeId, buff: false, hostile: true, Hit(-50, -50)))
                        .Add(Nano(DotId, buff: true, hostile: true, Hit(-50, -50, ticks: 5, interval: 100)))
                        .Add(Nano(HealId, buff: false, hostile: false, Hit(100, 100)))
                        .Add(Nano(AbsorbId, buff: true, hostile: false, absorb)))
                    .AddSingleton<IItemTemplateCatalog>(new StubCatalog())
                    .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                    .AddSingleton(MoveService())
                    .BuildServiceProvider();
                Set(Playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set(Playfield, "_serviceProvider", _services);
                Set(Playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set(Playfield, "_lifecycleSync", new System.Threading.Lock());
                Set(Playfield, "_tickSync", _tick);
                Set(Playfield, "<FightModes>k__BackingField", DistrictFightModes.None);
                Set(Manager, "_sync", new System.Threading.Lock());
                Set(Manager, "_playersByCharacterId", new Dictionary<int, Player>());
                Set(Manager, "_playfields", new Dictionary<int, Playfield> { [PlayfieldId] = Playfield });
            }

            internal Playfield Playfield { get; } = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));

            internal PlayfieldManager Manager { get; } = (PlayfieldManager)RuntimeHelpers.GetUninitializedObject(typeof(PlayfieldManager));

            internal ZoneModuleEvents Events { get; }

            internal List<HealthResolvedEvent> Health { get; } = new();

            internal List<AbsorbSpentEvent> Absorbs { get; } = new();

            internal List<string> Order { get; } = new();

            internal DateTime Now { get; } = DateTime.UtcNow;

            static void Set(object target, string field, object value)
                => target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

            static InventoryMoveService MoveService()
            {
                var service = (InventoryMoveService)RuntimeHelpers.GetUninitializedObject(typeof(InventoryMoveService));
                Set(service, "_gate", new object());
                FieldInfo pending = typeof(InventoryMoveService).GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!;
                pending.SetValue(service, Activator.CreateInstance(pending.FieldType));
                return service;
            }

            internal void OnTick(Action work)
            {
                lock (_tick)
                    work();
            }

            internal void Land(Character source, Character target, int nanoId)
                => NanoRuntime.TryApplyImmediate(source, target, nanoId, _services.GetRequiredService<IItemBuilder>(),
                    _services.GetRequiredService<IInventoryRepository>(), Now);

            /// <summary>One swing of the main hand, as the attack timer runs it.</summary>
            internal void Swing(Character character)
                => typeof(Character).GetMethod("ProcessWeaponSwing", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(character, [new CharacterWeapon()]);

            internal void Remove(Character character)
            {
                _locality.UnregisterDynel(character);
                _registry.Unregister(character.Identity);
            }

            internal RecordingZoneSession Session(Player player) => (RecordingZoneSession)player.Session!;

            internal void Join(Player leader, Player member)
            {
                _teams.TryHandle(leader, new CharacterActionMessage
                {
                    Identity = leader.Identity, Action = CharacterActionType.TeamRequestInvite, Target = member.Identity
                });
                _teams.TryHandle(member, new CharacterActionMessage
                {
                    Identity = member.Identity, Action = CharacterActionType.TeamRequestReply, Target = leader.Identity, Parameter2 = 1
                });
                Assert.IsTrue(_teams.AreTeammates(leader, member), "teamed");
            }

            internal NpcCharacter Monster(int instance)
            {
                var at = new Vector3(1, 0, 0);
                var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new StubItemBuilder())
                {
                    Playfield = Playfield,
                    Attackable = true,
                    Position = at,
                    SpawnHash = "CNDO",
                    MobTemplate = new MobTemplate { Hash = "CNDO" }
                };
                Vitals(npc);
                npc.SetWeapon(WeaponSlot.MainHand, new CharacterWeapon());
                _registry.Register(npc);
                _locality.RegisterDynel(npc);
                NpcBrain.Create(npc, at);
                return npc;
            }

            internal Player Player(int instance)
            {
                Player player = TestWorld.CreatePlayer(instance);
                var session = new RecordingZoneSession { State = SessionState.InPlay };
                session.BindPlayer(player);
                player.Session = session;
                player.Playfield = Playfield;
                player.Position = new Vector3(0, 0, 0);
                Vitals(player);
                _registry.Register(player);
                _locality.RegisterDynel(player);
                _teams.AttachPlayer(player);
                Manager.RegisterPlayer(player);
                return player;
            }

            static void Vitals(Character character)
            {
                character.Stats.Set(CharacterStat.Level, 200);
                character.Stats.Set(CharacterStat.MaxHealth, 1000);
                character.Stats.Set(CharacterStat.Health, 1000);
                character.Stats.Set(CharacterStat.MaxNanoEnergy, 1000);
                character.Stats.Set(CharacterStat.CurrentNano, 1000);
                character.Stats.Set(CharacterStat.MaxNCU, 500);
            }

            public void Dispose()
            {
                _services.Dispose();
                Directory.Delete(_root, true);
            }
        }
    }
}
