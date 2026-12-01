namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Core.GameData;
using AORebirth.Enums;
using AORebirth.Interfaces.Persistence.Shops;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Metrics;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Teams;
using ZoneEngine_New.Core.Trade;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// The server-wide event buff (Gameplay.json events.globalBuff): while the event runs, every player entering the world gets
/// the buff once. Driven the way a zone change runs: <see cref="SpawnService.ArriveFromTransfer"/> on the destination's
/// tick, then the client's reconnect (<see cref="SpawnService.CompletePendingReconnect"/>) once it has loaded. Real
/// playfield and items.dat from the runtime GameData (AO_REBIRTH_GAMEDATA_PATH): a plain buff drives the mechanics, and the
/// shipped nano 10000004 (Lost Eden's items.dat) is checked for its XP when present. Only the network and persistence are doubles.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class GlobalEventBuffTests
{
    /// <summary>The shipped event's nano: Lost Eden's items.dat has it, a dev items.dat may not.</summary>
    const int EventNano = 10000004;

    /// <summary>A plain items.dat buff (Engineer, 150628) that drives the mechanics on any GameData.</summary>
    const int TestBuff = 150628;
    const int RubiKa = 100;
    const int Elsewhere = 4582;

    static GameplaySettings Event(int nanoId = TestBuff, DateTime? startUtc = null, DateTime? endUtc = null) => new()
    {
        Events = new GameplayEvents { GlobalBuff = new GameplayGlobalBuff { NanoId = nanoId, StartUtc = startUtc, EndUtc = endUtc } }
    };

    [TestMethod]
    public void Entering_the_world_during_the_event_lands_the_buff()
    {
        using var w = new Rig(Event(endUtc: DateTime.UtcNow.AddDays(1)));
        Player player = w.Player(1);

        w.Enter(player, w.Playfield(RubiKa));

        Assert.AreEqual(1, player.Buffs.Count(b => b.Id == TestBuff), "the event buff is in NCU");
        Assert.AreEqual(SessionState.InPlay, w.SessionOf(player).State, "the zone-in completes");
    }

    [TestMethod]
    public void The_event_buff_raises_the_xp_modifier()
    {
        using var w = new Rig(Event(nanoId: EventNano));
        w.Require(EventNano);
        Player player = w.Player(9);
        int before = player.Stats.GetOrZero(CharacterStat.XPModifier);

        w.Enter(player, w.Playfield(RubiKa));

        Buff buff = player.Buffs.Single(b => b.Id == EventNano);
        Console.WriteLine("Event buff " + EventNano + " '" + buff.Name + "' duration " + buff.DurationCentiseconds
            + " cs, NCU " + buff.NcuCost + ": " + string.Join("; ", buff.ModifierSpells.Select(s =>
                (FunctionType)s.FunctionType + "(" + string.Join(",", Enumerable.Range(0, 3).Select(i => s.TryReadInt(i, out int v) ? v.ToString() : "-")) + ")")));
        Assert.IsTrue(player.Stats.GetOrZero(CharacterStat.XPModifier) > before, "the buff raises XPModifier (stat 319)");
    }

    [TestMethod]
    public void Entering_again_never_stacks_or_refreshes_the_buff()
    {
        using var w = new Rig(Event());
        Playfield rubiKa = w.Playfield(RubiKa), elsewhere = w.Playfield(Elsewhere);
        Player player = w.Player(2);
        w.Enter(player, rubiKa);
        Buff first = player.Buffs.Single(b => b.Id == TestBuff);
        DateTime expires = first.ExpiresAtUtc;

        w.Enter(player, elsewhere);
        w.Reconnect(player, elsewhere);
        w.Enter(player, rubiKa);

        Buff held = player.Buffs.Single(b => b.Id == TestBuff);
        Assert.AreSame(first, held, "the buff given first is the one still held");
        Assert.AreEqual(expires, held.ExpiresAtUtc, "zoning never resets its timer");
    }

    [TestMethod]
    public void A_buff_that_ran_out_is_given_again_on_the_next_entry()
    {
        using var w = new Rig(Event());
        Playfield rubiKa = w.Playfield(RubiKa);
        Player player = w.Player(3);
        w.Enter(player, rubiKa);
        Assert.AreEqual(BuffRemovalOutcome.Removed, player.TryRemoveBuff(TestBuff, BuffRemovalReason.Expired, out _));

        w.Enter(player, w.Playfield(Elsewhere));

        Assert.AreEqual(1, player.Buffs.Count(b => b.Id == TestBuff));
    }

    [TestMethod]
    public void A_reconnect_in_place_gives_the_buff_too()
    {
        using var w = new Rig(Event());
        Playfield rubiKa = w.Playfield(RubiKa);
        Player player = w.Player(4);
        w.Enter(player, rubiKa);
        Assert.AreEqual(BuffRemovalOutcome.Removed, player.TryRemoveBuff(TestBuff, BuffRemovalReason.Expired, out _));

        w.Reconnect(player, rubiKa);

        Assert.AreEqual(1, player.Buffs.Count(b => b.Id == TestBuff));
        Assert.AreEqual(SessionState.InPlay, w.SessionOf(player).State);
    }

    [TestMethod]
    public void After_the_end_no_one_gets_the_buff()
    {
        using var w = new Rig(Event(endUtc: DateTime.UtcNow.AddMinutes(-1)));
        Player player = w.Player(5);

        w.Enter(player, w.Playfield(RubiKa));

        Assert.IsFalse(player.Buffs.Any(b => b.Id == TestBuff));
        Assert.AreEqual(SessionState.InPlay, w.SessionOf(player).State);
    }

    [TestMethod]
    public void Before_the_start_no_one_gets_the_buff()
    {
        using var w = new Rig(Event(startUtc: DateTime.UtcNow.AddDays(1)));
        Player player = w.Player(6);

        w.Enter(player, w.Playfield(RubiKa));

        Assert.IsFalse(player.Buffs.Any(b => b.Id == TestBuff));
    }

    [TestMethod]
    public void No_nano_is_no_event()
    {
        using var w = new Rig(Event(nanoId: 0));
        Player player = w.Player(7);

        w.Enter(player, w.Playfield(RubiKa));

        Assert.AreEqual(0, player.Buffs.Count);
    }

    [TestMethod]
    public void A_nano_missing_from_the_catalog_never_blocks_the_zone_in()
    {
        using var w = new Rig(Event(nanoId: 999_999_999));
        Player player = w.Player(8);

        w.Enter(player, w.Playfield(RubiKa));

        Assert.AreEqual(SessionState.InPlay, w.SessionOf(player).State);
        Assert.AreEqual(0, player.Buffs.Count);
    }

    [TestMethod]
    public void The_active_window_has_an_inclusive_start_and_an_exclusive_end()
    {
        var start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var buff = new GameplayGlobalBuff { NanoId = EventNano, StartUtc = start, EndUtc = end };

        Assert.IsFalse(buff.IsActive(start.AddTicks(-1)));
        Assert.IsTrue(buff.IsActive(start));
        Assert.IsTrue(buff.IsActive(end.AddTicks(-1)));
        Assert.IsFalse(buff.IsActive(end));
        Assert.IsTrue(new GameplayGlobalBuff { NanoId = EventNano }.IsActive(DateTime.MaxValue), "no start or end: always on");
        Assert.IsFalse(new GameplayGlobalBuff().IsActive(start), "no nano: off");
    }

    [TestMethod]
    public void The_shipped_gameplay_config_runs_the_event_until_2027()
    {
        GameplaySettings settings = GameplaySettings.Load(RepoGameplayJson());
        GameplayGlobalBuff buff = settings.Events.GlobalBuff;

        Assert.AreEqual(EventNano, buff.NanoId);
        Assert.IsNull(buff.StartUtc);
        Assert.IsTrue(buff.IsActive(new DateTime(2026, 12, 31, 23, 59, 59, DateTimeKind.Utc)));
        Assert.IsFalse(buff.IsActive(new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc)), "ends at midnight UTC, January 1st 2027");
    }

    [TestMethod]
    public void An_end_before_the_start_fails_the_config_load()
    {
        string path = Path.Combine(Path.GetTempPath(), "global-buff-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, """
            {
              "schemaVersion": 1,
              "stuckLocation": { "playfield": 566, "x": 440, "y": 29, "z": 285 },
              "events": { "halloween": { "enabled": false },
                          "globalBuff": { "nanoId": 10000004, "startUtc": "2027-01-01T00:00:00Z", "endUtc": "2026-12-01T00:00:00Z" } }
            }
            """);
        try
        {
            Assert.ThrowsExactly<InvalidDataException>(() => GameplaySettings.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    static string RepoGameplayJson([CallerFilePath] string here = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "Config", GameplaySettings.ConfigFileName));

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static object Field(object target, string name)
        => typeof(Playfield).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    sealed class Rig : IDisposable
    {
        readonly Dictionary<Player, Session> _sessions = new();
        readonly ItemBuilder _items;

        internal PlayfieldManager Manager { get; }

        internal ItemTemplateCatalog Templates { get; }

        /// <summary>Inconclusive unless the runtime items.dat has <paramref name="nanoId"/> as a buff.</summary>
        internal void Require(int nanoId)
        {
            if (!Templates.TryGet(nanoId, out ItemTemplate nano) || !NanoSpell.From(nano).IsBuff)
                Assert.Inconclusive("The runtime items.dat lacks the buff " + nanoId + ".");
        }

        internal Rig(GameplaySettings gameplay)
        {
            var logger = new StubLogger();
            var data = new GameDataStore(logger);
            foreach (int id in new[] { RubiKa, Elsewhere })
            {
                if (!Directory.Exists(Path.Combine(data.RootPath, GameDataPaths.PlayfieldRelativeDirectory(id))))
                    Assert.Inconclusive("The runtime GameData at " + data.RootPath + " lacks playfield " + id + ".");
            }
            var templates = new ItemTemplateCatalog(data, logger);
            Templates = templates;
            Require(TestBuff);
            var ids = new InstanceIds();
            _items = new ItemBuilder(templates, ids, logger);
            PlayfieldManager? manager = null;
            var lazy = new Lazy<PlayfieldManager>(() => manager ?? throw new InvalidOperationException("The manager is not built yet."));
            var persistence = new Persistence();
            var flush = new InventoryFlushService(lazy, persistence, logger);
            var actions = new InventoryActionService(persistence, flush, ids, logger);
            var minter = new HashItemMinter(data, templates, _items);
            var teams = new TeamService(dispatchOnOwner: (player, action) => player.Playfield?.DispatchPlayerProjection(player, action));
            manager = new PlayfieldManager(logger, new MessageRouter([], logger), new PlayerHydrator(_items, data), data, _items, minter,
                new Inventory(), ids, new InventoryMoveService(logger, flush, actions), flush,
                new TradeService(logger, data, templates, minter, ids, flush, persistence), Blank<CharacterSnapshotService>(),
                new PlayfieldMetricsRegistry(), teams, templates, new Shops(), gameplay: gameplay, summons: new SummonService(lazy));
            Manager = manager;
        }

        internal Playfield Playfield(int id) => Manager.GetOrCreate(id);

        /// <summary>A level 60 player in play, on no playfield yet.</summary>
        internal Player Player(int id)
        {
            var session = new Session();
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new StubLogger(), _items)
            {
                FirstName = "Event" + id,
                Name = "Event" + id
            };
            player.LastName = "Tester";
            player.Inventory.Apply(new CharacterHydrationResult(), id, _items);
            // A spawnable character, as hydration leaves one: the reconnect checks its payload before it goes out.
            foreach (CharacterStat stat in CharacterHydrationValidator.RequiredSpawnStats)
                player.Stats.Set(stat, 100, StatDetail.Base);
            player.Stats.Set(CharacterStat.Flags, 0, StatDetail.Base);
            player.Stats.Set(CharacterStat.VisualFlags, 0, StatDetail.Base);
            player.Stats.Set(CharacterStat.Expansion, 0, StatDetail.Base);
            player.Stats.Set(CharacterStat.Breed, 1, StatDetail.Base);
            player.Stats.Set(CharacterStat.Sex, 1, StatDetail.Base);
            player.Stats.Set(CharacterStat.Race, 1, StatDetail.Base);
            player.Stats.Set(CharacterStat.Profession, 1, StatDetail.Base);
            player.Stats.Set(CharacterStat.Side, 1, StatDetail.Base);
            player.Stats.Set(CharacterStat.TitleLevel, 1, StatDetail.Base);
            player.Stats.Set(CharacterStat.HeadMesh, 40683, StatDetail.Base);
            player.Stats.Set(CharacterStat.MaxNCU, 1200, StatDetail.Base);
            player.Stats.Set(CharacterStat.Level, 60, StatDetail.Base);
            player.Stats.Set(CharacterStat.BodyDevelopment, 3000, StatDetail.Base);
            player.Rebase();
            player.Stats.Set(CharacterStat.MaxHealth, 20000);
            player.Stats.Set(CharacterStat.Health, 20000);
            player.Session = session;
            session.BindPlayer(player);
            Manager.RegisterPlayer(player);
            _sessions[player] = session;
            return player;
        }

        internal Session SessionOf(Player player) => _sessions[player];

        /// <summary>
        /// A zone change into <paramref name="destination"/>: the source lets go, the destination registers the player on
        /// its tick, then the client finishes loading and reconnects.
        /// </summary>
        internal void Enter(Player player, Playfield destination)
        {
            if (player.Playfield is Playfield source)
                OnTick(source, () => source.GetRequiredService<SpawnService>().LeaveForTransfer(player));
            Session session = SessionOf(player);
            session.State = SessionState.Loading;
            OnTick(destination, () => destination.GetRequiredService<SpawnService>()
                .ArriveFromTransfer(player, destination.SnapFeetToFloor(new Vector3(200, 10, 200))));
            Reconnect(player, destination);
        }

        /// <summary>The client connects (again) to the playfield the player is on.</summary>
        internal void Reconnect(Player player, Playfield playfield)
        {
            Session session = SessionOf(player);
            session.State = SessionState.Loading;
            OnTick(playfield, () => playfield.GetRequiredService<SpawnService>().CompletePendingReconnect(session,
                new PendingReconnectInboundItem { Session = session, CharacterId = player.Identity.Instance }));
        }

        static void OnTick(Playfield playfield, Action work)
        {
            lock ((Lock)Field(playfield, "_tickSync"))
                work();
        }

        public void Dispose()
        {
            foreach (Player player in _sessions.Keys)
            {
                player.Playfield?.GetService<DynelRegistry>()?.UnregisterExact(player);
                Manager.UnregisterPlayer(player);
            }
        }
    }

    sealed class Session : IZoneSession
    {
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing, AORebirth.Core.Vector.Quaternion heading) => false;
        public void SendIntrazoneTeleport(Vector3 landing, AORebirth.Core.Vector.Quaternion heading, int destinationKey) { }
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) { }
        public void Send(MessageBody body, int sender, int receiver) { }
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    /// <summary>The event buff writes nothing durable here; the character's save goes through its own lane.</summary>
    sealed class Persistence : ICharacterCoalesceCommit, IInventoryMutationPersistence, ITradePersistence
    {
        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks)
        {
            if (inserts.Count > 0)
                throw new AssertFailedException("The event buff grants no items.");
        }
        public void Persist(InventoryMutationBatch batch) => throw new AssertFailedException("The event buff moves no items.");
        public void Persist(TradePersistenceBatch batch) => throw new AssertFailedException("The event buff trades nothing.");
    }

    sealed class Shops : IShopDao
    {
        public IList<ShopVendorData> ListForPlayfield(int playfieldId) => [];
    }

    sealed class StubLogger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
        public void Error(Exception exception, string message) => throw new AssertFailedException(message, exception);
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Inventory : IInventoryRepository
    {
        public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int characterId) => [];
        public IReadOnlyList<ItemInstanceRecord> GetBankItems(int characterId) => [];
        public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int containerInstanceId) => [];
        public int LeaseInstanceIdBlock(int count) => throw new NotSupportedException();
        public ItemInstanceRecord Insert(ItemInstanceRecord item) => throw new AssertFailedException("The event buff grants no items.");
        public void UpdateLocation(int instanceId, int containerType, int containerInstance, int containerPlacement)
            => throw new AssertFailedException("The event buff moves no items.");
        public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> locations) => throw new AssertFailedException("The event buff moves no items.");
        public void PersistNewAndUpdateLocations(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates)
            => throw new AssertFailedException("The event buff grants no items.");
    }

    sealed class InstanceIds : IItemInstanceIdAllocator
    {
        int _next = 700000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }
}
