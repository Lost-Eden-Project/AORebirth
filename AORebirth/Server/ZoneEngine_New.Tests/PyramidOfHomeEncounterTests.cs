namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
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
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Teams;
using ZoneEngine_New.Core.Trade;
using ZoneEngine_New.Core.WorldSimulation;

using EventType = AORebirth.Enums.EventType;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Pyramid of Home (8020 / 8030 / 8050), team request #171, live capture 2026-12-13. Each test drives the encounter the way
/// the engine runs it and fails where the raid would be stuck or the fight would not progress:
/// <list type="bullet">
/// <item>Altar of Purification 302691 (CastBuff 53242) takes Festering Skin / Call of Rust off a player who steps in;</item>
/// <item>operator 121 (MustBeInRaid) lets a raid through the Energy Vortexes and Gateways and turns everyone else away;</item>
/// <item>a boss's 3 s spawn nano (flag bit 20) lasts until the boss dies, and its end brings what the fight needs:
/// the Nameless One's Waking Nightmare 302796 brings Phobettor (SpawnMonsterRot 53192, with its heading);</item>
/// <item>Aggressive Parasites 302838 (53241) turns a fighting player onto the Hiisi Berserker that cast it;</item>
/// <item>an Unstable Rift 302809 takes Phobettor's Mirror of the Xan 302808 down when he walks into it.</item>
/// </list>
/// </summary>
[TestClass]
public sealed class PyramidOfHomeEncounterTests
{
    const int FesteringSkin = 302677;
    const int CallOfRust = 302702;
    const int AltarOfPurification = 302691;
    const int WakingNightmare = 302796;
    const int MirrorOfTheXan = 302808;
    const int ShatteredMirrorFlagBit = 5;
    const int MirrorStrain = 821;
    const int AggressiveParasites = 302838;
    const string RiftHash = "RIFT";
    const int RiftTemplate = 302809;
    const int RiftMesh = 200990;
    const string PhobettorHash = "IMOL";
    static readonly Vector3 RiftSite = new(20f, 0f, 20f);
    static readonly Vector3 PhobettorSpawn = new(30f, 0f, 40f);

    /// <summary>Pyramid spawn nanos: NotRemovable, IsHostile, IsBuff, NoTimerNotify and bit 20 (Flags 1687552).</summary>
    const NanoFlags SpawnNanoFlags = NanoFlags.NotRemovable | NanoFlags.IsHostile | NanoFlags.IsBuff | NanoFlags.NoTimerNotify
        | NanoFlags.LastsUntilNpcDeath;

    // ---- 1. Altar of Purification (CastBuff 53242) ----

    [TestMethod]
    public void TheAltarOfPurificationEndsFesteringSkinOnThePlayerWhoStepsInAndTellsTheClient()
    {
        using var world = new World();
        Player player = world.AddPlayer(433);
        NpcCharacter azdaja = world.AddNpc(9001);
        Land(player, Debuff(FesteringSkin), azdaja);
        world.Session(player).Sent.Clear();

        world.StepOnto(Altar(), player);

        Assert.IsFalse(player.TryGetBuff(FesteringSkin, out _), "Festering Skin ends at the altar.");
        BuffMessage end = world.Session(player).Sent.OfType<BuffMessage>().Single();
        Assert.AreEqual(0, end.Unknown1, "The end the client reads as 'this nano ended'.");
        Assert.AreEqual(IdentityType.NanoProgram, end.Buff.Type);
        Assert.AreEqual(FesteringSkin, end.Buff.Instance);
        Assert.AreEqual(player.Identity, end.Identity);
    }

    [TestMethod]
    public void TheAltarEndsCallOfRustAndLeavesAPlayerWithoutEitherDebuffAlone()
    {
        using var world = new World();
        Player rusted = world.AddPlayer(481);
        Player clean = world.AddPlayer(450);
        NpcCharacter azdaja = world.AddNpc(9001);
        Land(rusted, Debuff(CallOfRust), azdaja);
        Land(clean, Nano(302999, durationCentiseconds: 18000, can: CanFlags.ApplyOnFriendly, flags: NanoFlags.IsBuff), clean);
        world.Session(rusted).Sent.Clear();
        world.Session(clean).Sent.Clear();

        world.StepOnto(Altar(), rusted);
        world.StepOnto(Altar(), clean);

        Assert.IsFalse(rusted.TryGetBuff(CallOfRust, out _));
        Assert.AreEqual(CallOfRust, world.Session(rusted).Sent.OfType<BuffMessage>().Single().Buff.Instance);
        Assert.IsTrue(clean.TryGetBuff(302999, out _), "The altar only takes its two debuffs.");
        // Standing beside the cleansed player it sees that player's debuff go, and nothing of its own.
        Assert.AreEqual(0, world.Session(clean).Sent.OfType<BuffMessage>().Count(message => message.Identity == clean.Identity));
    }

    // ---- 2. Operator 121 (MustBeInRaid) ----

    [TestMethod]
    public void ARaidMemberPassesTheEnergyVortexAndTheGatewayAndAnyoneElseIsTurnedAway()
    {
        using var world = new World();
        Player leader = world.AddPlayer(433);
        Player member = world.AddPlayer(446);
        Player teamOnly = world.AddPlayer(452);
        Player teamMate = world.AddPlayer(445);
        Player loner = world.AddPlayer(481);
        world.Join(leader, member);
        world.Join(teamOnly, teamMate);
        Assert.IsTrue(world.Teams.ConvertToRaid(leader));

        foreach (Player raider in new[] { leader, member })
        {
            Assert.IsTrue(CanUseVortex(raider), raider.FirstName + " is in the raid and may use the vortex.");
            Assert.AreEqual("Through the gateway", GatewayText(world, raider));
        }

        foreach (Player outsider in new[] { teamOnly, loner })
        {
            Assert.IsFalse(CanUseVortex(outsider), outsider.FirstName + " is not in a raid.");
            Assert.AreEqual("You must be in a raid.", GatewayText(world, outsider));
        }
    }

    [TestMethod]
    public void LeavingTheRaidTeamClosesTheVortexAgain()
    {
        using var world = new World();
        Player leader = world.AddPlayer(433);
        Player member = world.AddPlayer(446);
        world.Join(leader, member);
        Assert.IsTrue(world.Teams.ConvertToRaid(leader));
        Assert.IsTrue(CanUseVortex(member));

        world.Teams.TryHandle(member, new CharacterActionMessage
        {
            Identity = member.Identity, Action = CharacterActionType.LeaveTeam, Target = member.Identity
        });

        Assert.IsFalse(CanUseVortex(member), "Out of the raid, out of the Pyramid's vortexes.");
    }

    // ---- 3 + 6. Bit 20 spawn nanos, SpawnMonsterRot ----

    [TestMethod]
    public void TheNamelessOnesWakingNightmareLastsUntilHeDiesAndHisDeathBringsPhobettorFacingTheWayTheDataSays()
    {
        using var world = new World();
        NpcCharacter nameless = world.AddNpc(2074133035);
        DateTime landed = DateTime.UtcNow;
        Assert.AreEqual(BuffApplyDecision.Apply, nameless.TryApplyBuff(WakingNightmareNano(), nameless.Identity, landed,
            out Buff? nightmare, out _));

        // 300 cs on file; the capture saw him run it for minutes, until he died.
        Assert.IsFalse(nightmare!.IsExpired(landed.AddSeconds(3)), "Bit 20: TimeExist does not end it on a monster.");
        Assert.IsFalse(nightmare.IsExpired(landed.AddMinutes(20)), "However long the fight runs.");
        Assert.AreEqual(0, world.NpcsNear(PhobettorSpawn).Count, "Phobettor is not up while the Nameless One stands.");

        nameless.Stats.Set(CharacterStat.Health, 0);
        NanoRuntime.ClearBuffsOnDeath(nameless);

        Assert.IsFalse(nameless.TryGetBuff(WakingNightmare, out _));
        NpcCharacter phobettor = world.NpcsNear(PhobettorSpawn).Single();
        Assert.AreEqual(PhobettorSpawn.x, phobettor.Position.x, 0.01);
        Assert.AreEqual(PhobettorSpawn.z, phobettor.Position.z, 0.01);
        // Unk151 180: a half turn about the vertical axis.
        Assert.AreEqual(1.0, Math.Abs(phobettor.Rotation.y), 0.001, "Phobettor faces 180 degrees.");
        Assert.AreEqual(0.0, phobettor.Rotation.w, 0.001);
    }

    [TestMethod]
    public void ABitTwentyNanoOnAPlayerOrAPetStillEndsAtItsTimeExist()
    {
        using var world = new World();
        Player player = world.AddPlayer(433);
        DateTime landed = DateTime.UtcNow;
        Assert.AreEqual(BuffApplyDecision.Apply, player.TryApplyBuff(WakingNightmareNano(), player.Identity, landed,
            out Buff? onPlayer, out _));

        Assert.IsTrue(onPlayer!.IsExpired(landed.AddSeconds(3)), "Only a monster keeps a bit-20 nano until death.");
    }

    // ---- 5. AttackCaster (53241) ----

    [TestMethod]
    public void AggressiveParasitesTurnsAPlayerFightingSomethingElseOntoTheBerserker()
    {
        using var world = new World();
        Player player = world.AddPlayer(446);
        NpcCharacter shaman = world.AddNpc(2074056620);
        NpcCharacter berserker = world.AddNpc(2074056621);
        player.StartFighting(shaman.Identity, 0);
        Assert.AreEqual(shaman.Identity, player.FightingTarget);
        world.Session(player).Sent.Clear();

        Assert.IsTrue(ItemUseFunctions.TryExecute(AggressiveParasites, player, berserker, AttackCasterRow(), world.Inventory,
            world.Items));

        Assert.AreEqual(berserker.Identity, player.FightingTarget, "The player now attacks the Berserker.");
    }

    [TestMethod]
    public void AggressiveParasitesDoesNothingWithoutACasterOrOnADeadCaster()
    {
        using var world = new World();
        Player player = world.AddPlayer(446);
        NpcCharacter shaman = world.AddNpc(2074056620);
        NpcCharacter berserker = world.AddNpc(2074056621);
        player.StartFighting(shaman.Identity, 0);
        berserker.Stats.Set(CharacterStat.Health, 0);

        Assert.IsFalse(ItemUseFunctions.TryExecute(AggressiveParasites, player, null, AttackCasterRow(), world.Inventory, world.Items));
        Assert.IsFalse(ItemUseFunctions.TryExecute(AggressiveParasites, player, berserker, AttackCasterRow(), world.Inventory,
            world.Items));
        Assert.AreEqual(shaman.Identity, player.FightingTarget, "The player keeps its fight.");
    }

    // ---- 7. NPC walk-in on a HasRunningNano row ----

    [TestMethod]
    public void PhobettorWalkingIntoAnUnstableRiftLosesMirrorOfTheXanAndItsEndRuns()
    {
        using var world = new World();
        WorldItem rift = world.SpawnRift();
        NpcCharacter phobettor = world.AddNpc(2074133113);
        Assert.AreEqual(BuffApplyDecision.Apply, phobettor.TryApplyBuff(MirrorNano(), phobettor.Identity, DateTime.UtcNow,
            out _, out _));
        NpcCharacter add = world.AddNpc(2074133114);

        world.WalkOnto(add, rift.Position);
        world.WalkOnto(phobettor, rift.Position);

        Assert.IsFalse(phobettor.TryGetBuff(MirrorOfTheXan, out _), "The rift takes Mirror of the Xan down.");
        Assert.AreEqual(1 << ShatteredMirrorFlagBit,
            phobettor.Stats.GetOrZero(CharacterStat.NPCFlags) & (1 << ShatteredMirrorFlagBit),
            "Its OnTerminate (Shattered Mirror) ran.");
        Assert.AreEqual(0, add.Stats.GetOrZero(CharacterStat.NPCFlags), "An NPC without the Mirror is untouched.");
        Assert.AreSame(world.Playfield, rift.Playfield);
    }

    [TestMethod]
    public void ARowTestingANanoTheEnteringCharacterRunsFiresOnNpcs()
    {
        static ItemSpell Row(Operator op) => new()
        {
            FunctionType = (int)FunctionType.ReduceNanoStrainDuration, Target = (int)ItemTarget.Wearer, TickCount = 1,
            Arguments = [MirrorStrain, 1440000],
            Requirements = [new ItemRequirement { StatNumber = 0, Operator = (int)op, Value = MirrorOfTheXan }]
        };

        Assert.IsTrue(DynelEventSpells.TargetsNpcs([Row(Operator.HasRunningNano)]));
        Assert.IsTrue(DynelEventSpells.TargetsNpcs([Row(Operator.HasRunningNanoLine)]));
        Assert.IsFalse(DynelEventSpells.TargetsNpcs([Row(Operator.HasNotRunningNano)]), "Not running a nano picks out nobody.");
    }

    // ---- data, as the catalog maps it ----

    static NanoSpell Debuff(int id)
        => Nano(id, durationCentiseconds: 18000, can: CanFlags.ApplyOnHostile, flags: NanoFlags.IsHostile | NanoFlags.IsBuff);

    static NanoSpell WakingNightmareNano()
        => Nano(WakingNightmare, durationCentiseconds: 300, can: CanFlags.ApplyOnSelf, flags: SpawnNanoFlags,
            terminate:
            [
                new ItemSpell
                {
                    FunctionType = (int)FunctionType.SpawnMonsterRot, Target = (int)ItemTarget.Wearer, TickCount = 1,
                    // Hash, HighItemIdMaxQl, TimeExist, Flags, RelX/Y/Z, Unk1-3, Unk151.
                    Arguments = [PhobettorHash, 300, -1, 1, (int)PhobettorSpawn.x, (int)PhobettorSpawn.y, (int)PhobettorSpawn.z, 0, 0, 0, 180],
                    Requirements = []
                }
            ]);

    static NanoSpell MirrorNano()
        => Nano(MirrorOfTheXan, durationCentiseconds: 1440000, can: CanFlags.ApplyOnSelf, flags: SpawnNanoFlags, strain: MirrorStrain,
            terminate:
            [
                new ItemSpell
                {
                    FunctionType = (int)FunctionType.SetFlag, Target = (int)ItemTarget.Wearer, TickCount = 1,
                    Arguments = [(int)CharacterStat.NPCFlags, ShatteredMirrorFlagBit], Requirements = []
                }
            ]);

    static NanoSpell Nano(int id, int durationCentiseconds, CanFlags can, NanoFlags flags, int strain = 0,
        List<ItemSpell>? terminate = null)
    {
        var template = new ItemTemplate
        {
            Id = id, Name = "Nano " + id, Quality = 1, Flags = (int)flags, CanCancel = false,
            Stats = new Dictionary<CharacterStat, int>
            {
                [CharacterStat.TimeExist] = durationCentiseconds,
                [CharacterStat.MetaType] = strain,
                [CharacterStat.Can] = unchecked((int)can)
            }
        };
        if (terminate != null)
            template.SpellList[EventType.OnTerminate] = terminate;
        return ZoneEngine_New.Core.Nanos.NanoSpell.From(template);
    }

    /// <summary>Altar of Purification 302691: OnEnter CastBuff 302677 if HasRunningNano 302677, the same for 302702.</summary>
    static ItemTemplate Altar()
    {
        static ItemSpell CastBuff(int nano) => new()
        {
            FunctionType = (int)FunctionType.CastNano2, Target = (int)ItemTarget.Wearer, TickCount = 1, Arguments = [nano],
            Requirements = [new ItemRequirement { StatNumber = 0, Operator = (int)Operator.HasRunningNano, Value = nano }]
        };

        var template = new ItemTemplate { Id = AltarOfPurification, Quality = 1, Name = "Altar of Purification" };
        template.SpellList[EventType.OnEnter] = [CastBuff(FesteringSkin), CastBuff(CallOfRust)];
        return template;
    }

    /// <summary>Energy Vortex 302883's ToUse check, as StaticDynel.CanBeginUse asks it of the user.</summary>
    static bool CanUseVortex(Player user)
    {
        var vortex = new ItemTemplate { Id = 302883, Quality = 1, Name = "Energy Vortex" };
        vortex.Actions.Add(new ItemAction
        {
            ActionType = (int)ActionType.ToUse,
            Requirements = [new ItemRequirement { StatNumber = 0, Operator = (int)Operator.MustBeInRaid, Value = 0 }]
        });
        return vortex.MeetsActionRequirements(stat => user.Stats.Get(stat), ActionType.ToUse, user.ResolveRequirement);
    }

    /// <summary>
    /// Gateway 302806's OnEnter rows with its Teleport to 8050 replaced by a text (no 8050 here): one if 121, "You must be in a
    /// raid." if NOT 121. Returns the text the player got.
    /// </summary>
    static string GatewayText(World world, Player player)
    {
        static ItemRequirement InRaid() => new() { StatNumber = 0, Operator = (int)Operator.MustBeInRaid, Value = 0 };
        static ItemRequirement Not() => new() { StatNumber = 0, Operator = (int)Operator.Not, Value = 0 };

        var gateway = new ItemTemplate { Id = 302806, Quality = 1, Name = "Gateway" };
        gateway.SpellList[EventType.OnEnter] =
        [
            new ItemSpell
            {
                FunctionType = (int)FunctionType.Text, Target = (int)ItemTarget.Wearer, TickCount = 1, Arguments = ["Through the gateway"],
                Requirements = [InRaid()]
            },
            new ItemSpell
            {
                FunctionType = (int)FunctionType.Text, Target = (int)ItemTarget.Wearer, TickCount = 1, Arguments = ["You must be in a raid."],
                Requirements = [InRaid(), Not()]
            }
        ];
        world.Session(player).Sent.Clear();
        world.StepOnto(gateway, player);
        return world.Session(player).Sent.OfType<ChatTextMessage>().Single().Text;
    }

    static ItemSpell AttackCasterRow() => new()
    {
        FunctionType = (int)FunctionType.AttackCaster, Target = (int)ItemTarget.Target, TickCount = 1, Arguments = [], Requirements = []
    };

    static void Land(Character target, NanoSpell spell, Character caster)
    {
        Assert.AreEqual(BuffApplyDecision.Apply, target.TryApplyBuff(spell, caster.Identity, DateTime.UtcNow, out _, out _));
    }

    /// <summary>Unstable Rift 302809: OnEnter ReduceNanoStrainDuration 821 by 1440000 s on the Wearer if HasRunningNano 302808.</summary>
    static ItemTemplate RiftEvents()
    {
        var template = new ItemTemplate { Id = RiftTemplate, Quality = 1, Name = "Unstable Rift" };
        template.Stats[CharacterStat.Mesh] = RiftMesh;
        template.SpellList[EventType.OnEnter] =
        [
            new ItemSpell
            {
                FunctionType = (int)FunctionType.ReduceNanoStrainDuration, Target = (int)ItemTarget.Wearer, TickCount = 1,
                Arguments = [MirrorStrain, 1440000],
                Requirements = [new ItemRequirement { StatNumber = 0, Operator = (int)Operator.HasRunningNano, Value = MirrorOfTheXan }]
            }
        ];
        return template;
    }

    // ---- rig ----

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Field(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    static object GetField(object target, string name)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    static void Invoke(object target, string name, object argument)
        => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, [argument]);

    /// <summary>
    /// An outdoor playfield with hash spawning (one Unstable Rift), its locality grid, soft triggers, a team service and
    /// GameData that knows Phobettor's hash, as <c>NpcWalkInFenceTests</c> builds one.
    /// </summary>
    sealed class World : IDisposable
    {
        const int PlayfieldId = 8050;
        readonly string _root = Path.Combine(Path.GetTempPath(), "aorebirth-pyramid-test-" + Guid.NewGuid().ToString("N"));
        readonly ServiceProvider _services;
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();

        internal World()
        {
            WriteContent();
            var settings = new GameplaySettings { StuckLocation = new GameplayLocation { Playfield = 566, X = 1, Y = 2, Z = 3 } };
            Field(Playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
            Field(Playfield, "<ResourceId>k__BackingField", PlayfieldId);
            Field(Playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Field(Playfield, "_lifecycleSync", new Lock());
            Field(Playfield, "<FightModes>k__BackingField", DistrictFightModes.None);
            Field(_manager, "_sync", new Lock());
            Field(_manager, "_playersByCharacterId", new Dictionary<int, Player>());
            Data = new GameDataStore(new Logger(), null, _root);
            Locality = new PlayfieldLocality(PlayfieldId, new PlayfieldMetaData
            {
                SchemaVersion = 1,
                TilemapFormat = PlayfieldMetaData.ChunkedGroundFormat,
                TilemapResource = 1,
                Width = 100,
                Height = 100,
                TileSize = 1f
            });
            Simulation = PlayfieldWorldSimulation.Create(PlayfieldId, new PlayfieldGeometryData(), null, DestinationsCatalog.Instance,
                Data, new Logger());
            var catalog = new Catalog();
            var minter = new HashItemMinter(Data, catalog, Items);
            var moves = new InventoryMoveService(new Logger(), Blank<InventoryFlushService>(), Blank<InventoryActionService>());
            var activation = new NpcContentActivationService(Playfield, Registry, Locality, Items, catalog, Data);
            _services = new ServiceCollection()
                .AddSingleton(Registry).AddSingleton(Locality).AddSingleton<IGameData>(Data)
                .AddSingleton(Inventory)
                .AddSingleton<IItemBuilder>(Items).AddSingleton<IItemTemplateCatalog>(catalog)
                .AddSingleton(new WorldSimulationAccess { Instance = Simulation })
                .AddSingleton(moves).AddSingleton(activation).AddSingleton(settings)
                .AddSingleton(Teams)
                .AddSingleton(_ => Spawns).AddSingleton(_ => System)
                .BuildServiceProvider();
            Field(Playfield, "_serviceProvider", _services);
            Spawns = new SpawnService(_services, Registry, new Logger(), Playfield, _manager,
                Data, Items, minter, Blank<InventoryFlushService>(), Blank<TradeService>(), Blank<CharacterSnapshotService>());
            System = new HashSpawnSystem(Playfield, Spawns, Data, new Logger(), settings);
            System.Initialize(Locality);
        }

        internal Playfield Playfield { get; } = Blank<Playfield>();
        internal DynelRegistry Registry { get; } = new();
        internal PlayfieldLocality Locality { get; }
        internal PlayfieldWorldSimulation Simulation { get; }
        internal SpawnService Spawns { get; }
        internal HashSpawnSystem System { get; }
        internal GameDataStore Data { get; }
        internal TeamService Teams { get; } = new(dispatchOnOwner: (_, action) => action());
        internal Items Items { get; } = new();
        internal IInventoryRepository Inventory { get; } = new SilentInventory();

        internal RecordingSession Session(Player player) => (RecordingSession)player.Session!;

        internal Player AddPlayer(int characterId)
        {
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = characterId }, new Logger(), Items)
            {
                FirstName = "Raider" + characterId
            };
            player.Stats.Set(CharacterStat.Level, 210);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxNCU, 1000);
            var session = new RecordingSession();
            session.BindPlayer(player);
            player.Session = session;
            Place(player);
            _manager.RegisterPlayer(player);
            Teams.AttachPlayer(player);
            return player;
        }

        internal NpcCharacter AddNpc(int instance)
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, Items)
            {
                Name = "Pyramid " + instance
            };
            npc.Stats.Set(CharacterStat.Level, 220);
            npc.Stats.Set(CharacterStat.MaxHealth, 100);
            npc.Stats.Set(CharacterStat.Health, 100);
            npc.Stats.Set(CharacterStat.MaxNCU, 1000);
            Place(npc);
            return npc;
        }

        internal void Join(Player inviter, Player invitee)
        {
            Teams.TryHandle(inviter, new CharacterActionMessage
            {
                Identity = inviter.Identity, Action = CharacterActionType.TeamRequestInvite, Target = invitee.Identity
            });
            Teams.TryHandle(invitee, new CharacterActionMessage
            {
                Identity = invitee.Identity, Action = CharacterActionType.TeamRequestReply, Target = inviter.Identity, Parameter2 = 1
            });
            Assert.IsNotNull(Teams.GetTeam(invitee), invitee.FirstName + " joined " + inviter.FirstName + "'s team.");
        }

        /// <summary>A walk-in pad's rows on the character stepping in, as the world simulation runs them.</summary>
        internal void StepOnto(ItemTemplate pad, Character character)
            => pad.ExecuteSpells(EventType.OnEnter, character, Inventory, Items, new SpellCriteria());

        internal WorldItem SpawnRift()
        {
            HashSpawnPoint point = ((List<HashSpawnPoint>)GetField(System, "_allPoints")).Single();
            Invoke(System, "OnCellTick", point.CellId);
            WorldItem rift = point.MembersSnapshot().OfType<WorldItem>().Single();
            Assert.IsTrue(Registry.TryGet(rift.Identity, out _));
            return rift;
        }

        /// <summary>The NPCs standing within 1 m of <paramref name="at"/>.</summary>
        internal List<NpcCharacter> NpcsNear(Vector3 at)
        {
            var found = new List<NpcCharacter>();
            Locality.CollectNear(at, 2f, found);
            return found.Where(npc => Math.Abs(npc.Position.x - at.x) < 1 && Math.Abs(npc.Position.z - at.z) < 1).ToList();
        }

        /// <summary>Starts a character away from the rift, in the world and on the locality grid.</summary>
        void Place(Character character)
        {
            character.Playfield = Playfield;
            character.Position = new Vector3(RiftSite.x + 40, RiftSite.y, RiftSite.z);
            Registry.Register(character);
            Locality.RegisterDynel(character);
        }

        /// <summary>The character is first seen away from the rift, then steps onto it and the playfield ticks.</summary>
        internal void WalkOnto(Character character, Vector3 at)
        {
            Tick();
            character.Position = new Vector3(at.x, at.y, at.z);
            Tick();
        }

        internal void Tick()
        {
            Simulation.TickSoftTriggers(Playfield, 0.1);
            if (!Registry.HasPlayers())
                Locality.Tick(0.1);
        }

        void WriteContent()
        {
            string spawns = Path.Combine(_root, "Playfields", PlayfieldId.ToString(), "Spawns.json");
            Directory.CreateDirectory(Path.GetDirectoryName(spawns)!);
            File.WriteAllText(Path.Combine(_root, "NpcTemplates.json"),
                "{\"AAAA\":{\"Templates\":[{\"Name\":\"Diagnostic fixture\",\"Level\":1,\"Stats\":{\"54\":1}}]},"
                + "\"" + PhobettorHash + "\":{\"Templates\":[{\"Name\":\"Phobettor\",\"Level\":300,\"Stats\":{\"54\":300}}]}}");
            File.WriteAllText(Path.Combine(_root, "ItemTemplates.json"),
                "{\"" + RiftHash + "\":{\"Templates\":[" + RiftTemplate + "]}}");
            File.WriteAllText(Path.Combine(_root, "DynelCollision.json"),
                "{\"SchemaVersion\":1,\"PlayerSphere\":{\"Radius\":0.25075,\"CenterY\":0.25075},\"Templates\":{},"
                + "\"Meshes\":{\"" + RiftMesh + "\":{\"Radius\":3.0,\"CenterY\":0}}}");
            File.WriteAllText(spawns, JsonSerializer.Serialize(new PlayfieldSpawnsData
            {
                SchemaVersion = 1,
                PlayfieldId = PlayfieldId,
                Spawns =
                [
                    new PlayfieldSpawnEntry
                    {
                        HashText = RiftHash, Position = [RiftSite.xf, RiftSite.yf, RiftSite.zf], Radius = 0.001f, MinLevel = 1,
                        MaxLevel = 1, RespawnChance = 100, RespawnTime = 660
                    }
                ]
            }));
        }

        public void Dispose()
        {
            Simulation.Dispose();
            _services.Dispose();
            Directory.Delete(_root, true);
        }
    }

    internal sealed class RecordingSession : IZoneSession
    {
        internal List<MessageBody> Sent { get; } = [];
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) => Sent.Add(body);
        public void Send(MessageBody body, int sender, int receiver) => Sent.Add(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    sealed class SilentInventory : IInventoryRepository
    {
        public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int characterId) => [];
        public IReadOnlyList<ItemInstanceRecord> GetBankItems(int characterId) => [];
        public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int containerInstanceId) => [];
        public int LeaseInstanceIdBlock(int count) => 1;
        public ItemInstanceRecord Insert(ItemInstanceRecord item) => item;
        public void UpdateLocation(int instanceId, int containerType, int containerInstance, int containerPlacement) { }
        public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> locations) { }
        public void PersistNewAndUpdateLocations(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates) { }
    }

    sealed class Logger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
        public void Error(Exception exception, string message) => Console.WriteLine("ERROR " + message + " " + exception);
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Catalog : IItemTemplateCatalog
    {
        public bool TryGet(int aoid, out ItemTemplate template)
        {
            template = aoid == RiftTemplate ? RiftEvents() : null!;
            return aoid == RiftTemplate;
        }

        public ItemTemplate Require(int aoid) => TryGet(aoid, out ItemTemplate template) ? template : throw new KeyNotFoundException(aoid.ToString());
    }

    internal sealed class Items : IItemBuilder
    {
        int _next = 700000;

        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
        {
            Item item = Create(lowId, highId, quality, source, stackCount);
            item.AssignInstanceId(++_next);
            return item;
        }

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality)
            => lowId == RiftTemplate ? RiftEvents() : new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }
}
