namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using System.Threading;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Nanos;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Teams;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// PlayfieldNano (53228, "CastOnPf") lands its nano on every living player on the caster's playfield, never on NPCs.
    /// Most of its children in items.dat have Can 0: friendly ones such as Touched by the Ancient 281064 used to land
    /// only on the caster, and hostile ones a player uses (Solve Mission Playfield TTQT 281462) on nobody. The S7 defense
    /// drone tower (DFDR, pf 6123): Initiate Defense Repairs 287859 ends with PlayfieldNano Life Absorber 287858 (hostile,
    /// Can 0, every function Wearer), and Tower Defense System 287856 ends with PlayfieldNano Stunned 287855.
    /// </summary>
    [TestClass]
    public sealed class PlayfieldNanoTests
    {
        const int RepairsId = 287859;
        const int LifeAbsorberId = 287858;
        const int TowerSystemId = 287856;
        const int StunnedId = 287855;
        const int SolveMissionItemId = 281462;
        const int SolveMissionNanoId = 281461;
        const int InstanceBlockerItemId = 281065;
        const int TouchedByTheAncientId = 281064;

        const int FriendlyChildId = 21101;
        const int HostileChildId = 21102;

        const NanoFlags HostileFlags = (NanoFlags)0x9C000;

        [TestMethod]
        public void FriendlyCanZeroChildFromAnNpcLandsOnEveryPlayerAndNoNpc()
        {
            var items = new StubItemBuilder().Add(TestNanos.Create(FriendlyChildId, can: 0, flags: (NanoFlags)0x94100));
            using var world = new World(items);
            NpcCharacter boss = world.Npc(10, 0, 0, 0);
            NpcCharacter mob = world.Npc(11, 4, 0, 0);
            Player near = world.Player(1, 5, 0, 0);
            Player far = world.Player(2, 400, 0, 400);
            using var otherPlayfield = new World(items);
            Player elsewhere = otherPlayfield.Player(3, 5, 0, 0);

            Assert.IsTrue(UsePlayfieldNano(boss, items, FriendlyChildId));

            Assert.IsTrue(near.TryGetBuff(FriendlyChildId, out _));
            Assert.IsTrue(far.TryGetBuff(FriendlyChildId, out _));
            Assert.IsFalse(boss.TryGetBuff(FriendlyChildId, out _));
            Assert.IsFalse(mob.TryGetBuff(FriendlyChildId, out _));
            Assert.IsFalse(elsewhere.TryGetBuff(FriendlyChildId, out _));
        }

        [TestMethod]
        public void HostileChildAPlayerUsesLandsOnItselfAndEveryOtherPlayerButNoNpc()
        {
            var items = new StubItemBuilder().Add(TestNanos.Create(HostileChildId, durationCentiseconds: 100, can: 0,
                flags: (NanoFlags)0x109C000));
            using var world = new World(items);
            Player user = world.Player(1, 0, 0, 0);
            Player other = world.Player(2, 50, 0, 0);
            NpcCharacter mob = world.Npc(10, 3, 0, 0);

            Assert.IsTrue(UsePlayfieldNano(user, items, HostileChildId));

            Assert.IsTrue(user.TryGetBuff(HostileChildId, out _));
            Assert.IsTrue(other.TryGetBuff(HostileChildId, out _));
            Assert.IsFalse(mob.TryGetBuff(HostileChildId, out _));
            // A playfield effect, not an attack: nobody is marked as fighting anyone.
            Assert.AreEqual(Identity.None, other.FightingTarget);
            Assert.AreEqual(Identity.None, mob.FightingTarget);
        }

        [TestMethod]
        public void DeadPlayersAreSkipped()
        {
            var items = new StubItemBuilder().Add(TestNanos.Create(FriendlyChildId, can: 0, flags: (NanoFlags)0x94100));
            using var world = new World(items);
            NpcCharacter boss = world.Npc(10, 0, 0, 0);
            Player dead = world.Player(1, 5, 0, 0, dead: true);
            Assert.IsTrue(dead.IsDead);
            Player alive = world.Player(2, 6, 0, 0);

            Assert.IsTrue(UsePlayfieldNano(boss, items, FriendlyChildId));

            Assert.IsTrue(alive.TryGetBuff(FriendlyChildId, out _));
            Assert.IsFalse(dead.TryGetBuff(FriendlyChildId, out _));
        }

        [TestMethod]
        public void RealSolveMissionPlayfieldItemReachesEveryPlayer()
        {
            StubItemBuilder? items = RealNanos(SolveMissionItemId, SolveMissionNanoId);
            if (items == null)
                Assert.Inconclusive("items.dat with Solve Mission Playfield TTQT is not in the runtime GameData");
            using var world = new World(items);
            Player user = world.Player(1, 0, 0, 0);
            Player teammate = world.Player(2, 30, 0, 0);

            items.CreateTemplate(SolveMissionItemId, SolveMissionItemId, 1)
                .ExecuteOnUseSpells(user, new SilentInventory(), items);

            Assert.IsTrue(user.TryGetBuff(SolveMissionNanoId, out _));
            Assert.IsTrue(teammate.TryGetBuff(SolveMissionNanoId, out _));
        }

        [TestMethod]
        public void RealInstanceBlockerTouchesEveryPlayerNotTheNpcUsingIt()
        {
            StubItemBuilder? items = RealNanos(InstanceBlockerItemId, TouchedByTheAncientId);
            if (items == null)
                Assert.Inconclusive("items.dat with Xan Instance Blocker is not in the runtime GameData");
            using var world = new World(items);
            NpcCharacter xan = world.Npc(10, 0, 0, 0);
            Player near = world.Player(1, 5, 0, 0);
            Player far = world.Player(2, 300, 0, 300);

            items.CreateTemplate(InstanceBlockerItemId, InstanceBlockerItemId, 1)
                .ExecuteOnUseSpells(xan, new SilentInventory(), items);

            Assert.IsTrue(near.TryGetBuff(TouchedByTheAncientId, out _));
            Assert.IsTrue(far.TryGetBuff(TouchedByTheAncientId, out _));
            Assert.IsFalse(xan.TryGetBuff(TouchedByTheAncientId, out _));
        }

        static bool UsePlayfieldNano(Character user, StubItemBuilder items, int childId)
            => new ItemTemplate
            {
                Id = 9100,
                SpellList = new Dictionary<EventType, List<ItemSpell>>
                {
                    [EventType.OnUse] = [Wearer(FunctionType.PlayfieldNano, childId)]
                }
            }.ExecuteOnUseSpells(user, new SilentInventory(), items);

        static StubItemBuilder TowerNanos()
            => new StubItemBuilder()
                .Add(TestNanos.Create(RepairsId, durationCentiseconds: 300, can: 0, flags: HostileFlags,
                    terminate: [Wearer(FunctionType.PlayfieldNano, LifeAbsorberId)]))
                .Add(TestNanos.Create(LifeAbsorberId, durationCentiseconds: 0, can: 0, flags: (NanoFlags)0xC000,
                    modifiers: [Wearer(FunctionType.Hit, (int)CharacterStat.Health, -100, -100, 92)]))
                .Add(TestNanos.Create(TowerSystemId, durationCentiseconds: 1500, can: 0, flags: (NanoFlags)0x96100,
                    terminate: [Wearer(FunctionType.PlayfieldNano, StunnedId)]))
                .Add(TestNanos.Create(StunnedId, durationCentiseconds: 400, can: 0, flags: HostileFlags));

        static StubItemBuilder? RealTowerNanos() => RealNanos(RepairsId, LifeAbsorberId, TowerSystemId, StunnedId);

        /// <summary>These templates as items.dat has them; null when the runtime GameData lacks any of them.</summary>
        static StubItemBuilder? RealNanos(params int[] ids)
        {
            string path = AORebirth.Core.GameData.GameDataPaths.ResolveFile(
                AORebirth.Core.GameData.GameDataPaths.ResolveRuntimeRoot(), AORebirth.Core.GameData.GameDataPaths.ItemsFileName);
            if (!System.IO.File.Exists(path))
                return null;

            var wanted = new HashSet<int>(ids);
            var items = new StubItemBuilder();
            int found = 0;
            foreach (var dat in ZoneEngine_New.Core.Inventory.Dat.ItemsDatReader.Read(path))
            {
                if (!wanted.Contains(dat.ID))
                    continue;
                items.Add(ZoneEngine_New.Core.Inventory.Dat.DatItemMapper.ToTemplate(dat, dat.Name ?? string.Empty));
                found++;
            }

            return found == wanted.Count ? items : null;
        }

        [TestMethod]
        public void RealTowerRepairsEndingHitsEveryPlayerOnThePlayfield()
        {
            StubItemBuilder? items = RealTowerNanos();
            if (items == null)
                Assert.Inconclusive("items.dat with the S7 tower nanos is not in the runtime GameData");
            using var world = new World(items);
            NpcCharacter tower = world.Npc(10, 0, 0, 0);
            Player near = world.Player(1, 5, 0, 0);
            Player far = world.Player(2, 300, 0, 300);

            DateTime start = DateTime.UtcNow;
            Assert.IsTrue(NanoRuntime.TryApplyImmediate(tower, tower, RepairsId, items, new SilentInventory(), start));
            Assert.IsTrue(tower.TryGetBuff(RepairsId, out _));

            NanoRuntime.Tick(tower, start.AddSeconds(4));

            Assert.IsFalse(tower.TryGetBuff(RepairsId, out _));
            Assert.IsTrue(near.Stats.Get(CharacterStat.Health) <= 10000 - 1500, "near player health " + near.Stats.Get(CharacterStat.Health));
            Assert.IsTrue(far.Stats.Get(CharacterStat.Health) <= 10000 - 1500, "far player health " + far.Stats.Get(CharacterStat.Health));
            Assert.AreEqual(5000, tower.Stats.Get(CharacterStat.Health));
        }

        [TestMethod]
        public void RealTowerSystemEndingCastsItsPlayfieldChildren()
        {
            StubItemBuilder? items = RealTowerNanos();
            if (items == null)
                Assert.Inconclusive("items.dat with the S7 tower nanos is not in the runtime GameData");
            using var world = new World(items);
            NpcCharacter tower = world.Npc(10, 0, 0, 0);
            Player near = world.Player(1, 5, 0, 0);

            DateTime now = DateTime.UtcNow;
            Assert.IsTrue(NanoRuntime.TryApplyImmediate(tower, tower, TowerSystemId, items, new SilentInventory(), now));
            Assert.IsTrue(tower.TryGetBuff(TowerSystemId, out _), "tower system on the tower");

            // Each end rolls once: Stunned (287855) on the playfield above 65, Initiate Defense Repairs (287859) on the
            // tower between 33 and 65, then Tower Defense System again. 60 ends never miss the 35% stun.
            int stuns = 0, repairs = 0;
            for (int i = 0; i < 60; i++)
            {
                // A repairs end lands Life Absorber (1500-3000) on the player: keep them standing.
                near.Stats.Set(CharacterStat.Health, 10000);
                now = now.AddSeconds(16);
                NanoRuntime.Tick(tower, now);
                if (near.TryGetBuff(StunnedId, out _))
                    stuns++;
                if (tower.TryGetBuff(RepairsId, out _))
                    repairs++;
                Assert.IsTrue(tower.TryGetBuff(TowerSystemId, out _), "tower system recast after end " + i);
                Assert.IsFalse(tower.TryGetBuff(StunnedId, out _), "the tower stunned itself");
                NanoRuntime.Tick(near, now.AddSeconds(5));
                NanoRuntime.Tick(tower, now.AddSeconds(5));
                now = now.AddSeconds(5);
            }

            Assert.IsTrue(stuns > 0, "no stun in 60 ends");
            Assert.IsTrue(repairs > 0, "no repairs in 60 ends");
        }

        [TestMethod]
        public void TowerRepairsEndingHitsEveryPlayerOnThePlayfield()
        {
            StubItemBuilder items = TowerNanos();
            using var world = new World(items);
            NpcCharacter tower = world.Npc(10, 0, 0, 0);
            Player near = world.Player(1, 5, 0, 0);
            Player far = world.Player(2, 300, 0, 300);
            using var otherPlayfield = new World(items);
            Player elsewhere = otherPlayfield.Player(3, 5, 0, 0);

            DateTime start = DateTime.UtcNow;
            Assert.IsTrue(NanoRuntime.TryApplyImmediate(tower, tower, RepairsId, items, new SilentInventory(), start));
            Assert.IsTrue(tower.TryGetBuff(RepairsId, out _));

            NanoRuntime.Tick(tower, start.AddSeconds(4));

            Assert.IsFalse(tower.TryGetBuff(RepairsId, out _));
            Assert.AreEqual(9900, near.Stats.Get(CharacterStat.Health));
            Assert.AreEqual(9900, far.Stats.Get(CharacterStat.Health));
            Assert.AreEqual(10000, elsewhere.Stats.Get(CharacterStat.Health));
            Assert.AreEqual(5000, tower.Stats.Get(CharacterStat.Health));
        }

        [TestMethod]
        public void TowerSystemEndingStunsEveryPlayerOnThePlayfieldButNotTheTower()
        {
            StubItemBuilder items = TowerNanos();
            using var world = new World(items);
            NpcCharacter tower = world.Npc(10, 0, 0, 0);
            NpcCharacter otherMob = world.Npc(11, 8, 0, 0);
            Player near = world.Player(1, 5, 0, 0);
            Player far = world.Player(2, 300, 0, 300);

            DateTime start = DateTime.UtcNow;
            Assert.IsTrue(NanoRuntime.TryApplyImmediate(tower, tower, TowerSystemId, items, new SilentInventory(), start));

            NanoRuntime.Tick(tower, start.AddSeconds(16));

            Assert.IsTrue(near.TryGetBuff(StunnedId, out _));
            Assert.IsTrue(far.TryGetBuff(StunnedId, out _));
            Assert.IsFalse(tower.TryGetBuff(StunnedId, out _));
            Assert.IsFalse(otherMob.TryGetBuff(StunnedId, out _));
        }

        static ItemSpell Wearer(FunctionType function, params object[] arguments)
            => new()
            {
                FunctionType = (int)function,
                Target = (int)ItemTarget.Wearer,
                TickCount = 1,
                Arguments = [.. arguments],
                Requirements = []
            };

        sealed class World : IDisposable
        {
            readonly ServiceProvider _services;
            readonly DynelRegistry _registry = new();
            readonly TeamService _teams = new(dispatchOnOwner: (_, action) => action());
            readonly PlayfieldManager _manager;

            Playfield Playfield { get; }

            public World(StubItemBuilder items)
            {
                _manager = (PlayfieldManager)RuntimeHelpers.GetUninitializedObject(typeof(PlayfieldManager));
                Set(_manager, "_sync", new Lock());
                Set(_manager, "_playersByCharacterId", new Dictionary<int, Player>());

                // A stun or a death interrupts timed actions; nobody here has a pending equip.
                var moves = (InventoryMoveService)RuntimeHelpers.GetUninitializedObject(typeof(InventoryMoveService));
                Set(moves, "_gate", new object());
                Set(moves, "_pending", Activator.CreateInstance(typeof(InventoryMoveService)
                    .GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!.FieldType)!);
                // No mob or hash item templates: SpawnMonster2 (DFLE, DNLT) and SpawnItem (SVMS) make nothing.
                var gameData = new StubGameData(ZoneEngine_New.Core.GameData.HashItemCatalog.Parse("{}"),
                    mobs: new Dictionary<string, ZoneEngine_New.Core.Mobs.MobTemplate>());

                Playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(_teams)
                    .AddSingleton(_manager)
                    .AddSingleton<WorldSimulationAccess>()
                    .AddSingleton<IItemBuilder>(items)
                    .AddSingleton<IInventoryRepository>(new SilentInventory())
                    .AddSingleton(moves)
                    .AddSingleton<ZoneEngine_New.Core.GameData.IGameData>(gameData)
                    .AddSingleton(new HashItemMinter(gameData, new StubCatalog(), items))
                    .BuildServiceProvider();
                Set(Playfield, "_serviceProvider", _services);
                Set(Playfield, "_lifecycleSync", new Lock());
                Set(Playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set(Playfield, "<FightModes>k__BackingField", DistrictFightModes.None);
            }

            public Player Player(int id, double x, double y, double z, bool dead = false)
            {
                Player player = TestWorld.CreatePlayer(id);
                player.Stats.Set(CharacterStat.MaxNCU, 60);
                player.Stats.Set(CharacterStat.Level, 60);
                player.Stats.Set(CharacterStat.MaxHealth, 10000);
                player.Stats.Set(CharacterStat.Health, dead ? 0 : 10000);
                // Already dead (a death waiting for its respawn), with none of a death's effects run here.
                if (dead)
                    typeof(Character).GetField("_deathNotified", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(player, true);
                var session = new RecordingZoneSession();
                session.BindPlayer(player);
                player.Session = session;
                player.Playfield = Playfield;
                player.Position = new Vector3(x, y, z);
                _registry.Register(player);
                _manager.RegisterPlayer(player);
                _teams.AttachPlayer(player);
                return player;
            }

            public NpcCharacter Npc(int id, double x, double y, double z)
            {
                var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 50000 + id }, new StubItemBuilder())
                {
                    Playfield = Playfield,
                    Position = new Vector3(x, y, z),
                    Attackable = true
                };
                npc.Stats.Set(CharacterStat.MaxNCU, 2000);
                npc.Stats.Set(CharacterStat.Level, 150);
                npc.Stats.Set(CharacterStat.MaxHealth, 5000);
                npc.Stats.Set(CharacterStat.Health, 5000);
                _registry.Register(npc);
                return npc;
            }

            public void Dispose() => _services.Dispose();

            static void Set(object target, string field, object value)
                => target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
        }

        sealed class SilentInventory : IInventoryRepository
        {
            public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int characterId) => [];
            public IReadOnlyList<ItemInstanceRecord> GetBankItems(int characterId) => [];
            public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int containerInstanceId) => [];
            public int LeaseInstanceIdBlock(int count) => 1;
            public ItemInstanceRecord Insert(ItemInstanceRecord item) => item;
            public void UpdateLocation(int instanceId, int containerType, int containerInstance, int containerPlacement) { }
            public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> locations) { }
            public void PersistNewAndUpdateLocations(
                IReadOnlyList<ItemInstanceRecord> inserts,
                IReadOnlyList<ItemLocationUpdate> updates)
            {
            }
        }
    }
}
