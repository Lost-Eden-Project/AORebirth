namespace ZoneEngine_New.Core.Entities
{
    using System;
    using System.Collections.Generic;

    using AORebirth.Core.Vector;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;

    using Quaternion = AORebirth.Core.Vector.Quaternion;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>How a dynel was introduced into the world.</summary>
    public enum SpawnSource
    {
        None = 0,
        HashSpawn = 1,
        Command = 2,
        Player = 3,
        Corpse = 4,
        StaticDynel = 5,
        ContentPlacement = 6,
        Summoned = 7,

        /// <summary>An NPC script's SpawnNpc (its adds). Hash bindings still attach to it; it dies and despawns like any NPC.</summary>
        Script = 8,

        /// <summary>
        /// A monster an item or nano function brings in (SpawnMonster2, an NPC's DelayedSpawnNpc equipment). Not a pet:
        /// its hash bindings attach like any spawn's.
        /// </summary>
        ItemSpawn = 9
    }

    /// <summary>
    /// Skeleton dynel: identity and world transform until full entities land.
    /// </summary>
    public class Dynel : ISpawnable
    {
        public Dynel(Identity identity)
        {
            Identity = identity;
            Transform = new Transform();
            Stats = new StatCollection();
        }

        public Identity Identity { get; }

        public Transform Transform { get; }

        public StatCollection Stats { get; }

        Playfield? _playfield;

        /// <summary>The playfield this dynel is in. Entering one runs <see cref="OnEnteredPlayfield"/>.</summary>
        public Playfield? Playfield
        {
            get => _playfield;
            set
            {
                if (ReferenceEquals(_playfield, value))
                    return;
                _playfield = value;
                if (value != null)
                    OnEnteredPlayfield(value);
            }
        }

        /// <summary>Runs on every playfield entry: login, zoning, instanced and dungeon transitions, spawns.</summary>
        protected virtual void OnEnteredPlayfield(Playfield playfield)
        {
        }

        public Cell? Cell { get; internal set; }

        /// <summary>Origin of this dynel in the world (hash spawn, GM command, login, etc.).</summary>
        public SpawnSource SpawnSource { get; set; }

        public virtual bool IsPlayer => false;

        public virtual Vector3 Position
        {
            get => Transform.Position;
            set => Transform.Position = value;
        }

        public virtual Quaternion Rotation
        {
            get => Transform.Rotation;
            set => Transform.Rotation = value == null
                ? new Quaternion()
                : new Quaternion(value.xf, value.yf, value.zf, value.wf);
        }

        /// <summary>
        /// Body radius of a character without CharRadius (no MonsterData record, players): the client's initial
        /// radius, 1.0, not scaled.
        /// </summary>
        public const double DefaultCollisionRadius = 1.0;

        public double Distance3D(Dynel other)
        {
            ArgumentNullException.ThrowIfNull(other);
            // Component math: this runs thousands of times a tick, and Vector3 is a class.
            Vector3 a = Position;
            Vector3 b = other.Position;
            double dx = a.x - b.x;
            double dy = a.y - b.y;
            double dz = a.z - b.z;
            return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
        }

        public virtual double GetCollisionRadius() => 0.0;

        public double GetEdgeDistanceTo(Dynel other)
        {
            ArgumentNullException.ThrowIfNull(other);
            return Distance3D(other) - GetCollisionRadius() - other.GetCollisionRadius();
        }

        /// <summary>The same with <paramref name="other"/> standing at <paramref name="otherAt"/>.</summary>
        internal double GetEdgeDistanceTo(Dynel other, Vector3 otherAt)
        {
            Vector3 a = Position;
            double dx = a.x - otherAt.x;
            double dy = a.y - otherAt.y;
            double dz = a.z - otherAt.z;
            return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz)) - GetCollisionRadius() - other.GetCollisionRadius();
        }

        /// <summary>
        /// True when hard world geometry does not occlude the eye-height ray to <paramref name="other"/>.
        /// Soft zone triggers never block LOS. Missing WorldSimulation → true.
        /// </summary>
        public bool HasLineOfSightTo(Dynel other) => other != null && HasLineOfSightTo(other, other.Position);

        /// <summary>The same with <paramref name="other"/> standing at <paramref name="otherAt"/>.</summary>
        internal bool HasLineOfSightTo(Dynel other, Vector3 otherAt)
        {
            if (ReferenceEquals(other, this))
                return true;
            if (Playfield == null || other.Playfield == null
                || Playfield.Identity.Instance != other.Playfield.Identity.Instance)
                return false;

            WorldSimulation.PlayfieldWorldSimulation? world = Playfield.WorldAccess.Instance;
            if (world == null)
                return true;

            using Metrics.TickStallWatch.StageScope scope = Metrics.TickStallWatch.Enter("los", Identity.Instance);
            const float eye = Movement.MovementConfig.LineOfSightEyeHeight;
            Vector3 a = Position;
            Vector3 b = otherAt;
            float fx = (float)a.x, fy = (float)a.y + eye, fz = (float)a.z;
            float tx = (float)b.x, ty = (float)b.y + eye, tz = (float)b.z;
            float dx = tx - fx, dy = ty - fy, dz = tz - fz;
            if ((dx * dx) + (dy * dy) + (dz * dz) > 200f * 200f)
                return false;

            // In a mission dungeon two characters in rooms no chain of open doors joins cannot see each other, whatever
            // the walls let a ray through (an Alien Mothership door hid only the bottom 2 m of its doorway). Characters
            // only: a door or chest stands on its room's edge, and a player must still see a door to open it. Only where
            // each one's room is certain: where two rooms' boxes overlap (a doorway, a shared wall) the ray decides, and a
            // closed door's panel still stops it there.
            if (this is Character && other is Character && world.Doors.Count > 0
                && Playfield.GetService<ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality>() is { } locality
                && locality.TryGetSeparateRooms(this, other, out int room, out int otherRoom)
                && world.Doors.SeparatesRooms(room, otherRoom, locality.DungeonRoomLinks))
                return false;

            return world.HasLineOfSight(fx, fy, fz, tx, ty, tz);
        }

        public virtual MessageBody BuildSpawnMessage()
        {
            throw new NotSupportedException(
                GetType().Name + " does not implement BuildSpawnMessage.");
        }

        /// <summary>Exact accepted wire for a spawn not representable by the shared typed codec.
        /// Ordinary dynels return null and retain the existing typed path.</summary>
        public virtual byte[]? BuildSpawnPacket(Identity receiver) => null;

        /// <summary>
        /// Additional packets sent right after <see cref="BuildSpawnMessage"/> when this dynel enters
        /// a client's visibility. Used for objects that are rendered as part of another dynel, such as
        /// the shop pane attached to a vendor NPC.
        /// </summary>
        public virtual IEnumerable<MessageBody> BuildSpawnCompanionMessages() => [];

        public virtual void Tick(double deltaTime)
        {
            FlushDirtyStats();
        }

        public void FlushDirtyStats()
        {
            GameTuple<Stat, int>[] dirtyStats = Stats.DrainDirty();
            if (dirtyStats.Length == 0)
                return;

            StatMessage message = Network.StatMessages.For(Identity, dirtyStats);

            Playfield?.GetRequiredService<PlayfieldLocality>().Announce(this, message, includeSelf: true);
            OnStatsFlushed(dirtyStats);
        }

        /// <summary>
        /// The stat values a flush just sent to this dynel and everyone observing it (the wire values, i.e. the bases).
        /// </summary>
        protected virtual void OnStatsFlushed(GameTuple<Stat, int>[] flushed)
        {
        }
    }
}
