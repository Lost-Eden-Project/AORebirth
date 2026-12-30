namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.CompilerServices;

    using AORebirth.World.Pathfinding;

    using LostEden.Protocol.GameData;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Pets;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.Trade;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>A bare playfield with the runtime GameData, its real items, and the engine's own spawn and pet services.</summary>
    internal sealed class RealDataZone : IDisposable
    {
        /// <summary>Read once for all tests: the templates and items are never changed by a zone.</summary>
        static readonly Lazy<(GameDataStore Data, ItemTemplateCatalog Catalog)> Runtime = new(() =>
        {
            var data = new GameDataStore(new StubLogger());
            return (data, new ItemTemplateCatalog(data, new StubLogger()));
        });

        readonly DynelRegistry _registry = new();
        readonly ServiceProvider _services;

        internal RealDataZone(int playfieldId, NavMeshPathfinder? pathfinder = null)
        {
            var logger = new StubLogger();
            (Data, ItemTemplateCatalog catalog) = Runtime.Value;
            Items = new ItemBuilder(catalog, new StubInstanceIdAllocator(), logger);
            Playfield? playfield = null;
            var locality = new PlayfieldLocality(playfieldId, null);
            _services = new ServiceCollection()
                .AddSingleton(_registry)
                .AddSingleton(locality)
                .AddSingleton<IGameData>(Data)
                .AddSingleton(new WorldSimulationAccess())
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .AddSingleton<IItemBuilder>(Items)
                .AddSingleton<IItemTemplateCatalog>(catalog)
                .AddSingleton(new GameplaySettings())
                .AddSingleton(IdleMoves())
                .AddSingleton(_ => new NpcContentActivationService(playfield!, _registry, locality, Items, catalog, Data))
                .AddSingleton(_ => new PetService(playfield!, Data, logger))
                .AddSingleton(services => new SpawnService(services, _registry, logger, playfield!, Blank<PlayfieldManager>(), Data,
                    Items, new HashItemMinter(Data, catalog, Items), Blank<InventoryFlushService>(), Blank<TradeService>(),
                    Blank<CharacterSnapshotService>()))
                .BuildServiceProvider();
            Playfield = playfield = BarePlayfield.Create(playfieldId, _services);
            if (pathfinder != null)
                typeof(Playfield).GetField("_pathfinder", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(playfield, pathfinder);
        }

        internal GameDataStore Data { get; }

        internal IItemBuilder Items { get; }

        internal Playfield Playfield { get; }

        internal PetService Pets => _services.GetRequiredService<PetService>();

        internal IEnumerable<NpcCharacter> Npcs => _registry.Dynels().OfType<NpcCharacter>();

        internal Player Player(int level)
        {
            Player player = TestWorld.CreatePlayer(1, "Owner");
            player.Playfield = Playfield;
            player.Position = new Vector3(0, 0, 0);
            player.Stats.Set(CharacterStat.Level, level);
            player.Stats.Set(CharacterStat.MaxHealth, 20000);
            player.Stats.Set(CharacterStat.Health, 20000);
            var session = new RecordingZoneSession { State = SessionState.InPlay };
            session.BindPlayer(player);
            player.Session = session;
            _registry.Register(player);
            return player;
        }

        internal NpcCharacter Npc(string hash, int level, Vector3 at)
        {
            if (!Data.TryResolveMobTemplate(hash, level, out MobTemplate template))
                Assert.Inconclusive("The runtime GameData has no " + hash + " (set AO_REBIRTH_GAMEDATA_PATH).");
            return _services.GetRequiredService<SpawnService>().SpawnMob(template, at,
                new AORebirth.Core.Vector.Quaternion(0, 1, 0, 0), level, SpawnSource.Summoned, spawnHash: hash);
        }

        public void Dispose() => _services.Dispose();

        /// <summary>The engine's own, with nothing under way: a death or despawn interrupts it.</summary>
        static InventoryMoveService IdleMoves()
        {
            const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
            var moves = Blank<InventoryMoveService>();
            typeof(InventoryMoveService).GetField("_gate", Private)!.SetValue(moves, new object());
            FieldInfo pending = typeof(InventoryMoveService).GetField("_pending", Private)!;
            pending.SetValue(moves, Activator.CreateInstance(pending.FieldType));
            return moves;
        }

        static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    }
}
