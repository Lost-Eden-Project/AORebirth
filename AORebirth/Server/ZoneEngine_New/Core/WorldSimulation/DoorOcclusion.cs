namespace ZoneEngine_New.Core.WorldSimulation
{
    using System;
    using System.Collections.Generic;

    using N3Lite;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;

    using AoVector3 = AORebirth.Core.Vector.Vector3;
    using PlayfieldType = ZoneEngine_New.Core.Playfield.Playfield;

    /// <summary>
    /// Doors as line-of-sight blockers, open and closed as every client shows them. Gamecode.dll makes a door
    /// non-repulsive and asks for its contacts (0x1011687B); a character touching a closed, unlocked door opens it
    /// (Door_t contact handler 0x1007FAA9 calls Open, vtable +0xAC). Each client runs this for every character it
    /// sees, and retail sends nothing as doors open and close in play (capture: a character ran through several
    /// doors, only movement followed). A live retail door log shows the door stays open exactly while a character is
    /// in contact and closes as the last one leaves: template 300548's contact reaches 2.70 m out at the same floor,
    /// and every open came at 2.44-2.63 m and every close at 2.69-2.89 m, whether running through (0.42 s open) or
    /// standing in the doorway (10.71 s). So a door here opens on contact and closes when its contact ends; an
    /// arriving client gets each static door's state in a DoorStatusUpdate at zone-in.
    /// <para>
    /// Any living character in the sphere holds the door open, one standing still included: retail clients show doors
    /// open with an NPC standing in them, and the retail server sends that state (DoorStatusUpdate open=1 among the
    /// spawns of a visibility refresh). A client sees a character move in or out and moves the door itself, so those
    /// changes send nothing. A change no client can see - a character that appears inside (a spawn) or vanishes from
    /// inside (a despawn or a death) - is sent to everyone as a DoorStatusUpdate, as retail sends a door's state
    /// alongside the spawns of NPCs standing in it.
    /// </para>
    /// <para>
    /// A door is a vertical panel through its position, across its heading. Its template's collision sphere
    /// (DynelCollision.json, the sphere the client's contacts use) gives the panel's height (twice the sphere centre,
    /// or the sphere's top for one centred at the base) and half width (the rest of the radius), and the touch reach
    /// (sphere radius plus the player's).
    /// </para>
    /// <para>
    /// A locked, closed door is also a shut passage for the playfield's pathfinder (<see cref="AORebirth.World.Pathfinding.INavPassageGate"/>):
    /// the navmesh runs through every doorway, so without it an NPC or pet chased straight through a locked door
    /// (bug #632).
    /// </para>
    /// </summary>
    public sealed class DoorOcclusion : AORebirth.World.Pathfinding.INavPassageGate
    {
        /// <summary>Seconds between contact checks: how far the server may trail a client's door.</summary>
        const double TouchIntervalSeconds = 0.1;

        /// <summary>
        /// How far outside the touch sphere a character is watched, so an approach is seen before contact. A runner
        /// covers about 1 m per check.
        /// </summary>
        const float ApproachMargin = 3f;

        readonly List<Blocker> _blockers = new();
        readonly Dictionary<Identity, StaticDynel> _staticDoors = new();
        readonly Dictionary<Identity, bool> _closeInhibited = new();
        readonly List<Character> _nearby = new();
        readonly float _touchRadius;
        readonly float _touchCenterY;
        double _sinceTouch;

        /// <summary>Playfield seconds ticked, for <see cref="Blocker.LastPassable"/>.</summary>
        double _clock;

        public DoorOcclusion(float playerRadius, float playerCenterY)
        {
            _touchRadius = playerRadius;
            _touchCenterY = playerCenterY;
        }

        public int Count => _blockers.Count;

        /// <summary>A generated dungeon's doors, each between two known rooms.</summary>
        public bool HasRoomDoors => _roomDoors.Count > 0;

        /// <summary>Raised when a door changes state, so cached sight lines through it are dropped.</summary>
        public event Action? Changed;

        void RaiseChanged() => Changed?.Invoke();

        /// <summary>Room pair (low room &lt;&lt; 16 | high room) -> the quest dungeon doors in its doorways.</summary>
        readonly Dictionary<int, List<Blocker>> _roomDoors = new();

        /// <summary>Every door in <see cref="_roomDoors"/>, in the order <see cref="RoomGroups.Open"/> recorded them.</summary>
        readonly List<Blocker> _roomDoorList = new();

        /// <summary>
        /// Room -> one id per group of rooms joined through open doorways, and each room door's open state when they
        /// were grouped. A door's flags change on many paths (a touch, a use, a pick, an authored trigger), so the
        /// groups are checked against the doors themselves rather than trusting every path to say so.
        /// </summary>
        sealed record RoomGroups(Dictionary<int, int> Group, bool[] Open, IReadOnlyDictionary<int, IReadOnlyList<int>> Links);

        RoomGroups? _roomGroups;

        /// <summary>
        /// True when nothing in <paramref name="roomA"/> can see into <paramref name="roomB"/>: no chain of open doorways
        /// joins the two rooms (<paramref name="links"/>: the dungeon's room links). In a mission dungeon the rooms meet
        /// only at doorways, so a sight line from one room to another runs through every doorway between them, and one
        /// closed door on each way hides them from each other whatever the walls let a ray through. A link with no quest
        /// door in it (a static playfield's room links, a door without a collision sphere) counts as open, and a room
        /// missing from the links decides nothing.
        /// </summary>
        public bool SeparatesRooms(int roomA, int roomB, IReadOnlyDictionary<int, IReadOnlyList<int>> links)
        {
            ArgumentNullException.ThrowIfNull(links);
            if (roomA == roomB || _roomDoors.Count == 0 || !links.ContainsKey(roomA) || !links.ContainsKey(roomB))
                return false;

            Dictionary<int, int> groups = OpenRoomGroups(links);
            return groups.TryGetValue(roomA, out int groupA) && groups.TryGetValue(roomB, out int groupB) && groupA != groupB;
        }

        /// <summary>
        /// Seconds a doorway that could be walked through a moment ago still counts as passable for a client's reported
        /// position. A running client reports only about every 5 s, so it may have gone through before the door locked.
        /// </summary>
        const double PassedBeforeLockSeconds = 8;

        /// <summary>How two rooms are joined for a character on foot.</summary>
        public enum RoomPassage
        {
            /// <summary>A way of doorways that are not locked shut joins them, or nothing is known to say otherwise.</summary>
            Open,

            /// <summary>Every way between them goes through a locked, closed door.</summary>
            Locked,

            /// <summary>No doorways join them at all: only the server's lifts could.</summary>
            None
        }

        /// <summary>
        /// Whether someone in <paramref name="roomA"/> could have walked to <paramref name="roomB"/>. Asked only when a
        /// player changes room, so it walks the room links afresh each time.
        /// </summary>
        public RoomPassage PassageBetween(int roomA, int roomB, IReadOnlyDictionary<int, IReadOnlyList<int>> links)
        {
            ArgumentNullException.ThrowIfNull(links);
            if (roomA == roomB || _roomDoors.Count == 0 || Joined(roomA, roomB, links, lockedToo: false))
                return RoomPassage.Open;
            return Joined(roomA, roomB, links, lockedToo: true) ? RoomPassage.Locked : RoomPassage.None;
        }

        bool Joined(int roomA, int roomB, IReadOnlyDictionary<int, IReadOnlyList<int>> links, bool lockedToo)
        {
            var seen = new HashSet<int> { roomA };
            var reached = new List<int> { roomA };
            for (int i = 0; i < reached.Count; i++)
            {
                if (!links.TryGetValue(reached[i], out IReadOnlyList<int>? linked))
                    continue;
                for (int j = 0; j < linked.Count; j++)
                {
                    int next = linked[j];
                    if (seen.Contains(next) || (!lockedToo && !DoorwayPassable(reached[i], next)))
                        continue;
                    if (next == roomB)
                        return true;
                    seen.Add(next);
                    reached.Add(next);
                }
            }

            return false;
        }

        /// <summary>Some doorway between the two rooms is not locked shut (or none of them has a quest door in it).</summary>
        bool DoorwayPassable(int roomA, int roomB)
        {
            if (!_roomDoors.TryGetValue(RoomPair(roomA, roomB), out List<Blocker>? doors))
                return true;
            foreach (Blocker door in doors)
            {
                if (!IsShutForGood(door))
                    return true;
            }

            return false;
        }

        /// <summary>Locked and closed, and not merely since a moment ago.</summary>
        bool IsShutForGood(Blocker door)
            => door.IsLocked && !door.IsOpen && _clock - door.LastPassable > PassedBeforeLockSeconds;

        Dictionary<int, int> OpenRoomGroups(IReadOnlyDictionary<int, IReadOnlyList<int>> links)
        {
            RoomGroups? cached = _roomGroups;
            if (cached != null && ReferenceEquals(cached.Links, links) && cached.Open.Length == _roomDoorList.Count)
            {
                bool same = true;
                for (int i = 0; i < cached.Open.Length && same; i++)
                    same = cached.Open[i] == _roomDoorList[i].IsOpen;
                if (same)
                    return cached.Group;
            }

            var open = new bool[_roomDoorList.Count];
            for (int i = 0; i < open.Length; i++)
                open[i] = _roomDoorList[i].IsOpen;
            var groups = new Dictionary<int, int>(links.Count);
            var reached = new List<int>();
            foreach (int start in links.Keys)
            {
                if (groups.ContainsKey(start))
                    continue;
                groups[start] = start;
                reached.Clear();
                reached.Add(start);
                for (int i = 0; i < reached.Count; i++)
                {
                    int room = reached[i];
                    if (!links.TryGetValue(room, out IReadOnlyList<int>? linked))
                        continue;
                    for (int j = 0; j < linked.Count; j++)
                    {
                        int next = linked[j];
                        if (!groups.ContainsKey(next) && DoorwayOpen(room, next))
                        {
                            groups[next] = start;
                            reached.Add(next);
                        }
                    }
                }
            }

            _roomGroups = new RoomGroups(groups, open, links);
            return groups;
        }

        /// <summary>Some doorway between the two rooms is open (or none of them has a quest door in it).</summary>
        bool DoorwayOpen(int roomA, int roomB)
        {
            if (!_roomDoors.TryGetValue(RoomPair(roomA, roomB), out List<Blocker>? doors))
                return true;
            foreach (Blocker door in doors)
            {
                if (door.IsOpen)
                    return true;
            }

            return false;
        }

        static int RoomPair(int roomA, int roomB)
            => (Math.Min(roomA, roomB) << 16) | (Math.Max(roomA, roomB) & 0xFFFF);

        /// <summary>
        /// Binds placed door stats after template and placement overrides have been applied. State publication
        /// does not require a collision sphere; a door without one still receives trigger and zone-in updates.
        /// </summary>
        public void BindStaticDoor(StaticDynel door)
        {
            ArgumentNullException.ThrowIfNull(door);
            if (door.Identity.Type != IdentityType.Door)
                return;

            _staticDoors[door.Identity] = door;
            _closeInhibited.TryAdd(door.Identity, false);
            foreach (Blocker blocker in _blockers)
            {
                if (blocker.StaticIdentity == door.Identity)
                    blocker.StaticEntity = door;
            }
            RaiseChanged();
        }

        /// <summary>
        /// Writes the bound door's complete flags, then publishes an open/lock change. Returns true for a bound
        /// door, including an unchanged state; callers must not write Flags before calling this method.
        /// </summary>
        public bool ApplyDoorFlags(PlayfieldType playfield, StaticDynel door, int flags, bool? closeInhibit = null)
        {
            ArgumentNullException.ThrowIfNull(playfield);
            ArgumentNullException.ThrowIfNull(door);
            if (!_staticDoors.TryGetValue(door.Identity, out StaticDynel? bound) || !ReferenceEquals(bound, door))
                return false;

            int previous = door.Stats.GetOrZero(CharacterStat.Flags);
            bool previousInhibit = _closeInhibited[door.Identity];
            bool inhibit = closeInhibit ?? previousInhibit;
            door.Stats.Set(CharacterStat.Flags, flags);
            _closeInhibited[door.Identity] = inhibit;
            if (((previous ^ flags) & (Door.OpenFlag | Door.LockedFlag)) != 0 || previousInhibit != inhibit)
            {
                RaiseChanged();
                SendStaticStatus(playfield, door.Identity, flags, inhibit);
            }
            return true;
        }

        /// <summary>
        /// A quest dungeon's door entity: its own flags say open and locked. <paramref name="doorwayHeight"/> is how high
        /// its doorway stands open above the door's base (0 when unknown); the panel reaches at least that high, so a
        /// closed door hides its whole doorway even where its collision sphere is shorter than it.
        /// </summary>
        public void Add(Door door, float radius, float centerY, float doorwayHeight = 0f)
        {
            ArgumentNullException.ThrowIfNull(door);
            var blocker = new Blocker(door, door.Position, door.Rotation.yf, door.Rotation.wf, radius, centerY,
                door.IsOpen, door.IsLocked, doorwayHeight);
            if (!Add(blocker))
                return;

            // RoomLink is (room << 16) | linked room; the exit's 0xFFFF0000 leads outside and joins no two rooms.
            int room = (door.RoomLink >> 16) & 0xFFFF;
            int linkedRoom = door.RoomLink & 0xFFFF;
            if (room == linkedRoom || room == 0xFFFF || linkedRoom == 0xFFFF)
                return;
            int pair = RoomPair(room, linkedRoom);
            if (!_roomDoors.TryGetValue(pair, out List<Blocker>? doors))
                _roomDoors[pair] = doors = new List<Blocker>(1);
            doors.Add(blocker);
            _roomDoorList.Add(blocker);
        }

        /// <summary>A door placed in the playfield's static data (Dynels.dat), which the client creates itself.</summary>
        public void Add(int doorInstance, AoVector3 position, float rotationY, float rotationW, float radius, float centerY,
            int flags)
        {
            var identity = new Identity { Type = IdentityType.Door, Instance = doorInstance };
            _staticDoors.TryGetValue(identity, out StaticDynel? door);
            Add(new Blocker(null, position, rotationY, rotationW, radius, centerY,
                (flags & Door.OpenFlag) != 0, (flags & Door.LockedFlag) != 0)
            {
                StaticIdentity = identity,
                StaticEntity = door
            });
        }

        /// <summary>
        /// Puts an arriving client's copy of every static door on the server's state, as retail's zone-in sends a
        /// DoorStatusUpdate per door. A quest dungeon door sends its own with its spawn (Door.BuildSpawnCompanionMessages).
        /// </summary>
        public void SendStates(Network.IZoneSession session)
        {
            ArgumentNullException.ThrowIfNull(session);
            foreach (StaticDynel door in _staticDoors.Values)
            {
                int flags = door.Stats.GetOrZero(CharacterStat.Flags);
                session.Send(Door.StatusMessage(door.Identity, (flags & Door.OpenFlag) != 0, (flags & Door.LockedFlag) != 0,
                    _closeInhibited[door.Identity]));
            }
            foreach (Blocker d in _blockers)
            {
                if (d.StaticIdentity is { } identity && !_staticDoors.ContainsKey(identity))
                    session.Send(Door.StatusMessage(identity, d.IsOpen, d.IsLocked));
            }
        }

        bool Add(Blocker blocker)
        {
            if (blocker.Height <= 0f || blocker.HalfWidth <= 0f)
                return false;
            _blockers.Add(blocker);
            RaiseChanged();
            return true;
        }

        /// <summary>True when the segment passes through a closed door's panel.</summary>
        public bool Blocks(Vec3 from, Vec3 to)
        {
            foreach (Blocker d in _blockers)
            {
                if (!d.IsOpen && Crosses(d, from.X, from.Y, from.Z, to.X, to.Y, to.Z, 0f))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Height above the floor a walked route is tested at: route points are feet on the navmesh, which can sit a
        /// little under the door's base.
        /// </summary>
        const float PassageLift = 0.5f;

        /// <summary>
        /// How far past a door's panel edge a walked route still counts as going through it. A route through a doorway
        /// keeps an agent radius off its frame; only a wall lies past the frame, and no route runs through a wall.
        /// </summary>
        const float PassageSideMargin = 0.5f;

        /// <summary>A door is locked and closed: no one walks through it (a locked door never opens to a touch).</summary>
        public bool AnyShut
        {
            get
            {
                foreach (Blocker d in _blockers)
                {
                    if (d.IsLocked && !d.IsOpen)
                        return true;
                }

                return false;
            }
        }

        /// <summary>A locked, closed door's panel lies within <paramref name="radius"/> (XZ) of <paramref name="at"/>.</summary>
        public bool AnyShutWithin(System.Numerics.Vector3 at, float radius)
        {
            foreach (Blocker d in _blockers)
            {
                float reach = radius + d.HalfWidth;
                float dx = d.X - at.X, dz = d.Z - at.Z;
                if ((dx * dx) + (dz * dz) <= reach * reach && d.IsLocked && !d.IsOpen)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// True when the walked route from <paramref name="start"/> along <paramref name="waypoints"/> goes through a
        /// locked, closed door. Feet positions; each leg is tested at <see cref="PassageLift"/> above them.
        /// </summary>
        public bool BlocksRoute(System.Numerics.Vector3 start, IReadOnlyList<System.Numerics.Vector3> waypoints)
        {
            ArgumentNullException.ThrowIfNull(waypoints);
            foreach (Blocker d in _blockers)
            {
                if (!d.IsLocked || d.IsOpen)
                    continue;

                System.Numerics.Vector3 from = start;
                for (int i = 0; i < waypoints.Count; i++)
                {
                    System.Numerics.Vector3 to = waypoints[i];
                    if (Crosses(d, from.X, from.Y + PassageLift, from.Z, to.X, to.Y + PassageLift, to.Z, PassageSideMargin))
                        return true;
                    from = to;
                }
            }

            return false;
        }

        /// <summary>
        /// True when one movement step from <paramref name="from"/> to <paramref name="to"/> (feet) goes through a locked,
        /// closed door, judged as a walked route is (<see cref="BlocksRoute"/>). Every moving character asks this every
        /// step, so the cheap panel bounds test runs before the door's state is read. <paramref name="forgiveJustLocked"/>:
        /// a door that could be walked through a moment ago does not count (<see cref="PassedBeforeLockSeconds"/>).
        /// </summary>
        public bool BlocksStep(System.Numerics.Vector3 from, System.Numerics.Vector3 to, bool forgiveJustLocked = false)
        {
            foreach (Blocker d in _blockers)
            {
                if (Crosses(d, from.X, from.Y + PassageLift, from.Z, to.X, to.Y + PassageLift, to.Z, PassageSideMargin)
                    && (forgiveJustLocked ? IsShutForGood(d) : d.IsLocked && !d.IsOpen))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// The segment crosses <paramref name="d"/>'s panel, widened by <paramref name="sideMargin"/> past each edge. A
        /// segment that only touches the panel's plane at one end counts as crossing.
        /// </summary>
        static bool Crosses(Blocker d, float fromX, float fromY, float fromZ, float toX, float toY, float toZ, float sideMargin)
        {
            float half = d.HalfWidth + sideMargin;
            if (MathF.Max(fromX, toX) < d.X - half || MathF.Min(fromX, toX) > d.X + half
                || MathF.Max(fromZ, toZ) < d.Z - half || MathF.Min(fromZ, toZ) > d.Z + half)
                return false;

            // Signed distances to the panel's plane (vertical, normal = its facing).
            float sa = ((fromX - d.X) * d.FacingX) + ((fromZ - d.Z) * d.FacingZ);
            float sb = ((toX - d.X) * d.FacingX) + ((toZ - d.Z) * d.FacingZ);
            if ((sa > 0f && sb > 0f) || (sa < 0f && sb < 0f) || sa == sb)
                return false;

            float t = sa / (sa - sb);
            float hx = fromX + ((toX - fromX) * t) - d.X;
            float hy = fromY + ((toY - fromY) * t) - d.Y;
            float hz = fromZ + ((toZ - fromZ) * t) - d.Z;
            return MathF.Abs((hx * d.AcrossX) + (hz * d.AcrossZ)) <= half && hy >= 0f && hy <= d.Height;
        }

        /// <summary>
        /// Opens every closed, unlocked door a living character is touching, and closes every door whose contact
        /// ended. A door that is open with nobody having touched it (spawned open, or opened by Use) stays open until
        /// someone passes through it. An authored close-inhibit latch keeps an unlocked door open after contact.
        /// </summary>
        public void Tick(PlayfieldType playfield, double deltaTime)
        {
            _sinceTouch += deltaTime;
            _clock += deltaTime;
            if (_sinceTouch < TouchIntervalSeconds || _blockers.Count == 0)
                return;
            _sinceTouch = 0;

            PlayfieldLocality? locality = playfield.GetService<PlayfieldLocality>();
            if (locality == null)
                return;

            // Indoors and in dungeons every door's neighbourhood is the whole playfield: collect it once, not per door.
            bool shared = locality.NearbyIsWholePlayfield;
            if (shared)
                locality.CollectAll(_nearby);

            bool changed = false;
            foreach (Blocker d in _blockers)
            {
                if (d.IsLocked && !d.IsOpen)
                    continue;

                d.LastPassable = _clock;
                bool touched = IsTouched(locality, d, shared, out bool sendOpen, out bool sendClose);
                if (touched && !d.IsOpen)
                {
                    d.Open();
                    changed = true;
                    if (sendOpen)
                        SendStatus(playfield, d);
                }
                else if (!touched && d.Touched && d.IsOpen && !(IsCloseInhibited(d) && !d.IsLocked))
                {
                    d.Close();
                    changed = true;
                    if (sendClose)
                        SendStatus(playfield, d);
                }

                d.Touched = touched;
            }

            _nearby.Clear();
            if (changed)
                RaiseChanged();
        }

        /// <summary>
        /// True while a living character is in the sphere. <paramref name="sendOpen"/>: a character came into contact
        /// without clients seeing it move in - it was neither inside nor just outside last check (it spawned there).
        /// <paramref name="sendClose"/>: one left without being seen to move out - it is neither inside nor just outside
        /// now (it despawned or died there).
        /// </summary>
        bool IsTouched(PlayfieldLocality locality, Blocker d, bool sharedNearby, out bool sendOpen, out bool sendClose)
        {
            sendOpen = false;
            float reach = d.Radius + _touchRadius;
            float watch = reach + ApproachMargin;
            if (!sharedNearby)
                locality.CollectNear(d.Position, watch, _nearby);
            d.NextInContact.Clear();
            d.NextApproaching.Clear();
            foreach (Character character in _nearby)
            {
                if (character.IsDead)
                    continue;
                float dx = character.Position.xf - d.X;
                float dy = character.Position.yf + _touchCenterY - (d.Y + d.CenterY);
                float dz = character.Position.zf - d.Z;
                float distanceSquared = (dx * dx) + (dy * dy) + (dz * dz);
                if (distanceSquared <= reach * reach)
                {
                    d.NextInContact.Add(character);
                    if (!d.InContact.Contains(character) && !d.Approaching.Contains(character))
                        sendOpen = true;
                }
                else if (distanceSquared <= watch * watch)
                {
                    d.NextApproaching.Add(character);
                }
            }

            sendClose = false;
            foreach (Character previous in d.InContact)
            {
                if (!d.NextInContact.Contains(previous) && !d.NextApproaching.Contains(previous))
                {
                    sendClose = true;
                    break;
                }
            }

            d.SwapContacts();
            return d.InContact.Count > 0;
        }

        /// <summary>Tells every client the door's state: a quest dungeon door to those who see it, a static door to the playfield.</summary>
        bool IsCloseInhibited(Blocker door)
            => door.Entity?.CloseInhibited ?? (door.StaticIdentity is { } identity
                && _closeInhibited.TryGetValue(identity, out bool inhibit) && inhibit);

        void SendStatus(PlayfieldType playfield, Blocker d)
        {
            if (d.Entity is Door door)
            {
                door.AnnounceStatus();
                return;
            }

            if (d.StaticIdentity is not { } identity)
                return;
            var message = Door.StatusMessage(identity, d.IsOpen, d.IsLocked, IsCloseInhibited(d));
            foreach (Player player in playfield.GetRequiredService<DynelRegistry>().PlayerEntities())
                player.Session?.Send(message);
        }

        static void SendStaticStatus(PlayfieldType playfield, Identity identity, int flags, bool closeInhibit)
        {
            var message = Door.StatusMessage(identity, (flags & Door.OpenFlag) != 0, (flags & Door.LockedFlag) != 0, closeInhibit);
            foreach (Player player in playfield.GetRequiredService<DynelRegistry>().PlayerEntities())
                player.Session?.Send(message);
        }

        sealed class Blocker
        {
            readonly Door? _door;
            bool _open;
            readonly bool _locked;

            public Blocker(Door? door, AoVector3 position, float rotationY, float rotationW, float radius, float centerY,
                bool open, bool locked, float doorwayHeight = 0f)
            {
                _door = door;
                _open = open;
                _locked = locked;
                X = position.xf;
                Y = position.yf;
                Z = position.zf;
                Position = new AoVector3(X, Y, Z);
                Radius = radius;
                CenterY = centerY;
                // A sphere centred above the floor gives the panel inscribed in it from the floor up (twice the centre).
                // One centred at or below the door's base (the Alien Mothership door 262487: CenterY 0) gives the
                // sphere's span above the floor instead; twice the centre would be no panel at all. That door's sphere
                // is 2 m tall in a doorway nearly 6 m tall: the measured doorway raises the panel to fill it, or two
                // NPCs on either side saw each other over the closed door and answered each other's calls for help.
                Height = MathF.Max(centerY > 0f ? 2f * centerY : centerY + radius, doorwayHeight);
                HalfWidth = MathF.Sqrt(MathF.Max(0f, (radius * radius) - (centerY * centerY)));

                // Doors turn about the vertical axis only: facing is +Z turned by the yaw, across is +X.
                float yaw = 2f * MathF.Atan2(rotationY, rotationW);
                float sin = MathF.Sin(yaw), cos = MathF.Cos(yaw);
                AcrossX = cos;
                AcrossZ = -sin;
                FacingX = sin;
                FacingZ = cos;
            }

            public float X { get; }
            public float Y { get; }
            public float Z { get; }

            /// <summary>The panel's position as a locality query point, built once (the door never moves).</summary>
            public AoVector3 Position { get; }

            public float Radius { get; }
            public float CenterY { get; }
            public float Height { get; }
            public float HalfWidth { get; }
            public float AcrossX { get; }
            public float AcrossZ { get; }
            public float FacingX { get; }
            public float FacingZ { get; }

            /// <summary>Set for a door from the playfield data; a quest dungeon door is its entity's.</summary>
            public Identity? StaticIdentity { get; init; }

            public Door? Entity => _door;

            public StaticDynel? StaticEntity { get; set; }

            public bool IsOpen => _door?.IsOpen ?? (StaticEntity is { } door
                ? (door.Stats.GetOrZero(CharacterStat.Flags) & Door.OpenFlag) != 0 : _open);

            public bool IsLocked => _door?.IsLocked ?? (StaticEntity is { } door
                ? (door.Stats.GetOrZero(CharacterStat.Flags) & Door.LockedFlag) != 0 : _locked);

            /// <summary><see cref="_clock"/> when the door was last seen open or unlocked.</summary>
            public double LastPassable { get; set; } = double.NegativeInfinity;

            /// <summary>A character was in contact at the last check.</summary>
            public bool Touched { get; set; }

            /// <summary>Characters that moved into the sphere and are still in it.</summary>
            public HashSet<Character> InContact { get; private set; } = new();

            /// <summary>Characters just outside the sphere at the last check.</summary>
            public HashSet<Character> Approaching { get; private set; } = new();

            public HashSet<Character> NextInContact { get; private set; } = new();

            public HashSet<Character> NextApproaching { get; private set; } = new();

            /// <summary>The sets built this check become current; the old ones are reused next check.</summary>
            public void SwapContacts()
            {
                (InContact, NextInContact) = (NextInContact, InContact);
                (Approaching, NextApproaching) = (NextApproaching, Approaching);
                NextInContact.Clear();
                NextApproaching.Clear();
            }

            public void Open()
            {
                if (_door != null)
                    _door.OpenByTouch();
                else if (StaticEntity is { } door)
                    door.Stats.Set(CharacterStat.Flags, door.Stats.GetOrZero(CharacterStat.Flags) | Door.OpenFlag);
                else
                    _open = true;
            }

            public void Close()
            {
                if (_door != null)
                    _door.CloseAfterTouch();
                else if (StaticEntity is { } door)
                    door.Stats.Set(CharacterStat.Flags, door.Stats.GetOrZero(CharacterStat.Flags) & ~Door.OpenFlag);
                else
                    _open = false;
            }
        }
    }
}
