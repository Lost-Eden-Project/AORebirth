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
    /// An NPC's equipment OnTerminate casts run when it dies: The Great Ice Golem wears 296315, whose OnTerminate
    /// AreaCastNano (radius 40) puts Chill of the Ice Golem 296314 (flags IsHostile | IsBuff) on the players around it.
    /// </summary>
    [TestClass]
    public sealed class NpcDeathCastTests
    {
        const int WearableId = 296315;
        const int ChillId = 296314;

        [TestMethod]
        public void KillingTheGolemGivesThePlayersAroundItTheChill()
        {
            using var world = new World();
            NpcCharacter golem = world.Golem(1001);
            Player killer = world.Player(11, x: 5);
            Player near = world.Player(12, x: 30);
            Player far = world.Player(13, x: 60);
            NpcCharacter otherMonster = world.Monster(1002, x: 10);

            golem.OnDeath(killer);

            Assert.IsTrue(golem.IsDead);
            Assert.IsTrue(killer.TryGetBuff(ChillId, out _), "the killer did not get Chill of the Ice Golem");
            Assert.IsTrue(near.TryGetBuff(ChillId, out _), "a player 30 m away did not get the chill");
            Assert.IsFalse(far.TryGetBuff(ChillId, out _), "a player outside the 40 m radius got the chill");
            Assert.IsFalse(otherMonster.TryGetBuff(ChillId, out _), "another monster got the chill");
        }

        [TestMethod]
        public void ASecondDeathCallCastsNothingMore()
        {
            using var world = new World();
            NpcCharacter golem = world.Golem(1001);
            Player killer = world.Player(11, x: 5);

            golem.OnDeath(killer);
            Assert.IsTrue(killer.TryGetBuff(ChillId, out _));
            Player latecomer = world.Player(12, x: 5);

            golem.OnDeath(latecomer);

            Assert.IsFalse(latecomer.TryGetBuff(ChillId, out _), "a dead golem cast its chill again");
        }

        [TestMethod]
        public void AMonsterWithoutDeathEquipmentCastsNothing()
        {
            using var world = new World();
            NpcCharacter monster = world.Monster(1002, x: 0);
            Player killer = world.Player(11, x: 5);

            monster.OnDeath(killer);

            Assert.IsTrue(monster.IsDead);
            Assert.AreEqual(0, killer.Buffs.Count);
        }

        const int SelfTerminationId = 288457;
        const int BlastId = 288645;

        /// <summary>
        /// Retail Detonation Drone (capture 2026-12-05): it casts Self Termination 288457 on itself; health 0 comes 3.7 s
        /// later (Set Health 0, TickCount 1, TickInterval 370), and the nano's OnTerminate AreaCastNano 288645 (radius 4)
        /// hits the players around it. The delay used to be ignored (dead at the cast) and the blast caught nobody,
        /// because the dying drone could no longer attack.
        /// </summary>
        [TestMethod]
        public void SelfTerminationKillsTheDroneAfterItsDelayAndItsBlastCatchesThePlayersAround()
        {
            using var world = new World();
            NpcCharacter drone = world.Monster(1001, x: 0);
            Player near = world.Player(11, x: 3);
            Player far = world.Player(12, x: 10);
            NpcCharacter otherMonster = world.Monster(1002, x: 2);
            DateTime cast = DateTime.UtcNow;

            Assert.IsTrue(world.Land(drone, drone, SelfTerminationId, cast), "Self Termination lands on the drone");
            Assert.IsFalse(drone.IsDead, "not at the cast: the Set is 3.7 s off");

            NanoRuntime.Tick(drone, cast.AddSeconds(3.5));
            Assert.IsFalse(drone.IsDead, "still standing at 3.5 s");

            NanoRuntime.Tick(drone, cast.AddSeconds(3.8));
            Assert.IsTrue(drone.IsDead, "health 0 at 3.7 s");
            Assert.IsTrue(near.TryGetBuff(BlastId, out _), "a player 3 m away is caught by the 4 m blast");
            Assert.IsFalse(far.TryGetBuff(BlastId, out _), "a player 10 m away is not");
            Assert.IsFalse(otherMonster.TryGetBuff(BlastId, out _), "nor another monster");
            Assert.IsFalse(drone.RunningDeathEffects, "the death-effects window closes with the death");
        }

        /// <summary>A delayed single tick of a buff's own modifier is not delayed; any other function is.</summary>
        [TestMethod]
        public void EveryLandFunctionButTheBuffsModifiersHonoursADelayedSingleTick()
        {
            static ItemSpell Spell(FunctionType function) => new() { FunctionType = (int)function, TickCount = 1, TickInterval = 370 };

            Assert.IsTrue(Buff.IsDelayedOnce(Spell(FunctionType.Set)));
            Assert.IsTrue(Buff.IsDelayedOnce(Spell(FunctionType.SpawnMonster2)));
            Assert.IsTrue(Buff.IsDelayedOnce(Spell(FunctionType.Hit)));
            Assert.IsFalse(Buff.IsDelayedOnce(Spell(FunctionType.Modify)));
            Assert.IsFalse(Buff.IsDelayedOnce(Spell(FunctionType.ChangeVariable)));
            Assert.IsFalse(Buff.IsDelayedOnce(new ItemSpell { FunctionType = (int)FunctionType.Set, TickCount = 1, TickInterval = 0 }));
        }

        /// <summary>
        /// Retail Warped Mind (the Control Leech, capture 2026-12-05): StopFight goes to the player as Mind Control lands,
        /// and while it runs the player attacks nobody. It ends with the nano.
        /// </summary>
        [TestMethod]
        public void MindControlStopsThePlayersFightAndForbidsAttacksWhileItRuns()
        {
            using var world = new World();
            Player player = world.Player(11, x: 0);
            NpcCharacter monster = world.Monster(1001, x: 3);
            player.StartFighting(monster.Identity, 0);
            Assert.AreEqual(monster.Identity, player.FightingTarget);
            DateTime now = DateTime.UtcNow;

            Assert.IsTrue(world.Land(monster, player, WarpedMindId, now), "Warped Mind lands on the player");

            Assert.IsTrue(player.IsMindControlled);
            Assert.AreEqual(Identity.None, player.FightingTarget, "the fight stops as it lands");
            Assert.IsFalse(Core.Helpers.CombatRules.CanAttack(player, monster), "no attacks while it runs");

            NanoRuntime.Tick(player, now.AddSeconds(11));
            Assert.IsFalse(player.IsMindControlled, "it ends with the nano");
            Assert.IsTrue(Core.Helpers.CombatRules.CanAttack(player, monster));
        }

        const int WarpedMindId = 288048;

        static StubItemBuilder Catalog()
            => new StubItemBuilder()
                .Add(new ItemTemplate
                {
                    Id = SelfTerminationId,
                    Name = "Self Termination",
                    Quality = 1,
                    Flags = (int)NanoFlags.IsBuff,
                    Stats = new Dictionary<CharacterStat, int>
                    {
                        [CharacterStat.TimeExist] = 1000,
                        [CharacterStat.Level] = 1,
                        [CharacterStat.MetaType] = 998,
                    },
                    SpellList = new Dictionary<EventType, List<ItemSpell>>
                    {
                        [EventType.OnUse] =
                        [
                            new ItemSpell
                            {
                                FunctionType = (int)FunctionType.Set,
                                Target = (int)ItemTarget.Target,
                                TickCount = 1,
                                TickInterval = 370,
                                Arguments = new List<object> { (int)CharacterStat.Health, 0 },
                                Requirements = new List<ItemRequirement>(),
                            },
                        ],
                        [EventType.OnTerminate] =
                        [
                            new ItemSpell
                            {
                                FunctionType = (int)FunctionType.AreaCastNano,
                                Target = (int)ItemTarget.Wearer,
                                TickCount = 1,
                                Arguments = new List<object> { BlastId, 4 },
                                Requirements = new List<ItemRequirement>(),
                            },
                        ],
                    },
                })
                .Add(new ItemTemplate
                {
                    Id = BlastId,
                    Name = "Self Termination blast",
                    Quality = 1,
                    Flags = (int)(NanoFlags.IsHostile | NanoFlags.IsBuff),
                    Stats = new Dictionary<CharacterStat, int>
                    {
                        [CharacterStat.TimeExist] = 1000,
                        [CharacterStat.Level] = 1,
                        [CharacterStat.MetaType] = 998,
                        [CharacterStat.Can] = 0,
                    },
                    SpellList = new Dictionary<EventType, List<ItemSpell>>(),
                })
                .Add(new ItemTemplate
                {
                    Id = WarpedMindId,
                    Name = "Warped Mind",
                    Quality = 1,
                    Flags = (int)(NanoFlags.IsHostile | NanoFlags.IsBuff),
                    Stats = new Dictionary<CharacterStat, int>
                    {
                        [CharacterStat.TimeExist] = 1000,
                        [CharacterStat.Level] = 1,
                        [CharacterStat.MetaType] = 998,
                        [CharacterStat.Can] = 0,
                    },
                    SpellList = new Dictionary<EventType, List<ItemSpell>>
                    {
                        [EventType.OnUse] =
                        [
                            new ItemSpell
                            {
                                FunctionType = (int)FunctionType.MindControl,
                                Target = (int)ItemTarget.Target,
                                TickCount = 1,
                                Arguments = new List<object>(),
                                Requirements = new List<ItemRequirement>(),
                            },
                        ],
                    },
                })
                .Add(new ItemTemplate
                {
                    Id = ChillId,
                    Name = "Chill of the Ice Golem",
                    Quality = 1,
                    Flags = (int)(NanoFlags.IsHostile | NanoFlags.IsBuff),
                    CanCancel = true,
                    Stats = new Dictionary<CharacterStat, int>
                    {
                        [CharacterStat.TimeExist] = 1_800_000,
                        [CharacterStat.Level] = 1,
                        [CharacterStat.MetaType] = 998,
                        [CharacterStat.Can] = 0,
                    },
                    SpellList = new Dictionary<EventType, List<ItemSpell>>(),
                });

        static Item Wearable()
            => new()
            {
                InstanceId = 0,
                LowId = WearableId,
                HighId = WearableId,
                Quality = 1,
                StackCount = 1,
                Source = ItemSource.Command,
                Definition = new ItemTemplate
                {
                    Id = WearableId,
                    Name = "Wearable: The Great Ice Golem",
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
                                Arguments = new List<object> { ChillId, 40 },
                                Requirements = new List<ItemRequirement>(),
                            },
                        ],
                    },
                },
            };

        sealed class World : IDisposable
        {
            const int PlayfieldId = 4321;

            readonly string _root = Path.Combine(Path.GetTempPath(), "aorebirth-npc-death-cast-" + Guid.NewGuid().ToString("N"));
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

            /// <summary>Death cancels pending equips: the move service needs only its gate and pending map for that.</summary>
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

            /// <summary>Nano <paramref name="nanoId"/> from <paramref name="source"/> lands on <paramref name="target"/> at <paramref name="nowUtc"/>.</summary>
            internal bool Land(Character source, Character target, int nanoId, DateTime nowUtc)
                => NanoRuntime.TryApplyImmediate(source, target, nanoId, _services.GetRequiredService<IItemBuilder>(),
                    _services.GetRequiredService<IInventoryRepository>(), nowUtc);

            internal NpcCharacter Golem(int instance)
            {
                NpcCharacter golem = Monster(instance, x: 0);
                Assert.IsTrue(golem.Equipment.Add(10, Wearable()), "the wearable goes on the golem");
                return golem;
            }

            internal NpcCharacter Monster(int instance, float x)
            {
                var at = new Vector3(x, 0, 0);
                var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new StubItemBuilder())
                {
                    Playfield = _playfield,
                    Attackable = true,
                    Position = at,
                    SpawnHash = "GOLM",
                    MobTemplate = new MobTemplate { Hash = "GOLM" }
                };
                npc.Stats.Set(CharacterStat.Level, 150);
                npc.Stats.Set(CharacterStat.MaxHealth, 1000);
                npc.Stats.Set(CharacterStat.Health, 1000);
                npc.Stats.Set(CharacterStat.Side, 0);
                npc.SetWeapon(WeaponSlot.MainHand, new CharacterWeapon());
                _registry.Register(npc);
                _locality.RegisterDynel(npc);
                NpcBrain.Create(npc, at);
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
