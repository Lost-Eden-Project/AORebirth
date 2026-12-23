namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.CompilerServices;

    using AORebirth.Core.GameData;
    using AORebirth.Enums;
    using AORebirth.World.Collision;
    using AORebirth.World.Pathfinding;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.MessageHandlers;
    using ZoneEngine_New.Core.Nanos;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using MovementState = ZoneEngine_New.Core.Movement.MovementState;
    using MsgQuaternion = LostEden.Protocol.GameData.Quaternion;
    using MsgVector3 = LostEden.Protocol.GameData.Vector3;
    using NVector3 = System.Numerics.Vector3;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Fear as retail plays it (capture 2026-12-11, Vortexx's Terrified; team request 76): StopMovingCmd, then a new run in
    /// any direction every second or two until the nano ends. The feared character does nothing else, and never leaves
    /// the ground it could have walked to.
    /// </summary>
    [TestClass]
    public sealed class FearDriverTests
    {
        const int PlayfieldId = 900376;
        const int FearId = 900280;
        const int RootId = 900281;
        const int ControlId = 900282;
        const int UniqueId = 900283;
        const int FearSeconds = 7;
        const int OtherSeconds = 3;

        /// <summary>The floor the characters stand on ends at z 20; the next one starts a metre further, with no way over.</summary>
        const float FloorEnd = 20f;

        static readonly NavMeshBuildSettings Agent = new()
        {
            CellSize = 0.13f, CellHeight = 0.15f, AgentRadius = 0.25f, AgentHeight = 0.5f, AgentMaxClimb = 0.3f, AgentMaxSlope = 60f
        };

        static NavMeshPathfinder? _finder;

        [ClassInitialize]
        public static void Bake(TestContext _)
            => _finder = NavMeshPathfinder.FromBytes(PlayfieldId, NavMeshFile.ToBytes(NavMeshBaker.Bake(Scene(), Agent)), Agent);

        [ClassCleanup]
        public static void Cleanup() => _finder?.Dispose();

        [TestMethod]
        public void AFearedPlayerIsStoppedAndRunsAboutUntilItEnds()
        {
            using var world = new World(_finder);
            Player player = world.Player(1, new Vector3(20, 0, 10));
            DateTime now = DateTime.UtcNow;
            world.Fear(player, now);
            world.Sent(player).Clear();

            var fear = new FearDriver(player);
            double run = Run(player, fear, now, FearSeconds, out HashSet<int> directions);

            List<MessageBody> sent = world.Sent(player);
            var stop = (StopMovingCmdMessage)sent.First(body => body is StopMovingCmdMessage);
            Assert.AreEqual((player.Identity, (byte)0, 2, 1), (stop.Identity, stop.Unknown, stop.Verification, stop.Unknown1), "as retail's");
            FollowTargetMessage[] legs = Legs(sent);
            Assert.IsTrue(sent.IndexOf(stop) < sent.IndexOf(legs[0]), "stopped, then sent running");
            Assert.IsTrue(legs.Length is >= 3 and <= 8, legs.Length + " legs in 7 s");
            Assert.IsTrue(legs.All(leg => leg.Path!.Waypoints.Count is >= 2 and <= FollowTargetMessage.MaxWaypoints));
            Assert.IsTrue(run > 8, "it ran " + run + " m");
            Assert.IsTrue(directions.Count >= 2, "not all one way");

            sent.Clear();
            NanoRuntime.Tick(player, now.AddSeconds(FearSeconds + 1));
            Assert.IsFalse(player.IsFeared);
            fear.Tick(now.AddSeconds(FearSeconds + 1));
            Assert.IsFalse(fear.Running);
            Assert.IsFalse(player.Motor.HasPath, "it stops where it is");
            Assert.IsTrue(sent.Exists(body => body is FollowTargetMessage { Target: { Target: { Instance: 0 } } }), "for everyone who sees it");
        }

        /// <summary>EXPLOIT: fear must never carry anyone over ground they could not walk: here, a gap a metre wide.</summary>
        [TestMethod]
        public void FearNeverLeavesTheGroundItCouldWalkTo()
        {
            using var world = new World(_finder);
            for (int i = 0; i < 25; i++)
            {
                Player player = world.Player(100 + i, new Vector3(20, 0, FloorEnd - 1));
                DateTime now = DateTime.UtcNow;
                world.Fear(player, now);
                Run(player, new FearDriver(player), now, 4, out _);
                foreach (FollowTargetMessage leg in Legs(world.Sent(player)))
                {
                    foreach (MsgVector3 point in leg.Path!.Waypoints)
                        Assert.IsTrue(point.Z <= FloorEnd && point.X is >= 0 and <= 40, "a leg to " + point);
                }

                Assert.IsTrue(player.Position.z <= FloorEnd + 0.1 && Math.Abs(player.Position.y) < 0.2, "ended at " + player.Position);
            }
        }

        [TestMethod]
        public void WithoutANavmeshItStandsStill()
        {
            using var world = new World(null);
            Player player = world.Player(1, new Vector3(20, 0, 10));
            DateTime now = DateTime.UtcNow;
            world.Fear(player, now);

            Assert.AreEqual(0, Run(player, new FearDriver(player), now, 3, out _), 0.01);
            Assert.AreEqual(0, Legs(world.Sent(player)).Length);
        }

        [TestMethod]
        public void ThePlayersOwnMovesDoNothingUntilItEnds()
        {
            using var world = new World(_finder);
            Player player = world.Player(1, new Vector3(20, 0, 10));
            DateTime now = DateTime.UtcNow;
            world.Fear(player, now);
            var fear = new FearDriver(player);
            fear.Tick(now);
            Assert.IsTrue(player.Motor.HasPath);

            var handler = new CharDCMoveMessageHandler();
            CharDCMoveMessage Move(float x) => new()
            {
                MoveType = LostEden.Protocol.GameData.MovementAction.ForwardStart,
                Heading = new MsgQuaternion { W = 1 },
                Position = new MsgVector3 { X = x, Z = 10 }
            };
            handler.Handle(Move(22), player.Session!);
            Assert.AreEqual(20d, player.Position.x, 0.001);
            Assert.IsTrue(player.Motor.HasPath, "the run goes on");

            NanoRuntime.Tick(player, now.AddSeconds(FearSeconds + 1));
            fear.Tick(now.AddSeconds(FearSeconds + 1));
            handler.Handle(Move(20), player.Session!);
            player.Motor.Tick(0.1);
            handler.Handle(Move(20.4f), player.Session!);
            Assert.AreEqual(20.4d, player.Position.x, 0.01, "the controls are back");
        }

        [TestMethod]
        public void ItNeitherCastsUsesNorSwings()
        {
            using var world = new World(_finder);
            Player player = world.Player(1, new Vector3(20, 0, 10));
            player.UploadedNanoIds.Add(FearId);
            NpcCharacter mob = world.Npc(2, new Vector3(21, 0, 10));
            Assert.AreEqual(NanoCastRefusal.None, NanoRuntime.TryStartCast(player, FearId, mob.Identity, DateTime.UtcNow), "fixture");
            Assert.IsNotNull(player.PendingCast);

            world.Fear(player, DateTime.UtcNow);

            Assert.IsNull(player.PendingCast, "the cast under way is lost");
            Assert.AreEqual(NanoCastRefusal.CasterFeared, NanoRuntime.TryStartCast(player, FearId, mob.Identity, DateTime.UtcNow));

            Assert.IsFalse(player.TryPreparePerkAction(1, out _), "nor a perk action");
            var weapon = new CharacterWeapon();
            player.SetWeapon(WeaponSlot.MainHand, weapon);
            player.StartFighting(mob.Identity, 0);
            for (int i = 0; i < 100; i++)
                player.Tick(0.1);
            Assert.AreEqual(1000, mob.Stats.Get(CharacterStat.Health), "10 s beside it without a swing");
        }

        /// <summary>EXPLOIT: an item asked for just before the fear must not run under it, nor be spent or stay locked.</summary>
        [TestMethod]
        public void AnItemQueuedBeforeTheFearIsNotUsedAndNotSpent()
        {
            using var world = new World(_finder);
            Player player = world.Player(1, new Vector3(20, 0, 10));
            player.Stats.Set(CharacterStat.Health, 200);
            Item potion = world.Potion(player);
            var slot = new Identity { Type = IdentityType.Inventory, Instance = 64 };
            Assert.AreEqual(ItemUseStart.Started, world.Uses.TryBegin(player, slot, potion));

            world.Fear(player, DateTime.UtcNow);
            world.Uses.Tick(3.0);
            Assert.AreEqual(200, player.Stats.Get(CharacterStat.Health));
            Assert.AreEqual(3, potion.StackCount);
            Assert.IsFalse(potion.Locked);

            world.Sent(player).Clear();
            new GenericCmdMessageHandler(new StubInventoryRepository(), new StubItemBuilder()).Handle(
                new GenericCmdMessage { Identity = player.Identity, Action = GenericCmdAction.Use, User = player.Identity, Target = slot },
                player.Session!);
            Assert.IsFalse(world.Uses.HasPending(player.Identity.Instance), "nor may it ask for another");
            Assert.IsTrue(world.Sent(player).Exists(body => body is GenericCmdMessage { Temp1: 2 }), "it is told so");
        }

        /// <summary>
        /// EXPLOIT: a use outlasting a short fear must not fire from wherever the fear carried the player, nor may the ones
        /// queued behind it.
        /// </summary>
        [TestMethod]
        public void UsesOutlastingTheFearAreLostUnspent()
        {
            using var world = new World(_finder);
            Player player = world.Player(1, new Vector3(20, 0, 10));
            player.Stats.Set(CharacterStat.Health, 200);
            Item first = world.Potion(player, 64, delay: 2000);
            Item second = world.Potion(player, 65, delay: 100);
            world.Uses.TryBegin(player, new Identity { Type = IdentityType.Inventory, Instance = 64 }, first);
            world.Uses.TryBegin(player, new Identity { Type = IdentityType.Inventory, Instance = 65 }, second);
            Assert.IsTrue(first.Locked);

            DateTime now = DateTime.UtcNow;
            world.Fear(player, now);
            Assert.IsFalse(world.Uses.HasPending(player.Identity.Instance));
            NanoRuntime.Tick(player, now.AddSeconds(FearSeconds + 1));
            Assert.IsFalse(player.IsFeared);
            for (int i = 0; i < 30; i++)
                world.Uses.Tick(1.0);

            Assert.AreEqual(200, player.Stats.Get(CharacterStat.Health));
            Assert.AreEqual((3, 3, false, false), (first.StackCount, second.StackCount, first.Locked, second.Locked));
        }

        /// <summary>The ways to act that do not go through a use: the reload button and picking an item up.</summary>
        [TestMethod]
        public void NeitherReloadsNorPicksUp()
        {
            using var world = new World(_finder);
            Player player = world.Player(1, new Vector3(20, 0, 10));
            Item gun = TestWorld.CreateItem();
            gun.Definition.Stats[CharacterStat.MaxEnergy] = 10;
            gun.Definition.Stats[CharacterStat.AmmoType] = 1;
            gun.ClipRounds = 0;
            var weapon = new CharacterWeapon();
            typeof(CharacterWeapon).GetProperty(nameof(CharacterWeapon.Item))!.SetValue(weapon, gun);
            player.SetWeapon(WeaponSlot.MainHand, weapon);
            var actions = new CharacterActionMessageHandler(
                (InventoryActionService)RuntimeHelpers.GetUninitializedObject(typeof(InventoryActionService)),
                new ZoneEngine_New.Core.Teams.TeamService(null, () => DateTime.UtcNow, (_, action) => action()));
            var pickups = new ClientGetItemMessageHandler(
                (InventoryActionService)RuntimeHelpers.GetUninitializedObject(typeof(InventoryActionService)));
            Identity onTheGround = world.HeldUnique(player);

            // Each answers with a line of text: no ammo, and already holding the unique item.
            int Answers(Action act)
            {
                world.Sent(player).Clear();
                act();
                return world.Sent(player).Count;
            }

            void Reload() => actions.Handle(new CharacterActionMessage
            {
                Identity = player.Identity, Action = CharacterActionType.Reload, Target = player.Identity
            }, player.Session!);
            void PickUp() => pickups.Handle(new PickUpMessage { Identity = player.Identity, Target = onTheGround }, player.Session!);

            Assert.IsTrue(Answers(Reload) > 0, "fixture");
            Assert.IsTrue(Answers(PickUp) > 0, "fixture");
            world.Fear(player, DateTime.UtcNow);
            Assert.AreEqual(0, Answers(Reload));
            Assert.AreEqual(0, Answers(PickUp));
        }

        [TestMethod]
        [DataRow(MovementState.Sit)]
        [DataRow(MovementState.Sleep)]
        [DataRow(MovementState.Lounge)]
        public void ItGetsUpToRun(MovementState pose)
        {
            using var world = new World(_finder);
            // No player reaches sleep or lounge through the movement rules; a monster may be placed in them.
            NpcCharacter mob = world.Npc(1, new Vector3(20, 0, 10));
            mob.Motor.ApplyAction(pose switch
            {
                MovementState.Sit => ZoneEngine_New.Core.Movement.MovementAction.SwitchToSit,
                MovementState.Sleep => ZoneEngine_New.Core.Movement.MovementAction.SwitchToSleep,
                _ => ZoneEngine_New.Core.Movement.MovementAction.SwitchToLounge
            });
            Assert.AreEqual(pose, mob.Motor.State, "fixture");
            DateTime now = DateTime.UtcNow;
            world.Fear(mob, now);
            Assert.IsTrue(Run(mob, new FearDriver(mob), now, 3, out _) > 1, "in " + mob.Motor.State);
        }

        /// <summary>
        /// EXPLOIT: fear longer than leash.outOfSightSeconds must not make the monster give its enemies up and heal; and the
        /// path it then sets off on is not wiped by the fear's own end.
        /// </summary>
        [TestMethod]
        public void FearDoesNotRunTheOutOfSightClockNorWipeTheNextPath()
        {
            using var world = new World(_finder);
            NpcCharacter mob = world.Npc(2, new Vector3(5, 0, 10));
            Player player = world.Player(1, new Vector3(35, 0, 10));
            NpcBrain brain = NpcBrain.Create(mob, mob.Position);
            brain.Hate.Add(player.Identity, 100);
            world.Fear(mob, DateTime.UtcNow);
            brain.Hate.MarkSeen(player.Identity, DateTime.UtcNow.AddMinutes(-1));
            for (int i = 0; i < 10; i++)
                mob.Tick(0.1);
            Assert.IsTrue((DateTime.UtcNow - brain.Hate.LastSeenUtc(player.Identity)).TotalSeconds < 5);

            NanoRuntime.Tick(mob, DateTime.UtcNow.AddSeconds(FearSeconds + 1));
            world.Sent(player).Clear();
            mob.Tick(NpcAiRules.BrainThinkSeconds);
            Assert.IsTrue(brain.Hate.Contains(player.Identity));
            Assert.IsTrue(mob.Motor.HasPath, "after its enemy at the first think");
        }

        [TestMethod]
        public void AFearedMonsterRunsAboutAndThenFightsOn()
        {
            using var world = new World(_finder);
            NpcCharacter mob = world.Npc(2, new Vector3(20, 0, 10));
            Player player = world.Player(1, new Vector3(22, 0, 10));
            NpcBrain brain = NpcBrain.Create(mob, mob.Position);
            brain.Hate.Add(player.Identity, 100);
            world.Fear(mob, DateTime.UtcNow);
            world.Sent(player).Clear();

            double run = 0;
            for (int i = 0; i < 40; i++)
            {
                Vector3 from = mob.Position;
                mob.Tick(0.1);
                run += Flat(from, mob.Position);
            }

            Assert.IsTrue(run > 1, "it ran " + run + " m");
            Assert.AreEqual(1000, player.Stats.Get(CharacterStat.Health), "and attacked nobody");
            var stop = (StopMovingCmdMessage)world.Sent(player).First(body => body is StopMovingCmdMessage);
            Assert.AreEqual(StopMovingCmdMessage.Verified, stop.Verification, "retail's for a monster");
            Assert.IsTrue(brain.Hate.Contains(player.Identity), "the fight is not forgotten");
            Assert.IsFalse(brain.IsEvading);

            NanoRuntime.Tick(mob, DateTime.UtcNow.AddSeconds(FearSeconds + 1));
            mob.Tick(0.1);
            Assert.IsFalse(mob.IsFeared);
            for (int i = 0; i < 10; i++)
                brain.Tick(NpcAiRules.BrainThinkSeconds);
            Assert.AreEqual(player.Identity, brain.CurrentTarget, "back to its fight");
        }

        [TestMethod]
        public void ARootHoldsItInPlaceAndItRunsOnceTheRootEnds()
        {
            using var world = new World(_finder);
            Player player = world.Player(1, new Vector3(20, 0, 10));
            DateTime now = DateTime.UtcNow;
            world.Fear(player, now);
            var fear = new FearDriver(player);
            fear.Tick(now);
            Assert.IsTrue(player.Motor.HasPath);

            world.Apply(player, player, RootId, now);
            Assert.IsTrue(player.IsRooted);
            world.Sent(player).Clear();
            Assert.AreEqual(0, Run(player, fear, now.AddSeconds(0.1), 2.5, out _), 0.01);
            Assert.AreEqual(0, Legs(world.Sent(player)).Length);

            NanoRuntime.Tick(player, now.AddSeconds(3.1));
            Assert.IsFalse(player.IsRooted);
            Assert.IsTrue(player.IsFeared);
            Assert.IsTrue(Run(player, fear, now.AddSeconds(3.2), 2, out _) > 1);
        }

        /// <summary>Fear on a mind-controlled player: it runs about, and the control goes on after it.</summary>
        [TestMethod]
        public void FearComesBeforeMindControl()
        {
            using var world = new World(_finder);
            Player player = world.Player(1, new Vector3(20, 0, 10));
            NpcCharacter boss = world.Npc(2, new Vector3(25, 0, 10));
            DateTime now = DateTime.UtcNow;
            world.Fear(player, now);
            world.Apply(boss, player, ControlId, now);
            Assert.IsTrue(player.IsMindControlled);

            var fear = new FearDriver(player);
            fear.Tick(now);
            player.MindControl.Tick(now);
            fear.Tick(now.AddSeconds(2.1));
            Assert.IsTrue(player.Motor.HasPath);
            player.MindControl.Tick(now.AddSeconds(2.2));
            Assert.IsTrue(player.Motor.HasPath, "the control leaves the run alone");

            // The control ends first: the player still has no controls.
            NanoRuntime.Tick(player, now.AddSeconds(3.1));
            Assert.IsFalse(player.IsMindControlled);
            player.MindControl.Tick(now.AddSeconds(3.1));
            Assert.IsTrue(player.Motor.HasPath);
            Assert.IsTrue(player.IsAiControlled);
        }

        [TestMethod]
        public void TheDeadStopRunning()
        {
            using var world = new World(_finder);
            Player player = world.Player(1, new Vector3(20, 0, 10));
            DateTime now = DateTime.UtcNow;
            world.Fear(player, now);
            var fear = new FearDriver(player);
            fear.Tick(now);
            player.Stats.Set(CharacterStat.Health, 0);
            player.OnDeath(null);
            fear.Tick(now.AddSeconds(0.1));
            Assert.IsFalse(player.Motor.HasPath);
            Assert.IsFalse(fear.Running);
        }

        /// <summary>The real records: Vortexx's Terrified and the Alien Mine's Fear.</summary>
        [TestMethod]
        [DataRow(280868)]
        [DataRow(287854)]
        public void TheRealFearsTakeHold(int nanoId)
        {
            var catalog = new ItemTemplateCatalog(new GameDataStore(new StubLogger()), new StubLogger());
            if (!catalog.TryGet(nanoId, out ItemTemplate real))
                Assert.Inconclusive("The runtime items.dat lacks " + nanoId + ".");

            using var world = new World(_finder, real);
            Player player = world.Player(1, new Vector3(20, 0, 10));
            NpcCharacter mob = world.Npc(2, new Vector3(21, 0, 10));
            world.Fear(player, DateTime.UtcNow, nanoId, mob);
            player.Tick(0.1);
            Assert.IsTrue(player.Motor.HasPath);
        }

        static double Run(Character character, FearDriver fear, DateTime now, double seconds, out HashSet<int> directions)
        {
            directions = new HashSet<int>();
            double run = 0;
            for (double at = 0; at < seconds - 0.05; at += 0.1)
            {
                Vector3 from = character.Position;
                fear.Tick(now.AddSeconds(at));
                character.Motor.Tick(0.1);
                double step = Flat(from, character.Position);
                run += step;
                if (step > 0.1)
                    directions.Add((int)Math.Floor(Math.Atan2(character.Position.z - from.z, character.Position.x - from.x) / (Math.PI / 4)));
            }

            return run;
        }

        static FollowTargetMessage[] Legs(List<MessageBody> sent)
            => sent.OfType<FollowTargetMessage>().Where(message => message.Path != null).ToArray();

        static double Flat(Vector3 a, Vector3 b) => Math.Sqrt(((a.x - b.x) * (a.x - b.x)) + ((a.z - b.z) * (a.z - b.z)));

        /// <summary>Two floors at y 0, x 0..40: z 0..20, and z 21..41 past the gap.</summary>
        static PlayfieldCollisionSet Scene()
        {
            var vertices = new List<NVector3>();
            var triangles = new List<CollisionTriangle>();
            foreach (float z in new[] { 0f, FloorEnd + 1 })
            {
                int start = vertices.Count;
                vertices.Add(new(0, 0, z));
                vertices.Add(new(40, 0, z));
                vertices.Add(new(40, 0, z + 20));
                vertices.Add(new(0, 0, z + 20));
                triangles.Add(new CollisionTriangle(start, start + 1, start + 3));
                triangles.Add(new CollisionTriangle(start + 1, start + 2, start + 3));
                triangles.Add(new CollisionTriangle(start, start + 3, start + 1));
                triangles.Add(new CollisionTriangle(start + 1, start + 3, start + 2));
            }

            return new PlayfieldCollisionSet(
                PlayfieldId,
                new[] { new CollisionTriangleMesh(vertices.ToArray(), triangles.ToArray(), cellId: null, source: "fear") },
                terrain: null);
        }

        static ItemTemplate Nano(int id, FunctionType function, int seconds, int strain, params object[] arguments)
            => new()
            {
                Id = id,
                Name = function.ToString(),
                Quality = 1,
                Flags = (int)(NanoFlags.IsHostile | NanoFlags.IsBuff),
                Stats = new Dictionary<CharacterStat, int>
                {
                    [CharacterStat.TimeExist] = seconds * 100,
                    [CharacterStat.Level] = 1,
                    [CharacterStat.MetaType] = strain,
                    [CharacterStat.AttackRange] = 30,
                    [CharacterStat.AttackDelay] = 500,
                },
                SpellList = new Dictionary<EventType, List<ItemSpell>>
                {
                    [EventType.OnUse] =
                    [
                        new ItemSpell
                        {
                            FunctionType = (int)function,
                            Target = (int)ItemTarget.Target,
                            TickCount = 1,
                            Arguments = arguments.ToList(),
                            Requirements = new List<ItemRequirement>(),
                        },
                    ],
                },
            };

        sealed class StubCatalog : IItemTemplateCatalog
        {
            public bool TryGet(int aoid, out ItemTemplate template)
            {
                template = null!;
                return false;
            }

            public ItemTemplate Require(int aoid) => throw new KeyNotFoundException();
        }

        sealed class World : IDisposable
        {
            readonly DynelRegistry _registry = new();
            readonly PlayfieldLocality _locality = new(PlayfieldId, null);
            readonly ServiceProvider _services;
            readonly Playfield _playfield;
            readonly PlayfieldWorldSimulation _world;

            internal World(NavMeshPathfinder? finder, ItemTemplate? real = null)
            {
                var logger = new StubLogger();
                var data = new GameDataStore(logger);
                DestinationsCatalog.Instance.ConfigureRoot(data.RootPath);
                _world = PlayfieldWorldSimulation.Create(
                    PlayfieldId, new PlayfieldGeometryData { Collision = Scene() }, meta: null, DestinationsCatalog.Instance, data, logger);
                StubItemBuilder items = new StubItemBuilder().Add(Nano(FearId, FunctionType.Fear, FearSeconds, 883))
                    .Add(Nano(RootId, FunctionType.RestrictAction, OtherSeconds, 884, Character.RestrictMovementBit)).Add(Nano(ControlId, FunctionType.MindControl, OtherSeconds, 885));
                if (real != null)
                    items.Add(real);
                _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                InventoryMoveService moves = MoveService();
                Uses = new ItemUseService(_playfield, logger, moves, new StubInventoryRepository(), items);
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(_locality)
                    .AddSingleton(new WorldSimulationAccess { Instance = _world })
                    .AddSingleton(new ReachMaps())
                    .AddSingleton<IGameData>(new StubGameData(HashItemCatalog.Parse("{}"), rootPath: data.RootPath))
                    .AddSingleton<IItemBuilder>(items)
                    .AddSingleton<IItemTemplateCatalog>(new StubCatalog())
                    .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                    .AddSingleton(moves)
                    .AddSingleton(Uses)
                    .BuildServiceProvider();
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);
                Set("_pathfinder", finder);
            }

            internal ItemUseService Uses { get; }

            static InventoryMoveService MoveService()
            {
                var service = (InventoryMoveService)RuntimeHelpers.GetUninitializedObject(typeof(InventoryMoveService));
                const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
                typeof(InventoryMoveService).GetField("_gate", Private)!.SetValue(service, new object());
                FieldInfo pending = typeof(InventoryMoveService).GetField("_pending", Private)!;
                pending.SetValue(service, Activator.CreateInstance(pending.FieldType));
                return service;
            }

            void Set(string field, object? value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

            internal void Fear(Character target, DateTime at, int nanoId = FearId, Character? source = null)
            {
                Apply(source ?? target, target, nanoId, at);
                Assert.IsTrue(target.IsFeared);
            }

            internal void Apply(Character source, Character target, int nanoId, DateTime at)
                => Assert.IsTrue(NanoRuntime.TryApplyImmediate(source, target, nanoId, _services.GetRequiredService<IItemBuilder>(),
                    _services.GetRequiredService<IInventoryRepository>(), at), nanoId + " lands");

            internal List<MessageBody> Sent(Player player) => ((RecordingZoneSession)player.Session!).Sent;

            internal Player Player(int id, Vector3 at)
            {
                Player player = TestWorld.CreatePlayer(id);
                var session = new RecordingZoneSession { State = SessionState.InPlay };
                session.BindPlayer(player);
                player.Session = session;
                Place(player, at);
                return player;
            }

            internal NpcCharacter Npc(int id, Vector3 at)
            {
                var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new StubItemBuilder()) { Attackable = true };
                Place(npc, at);
                return npc;
            }

            void Place(Character character, Vector3 at)
            {
                character.Playfield = _playfield;
                character.Position = at;
                foreach (CharacterStat stat in new[] { CharacterStat.MaxHealth, CharacterStat.Health, CharacterStat.MaxNanoEnergy, CharacterStat.CurrentNano })
                    character.Stats.Set(stat, 1000);
                character.Stats.Set(CharacterStat.Level, 150);
                character.Stats.Set(CharacterStat.MaxNCU, 500);
                character.Stats.Set(CharacterStat.RunSpeed, 500);
                _registry.Register(character);
                _locality.RegisterDynel(character);
                for (int i = 0; i < 5; i++)
                    character.Motor.Tick(0.1);
            }

            /// <summary>A unique item on the ground beside the player, who already holds one.</summary>
            internal Identity HeldUnique(Player player)
            {
                var template = new ItemTemplate { Id = UniqueId, Quality = 1, Name = "Only one", Flags = (int)ItemFlags.Unique,
                    Stats = new Dictionary<CharacterStat, int> { [CharacterStat.Can] = (int)CanFlags.Carry } };
                ((StubItemBuilder)_services.GetRequiredService<IItemBuilder>()).Add(template);
                typeof(Container).GetProperty(nameof(Container.IsHydrated))!.SetValue(player.Inventory.Bank, true);
                player.Inventory.Inventory.Content[70] = _services.GetRequiredService<IItemBuilder>().CreateWithNewInstance(UniqueId, UniqueId, 1, ItemSource.Other);
                var item = new WorldItem(_registry.AllocateStaticDynelIdentity(), template, UniqueId, UniqueId, 1)
                {
                    Playfield = _playfield, Position = player.Position
                };
                _registry.Register(item);
                return item.Identity;
            }

            internal Item Potion(Player player, int slot = 64, int delay = 150)
            {
                Item item = TestWorld.CreateItem();
                item.StackCount = 3;
                item.Definition.Stats[CharacterStat.Can] = (int)(CanFlags.Use | CanFlags.Consume | CanFlags.Stackable);
                item.Definition.Stats[CharacterStat.AttackDelay] = delay;
                item.SpellList[EventType.OnUse] =
                [
                    new ItemSpell
                    {
                        FunctionType = (int)FunctionType.Hit, Target = (int)ItemTarget.User,
                        Arguments = new List<object> { (int)CharacterStat.Health, 100 }
                    }
                ];
                player.Inventory.Inventory.Content[slot] = item;
                return item;
            }

            public void Dispose()
            {
                _services.Dispose();
                _world.Dispose();
            }
        }
    }
}
