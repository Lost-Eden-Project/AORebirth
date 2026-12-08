namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Monsters above level 220 (bug #889): the kill pool is Xp.json's KillAward at the victim's level plus its XP stat, and
/// Xp.json stopped at 220, so a level 230 monster paid only its own XP stat. The rows now run to 400; players still stop
/// at 220.
/// </summary>
[TestClass]
public sealed class KillXpAbove220Tests
{
    [TestMethod]
    public void EveryMonsterLevelUpTo400HasAKillAwardThatGrowsPast220()
    {
        var data = new GameDataStore(new Logger());

        int previous = 0;
        for (int level = 1; level <= 400; level++)
        {
            Assert.IsTrue(data.TryGetXpLevel(level, out XpLevelEntry entry), "Xp.json has no row for level " + level);
            Assert.IsTrue(entry.KillAward > 0, "level " + level + " pays no kill award");
            Assert.IsTrue(entry.FloorXp >= 0, "level " + level + " has a wrapped XP floor");
            if (level > 220)
                Assert.IsTrue(entry.KillAward > previous, "level " + level + " pays no more than level " + (level - 1));
            previous = entry.KillAward;
        }

        data.TryGetXpLevel(220, out XpLevelEntry at220);
        data.TryGetXpLevel(230, out XpLevelEntry at230);
        Assert.IsTrue(at230.KillAward > at220.KillAward);
    }

    [TestMethod]
    public void ALevel220PlayerStillGoesNoFurtherWithTheNewRows()
    {
        var data = new GameDataStore(new Logger());
        Assert.IsTrue(data.TryGetXpLevel(221, out _), "the runtime Xp.json has a level 221 row");
        Assert.IsTrue(data.TryGetXpLevel(220, out XpLevelEntry at220));
        Assert.IsTrue(data.TryGetXpLevel(200, out XpLevelEntry at200));
        int sk220Start = at220.FloorXp - at200.FloorXp;

        using var rig = new Rig(data, level: 220, sk: sk220Start + at220.NextLevelXp - 10, xp: at200.FloorXp);

        for (int kill = 0; kill < 50; kill++)
            rig.Player.AwardXp(500_000_000, XpSource.Kill);

        Assert.AreEqual(220, rig.Player.Stats.GetOrZero(CharacterStat.Level, StatDetail.Base));
        Assert.IsFalse(rig.Session.Sent.Exists(m => m is ShadowLevelMessage or NewLevelMessage), "no level is announced past 220");
    }

    sealed class Rig : IDisposable
    {
        internal readonly Player Player;
        internal readonly Session Session = new();
        readonly ServiceProvider _services;
        readonly Playfield _world = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
        readonly Logger _log = new();

        internal Rig(IGameData data, int level, int sk, int xp)
        {
            var items = new Items();
            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 4403 }, _log, items) { FirstName = "Shade" };
            Player.Inventory.Apply(new CharacterHydrationResult(), 4403, items);
            Player.Stats.Set(CharacterStat.Level, level);
            Player.Stats.Set(CharacterStat.XP, xp);
            Player.Stats.Set(CharacterStat.SK, sk, StatDetail.Base);
            Player.Stats.Set(CharacterStat.XPModifier, 0);
            Player.Stats.Set(CharacterStat.RegainXPPercentage, 0);
            Player.EnterOnline(Session);

            _services = new ServiceCollection()
                .AddSingleton(data)
                .AddSingleton(new GameplaySettings())
                .AddSingleton(new DynelRegistry())
                .AddSingleton(new ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality(4001, null))
                .BuildServiceProvider();
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = 4001 });
            Set(_world, "<MetaData>k__BackingField", new PlayfieldMetaData { UnknownV9A = PlayfieldEntryFlags.ShadowlandsMetaDataBit });
            Set(_world, "_serviceProvider", _services);
            Set(_world, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_logger", _log);
            Player.Playfield = _world;
        }

        public void Dispose() => _services.Dispose();

        static void Set(object target, string name, object value)
            => (target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new AssertFailedException("No field " + name)).SetValue(target, value);
    }

    sealed class Session : IZoneSession
    {
        internal readonly System.Collections.Generic.List<MessageBody> Sent = [];
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) => Sent.Add(body);
        public void Send(MessageBody body, int sender, int receiver) => Send(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    sealed class Logger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) => throw new AssertFailedException("ERROR " + message);
        public void Error(Exception exception, string message) => throw new AssertFailedException("ERROR " + message + " " + exception);
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Items : IItemBuilder
    {
        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null)
            => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };
        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
            => throw new NotSupportedException();
        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };
        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }
}
