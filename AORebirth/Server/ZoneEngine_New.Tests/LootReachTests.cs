namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Loot is opened and taken only from within the client's own use range (5 m between the bodies). A modified client could
/// use any corpse on the playfield by its identity: its credits were paid on opening, and items taken before the next
/// tick closed it.
/// </summary>
[TestClass]
public sealed class LootReachTests
{
    [TestMethod]
    [DataRow(1.0, true)]
    [DataRow(4.9, true)]
    [DataRow(40.0, false)]
    public void ACorpseOpensAndPaysOnlyWithinReach(double distance, bool opens)
    {
        var rig = new Rig(distance);

        bool opened = rig.Corpse.TryUse(rig.Player);

        Assert.AreEqual(opens, opened);
        Assert.AreEqual(opens, rig.Corpse.IsOpen);
        Assert.AreEqual(opens, rig.Corpse.WasOpened, "credits are paid when a corpse opens");
        Assert.AreEqual(opens, rig.Session.Sent.Any(), "a refused open sends no loot window");
    }

    [TestMethod]
    public void LootOpenedUpCloseCannotBeTakenFromAfar()
    {
        var rig = new Rig(2);
        Assert.IsTrue(rig.Corpse.TryUse(rig.Player));
        int handle = rig.Corpse.InventoryHandle;
        Assert.AreSame(rig.Corpse, InventoryMoveService.FindOpenLootByHandle(rig.Player, handle), "in reach it can be looted");

        rig.Player.Position = new Vector3(100, 10, 160);
        Assert.IsNull(InventoryMoveService.FindOpenLootByHandle(rig.Player, handle), "before the next tick closes it");

        rig.Player.Position = new Vector3(100, 10, 101);
        Assert.AreSame(rig.Corpse, InventoryMoveService.FindOpenLootByHandle(rig.Player, handle), "stepping back brings it back");
    }

    [TestMethod]
    public void LootCanAlwaysBeClosed()
    {
        var rig = new Rig(2);
        Assert.IsTrue(rig.Corpse.TryUse(rig.Player));
        rig.Player.Position = new Vector3(100, 10, 160);
        Assert.IsTrue(rig.Corpse.TryUse(rig.Player), "using open loot again closes it, from anywhere");
        Assert.IsFalse(rig.Corpse.IsOpen);
    }

    sealed class Rig
    {
        internal readonly Session Session = new();
        internal readonly Player Player;
        internal readonly Corpse Corpse;

        internal Rig(double distance)
        {
            var registry = new DynelRegistry();
            var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(playfield, value);
            Set("_serviceProvider", new ServiceCollection().AddSingleton(registry).BuildServiceProvider());
            Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set("_lifecycleSync", new System.Threading.Lock());

            var items = new StubItemBuilder();
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 1_000_200 }, items) { Name = "Thug" };
            npc.Position = new Vector3(100, 10, 100);
            Corpse = new Corpse(new Identity { Type = IdentityType.Corpse, Instance = 1_000_201 }, npc,
                new StubGameData(HashItemCatalog.Parse("{}"), allowMissingCatMesh: true)) { Playfield = playfield };
            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 9300 }, new StubLogger(), items) { FirstName = "Looter" };
            Player.Inventory.Apply(new CharacterHydrationResult(), 9300, items);
            Player.Playfield = playfield;
            Player.EnterOnline(Session);
            double bodies = Corpse.GetCollisionRadius() + Player.GetCollisionRadius();
            Player.Position = new Vector3(100, 10, 100 + distance + bodies);
            registry.Register(Player);
            registry.Register(Corpse);
            Session.Sent.Clear();
        }
    }

    sealed class Session : IZoneSession
    {
        internal readonly ConcurrentQueue<MessageBody> Sent = new();
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) => Sent.Enqueue(body);
        public void Send(MessageBody body, int sender, int receiver) => Sent.Enqueue(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }
}
