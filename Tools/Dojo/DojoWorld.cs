namespace Dojo;

using System.Reflection;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Metrics;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Teams;
using ZoneEngine_New.Core.Trade;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// One real playfield, built by the real <see cref="PlayfieldManager"/> from the runtime GameData and running on its own
/// heartbeat, with the network and persistence replaced. A hidden observer keeps the cells around the scene hot, so the
/// playfield's own spawn system fills them; scenario work runs on the playfield's tick lock, as the engine's does.
/// </summary>
sealed class DojoWorld : IDisposable
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    readonly List<Player> _players = new();
    int _nextPlayerId = 990000;

    DojoWorld(PlayfieldManager manager, Playfield playfield, IGameData data, IItemTemplateCatalog templates, IItemBuilder items,
        GameplaySettings gameplay, string gameplayPath, DojoLogger logger)
    {
        Manager = manager;
        Playfield = playfield;
        Data = data;
        Templates = templates;
        Items = items;
        Gameplay = gameplay;
        GameplayPath = gameplayPath;
        Logger = logger;
    }

    public PlayfieldManager Manager { get; }
    public Playfield Playfield { get; }
    public IGameData Data { get; }
    public IItemTemplateCatalog Templates { get; }
    public IItemBuilder Items { get; }
    public GameplaySettings Gameplay { get; }
    public string GameplayPath { get; }
    public DojoLogger Logger { get; }
    public IInventoryRepository Inventory { get; } = new NoInventory();

    public DynelRegistry Registry => Playfield.GetRequiredService<DynelRegistry>();
    public HashSpawnSystem Spawns => Playfield.GetRequiredService<HashSpawnSystem>();

    /// <summary>Builds <paramref name="playfieldId"/> as the engine does, with Gameplay.json from beside the GameData unless given.</summary>
    public static DojoWorld Open(int playfieldId, string? gameplayPath, bool verbose)
    {
        var logger = new DojoLogger(verbose);
        var data = new GameDataStore(logger);
        if (!Directory.Exists(Path.Combine(data.RootPath, GameDataPaths.PlayfieldRelativeDirectory(playfieldId))))
            throw new DojoException("The runtime GameData at " + data.RootPath + " has no playfield " + playfieldId
                + ". Set AO_REBIRTH_GAMEDATA_PATH to the private GameData.");

        string path = Path.GetFullPath(gameplayPath ?? GameplaySettings.ResolvePath(data.RootPath));
        GameplaySettings gameplay = GameplaySettings.Load(path);
        var templates = new ItemTemplateCatalog(data, logger);
        var ids = new MemoryInstanceIds();
        var items = new ItemBuilder(templates, ids, logger);
        PlayfieldManager? manager = null;
        var lazy = new Lazy<PlayfieldManager>(() => manager ?? throw new InvalidOperationException("The manager is not built yet."));
        var persistence = new NoPersistence();
        var flush = new InventoryFlushService(lazy, persistence, logger);
        var actions = new InventoryActionService(persistence, flush, ids, logger);
        var minter = new HashItemMinter(data, templates, items);
        var teams = new TeamService(dispatchOnOwner: (player, action) => player.Playfield?.DispatchPlayerProjection(player, action));
        manager = new PlayfieldManager(logger, new MessageRouter([], logger), new PlayerHydrator(items, data), data, items, minter,
            new NoInventory(), ids, new InventoryMoveService(logger, flush, actions), flush,
            new TradeService(logger, data, templates, minter, ids, flush, persistence),
            new CharacterSnapshotService(NoOpRepository.Create<ICharacterRepository>(), NoOpRepository.Create<IStatRepository>(), logger),
            new PlayfieldMetricsRegistry(), teams, templates, new NoShops(), gameplay: gameplay);
        Playfield playfield = manager.GetOrCreate(playfieldId);
        return new DojoWorld(manager, playfield, data, templates, items, gameplay, path, logger);
    }

    /// <summary>Runs <paramref name="work"/> on the playfield's tick, between two heartbeats.</summary>
    public T OnTick<T>(Func<T> work)
    {
        var sync = (Lock)typeof(Playfield).GetField("_tickSync", Private)!.GetValue(Playfield)!;
        lock (sync)
            return work();
    }

    public void OnTick(Action work) => OnTick(() => { work(); return 0; });

    /// <summary>A player in play at <paramref name="at"/>, standing on the floor there.</summary>
    public Player AddPlayer(string name, Vector3 at, int level, int side, bool hidden)
    {
        int id = Interlocked.Increment(ref _nextPlayerId);
        var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, Logger, Items)
        {
            FirstName = name,
            Name = name
        };
        player.LastName = "Dojo";
        player.Inventory.Apply(new CharacterHydrationResult(), id, Items);
        player.Stats.Set(CharacterStat.Level, level);
        player.Stats.Set(CharacterStat.Side, side);
        player.Stats.Set(CharacterStat.MaxHealth, 1_000_000);
        player.Stats.Set(CharacterStat.Health, 1_000_000);
        var session = new DojoSession();
        player.Session = session;
        session.BindPlayer(player);
        player.HiddenFromPlayers = hidden;
        OnTick(() =>
        {
            player.Playfield = Playfield;
            Manager.RegisterPlayer(player);
            Registry.Register(player);
            Playfield.GetRequiredService<PlayfieldLocality>().RegisterDynel(player);
            Stand(player, at);
        });
        _players.Add(player);
        return player;
    }

    /// <summary>Places the player and lets its motor settle onto the floor there. Tick only.</summary>
    public void Stand(Player player, Vector3 at)
    {
        Playfield.RequireTick();
        player.Motor.Warp(Playfield.SnapFeetToFloor(at));
        for (int i = 0; i < 40 && player.Motor.IsFalling; i++)
            player.Motor.Tick(0.05);
    }

    /// <summary>Living NPCs within <paramref name="radius"/> m (flat) of <paramref name="at"/>, nearest first. Tick only.</summary>
    public List<NpcCharacter> NpcsNear(Vector3 at, float radius)
    {
        Playfield.RequireTick();
        var found = new List<(double Distance, NpcCharacter Npc)>();
        foreach (Dynel dynel in Registry.Dynels())
        {
            if (dynel is not NpcCharacter { IsDead: false } npc || npc.PetOwner != null)
                continue;
            double distance = Flat(npc.Position, at);
            if (distance <= radius)
                found.Add((distance, npc));
        }

        found.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        return found.ConvertAll(entry => entry.Npc);
    }

    /// <summary>
    /// Waits for the spawn system to fill the cells around <paramref name="at"/>: until the NPC count within
    /// <paramref name="radius"/> holds still for two seconds, or <paramref name="timeout"/> passes.
    /// </summary>
    public int WaitForSpawns(Vector3 at, float radius, TimeSpan timeout)
    {
        DateTime until = DateTime.UtcNow + timeout;
        int last = -1;
        DateTime steadySince = DateTime.UtcNow;
        while (DateTime.UtcNow < until)
        {
            int count = OnTick(() => NpcsNear(at, radius).Count);
            if (count != last)
            {
                last = count;
                steadySince = DateTime.UtcNow;
            }
            else if (count > 0 && DateTime.UtcNow - steadySince >= TimeSpan.FromSeconds(2))
                return count;

            Thread.Sleep(200);
        }

        return Math.Max(0, last);
    }

    /// <summary>The spawn point AssistanceRadius behind <paramref name="npc"/>; null when no spawn point owns it.</summary>
    public int? AssistanceRadius(NpcCharacter npc)
        => Spawns.TryGetSpawnPoint(npc, out HashSpawnPoint point) ? Math.Max(0, point.Source.AssistanceRadius) : null;

    /// <summary>
    /// Every NPC within <paramref name="radius"/> of <paramref name="at"/> is despawned and its point spawned again now,
    /// as GM <c>.npc respawn</c> does: a fresh camp with no hate, re-rolled where each point scatters it. NPCs no point
    /// respawns only have their hate cleared. Tick only.
    /// </summary>
    public void ResetCamp(Vector3 at, float radius)
    {
        foreach (NpcCharacter npc in NpcsNear(at, radius))
        {
            if (npc.IsDead)
                continue;
            if (!Spawns.TryRespawnNow(npc))
                npc.Brain?.ClearHate();
        }
    }

    public static double Flat(Vector3 a, Vector3 b)
    {
        double dx = a.x - b.x, dz = a.z - b.z;
        return Math.Sqrt(dx * dx + dz * dz);
    }

    /// <summary>Takes <paramref name="player"/> out of play. Tick only.</summary>
    public void RemovePlayer(Player player)
    {
        Playfield.RequireTick();
        player.HiddenFromPlayers = false;
        Playfield.GetService<PlayfieldLocality>()?.UnregisterDynel(player);
        Registry.UnregisterExact(player);
        Manager.UnregisterPlayer(player);
        _players.Remove(player);
    }

    public void Dispose()
    {
        foreach (Player player in _players.ToArray())
            OnTick(() => RemovePlayer(player));
    }
}

sealed class DojoException(string message) : Exception(message);
