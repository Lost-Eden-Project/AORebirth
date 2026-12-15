namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections;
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
    /// Team request #152: Mitaar (Technomaster Sinuh, 6017) and the Xan 12-man (6015). The spirits' penalties are
    /// PlayfieldNano (CastOnPf) children that retail runs as each player's own cast; Alien Cocoon's Stun spares the Focus of
    /// Ire holder; a CastOnPf child lands only on players passing its ToUse; Sinuh's death places the Strange Alien Device;
    /// the towers' worn casts wait out their Interval and an OnWear one dies with its tower. Each test drives the engine's
    /// own path (the item use, the landing, the NPC death, the playfield tick's equipment-cast queue).
    /// </summary>
    [TestClass]
    public sealed class MitaarEncounterEngineTests
    {
        const int RedPenaltyItemId = 280471;
        const int NotumDisconnectId = 280468;
        const int CorruptedNcuId = 280469;
        const int OneWithTheSpiritsCastId = 280755;
        const int TreeId = 280470;
        const int RedBlessingId = 280472;
        const int FocusOfIreId = 280467;
        const int StrippedNanoId = 280999;

        const int GreenPenaltyItemId = 280491;
        const int GreenSpotId = 280492;
        const int AlienCocoonId = 280486;
        const int CocoonStunId = 257127;
        const int GreenBlessingId = 280493;

        const int SinuhWearableId = 280518;
        const int StrangeAlienDeviceId = 280520;

        const int TowerWearableId = 281038;
        const int NcuWipeId = 281039;
        const int NcuReconnectId = 281041;

        const int SpiritFamily = 36;

        // 1 + 3: the red penalty -------------------------------------------------------------------------------------

        [TestMethod]
        public void RedPenaltyRunsEachPlayersOwnCastNotTheSpirits()
        {
            using var world = new World();
            NpcCharacter spirit = world.Monster(1001, x: 0, family: SpiritFamily);
            Player tank = world.Player(11, x: 5);
            Player blessed = world.Player(12, x: 6);
            Player plain = world.Player(13, x: 7);
            Assert.IsTrue(world.Land(tank, tank, FocusOfIreId), "the tank holds Focus of Ire");
            Assert.IsTrue(world.Land(blessed, blessed, RedBlessingId), "one player stood on the red altar");

            Assert.IsTrue(world.Use(spirit, RedPenaltyItemId));

            Assert.IsTrue(plain.TryGetBuff(CorruptedNcuId, out _), "an unblessed player's NCU is corrupted");
            Assert.IsTrue(tank.TryGetBuff(CorruptedNcuId, out _), "so is the unblessed tank's");
            Assert.IsFalse(blessed.TryGetBuff(CorruptedNcuId, out _), "the blessed player's NCU remains intact");
            Assert.IsFalse(spirit.TryGetBuff(CorruptedNcuId, out _), "the spirit that used the penalty is never corrupted");
            Assert.IsTrue(tank.TryGetBuff(TreeId, out _), "the Focus of Ire holder becomes one with the spirits");
            Assert.IsFalse(plain.TryGetBuff(TreeId, out _), "nobody else does");
            Assert.IsFalse(blessed.TryGetBuff(TreeId, out _));
            Assert.IsFalse(spirit.TryGetBuff(TreeId, out _));
        }

        /// <summary>
        /// The control: the same nano cast straight from the spirit onto a player is the spirit's cast, so its Wearer rows
        /// stay with the spirit and never reach the player (its hostile Corrupted NCU on the spirit itself is refused).
        /// </summary>
        [TestMethod]
        public void OutsideAPlayfieldLandingWearerRowsStayWithTheCaster()
        {
            using var world = new World();
            NpcCharacter spirit = world.Monster(1001, x: 0, family: 0);
            Player tank = world.Player(11, x: 5);
            Player plain = world.Player(13, x: 7);
            Assert.IsTrue(world.Land(tank, tank, FocusOfIreId));

            Assert.IsTrue(world.Land(spirit, plain, NotumDisconnectId));

            Assert.IsFalse(plain.TryGetBuff(CorruptedNcuId, out _), "a normal cast's Wearer row is not its target's");
            Assert.IsTrue(tank.TryGetBuff(TreeId, out _), "its Wearer CastOnPf runs from the spirit (family 0 here)");
        }

        // 2: a criteria-gated Stun ----------------------------------------------------------------------------------

        [TestMethod]
        public void CocoonStunSparesTheFocusOfIreHolderOnly()
        {
            using var world = new World();
            NpcCharacter spirit = world.Monster(1001, x: 0, family: SpiritFamily);
            Player tank = world.Player(11, x: 5);
            Player plain = world.Player(13, x: 7);
            Assert.IsTrue(world.Land(tank, tank, FocusOfIreId));

            Assert.IsTrue(world.Land(spirit, tank, CocoonStunId), "the stun buff lands on the tank");
            Assert.IsTrue(world.Land(spirit, plain, CocoonStunId), "and on the other player");

            Assert.IsFalse(tank.IsStunned, "Stun() if HasNotRunningNano Focus of Ire: the tank keeps fighting");
            Assert.IsTrue(plain.IsStunned, "the other player is held");
            Assert.IsTrue(plain.IsRooted);

            Assert.IsTrue(NanoRuntime.StripBuff(tank, FocusOfIreId), "the tank loses Focus of Ire");
            Assert.IsTrue(tank.IsStunned, "and the cocoon's stun now holds it");
        }

        // 3: CastOnPf reads its child's ToUse on each player ---------------------------------------------------------

        [TestMethod]
        public void MissedGreenCocoonsEachUnblessedNonTankPlayerOnce()
        {
            using var world = new World();
            NpcCharacter spirit = world.Monster(1001, x: 0, family: SpiritFamily);
            Player tank = world.Player(11, x: 5);
            Player blessed = world.Player(12, x: 6);
            Player first = world.Player(13, x: 7);
            Player second = world.Player(14, x: 8);
            Assert.IsTrue(world.Land(tank, tank, FocusOfIreId));
            Assert.IsTrue(world.Land(blessed, blessed, GreenBlessingId));

            Assert.IsTrue(world.Use(spirit, GreenPenaltyItemId));

            // Two unblessed non-tank players cast the cocoon on the playfield; each copy hits 100 when it lands.
            Assert.AreEqual(900, first.Stats.Get(CharacterStat.Health), "cocooned once, not once per caster");
            Assert.AreEqual(900, second.Stats.Get(CharacterStat.Health));
            Assert.AreEqual(900, blessed.Stats.Get(CharacterStat.Health), "the blessed player casts none but is caught");
            Assert.AreEqual(1000, tank.Stats.Get(CharacterStat.Health), "the Focus of Ire holder is never cocooned");
            Assert.IsTrue(first.TryGetBuff(CocoonStunId, out _));
            Assert.IsFalse(tank.TryGetBuff(CocoonStunId, out _));
            Assert.IsFalse(spirit.TryGetBuff(CocoonStunId, out _));
        }

        // 4: Sinuh's death places the Strange Alien Device ----------------------------------------------------------

        [TestMethod]
        public void SinuhsDeathPlacesTheDeviceAtItsPlayfieldPositionAndNobodyCanTakeIt()
        {
            using var world = new World();
            NpcCharacter sinuh = world.Monster(1001, x: 40, family: SpiritFamily);
            Assert.IsTrue(sinuh.Equipment.Add(10, world.Wearable(SinuhWearableId)), "MITAAR_BOSS goes on Sinuh");
            Player killer = world.Player(11, x: 45);

            sinuh.OnDeath(killer);

            List<WorldItem> devices = world.WorldItems(StrangeAlienDeviceId);
            Assert.AreEqual(1, devices.Count, "one device per death");
            WorldItem device = devices[0];
            Assert.AreEqual(100f, device.Position.xf, 0.01f);
            Assert.AreEqual(12f, device.Position.yf, 0.01f);
            Assert.AreEqual(110f, device.Position.zf, 0.01f, "Flags 4: Rel is the playfield position, not an offset");
            Assert.IsTrue(device.ExpiresAtUtc > DateTime.UtcNow.AddDays(30), "its TimeExist keeps it for the whole run");
            Assert.IsFalse(device.CanBePickedUpBy(killer), "the exit stays where it is: no player carries it away");

            sinuh.OnDeath(killer);
            Assert.AreEqual(1, world.WorldItems(StrangeAlienDeviceId).Count, "a second death call places nothing more");
        }

        // 5: the towers' worn casts keep their Interval -------------------------------------------------------------

        [TestMethod]
        public void TowerWipeWaitsItsIntervalThenLandsOnEveryPlayer()
        {
            using var world = new World();
            NpcCharacter tower = world.Monster(1001, x: 0, family: SpiritFamily);
            Assert.IsTrue(tower.Equipment.Add(10, world.Wearable(TowerWearableId)));
            Player player = world.Player(11, x: 30);
            long spawnedAt = Environment.TickCount64;

            world.Wear(tower);

            Assert.IsFalse(player.TryGetBuff(NcuWipeId, out _), "Interval 400: nothing lands as the tower appears");
            world.Spawns.RunDueEquipmentCasts(spawnedAt + 3_900);
            Assert.IsFalse(player.TryGetBuff(NcuWipeId, out _), "still nothing just under 4 s in");
            world.Spawns.RunDueEquipmentCasts(spawnedAt + 60_000);
            Assert.IsTrue(player.TryGetBuff(NcuWipeId, out _), "the wipe lands once its 4 s are up");
        }

        [TestMethod]
        public void KillingTheTowerInTimeCancelsTheWipeAndRunsItsDeathCast()
        {
            using var world = new World();
            NpcCharacter tower = world.Monster(1001, x: 0, family: SpiritFamily);
            Assert.IsTrue(tower.Equipment.Add(10, world.Wearable(TowerWearableId)));
            Player player = world.Player(11, x: 30);
            long spawnedAt = Environment.TickCount64;
            world.Wear(tower);

            tower.OnDeath(player);

            Assert.IsFalse(player.TryGetBuff(NcuReconnectId, out _), "Interval 10: the death cast waits its 0.1 s too");
            world.Spawns.RunDueEquipmentCasts(spawnedAt + 60_000);
            Assert.IsTrue(player.TryGetBuff(NcuReconnectId, out _), "the dead tower's reconnect reaches the player");
            Assert.IsFalse(player.TryGetBuff(NcuWipeId, out _), "the wipe died with its tower");
            world.Spawns.RunDueEquipmentCasts(spawnedAt + 120_000);
            Assert.IsFalse(player.TryGetBuff(NcuWipeId, out _), "and never comes later");
        }

        // Catalog ----------------------------------------------------------------------------------------------------

        static StubItemBuilder Catalog()
        {
            ItemRequirement Has(int nano) => new() { Operator = (int)Operator.HasRunningNano, Value = nano };
            ItemRequirement HasNot(int nano) => new() { Operator = (int)Operator.HasNotRunningNano, Value = nano };
            ItemRequirement IsPlayerFamily() => new() { StatNumber = (int)CharacterStat.NPCFamily, Operator = (int)Operator.EqualTo, Value = 0 };
            ItemRequirement And() => new() { Operator = (int)Operator.And };

            return new StubItemBuilder()
                .Add(Item(RedPenaltyItemId, "Xan Spirit Red Penalty", Row(FunctionType.PlayfieldNano, ItemTarget.Wearer, [NotumDisconnectId])))
                // Mixed ApplyOn, as 280468: a Target Remove, then Wearer rows read on the player it lands on.
                .Add(Nano(NotumDisconnectId, "Notum Disconnect", NanoFlags.IsHostile, 0, duration: 0, toUse: [],
                    Row(FunctionType.RemoveNano, ItemTarget.Target, [StrippedNanoId]),
                    Row(FunctionType.CastNano, ItemTarget.Wearer, [CorruptedNcuId], HasNot(RedBlessingId), IsPlayerFamily(), And()),
                    Row(FunctionType.PlayfieldNano, ItemTarget.Wearer, [OneWithTheSpiritsCastId], IsPlayerFamily())))
                .Add(Nano(CorruptedNcuId, "Corrupted NCU", NanoFlags.IsHostile | NanoFlags.IsBuff, 0, duration: 1_800_000, toUse: []))
                .Add(Nano(OneWithTheSpiritsCastId, "One With The Spirits", 0, 0, duration: 0, toUse: [Has(FocusOfIreId)],
                    Row(FunctionType.CastNano, ItemTarget.Wearer, [TreeId])))
                .Add(Nano(TreeId, "One With The Spirits (tree)", NanoFlags.IsBuff, CanFlags.ApplyOnSelf, duration: 1_800_000, toUse: []))
                .Add(Nano(RedBlessingId, "Blessing of the red spirit", NanoFlags.IsBuff, CanFlags.ApplyOnSelf, duration: 1_800_000, toUse: []))
                .Add(Nano(GreenBlessingId, "Blessing of the green spirit", NanoFlags.IsBuff, CanFlags.ApplyOnSelf, duration: 1_800_000, toUse: []))
                .Add(Nano(FocusOfIreId, "Focus of Ire", NanoFlags.IsBuff, CanFlags.ApplyOnSelf, duration: 1_800_000, toUse: []))
                .Add(Item(GreenPenaltyItemId, "Xan Spirit Green Penalty", Row(FunctionType.PlayfieldNano, ItemTarget.Wearer, [GreenSpotId])))
                .Add(Nano(GreenSpotId, "Green Spot", 0, 0, duration: 0, toUse: [],
                    Row(FunctionType.PlayfieldNano, ItemTarget.Wearer, [AlienCocoonId], HasNot(FocusOfIreId), HasNot(GreenBlessingId), And())))
                .Add(Nano(AlienCocoonId, "Alien Cocoon", NanoFlags.IsHostile, 0, duration: 0,
                    toUse: [HasNot(CocoonStunId), HasNot(FocusOfIreId), And()],
                    Row(FunctionType.Hit, ItemTarget.Wearer, [(int)CharacterStat.Health, -100, -100, 0]),
                    Row(FunctionType.CastNano, ItemTarget.Wearer, [CocoonStunId])))
                .Add(Nano(CocoonStunId, "Alien Cocoon (stun)", NanoFlags.IsHostile | NanoFlags.IsBuff, 0, duration: 1_800_000, toUse: [],
                    Row(FunctionType.Stun, ItemTarget.Wearer, [], HasNot(FocusOfIreId))))
                .Add(Nano(NcuWipeId, "Notum Disconnect (tower)", NanoFlags.IsBuff, CanFlags.ApplyOnSelf, duration: 1_800_000, toUse: []))
                .Add(Nano(NcuReconnectId, "Notum Reconnect", NanoFlags.IsBuff, CanFlags.ApplyOnSelf, duration: 1_800_000, toUse: []));
        }

        static ItemSpell Row(FunctionType function, ItemTarget target, object[] arguments, params ItemRequirement[] criteria)
            => new()
            {
                FunctionType = (int)function,
                Target = (int)target,
                TickCount = 1,
                Arguments = [.. arguments],
                Requirements = [.. criteria],
            };

        static ItemSpell Delayed(ItemSpell row, uint intervalCentiseconds)
        {
            row.TickInterval = intervalCentiseconds;
            return row;
        }

        static ItemTemplate Item(int id, string name, params ItemSpell[] onUse)
            => new()
            {
                Id = id,
                Name = name,
                Quality = 1,
                Stats = new Dictionary<CharacterStat, int>(),
                SpellList = new Dictionary<EventType, List<ItemSpell>> { [EventType.OnUse] = [.. onUse] },
            };

        static ItemTemplate Nano(int id, string name, NanoFlags flags, CanFlags can, int duration, ItemRequirement[] toUse,
            params ItemSpell[] onUse)
            => new()
            {
                Id = id,
                Name = name,
                Quality = 1,
                Flags = (int)flags,
                CanCancel = true,
                Stats = new Dictionary<CharacterStat, int>
                {
                    [CharacterStat.TimeExist] = duration,
                    [CharacterStat.Level] = 1,
                    [CharacterStat.Can] = unchecked((int)can),
                },
                Actions = toUse.Length == 0
                    ? []
                    : [new ItemAction { ActionType = (int)ActionType.ToUse, Requirements = [.. toUse] }],
                SpellList = onUse.Length == 0
                    ? new Dictionary<EventType, List<ItemSpell>>()
                    : new Dictionary<EventType, List<ItemSpell>> { [EventType.OnUse] = [.. onUse] },
            };

        /// <summary>The engine-side rig: a registry-backed playfield with a SpawnService for the item queues.</summary>
        sealed class World : IDisposable
        {
            const int PlayfieldId = 6017;

            readonly string _root = Path.Combine(Path.GetTempPath(), "aorebirth-mitaar-" + Guid.NewGuid().ToString("N"));
            readonly DynelRegistry _registry = new();
            readonly PlayfieldLocality _locality = new(PlayfieldId, null);
            readonly ServiceProvider _services;
            readonly Playfield _playfield;
            readonly StubItemBuilder _items = Catalog();

            internal SpawnService Spawns { get; }

            internal World()
            {
                Directory.CreateDirectory(_root);
                GameplaySettings shipped = GameplaySettings.Load(Path.Combine(FindRepositoryRoot(), "AORebirth", "Config", "Gameplay.json"));
                var gameData = new StubGameData(HashItemCatalog.Parse("""{ "SRAD": { "Templates": [280520] } }"""), rootPath: _root);
                var templates = new StubCatalog().Add(StrangeAlienDeviceId, 1);
                _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                Spawns = (SpawnService)RuntimeHelpers.GetUninitializedObject(typeof(SpawnService));
                SetField(Spawns, "_registry", _registry);
                SetField(Spawns, "_playfield", _playfield);
                SetField(Spawns, "_items", _items);
                SetField(Spawns, "_logger", new StubLogger());
                SetField(Spawns, "_gameData", gameData);
                FillCollections(Spawns);
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(_locality)
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton<IGameData>(gameData)
                    .AddSingleton(shipped)
                    .AddSingleton<IItemBuilder>(_items)
                    .AddSingleton<IInventoryRepository>(new NullInventory())
                    .AddSingleton(new HashItemMinter(gameData, templates, _items))
                    .AddSingleton(MoveService())
                    .AddSingleton(Spawns)
                    .BuildServiceProvider();
                SetField(_playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                SetField(_playfield, "_serviceProvider", _services);
                SetField(_playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                SetField(_playfield, "_lifecycleSync", new System.Threading.Lock());
                SetField(_playfield, "<FightModes>k__BackingField", DistrictFightModes.None);
            }

            /// <summary>Gives every collection field the SpawnService constructor would have made an empty one.</summary>
            static void FillCollections(SpawnService service)
            {
                for (Type? type = typeof(SpawnService); type != null; type = type.BaseType)
                {
                    foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic))
                    {
                        if (field.GetValue(service) != null || !field.FieldType.IsGenericType
                            || !typeof(IEnumerable).IsAssignableFrom(field.FieldType) || field.FieldType.IsInterface
                            || field.FieldType.GetConstructor(Type.EmptyTypes) == null)
                            continue;
                        field.SetValue(service, Activator.CreateInstance(field.FieldType));
                    }
                }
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

            static void SetField(object target, string field, object value)
            {
                for (Type? type = target.GetType(); type != null; type = type.BaseType)
                {
                    FieldInfo? info = type.GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
                    if (info != null)
                    {
                        info.SetValue(target, value);
                        return;
                    }
                }

                throw new MissingFieldException(target.GetType().Name, field);
            }

            internal bool Land(Character source, Character target, int nanoId)
                => NanoRuntime.TryApplyImmediate(source, target, nanoId, _items, _services.GetRequiredService<IInventoryRepository>(),
                    DateTime.UtcNow);

            /// <summary>The NPC uses the item, as its script's or brain's item use runs its OnUse.</summary>
            internal bool Use(Character user, int itemId)
                => _items.CreateTemplate(itemId, itemId, 1).ExecuteOnUseSpells(user, _services.GetRequiredService<IInventoryRepository>(), _items);

            /// <summary>The spawn's wear casts, as SpawnService.SpawnMob runs them.</summary>
            internal void Wear(NpcCharacter npc)
                => WearCastNano.ApplyContainer(npc, npc.Equipment, includeWield: true, _items,
                    _services.GetRequiredService<IInventoryRepository>());

            internal Item Wearable(int id)
            {
                Dictionary<EventType, List<ItemSpell>> events = id switch
                {
                    SinuhWearableId => new()
                    {
                        [EventType.OnTerminate] =
                        [
                            Row(FunctionType.SpawnItem, ItemTarget.Wearer, ["SRAD", 1, 0, 21474836, 4, 100, 12, 110]),
                        ],
                    },
                    TowerWearableId => new()
                    {
                        [EventType.OnWear] = [Delayed(Row(FunctionType.PlayfieldNano, ItemTarget.Wearer, [NcuWipeId]), 400)],
                        [EventType.OnTerminate] = [Delayed(Row(FunctionType.PlayfieldNano, ItemTarget.Wearer, [NcuReconnectId]), 10)],
                    },
                    _ => throw new ArgumentOutOfRangeException(nameof(id)),
                };

                return new Item
                {
                    InstanceId = 0,
                    LowId = id,
                    HighId = id,
                    Quality = 1,
                    StackCount = 1,
                    Source = ItemSource.Command,
                    Definition = new ItemTemplate
                    {
                        Id = id,
                        Name = "Wearable " + id,
                        Quality = 1,
                        Stats = new Dictionary<CharacterStat, int>(),
                        SpellList = events,
                    },
                };
            }

            internal List<WorldItem> WorldItems(int templateId)
            {
                var found = new List<WorldItem>();
                foreach (Dynel dynel in _registry.Dynels())
                {
                    if (dynel is WorldItem item && item.LowId == templateId && ReferenceEquals(item.Playfield, _playfield))
                        found.Add(item);
                }

                return found;
            }

            internal NpcCharacter Monster(int instance, float x, int family)
            {
                var at = new Vector3(x, 0, 0);
                var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new StubItemBuilder())
                {
                    Playfield = _playfield,
                    Attackable = true,
                    Position = at,
                    SpawnHash = "XSRX",
                    MobTemplate = new MobTemplate { Hash = "XSRX" }
                };
                npc.Stats.Set(CharacterStat.Level, 150);
                npc.Stats.Set(CharacterStat.MaxHealth, 1000);
                npc.Stats.Set(CharacterStat.Health, 1000);
                npc.Stats.Set(CharacterStat.Side, 0);
                npc.Stats.Set(CharacterStat.NPCFamily, family);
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
                player.Stats.Set(CharacterStat.NPCFamily, 0);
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
