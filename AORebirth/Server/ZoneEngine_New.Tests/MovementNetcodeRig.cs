namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using AORebirth.Core.GameData;
using AORebirth.Enums;
using AORebirth.World.Collision;

using LostEden.Protocol;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;
using LostEden.Protocol.Netcode;

using Microsoft.Extensions.DependencyInjection;

using N3Lite;
using N3Lite.AORules;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Movement;
using ZoneEngine_New.Core.Movement.Net;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using Identity = LostEden.Protocol.GameData.Identity;
using IdentityType = LostEden.Protocol.GameData.IdentityType;
using MovementAction = ZoneEngine_New.Core.Movement.MovementAction;
using MsgVector3 = LostEden.Protocol.GameData.Vector3;
using NVector3 = System.Numerics.Vector3;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// The server's movement netcode on a playfield with real collision, against clients that do what the client request
/// asks of the real one: the shared predictor over an N3Lite body of their own, over a network that delays, jumbles and
/// loses what goes through it. Time is the rig's: a minute of play takes a moment.
/// </summary>
internal sealed class MovementNetWorld : IDisposable
{
    internal const int PlayfieldId = 0x0FF0C0DE;
    const double TickMs = 1000.0 / 32.0;

    readonly DynelRegistry _registry = new();
    readonly PlayfieldLocality _locality;
    readonly PlayfieldWorldSimulation _world;
    /// <summary>What the clients' own bodies move in: the server's world, unless the clients know more of the place.</summary>
    readonly PlayfieldWorldSimulation _clientWorld;
    readonly ServiceProvider _services;
    readonly List<Player> _players = new();
    readonly List<Client> _clients = new();
    readonly List<(double At, long Order, Action Arrive)> _wire = new();
    double _nextTickMs;
    long _order;

    /// <param name="collision">The place to move in; <see cref="Scene"/> when null.</param>
    /// <param name="clientCollision">The same place as the clients have it; the server's when null.</param>
    internal MovementNetWorld(GameplayMovementMode mode = GameplayMovementMode.Authoritative, GameplayMovement? settings = null, bool edges = false,
        PlayfieldCollisionSet? collision = null, PlayfieldCollisionSet? clientCollision = null)
    {
        // Outdoors, so one may fly; with edges the playfield also ends where its floor does.
        var outdoors = new PlayfieldMetaData
        {
            SchemaVersion = 1, PlayfieldId = PlayfieldId, TilemapFormat = PlayfieldMetaData.ChunkedGroundFormat, TilemapResource = 1,
            Width = 50, Height = 50, TileSize = 4f
        };
        _locality = new PlayfieldLocality(PlayfieldId, edges ? outdoors : null);
        var data = new GameDataStore(new StubLogger());
        DestinationsCatalog.Instance.ConfigureRoot(data.RootPath);
        _world = PlayfieldWorldSimulation.Create(PlayfieldId, new PlayfieldGeometryData { Collision = collision ?? Scene() }, null,
            DestinationsCatalog.Instance, data, new StubLogger());
        _clientWorld = clientCollision == null
            ? _world
            : PlayfieldWorldSimulation.Create(PlayfieldId, new PlayfieldGeometryData { Collision = clientCollision }, null,
                DestinationsCatalog.Instance, data, new StubLogger());
        _services = new ServiceCollection()
            .AddSingleton(_registry)
            .AddSingleton(_locality)
            .AddSingleton(new WorldSimulationAccess { Instance = _world })
            .AddSingleton(Moves())
            .AddSingleton<IGameData>(data)
            .AddSingleton<IItemBuilder>(_items)
            .AddSingleton<IItemTemplateCatalog>(new StubCatalog())
            .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
            .BuildServiceProvider();
        Playfield = BarePlayfield.Create(PlayfieldId, _services);
        typeof(Playfield).GetField("<MetaData>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Playfield, outdoors);
        Service = new MovementService(settings ?? new GameplayMovement { Mode = mode }, () => NowMs);
        Movement = new PlayfieldMovement(Playfield, Service);
        typeof(Playfield).GetField("<Movement>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Playfield, Movement);
    }

    const int RootId = 900281;

    readonly StubItemBuilder _items = new StubItemBuilder().Add(Wings()).Add(new ItemTemplate
    {
        Id = RootId, Name = "Root", Quality = 1, Flags = (int)(NanoFlags.IsHostile | NanoFlags.IsBuff),
        Stats = new Dictionary<CharacterStat, int>
        {
            [CharacterStat.TimeExist] = 60000, [CharacterStat.Level] = 1, [CharacterStat.MetaType] = 884,
            [CharacterStat.AttackRange] = 30, [CharacterStat.AttackDelay] = 500
        },
        SpellList = new Dictionary<EventType, List<ItemSpell>>
        {
            [EventType.OnUse] =
            [
                new ItemSpell
                {
                    FunctionType = (int)FunctionType.RestrictAction, Target = (int)ItemTarget.Target, TickCount = 1,
                    Arguments = [Character.RestrictMovementBit], Requirements = []
                }
            ]
        }
    });

    /// <summary>Quantum Wings as items.dat has it: flight, no fighting, and 600 Run Speed.</summary>
    const int WingsId = 120499;

    static ItemTemplate Wings()
    {
        static ItemSpell Spell(FunctionType function, params object[] arguments) => new()
        {
            FunctionType = (int)function, Target = (int)ItemTarget.Target, TickCount = 1, Arguments = [.. arguments], Requirements = []
        };
        return new ItemTemplate
        {
            Id = WingsId, Name = "Quantum Wings", Quality = 103, Flags = (int)NanoFlags.IsBuff,
            Stats = new Dictionary<CharacterStat, int>
            {
                [CharacterStat.TimeExist] = 1440000, [CharacterStat.Level] = 32, [CharacterStat.MetaType] = 223,
                [CharacterStat.AttackRange] = 30, [CharacterStat.AttackDelay] = 500
            },
            SpellList = new Dictionary<EventType, List<ItemSpell>>
            {
                [EventType.OnUse] =
                [
                    Spell(FunctionType.CanFly), Spell(FunctionType.RestrictAction, 2),
                    Spell(FunctionType.Modify, (int)CharacterStat.RunSpeed, 600)
                ]
            }
        };
    }

    internal void GiveWings(Player target)
    {
        if (!NanoRuntime.TryApplyImmediate(target, target, WingsId, _items, _services.GetRequiredService<IInventoryRepository>(), DateTime.UtcNow))
            throw new InvalidOperationException("The wings did not land.");
        target.Rebase();
    }

    internal void TakeWings(Player target)
    {
        if (target.TryRemoveBuff(WingsId, BuffRemovalReason.Cancelled, out _) != BuffRemovalOutcome.Removed)
            throw new InvalidOperationException("The wings did not end.");
        target.Rebase();
    }

    internal void Root(Character target)
    {
        if (!NanoRuntime.TryApplyImmediate(target, target, RootId, _items, _services.GetRequiredService<IInventoryRepository>(), DateTime.UtcNow)
            || !target.IsRooted)
            throw new InvalidOperationException("The root did not land.");
    }

    internal void Unroot(Character target)
    {
        target.TryRemoveBuff(RootId, BuffRemovalReason.Stripped, out _);
        if (target.IsRooted)
            throw new InvalidOperationException("The root did not end.");
    }

    internal void SetRunSpeed(Character character, int runSpeed)
    {
        character.Stats.Set(CharacterStat.RunSpeed, runSpeed, StatDetail.Base);
        character.Motor.RefreshFromStats();
    }

    static InventoryMoveService Moves()
    {
        InventoryMoveService service = Blank<InventoryMoveService>();
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(InventoryMoveService).GetField("_gate", Private)!.SetValue(service, new object());
        FieldInfo pending = typeof(InventoryMoveService).GetField("_pending", Private)!;
        pending.SetValue(service, Activator.CreateInstance(pending.FieldType));
        return service;
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    internal double NowMs { get; private set; } = 5_000_000;

    internal Playfield Playfield { get; }

    internal MovementService Service { get; }

    internal PlayfieldMovement Movement { get; }

    internal PlayfieldWorldSimulation World => _world;

    internal PlayfieldLocality Locality => _locality;

    internal IReadOnlyList<Client> Clients => _clients;

    /// <summary>Counts what the players' own loggers write.</summary>
    internal CountingLogger Log { get; } = new();

    /// <summary>Runs on every server tick, before the characters move.</summary>
    internal Action? OnTick { get; set; }

    /// <summary>
    /// A floor from 0 to 200 at height 0 with a hole in it (x 150..160, z 150..160); a block 5 m high (x 60..70, z 60..70); a
    /// platform 3 m high (x 100..120, z 40..60) with a ramp up to it from x 80.
    /// </summary>
    static PlayfieldCollisionSet Scene()
    {
        var vertices = new List<NVector3>();
        var triangles = new List<CollisionTriangle>();
        void Both(NVector3 a, NVector3 b, NVector3 c, NVector3 d)
        {
            foreach (NVector3[] face in new[] { new[] { a, b, c, d }, new[] { d, c, b, a } })
            {
                int start = vertices.Count;
                vertices.AddRange(face);
                triangles.Add(new CollisionTriangle(start, start + 1, start + 3));
                triangles.Add(new CollisionTriangle(start + 1, start + 2, start + 3));
            }
        }

        for (int x = 0; x < 200; x += 10)
            for (int z = 0; z < 200; z += 10)
                if (x != 150 || z != 150)
                    Both(new(x, 0, z), new(x + 10, 0, z), new(x + 10, 0, z + 10), new(x, 0, z + 10));
        void Box(float x0, float z0, float x1, float z1, float top)
        {
            Both(new(x0, top, z0), new(x1, top, z0), new(x1, top, z1), new(x0, top, z1));
            Both(new(x0, 0, z0), new(x0, top, z0), new(x1, top, z0), new(x1, 0, z0));
            Both(new(x1, 0, z0), new(x1, top, z0), new(x1, top, z1), new(x1, 0, z1));
            Both(new(x1, 0, z1), new(x1, top, z1), new(x0, top, z1), new(x0, 0, z1));
            Both(new(x0, 0, z1), new(x0, top, z1), new(x0, top, z0), new(x0, 0, z0));
        }

        Box(60, 60, 70, 70, 5);
        Box(100, 40, 120, 60, 3);
        Both(new(80, 0, 40), new(100, 3, 40), new(100, 3, 60), new(80, 0, 60));
        return new PlayfieldCollisionSet(PlayfieldId,
            [new CollisionTriangleMesh(vertices.ToArray(), triangles.ToArray(), cellId: null, source: "movement")], terrain: null);
    }

    internal Player AddPlayer(int id, float x, float z, int runSpeed = 500, float y = 0f)
    {
        var items = new StubItemBuilder();
        var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, Log, items) { FirstName = "Runner" + id, LastName = "Test", Name = "Runner" + id };
        player.Inventory.Apply(new CharacterHydrationResult(), id, items);
        player.Playfield = Playfield;
        player.Position = new Vector3(x, y, z);
        Prepare(player, runSpeed);
        _players.Add(player);
        // Whoever is connected and near is shown the arrival, as ActivatePlayerVisibility does for one with a client.
        _locality.ReconcileVisibility(player);
        return player;
    }

    internal NpcCharacter AddNpc(int id, float x, float z, int runSpeed = 500)
    {
        var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new StubItemBuilder())
        {
            Playfield = Playfield, Attackable = true, Position = new Vector3(x, 0, z)
        };
        Prepare(npc, runSpeed);
        return npc;
    }

    void Prepare(Character character, int runSpeed)
    {
        foreach (CharacterStat stat in CharacterHydrationValidator.RequiredSpawnStats)
            character.Stats.Set(stat, 100, StatDetail.Base);
        foreach (CharacterStat stat in new[] { CharacterStat.Flags, CharacterStat.VisualFlags, CharacterStat.Expansion })
            character.Stats.Set(stat, 0, StatDetail.Base);
        foreach (CharacterStat stat in new[] { CharacterStat.Breed, CharacterStat.Sex, CharacterStat.Race, CharacterStat.Profession,
                     CharacterStat.Side, CharacterStat.TitleLevel })
            character.Stats.Set(stat, 1, StatDetail.Base);
        character.Stats.Set(CharacterStat.HeadMesh, 40683, StatDetail.Base);
        character.Stats.Set(CharacterStat.CurrentMovementMode, (int)MovementState.Run, StatDetail.Base);
        character.Stats.Set(CharacterStat.Level, 60, StatDetail.Base);
        character.Stats.Set(CharacterStat.MaxHealth, 1000, StatDetail.Base);
        character.Stats.Set(CharacterStat.Health, 1000, StatDetail.Base);
        character.Stats.Set(CharacterStat.MaxNCU, 500, StatDetail.Base);
        SetRunSpeed(character, runSpeed);
        _registry.Register(character);
        _locality.RegisterDynel(character);
    }

    /// <summary>Connects a client for the player and lets it say hello: with the new movement, or an <paramref name="old"/> one's.</summary>
    internal Client Connect(Player player, Network? network = null, bool old = false)
    {
        var client = new Client(this, player, network ?? new Network());
        player.EnterOnline(client);
        client.BindPlayer(player);
        player.MarkClientInPlay(DateTime.UtcNow);
        _clients.Add(client);
        _locality.ActivatePlayerVisibility(player);
        client.Hello(old ? ClientHelloMessage.FirstVersion : ClientHelloMessage.MovementVersion);
        return client;
    }

    /// <summary>Something arrives at the other end later.</summary>
    internal void Post(double atMs, Action arrive) => _wire.Add((atMs, _order++, arrive));

    /// <summary>Time passes: a millisecond at a time what is on the wire arrives, clients make frames, the server ticks.</summary>
    internal void Run(double seconds, Action? eachMs = null)
    {
        double end = NowMs + (seconds * 1000.0);
        while (NowMs < end)
        {
            NowMs += 1.0;
            if (_wire.Count > 0)
            {
                foreach ((double At, long Order, Action Arrive) item in _wire.Where(item => item.At <= NowMs)
                             .OrderBy(item => item.At).ThenBy(item => item.Order).ToList())
                {
                    _wire.Remove(item);
                    item.Arrive();
                }
            }

            foreach (Client client in _clients)
                client.Frame();
            if (NowMs >= _nextTickMs)
            {
                _nextTickMs = Math.Max(_nextTickMs + TickMs, NowMs);
                Tick();
            }

            eachMs?.Invoke();
        }
    }

    void Tick()
    {
        OnTick?.Invoke();
        // Steps every character, players too, as the playfield's own tick does.
        _locality.Tick(TickMs / 1000.0);
        Movement.Tick(_players);
    }

    public void Dispose()
    {
        _services.Dispose();
        _world.Dispose();
        if (!ReferenceEquals(_clientWorld, _world))
            _clientWorld.Dispose();
    }

    /// <summary>What a connection does to the packets on it.</summary>
    internal sealed class Network
    {
        internal double DelayMs { get; init; } = 30;

        /// <summary>Up to this much more, each packet by itself.</summary>
        internal double JitterMs { get; init; }

        /// <summary>Of a hundred packets this many are lost: by TCP they come later and hold up all behind them, by UDP not at all.</summary>
        internal double LossPercent { get; init; }

        /// <summary>Datagrams: packets may overtake each other and be lost.</summary>
        internal bool Udp { get; init; }

        /// <summary>Set for a while, nothing arrives until it is cleared.</summary>
        internal double SilentUntilMs { get; set; }

        internal Random Random { get; } = new(4711);
    }

    /// <summary>One player's client, and the session that carries what the server sends it.</summary>
    internal sealed class Client : MovementTestSession
    {
        readonly MovementNetWorld _net;
        readonly Network _network;
        readonly CommandPacer _pacer = new();
        readonly MovementCommandsMessageHandler _commands = new();
        readonly ClientHelloMessageHandler _hello = new(new ZoneEngine_New.Core.Teams.TeamService());
        double _upMs;
        double _downMs;
        double _frameMs;

        internal Client(MovementNetWorld net, Player player, Network network)
        {
            _net = net;
            Of = player;
            _network = network;
            Body = new ClientBody(net);
            _frameMs = net.NowMs;
        }

        internal Player Of { get; }

        internal ClientBody Body { get; }

        internal MovementPredictor? Predictor { get; private set; }

        internal MovementSetupMessage? Setup { get; private set; }

        internal ServerClock Clock { get; } = new();

        internal Dictionary<int, SnapshotBuffer> Others { get; } = new();

        internal Dictionary<int, NpcPathMessage> Paths { get; } = new();

        internal List<MessageBody> Legacy { get; } = new();

        internal List<MovementStateMessage> States { get; } = new();

        internal List<MovementSnapshotMessage> Snapshots { get; } = new();

        /// <summary>The keys and heading for the client's next steps.</summary>
        internal MoveAxes Keys;
        internal float Yaw;
        /// <summary>Up is positive; only a flyer moves by it.</summary>
        internal float Pitch;
        internal bool Jump;
        internal MovementAction Action;

        /// <summary>Asked before every step.</summary>
        internal Action? BeforeStep { get; set; }

        /// <summary>Its clock against real time: 2 makes commands twice as fast.</summary>
        internal double ClockRate { get; set; } = 1.0;

        /// <summary>A modified client that says nothing for now.</summary>
        internal bool Withholds { get; set; }

        /// <summary>Commands made ahead of time do not slow this one down.</summary>
        internal bool IgnoresPacer { get; set; }

        /// <summary>The furthest the drawn character jumped by a correction.</summary>
        internal double WorstCorrection { get; private set; }

        internal double Smoothed { get; private set; }

        uint _snapshotTime;
        double _snapshotAtMs;

        /// <summary>The program hangs until then: no frames, and what comes in is only taken by the network.</summary>
        internal double FrozenUntilMs { get; set; }

        internal void Hello(int version)
            => Up(() => _hello.Handle(new ClientHelloMessage { Identity = Of.Identity, Version = version }, this), datagram: false);

        /// <summary>To the server.</summary>
        void Up(Action arrive, bool datagram)
        {
            double at = _net.NowMs + _network.DelayMs + (_network.Random.NextDouble() * _network.JitterMs);
            bool lost = _network.Random.NextDouble() * 100.0 < _network.LossPercent;
            if (datagram && _network.Udp)
            {
                if (lost || _network.SilentUntilMs > _net.NowMs)
                    return;
            }
            else
            {
                if (lost)
                    at += Math.Max(200.0, _network.DelayMs * 3.0);
                at = Math.Max(Math.Max(at, _upMs), _network.SilentUntilMs);
                _upMs = at;
            }

            _net.Post(at, arrive);
        }

        void Down(Action arrive, bool datagram)
        {
            double at = _net.NowMs + _network.DelayMs + (_network.Random.NextDouble() * _network.JitterMs);
            bool lost = _network.Random.NextDouble() * 100.0 < _network.LossPercent;
            if (datagram && _network.Udp)
            {
                if (lost || _network.SilentUntilMs > _net.NowMs)
                    return;
            }
            else
            {
                if (lost)
                    at += Math.Max(200.0, _network.DelayMs * 3.0);
                at = Math.Max(Math.Max(at, _downMs), _network.SilentUntilMs);
                _downMs = at;
            }

            _net.Post(at, arrive);
        }

        /// <summary>Every message to this client fails.</summary>
        internal bool Broken { get; set; }

        public override void Send(MessageBody body)
        {
            if (Broken)
                throw new InvalidOperationException("broken");
            switch (body)
            {
                case MovementSetupMessage setup:
                    Down(() =>
                    {
                        Setup = setup;
                        Predictor = new MovementPredictor(Body, setup.Mode);
                        Clock.Observe(setup.ServerTime, _net.NowMs);
                    }, datagram: false);
                    break;
                case MovementStateMessage state:
                    MovementStateMessage carried = Carry(state, state.WritePayload, (MovementStateMessage to, ref SpanReader r) => to.ReadPayload(ref r));
                    Down(() => Take(carried), datagram: false);
                    break;
                case MovementSnapshotMessage snapshot:
                    MovementSnapshotMessage copy = Carry(snapshot, snapshot.WritePayload, (MovementSnapshotMessage to, ref SpanReader r) => to.ReadPayload(ref r));
                    Down(() => Take(copy), datagram: true);
                    break;
                case NpcPathMessage path:
                    Down(() => Paths[path.Identity.Instance] = path, datagram: false);
                    break;
                case CharDCMoveMessage or FollowTargetMessage:
                    Legacy.Add(body);
                    break;
            }
        }

        delegate void Reader<in T>(T to, ref SpanReader reader);

        /// <summary>Over the wire's own bytes, so what it rounds is rounded.</summary>
        static T Carry<T>(T message, Action<PacketWriter> write, Reader<T> read) where T : MessageBody, new()
        {
            var writer = new PacketWriter(2048);
            write(writer);
            var reader = new SpanReader(writer.WrittenSpan);
            var copy = new T();
            read(copy, ref reader);
            if (reader.Failed)
                throw new InvalidOperationException(typeof(T).Name + " did not read back.");
            return copy;
        }

        void Take(MovementStateMessage state)
        {
            States.Add(state);
            if (Predictor == null)
                return;
            StateOutcome outcome = Predictor.Apply(state, out MsgVector3 offset);
            if (outcome != StateOutcome.Corrected)
                return;
            double meters = Math.Sqrt((offset.X * offset.X) + (offset.Y * offset.Y) + (offset.Z * offset.Z));
            WorstCorrection = Math.Max(WorstCorrection, meters);
            Smoothed += meters;
        }

        void Take(MovementSnapshotMessage snapshot)
        {
            Snapshots.Add(snapshot);
            Clock.Observe(snapshot.ServerTime, _net.NowMs);
            if (_snapshotTime == 0 || MovementNetcode.IsAfter(snapshot.ServerTime, _snapshotTime))
            {
                _snapshotTime = snapshot.ServerTime;
                _snapshotAtMs = _net.NowMs;
                _pacer.OnSnapshot(snapshot.CommandsWaiting);
            }

            Predictor?.Acknowledge(snapshot);
            foreach (SnapshotEntry entry in snapshot.Entries)
            {
                if (!Others.TryGetValue(entry.Character, out SnapshotBuffer? buffer))
                    Others[entry.Character] = buffer = new SnapshotBuffer();
                buffer.Add(snapshot.ServerTime, entry);
            }
        }

        /// <summary>The server time at which it draws the others now.</summary>
        internal uint ViewTime => unchecked(Clock.Now(_net.NowMs) - Setup!.InterpolationMs);

        /// <summary>One frame, here once a millisecond.</summary>
        internal void Frame()
        {
            if (_net.NowMs < FrozenUntilMs)
                return;
            double passed = _net.NowMs - _frameMs;
            _frameMs = _net.NowMs;
            if (Predictor is not { Ready: true } || Setup!.Mode == MovementMode.Legacy)
                return;
            int ticks = _pacer.Advance(passed * ClockRate / 1000.0);
            if (IgnoresPacer)
                _pacer.OnSnapshot(0);
            for (int i = 0; i < ticks; i++)
            {
                BeforeStep?.Invoke();
                Predictor.Tick(new MoveCommand
                {
                    Axes = Keys, Yaw = MovementAngles.PackYaw(Yaw), Jump = Jump, Action = (byte)Action,
                    Pitch = Body.Mode == MovementState.Fly ? MovementAngles.PackPitch(Pitch) : (short)0
                });
                Jump = false;
                Action = default;
            }

            bool resting = Keys.Bits == 0 && Body.IsAtRest;
            if (!Withholds && Predictor.IsPacketDue(_net.NowMs, Setup, resting))
                SendCommands(resting);
        }

        internal void SendCommands(bool resting = false)
        {
            if (Predictor!.BuildPacket(_net.NowMs, Setup!, resting) is not { } packet)
                return;
            packet.ViewTime = unchecked(ViewTime - (uint)ViewLieMs);
            packet.SnapshotTime = _snapshotTime;
            packet.SnapshotAgeMs = (ushort)(_net.NowMs - _snapshotAtMs);
            Deliver(packet);
        }

        /// <summary>How much older than it is it says its view of the others is.</summary>
        internal int ViewLieMs { get; set; }

        /// <summary>A stock client's move.</summary>
        internal void Move(MovementAction action, float x, float y, float z) => new CharDCMoveMessageHandler().Handle(
            new CharDCMoveMessage
            {
                Identity = Of.Identity,
                MoveType = (LostEden.Protocol.GameData.MovementAction)(byte)action,
                Position = new MsgVector3(x, y, z),
                Heading = new LostEden.Protocol.GameData.Quaternion(0, 0, 0, 1)
            }, this);

        internal MovementCommandsMessage? LastPacket { get; private set; }

        internal void Deliver(MovementCommandsMessage packet)
        {
            LastPacket = packet;
            MovementCommandsMessage carried = Carry(packet, packet.WritePayload, (MovementCommandsMessage to, ref SpanReader r) => to.ReadPayload(ref r));
            carried.Identity = Of.Identity;
            Up(() => _commands.Handle(carried, this), datagram: true);
        }

        /// <summary>How far the client's body is from the server's, now that nothing is on its way.</summary>
        internal double Apart
        {
            get
            {
                Vector3 server = Of.Position;
                MsgVector3 client = Body.Position;
                double dx = server.x - client.X, dy = server.y - client.Y, dz = server.z - client.Z;
                return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
            }
        }
    }

    /// <summary>The client's own character: a body of its own, stepped by the shared rules.</summary>
    internal sealed class ClientBody(MovementNetWorld net) : IPredictedBody, MovementBody.IWorld
    {
        readonly CharMovement _move = Create(net);
        MoveAxes _axes;
        bool _overVoid;

        static CharMovement Create(MovementNetWorld net)
        {
            var move = new CharMovement(isNpc: false, MovementConfig.Mass, MovementConfig.BodyRadius);
            move.Core.Surface = net._clientWorld.Surface;
            return move;
        }

        public MsgVector3 Position => new(_move.Core.Vehicle.Position.X, _move.Core.Vehicle.Position.Y, _move.Core.Vehicle.Position.Z);

        internal bool IsAtRest => MovementBody.IsAtRest(_move);

        internal MovementState Mode => (MovementState)_move.State;

        internal bool Airborne => _move.Core.Vehicle.Airborne;

        /// <summary>A modified client's longer steps: this much of each on top.</summary>
        internal float LongerSteps { get; set; }

        internal MovementBodyState Capture() => MovementBody.Capture(_move, _axes);

        public void Step(in MoveCommand command, bool again)
        {
            Vec3 from = _move.Core.Vehicle.Position;
            MovementBody.Step(_move, this, ref _axes, ref _overVoid, command);
            Vec3 to = _move.Core.Vehicle.Position;
            if (LongerSteps != 0f)
                _move.Core.Vehicle.Position = to + new Vec3((to.X - from.X) * LongerSteps, 0f, (to.Z - from.Z) * LongerSteps);
        }

        public void Restore(in MovementBodyState state, in MovementValues values)
        {
            MovementBody.Restore(_move, state, values);
            _axes = state.Axes;
            _overVoid = false;
        }

        public void TakeValues(in MovementValues values) => _move.SetStats(MovementBody.ToStats(values));

        public bool StopsStep(Vec3 from, Vec3 to) => !net._locality.ContainsWorldPosition(to.X, to.Z);

        public bool HasGroundBelow(Vec3 feet)
            => net._clientWorld.TryRaycastDown(new Vector3(feet.X, feet.Y + MovementConfig.VoidProbeLift, feet.Z), MovementConfig.VoidProbeDepth, out _);
    }
}

/// <summary>How many lines were logged.</summary>
internal sealed class CountingLogger : ZoneEngine_New.Core.Logging.IZoneLogger
{
    internal int Lines { get; private set; }
    internal List<string> Warnings { get; } = new();
    public void Debug(string message) { }
    public void Info(string message) => Lines++;
    public void Warn(string message)
    {
        Lines++;
        Warnings.Add(message);
    }

    public void Error(string message) => Lines++;
    public void Error(Exception exception, string message) => Lines++;
    public ZoneEngine_New.Core.Logging.IZoneLogger CreateForPlayfield(int playfieldId) => this;
}

/// <summary>The parts of a session no movement test uses.</summary>
internal abstract class MovementTestSession : ZoneEngine_New.Core.Network.IZoneSession
{
    public ZoneEngine_New.Core.Network.SessionState State { get; set; } = ZoneEngine_New.Core.Network.SessionState.InPlay;
    public Player? Player { get; private set; }
    public void BindPlayer(Player player) => Player = player;
    public void UnbindPlayer() => Player = null;
    public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
    /// <summary>Where the client was put in place by an N3Teleport.</summary>
    internal List<Vector3> SoftTeleports { get; } = new();
    public void SendIntrazoneTeleport(Vector3 landing, AORebirth.Core.Vector.Quaternion heading, int destinationKey) => SoftTeleports.Add(landing);
    public void Send(byte[] packet) { }
    public abstract void Send(MessageBody body);
    public void Send(MessageBody body, int sender, int receiver) => Send(body);
    public void SendInitiateCompression() { }
    public void Close() => State = ZoneEngine_New.Core.Network.SessionState.Closed;
}
