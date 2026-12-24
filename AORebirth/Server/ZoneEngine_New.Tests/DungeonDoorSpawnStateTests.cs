namespace ZoneEngine_New.Tests
{
    using System.Collections.Generic;
    using System.Linq;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using N3Lite;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Bug 1167: a mission door that spawned open (DungeonDoorStyles OpenChancePercent) was open on the server, so
    /// aliens behind it saw and attacked the player, while the client drew it shut: the full spawn alone does not open
    /// the client's door. Every client that receives the door must be told its state with a DoorStatusUpdate, as retail
    /// does at zone-in.
    /// </summary>
    [TestClass]
    public sealed class DungeonDoorSpawnStateTests
    {
        // Alien Mothership door 262487's collision sphere (DynelCollision.json).
        const float Radius = 2.00725f;
        const float CenterY = 0f;
        const float DoorwayHeight = 6f;

        static Door AddDoor(TriggerTestWorld f, int instance, int flags, double x)
        {
            var door = new Door(new Identity { Type = IdentityType.Door, Instance = instance }, 262487, flags,
                (1 << 16) | 2, lockDifficulty: 60)
            {
                Playfield = f.Playfield,
                Position = new Vector3(x, 0, 0),
                Rotation = Door.Heading(0)
            };
            f.Registry.Register(door);
            f.Locality.RegisterDynel(door);
            f.World.Doors.Add(door, Radius, CenterY, DoorwayHeight);
            return door;
        }

        /// <summary>The door state a client ends up drawing from what it was sent: built closed, moved by status updates.</summary>
        static bool ClientShowsOpen(IEnumerable<MessageBody> sent, Identity door)
        {
            bool open = false;
            foreach (MessageBody message in sent)
            {
                if (message is DoorStatusUpdateMessage status && status.Identity == door)
                    open = status.Open != 0;
            }

            return open;
        }

        /// <summary>A sight line straight through the door's panel, alien on one side, player on the other.</summary>
        static bool SightThrough(TriggerTestWorld f, Door door)
            => !f.World.Doors.Blocks(new Vec3(door.Position.xf, 1.6f, -8f), new Vec3(door.Position.xf, 1.6f, 8f));

        [TestMethod]
        public void ArrivingPlayerIsToldADoorThatSpawnedOpenIsOpen()
        {
            using var f = new TriggerTestWorld();
            Door open = AddDoor(f, 0x10000001, Door.OpenFlag, 0);
            f.First.Position = new Vector3(0, 0, 8);
            f.FirstSession.Sent.Clear();

            f.Locality.ActivatePlayerVisibility(f.First);

            List<MessageBody> sent = f.FirstSession.Sent.ToList();
            int spawn = sent.FindIndex(m => m is DoorFullUpdateMessage full && full.Identity == open.Identity);
            int status = sent.FindIndex(m => m is DoorStatusUpdateMessage s && s.Identity == open.Identity);
            Assert.IsTrue(spawn >= 0, "The player must receive the door.");
            Assert.IsTrue(status > spawn, "The door's state must follow its spawn, or the client keeps it built closed.");
            var message = (DoorStatusUpdateMessage)sent[status];
            Assert.AreEqual((byte)1, message.Open);
            Assert.AreEqual((byte)0, message.FlagA, "An open door is not locked.");
            Assert.AreEqual((byte)0, message.FlagC, "An ordinary door has no close-inhibit latch.");

            Assert.IsTrue(SightThrough(f, open), "The server sees through the open door, so aliens behind it can fight.");
            Assert.AreEqual(SightThrough(f, open), ClientShowsOpen(sent, open.Identity),
                "The client must draw the door the way the server's line of sight treats it.");
        }

        [TestMethod]
        public void EveryDoorStateMatchesBetweenServerSightAndTheArrivingClient()
        {
            using var f = new TriggerTestWorld();
            Door open = AddDoor(f, 0x10000001, Door.OpenFlag, 0);
            Door closed = AddDoor(f, 0x10000002, 0, 20);
            Door locked = AddDoor(f, 0x10000003, Door.LockedFlag, 40);
            f.First.Position = new Vector3(20, 0, 8);
            f.FirstSession.Sent.Clear();

            f.Locality.ActivatePlayerVisibility(f.First);

            List<MessageBody> sent = f.FirstSession.Sent.ToList();
            foreach (Door door in new[] { open, closed, locked })
            {
                Assert.IsTrue(sent.OfType<DoorFullUpdateMessage>().Any(m => m.Identity == door.Identity));
                Assert.AreEqual(SightThrough(f, door), ClientShowsOpen(sent, door.Identity),
                    $"Door {door.Identity.Instance:X} (flags {door.Flags:X}) is drawn differently from how it blocks sight.");
            }

            Assert.AreEqual(1, sent.OfType<DoorStatusUpdateMessage>().Count(),
                "A closed door is built closed: it needs no status update.");
        }

        [TestMethod]
        public void PlayerReconnectingAfterADoorClosedIsNotToldItIsOpen()
        {
            using var f = new TriggerTestWorld();
            Door door = AddDoor(f, 0x10000001, Door.OpenFlag, 0);
            f.First.Stats.Set(CharacterStat.Health, 100);
            f.Second.Stats.Set(CharacterStat.Health, 100);
            f.Second.Position = new Vector3(0, 0, -20);

            // Someone walks through: the door's contact closes it behind them, as every client closes it.
            f.First.Position = new Vector3(0, 0, 0);
            f.World.Doors.Tick(f.Playfield, 0.1);
            f.First.Position = new Vector3(0, 0, 8);
            f.World.Doors.Tick(f.Playfield, 0.1);
            Assert.IsFalse(door.IsOpen);

            var session = (RecordingZoneSession)f.Second.Session!;
            session.Sent.Clear();
            f.Locality.ActivatePlayerVisibility(f.Second);
            Assert.IsTrue(session.Sent.OfType<DoorFullUpdateMessage>().Any(m => m.Identity == door.Identity));
            Assert.IsFalse(ClientShowsOpen(session.Sent, door.Identity));
            Assert.IsFalse(SightThrough(f, door));
            Assert.AreEqual(0, session.Sent.OfType<DoorStatusUpdateMessage>().Count(m => m.Identity == door.Identity));
        }
    }
}
