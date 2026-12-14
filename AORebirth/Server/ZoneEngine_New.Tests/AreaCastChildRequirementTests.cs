namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Reflection;
    using System.Runtime.CompilerServices;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.Nanos;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Team request 138: an AreaCastNano child's ToUse is read from each character it would land on. Execute Debuff
    /// Curse 291192 spreads Cursed Triangle of Nano Power 291190 ("HasRunningNano 291177 And NpcFamily EqualTo 0") over
    /// 40 m, so only the players holding the Triangle shape are cursed; Burned From Within 291197
    /// ("HasNotRunningNanoLine 963 And NpcFamily EqualTo 0") spares the already cursed. The area used to land its child on
    /// everyone in range.
    /// </summary>
    [TestClass]
    public sealed class AreaCastChildRequirementTests
    {
        const int TriangleShapeId = 291177;
        const int CursedTriangleId = 291190;
        const int BurnedFromWithinId = 291197;
        const int PlainCurseId = 291199;
        const int MezzId = 223444;
        const int ForgetMeId = 273383;
        const int CurseStrain = 963;

        [TestMethod]
        public void AShapeCurseLandsOnlyOnThePlayersHoldingThatShape()
        {
            using var world = new World();
            NpcCharacter caster = world.Monster(1001, x: 0, areaChild: CursedTriangleId);
            Player holder = world.Player(11, x: 5);
            Player bystander = world.Player(12, x: 6);
            Player killer = world.Player(13, x: 7);
            Assert.IsTrue(world.Land(holder, holder, TriangleShapeId, DateTime.UtcNow), "the holder runs the Triangle shape");

            caster.OnDeath(killer);

            Assert.IsTrue(holder.TryGetBuff(CursedTriangleId, out _), "the shape holder is cursed");
            Assert.IsFalse(bystander.TryGetBuff(CursedTriangleId, out _), "a player without the shape is not");
            Assert.IsFalse(killer.TryGetBuff(CursedTriangleId, out _), "nor the killer without it");
        }

        [TestMethod]
        public void ABurnSparesThePlayersAlreadyRunningTheCurseLine()
        {
            using var world = new World();
            NpcCharacter caster = world.Monster(1001, x: 0, areaChild: BurnedFromWithinId);
            Player cursed = world.Player(11, x: 5);
            Player unharmed = world.Player(12, x: 6);
            Assert.IsTrue(world.Land(caster, cursed, PlainCurseId, DateTime.UtcNow), "one player already carries a 963 curse");

            caster.OnDeath(unharmed);

            Assert.IsFalse(cursed.TryGetBuff(BurnedFromWithinId, out _), "the cursed player is not burned");
            Assert.IsTrue(unharmed.TryGetBuff(BurnedFromWithinId, out _), "the other one is");
        }

        [TestMethod]
        public void AChildWithoutToUseStillLandsOnEveryoneInRange()
        {
            using var world = new World();
            NpcCharacter caster = world.Monster(1001, x: 0, areaChild: PlainCurseId);
            Player near = world.Player(11, x: 5);
            Player alsoNear = world.Player(12, x: 30);
            Player far = world.Player(13, x: 60);

            caster.OnDeath(near);

            Assert.IsTrue(near.TryGetBuff(PlainCurseId, out _));
            Assert.IsTrue(alsoNear.TryGetBuff(PlainCurseId, out _));
            Assert.IsFalse(far.TryGetBuff(PlainCurseId, out _), "outside the 40 m radius");
        }

        /// <summary>
        /// Soothing Breeze 222843's area child Mezz 223444 is "IsNpc": from an NPC it reaches only the NPC it fights
        /// (hostile area rules), and never the players around, now that the leaf is answered.
        /// </summary>
        [TestMethod]
        public void AnIsNpcChildLandsOnNpcCandidatesOnly()
        {
            using var world = new World();
            NpcCharacter rival = world.Monster(1002, x: 3, areaChild: 0);
            NpcCharacter caster = world.Monster(1001, x: 0, areaChild: MezzId);
            caster.StartFighting(rival.Identity, 0);
            Player near = world.Player(11, x: 5);

            caster.OnDeath(near);

            Assert.IsTrue(rival.TryGetBuff(MezzId, out _), "the NPC it fought is mezzed");
            Assert.IsFalse(near.TryGetBuff(MezzId, out _), "a player is never an NPC");
        }

        [TestMethod]
        public void TheRigReachesTheFoughtNpcAndThePlayersWithoutToUse()
        {
            using var world = new World();
            NpcCharacter rival = world.Monster(1002, x: 3, areaChild: 0);
            NpcCharacter caster = world.Monster(1001, x: 0, areaChild: PlainCurseId);
            caster.StartFighting(rival.Identity, 0);
            Player near = world.Player(11, x: 5);

            caster.OnDeath(near);

            Assert.IsTrue(rival.TryGetBuff(PlainCurseId, out _), "the control: the fought NPC is in the area");
            Assert.IsTrue(near.TryGetBuff(PlainCurseId, out _), "and so is the player");
        }

        /// <summary>Forget Me! 273382's area child 273383 is "IsFighting": only the players in combat are caught.</summary>
        [TestMethod]
        public void AnIsFightingChildLandsOnlyOnCandidatesInCombat()
        {
            using var world = new World();
            NpcCharacter rival = world.Monster(1002, x: 30, areaChild: 0);
            NpcCharacter caster = world.Monster(1001, x: 0, areaChild: ForgetMeId);
            Player fighting = world.Player(11, x: 5);
            Player idle = world.Player(12, x: 6);
            Player killer = world.Player(13, x: 7);
            fighting.StartFighting(rival.Identity, 0);
            Assert.IsTrue(fighting.IsInCombat);
            Assert.IsFalse(idle.IsInCombat);

            caster.OnDeath(killer);

            Assert.IsTrue(fighting.TryGetBuff(ForgetMeId, out _), "the player fighting the rival is caught");
            Assert.IsFalse(idle.TryGetBuff(ForgetMeId, out _), "the idle player is not");
        }

        static StubItemBuilder Catalog()
            => new StubItemBuilder()
                .Add(Nano(MezzId, "Mezz", NanoFlags.IsHostile | NanoFlags.IsBuff, 0, strain: 2,
                    new ItemRequirement { Operator = (int)Operator.IsNpc, Value = 2 }))
                .Add(Nano(ForgetMeId, "Forget Me!", NanoFlags.IsHostile | NanoFlags.IsBuff, 0, strain: 3,
                    new ItemRequirement { Operator = (int)Operator.IsFighting, Value = 2 }))
                .Add(Nano(TriangleShapeId, "Triangle of Nano Power", NanoFlags.IsBuff, CanFlags.ApplyOnSelf | CanFlags.ApplyOnFriendly, strain: 1))
                .Add(Nano(CursedTriangleId, "Cursed Triangle of Nano Power", NanoFlags.IsHostile | NanoFlags.IsBuff, 0, CurseStrain,
                    new ItemRequirement { Operator = (int)Operator.HasRunningNano, Value = TriangleShapeId },
                    new ItemRequirement { StatNumber = (int)CharacterStat.NPCFamily, Operator = (int)Operator.EqualTo, Value = 0 },
                    new ItemRequirement { Operator = (int)Operator.And }))
                .Add(Nano(BurnedFromWithinId, "Burned From Within", NanoFlags.IsHostile | NanoFlags.IsBuff, 0, CurseStrain,
                    new ItemRequirement { Operator = (int)Operator.HasNotRunningNanoLine, Value = CurseStrain },
                    new ItemRequirement { StatNumber = (int)CharacterStat.NPCFamily, Operator = (int)Operator.EqualTo, Value = 0 },
                    new ItemRequirement { Operator = (int)Operator.And }))
                .Add(Nano(PlainCurseId, "Cursed", NanoFlags.IsHostile | NanoFlags.IsBuff, 0, CurseStrain));

        static ItemTemplate Nano(int id, string name, NanoFlags flags, CanFlags can, int strain, params ItemRequirement[] toUse)
            => new()
            {
                Id = id,
                Name = name,
                Quality = 1,
                Flags = (int)flags,
                CanCancel = true,
                Stats = new Dictionary<CharacterStat, int>
                {
                    [CharacterStat.TimeExist] = 1_800_000,
                    [CharacterStat.Level] = 1,
                    [CharacterStat.MetaType] = strain,
                    [CharacterStat.Can] = unchecked((int)can),
                },
                Actions = toUse.Length == 0
                    ? []
                    : [new ItemAction { ActionType = (int)ActionType.ToUse, Requirements = new List<ItemRequirement>(toUse) }],
                SpellList = new Dictionary<EventType, List<ItemSpell>>(),
            };

        /// <summary>Execute Debuff Curse 291192's shape: an OnTerminate AreaCastNano of the child over 40 m.</summary>
        static Item Wearable(int areaChild)
            => new()
            {
                InstanceId = 0,
                LowId = 291192,
                HighId = 291192,
                Quality = 1,
                StackCount = 1,
                Source = ItemSource.Command,
                Definition = new ItemTemplate
                {
                    Id = 291192,
                    Name = "Execute Debuff Curse",
                    Quality = 1,
                    Stats = new Dictionary<CharacterStat, int>(),
                    SpellList = new Dictionary<EventType, List<ItemSpell>>
                    {
                        [EventType.OnTerminate] =
                        [
                            new ItemSpell
                            {
                                FunctionType = (int)FunctionType.AreaCastNano,
                                Target = (int)ItemTarget.Wearer,
                                TickCount = 1,
                                Arguments = new List<object> { areaChild, 40 },
                                Requirements = new List<ItemRequirement>(),
                            },
                        ],
                    },
                },
            };

        /// <summary>The NpcDeathCastTests rig: a registry-backed playfield with the shipped Gameplay.json.</summary>
        sealed class World : IDisposable
        {
            const int PlayfieldId = 4322;

            readonly string _root = Path.Combine(Path.GetTempPath(), "aorebirth-area-child-" + Guid.NewGuid().ToString("N"));
            readonly DynelRegistry _registry = new();
            readonly PlayfieldLocality _locality = new(PlayfieldId, null);
            readonly ServiceProvider _services;
            readonly Playfield _playfield;

            internal World()
            {
                Directory.CreateDirectory(_root);
                GameplaySettings shipped = GameplaySettings.Load(Path.Combine(FindRepositoryRoot(), "AORebirth", "Config", "Gameplay.json"));
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(_locality)
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton<IGameData>(new StubGameData(HashItemCatalog.Parse("{}"), rootPath: _root))
                    .AddSingleton(shipped)
                    .AddSingleton<IItemBuilder>(Catalog())
                    .AddSingleton<IInventoryRepository>(new NullInventory())
                    .AddSingleton(MoveService())
                    .BuildServiceProvider();
                _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);
            }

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

            internal bool Land(Character source, Character target, int nanoId, DateTime nowUtc)
                => NanoRuntime.TryApplyImmediate(source, target, nanoId, _services.GetRequiredService<IItemBuilder>(),
                    _services.GetRequiredService<IInventoryRepository>(), nowUtc);

            internal NpcCharacter Monster(int instance, float x, int areaChild)
            {
                var at = new Vector3(x, 0, 0);
                var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new StubItemBuilder())
                {
                    Playfield = _playfield,
                    Attackable = true,
                    Position = at,
                    SpawnHash = "KYTE",
                    MobTemplate = new MobTemplate { Hash = "KYTE" }
                };
                npc.Stats.Set(CharacterStat.Level, 150);
                npc.Stats.Set(CharacterStat.MaxHealth, 1000);
                npc.Stats.Set(CharacterStat.Health, 1000);
                npc.Stats.Set(CharacterStat.Side, 0);
                npc.Stats.Set(CharacterStat.NPCFamily, 94);
                npc.SetWeapon(WeaponSlot.MainHand, new CharacterWeapon());
                _registry.Register(npc);
                _locality.RegisterDynel(npc);
                NpcBrain.Create(npc, at);
                if (areaChild > 0)
                    Assert.IsTrue(npc.Equipment.Add(10, Wearable(areaChild)), "the curse item goes on the NPC");
                return npc;
            }

            internal Player Player(int instance, float x)
            {
                Player player = TestWorld.CreatePlayer(instance);
                player.Playfield = _playfield;
                player.Position = new Vector3(x, 0, 0);
                player.Stats.Set(CharacterStat.Level, 150);
                player.Stats.Set(CharacterStat.MaxHealth, 1000);
                player.Stats.Set(CharacterStat.Health, 1000);
                player.Stats.Set(CharacterStat.MaxNCU, 500);
                player.Stats.Set(CharacterStat.Side, 1);
                _registry.Register(player);
                _locality.RegisterDynel(player);
                return player;
            }

            public void Dispose()
            {
                _services.Dispose();
                Directory.Delete(_root, true);
            }

            static string FindRepositoryRoot()
            {
                for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
                {
                    if (File.Exists(Path.Combine(directory.FullName, "AORebirth", "Config", "Gameplay.json")))
                        return directory.FullName;
                }

                string fixedRoot = Path.Combine(Path.GetPathRoot(Environment.CurrentDirectory) ?? "C:\\", "Dev", "AORebirth");
                if (File.Exists(Path.Combine(fixedRoot, "AORebirth", "Config", "Gameplay.json")))
                    return fixedRoot;
                Assert.Inconclusive("The repository's AORebirth/Config/Gameplay.json was not found.");
                return string.Empty;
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
