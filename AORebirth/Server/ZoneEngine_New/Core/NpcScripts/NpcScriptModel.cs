namespace ZoneEngine_New.Core.NpcScripts;

using System;
using System.Collections.Generic;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// What starts a handler. Each is one bit of <see cref="NpcScriptProgram.TriggerMask"/>, so a runner answers an
/// unsubscribed <c>Raise</c> with one AND.
/// </summary>
public enum NpcScriptTrigger
{
    Spawned = 0,
    Arrived = 1,
    Stuck = 2,
    HealthBelow = 3,
    Death = 4,
    Reset = 5,
    CombatStart = 6,
    CombatEnd = 7,
    NanoEnded = 8,
    Timer = 9,
    Used = 10,

    /// <summary>
    /// One of this runner's SpawnNpc adds was killed (not despawned) while the owner lives. Filter = tag id or -1 for
    /// any add, Filter2 = delay ms. Queued rather than dropped while another handler runs.
    /// </summary>
    AddDied = 11,

    /// <summary>
    /// The NPC's Knubot dialog reached a <c>{npcevent N}</c> tag (raised whether or not the chat is still open).
    /// Filter = event N, or 0 for any.
    /// </summary>
    Dialog = 12,

    /// <summary>
    /// Another NPC's <see cref="ScriptOpCode.Signal"/> named this NPC. Filter = event N, or 0 for any.
    /// </summary>
    Signal = 13,

    /// <summary>
    /// An item's NpcSayRobotSpeech function (53104) reached this NPC: a player used the item on it. Filter = the
    /// function's Value, or 0 for any. Alappaa's Bane of Ice 269992 says Value 1 to the Pulsating Ice Obelisk (PSIE),
    /// which dies of it on live.
    /// </summary>
    NpcSay = 14
}

/// <summary>One compiled verb. Operand meanings per code are documented on <see cref="ScriptOp"/>.</summary>
public enum ScriptOpCode : byte
{
    /// <summary>Handler ends.</summary>
    End = 0,

    /// <summary>Blocking delay. A = min ms, B = max ms.</summary>
    Wait,

    /// <summary>
    /// Blocking walk. D = kind: 0 program vector A; 1 param vector array A at index B; 2 param vector array A at the
    /// runner's waypoint cursor (advancing it); 3 home. C = flags: 1 run (else walk), 2 direct (straight line, no navmesh).
    /// </summary>
    MoveTo,

    /// <summary>Blocking emote. A = anim id value ref, B = duration ms.</summary>
    Emote,

    /// <summary>A = text (string table index or Text param ref), B = chat type.</summary>
    Say,

    /// <summary>
    /// A = item hash (string table index or ItemHash param ref), B = vector ref or <see cref="ScriptOp.None"/>, C = quality,
    /// D = lifetime seconds, plus <see cref="NpcScriptCompiler.WorldItemAt"/> when B is a world position (else an offset
    /// in the NPC's frame) and <see cref="NpcScriptCompiler.WorldItemWhileInside"/> when its OnEnter nanos repeat.
    /// </summary>
    SpawnWorldItem,

    /// <summary>A = gfx id value ref, B = anchor mode (<see cref="GfxAnchor"/>), C = vector ref 1, D = vector ref 2.</summary>
    Gfx,

    /// <summary>The NPC leaves the world as a GM despawn would; the handler ends.</summary>
    Despawn,

    /// <summary>A = CharacterStat, B = value.</summary>
    SetStat,

    /// <summary>A = var slot, B = value.</summary>
    SetVar,

    /// <summary>A = var slot, B = delta.</summary>
    AddVar,

    /// <summary>Jump to D when the predicate holds. A = <see cref="ScriptPredicate"/>, B and C its operands.</summary>
    If,

    /// <summary>Jump to A.</summary>
    Goto,

    /// <summary>
    /// Jump to one of A entries of the jump table starting at B: picked evenly when C is 0, else weighted, with the
    /// running weight totals at B + A .. B + 2A - 1 and C their sum.
    /// </summary>
    Random,

    /// <summary>End this handler and start the first handler of trigger A.</summary>
    Restart,

    /// <summary>Give movement back to the brain's patrol / wander / idle without ending the handler.</summary>
    ReleaseMovement,

    /// <summary>
    /// Re-posts the NPC: its home for leash and return becomes the point. A, B, D as <see cref="MoveTo"/>; D = 4 is
    /// the NPC's current position ("Here").
    /// </summary>
    SetHome,

    /// <summary>
    /// Spawns NPCs owned by this runner. A = NPC hash (string table index or NpcHash param ref), B = centre vector ref
    /// or <see cref="ScriptOp.None"/> (the NPC's position), C = index into <see cref="NpcScriptProgram.Spawns"/>.
    /// </summary>
    SpawnNpc,

    /// <summary>
    /// Casts a nano from the NPC. A = nano id value ref, or with flag 2 an index into
    /// <see cref="NpcScriptProgram.NanoLists"/>; B = <see cref="NpcScriptTarget"/>, C = minimum distance in metres for
    /// a hostile picker (maximum distance for <see cref="NpcScriptTarget.RandomNearby"/>), D = flags: 1 warp the
    /// recipient to the NPC's feet when the nano lands, 2 A is a nano list; bits 8 and up hold 1 + an index into
    /// <see cref="NpcScriptProgram.HashLists"/> (the RandomNearby hash filter). Blocks while the cast bar runs.
    /// </summary>
    CastNano,

    /// <summary>
    /// Plays a gfx on the NPC as a GfxEffect function effect (a SpellList, as retail plays the Fresh Recruit's hatch
    /// flash 43232), not a GfxTrigger. A = gfx id value ref.
    /// </summary>
    GfxEffect,

    /// <summary>
    /// Raises <see cref="NpcScriptTrigger.Signal"/> event C on every living NPC of the same playfield instance (never
    /// this one or a player's pet) within B metres, edge to edge, whose spawn or template hash is in
    /// <see cref="NpcScriptProgram.HashLists"/>[A]. Does not block; each receiver starts its handler on its own tick.
    /// </summary>
    Signal,

    /// <summary>
    /// The NPC attacks the nearest living NPC of the same playfield instance (never itself or a player's pet) within B
    /// metres, edge to edge, whose spawn or template hash is in <see cref="NpcScriptProgram.HashLists"/>[A] and which it
    /// may attack. Does not block; with no such NPC it does nothing.
    /// </summary>
    AttackNpc,

    /// <summary>
    /// Completes the Quests.json quest step <see cref="NpcScriptProgram.Strings"/>[A], as an NPC turn-in does, for
    /// every living player of the same playfield instance within B metres, edge to edge, who holds it active. Players
    /// without it are left alone. Does not block.
    /// </summary>
    CompleteQuest,

    /// <summary>
    /// Sends a Script message (ScriptIIR_t) to every player of the playfield instance: Strings[A] the text ("{X}", "{Y}",
    /// "{Z}" become the position's coordinates), B = kind + duration seconds * 8, C = Strings index of the district name
    /// or -1, D = offset vector ref in the NPC's frame (or <see cref="ScriptOp.None"/>: the NPC's own position), whose X
    /// and Z also go in the message. Does not block.
    /// </summary>
    SendScript,

    /// <summary>
    /// Takes B thousandths off the charge of a city controller within A metres of the NPC (the nearest), as an alien
    /// hacker does. Does not block.
    /// </summary>
    DrainController,

    /// <summary>
    /// Summons C pets of NPC hash Strings[A] for the NPC (PetService.Summon, several of a kind): at level B (a value ref),
    /// or with D = 1 at the NPC's own level plus B.
    /// </summary>
    SummonPet,

    /// <summary>
    /// Blocking: waits until every live add this runner spawned with tag A is gone, then C ms more; or B ms in all,
    /// whichever comes first (a wave cleared fast brings the next sooner; a slow one is overrun on time).
    /// </summary>
    WaitWave,

    /// <summary>
    /// Places the NPC at a point at once (on the floor there), keeping its fight, target and hate. A, B, D as
    /// <see cref="MoveTo"/>; C = flags: <see cref="NpcScriptCompiler.TeleportSetHome"/> moves its home there too.
    /// Does not block.
    /// </summary>
    Teleport,

    /// <summary>
    /// Removes the NCU entry of nano A (a value ref) as a strip does (<see cref="Nanos.NanoRuntime.StripBuff"/>, so
    /// even an uncancellable one goes and its OnTerminate runs) from B = <see cref="NpcScriptTarget.Self"/>,
    /// <see cref="NpcScriptTarget.Target"/>, <see cref="NpcScriptTarget.Playfield"/> (every player on the NPC's
    /// playfield instance) or <see cref="NpcScriptTarget.SpawnedOn"/>. Recipients without it are left alone. Does not block.
    /// </summary>
    RemoveNano,

    /// <summary>
    /// Puts nano A (a value ref) on the NPC itself for the time its timed flag B (string table index) has left
    /// (<see cref="NpcFlagService"/>); nothing when the flag is not set. Does not block.
    /// </summary>
    ApplyFlagNano,

    /// <summary>
    /// Uses item template A (a value ref) on the NPC itself: its OnUse functions run from and on the NPC, each when its
    /// TickCount / TickInterval says (TickCount 1: once, TickInterval centiseconds from now; more: the first now, the
    /// rest one TickInterval apart), as retail's Searing Flame Wearitem 268355 casts the Alien Napalm's Searing Flame
    /// 268372 and then its pulse 268363 every 2 s. Does not block; the NPC's death or despawn drops what is still due.
    /// </summary>
    UseItem,

    /// <summary>
    /// Starts the NPC's fight with players, whatever its Aggressiveness: every living player of the playfield instance
    /// within B metres (edge to edge) that it may attack goes onto its hate list, and the one A
    /// (<see cref="NpcScriptAggroTarget"/>) names becomes its highest threat and target. Does not block; with nobody
    /// eligible it does nothing.
    /// </summary>
    Aggro,

    /// <summary>
    /// Opens a city raid ship (<see cref="Cities.CityRaidShipService"/>): mission Strings[A]'s dungeon for the raid group
    /// of this director, entered through a door at B (an offset vector ref in the NPC's frame, or
    /// <see cref="ScriptOp.None"/>: the NPC's own position) that stands C seconds. Only when the raid group has at least
    /// D members on the playfield. Does not block.
    /// </summary>
    OpenRaidShip,

    /// <summary>
    /// Ends the city raid ship whose dungeon this NPC stands in (<see cref="Cities.CityRaidShipService.Close"/>): its door
    /// comes off the city and nobody boards any more; players inside stay. Nothing outside a raid ship. Does not block.
    /// </summary>
    CloseRaidShip
}

/// <summary>Whom an <see cref="ScriptOpCode.Aggro"/> op attacks first.</summary>
public enum NpcScriptAggroTarget
{
    /// <summary>
    /// The fighting target of the NPC's owner: the NPC that spawned it (SpawnNpc, or the item that spawned it), else the
    /// NPC whose Signal last reached it. A boss's towers go for the player the boss is fighting. When there is no such
    /// target within the op's radius, the nearest player instead.
    /// </summary>
    OwnerTarget = 0,

    /// <summary>The nearest eligible player.</summary>
    Nearest = 1,

    /// <summary>A random eligible player.</summary>
    RandomHostile = 2
}

/// <summary>Who a <see cref="ScriptOpCode.CastNano"/> lands on.</summary>
public enum NpcScriptTarget
{
    /// <summary>The NPC itself.</summary>
    Self = 0,

    /// <summary>The NPC's current fighting target.</summary>
    Target = 1,

    /// <summary>
    /// A random player on the NPC's hate list that it may attack, at least the op's minimum distance away. Pets are
    /// never picked.
    /// </summary>
    RandomHostile = 2,

    /// <summary>
    /// Every living player on the NPC's playfield instance, whatever their distance (pets never). One cast bar, one
    /// cost and one recharge; with a nano list each player gets their own even pick.
    /// </summary>
    Playfield = 3,

    /// <summary>
    /// A random living NPC near this one (never itself or a player's pet), within the op's maximum distance, whose spawn
    /// hash is in the op's hash list: an NPC that acts on particular neighbours, such as the Coccoon Accelerator
    /// hatching the cocoons around it.
    /// </summary>
    RandomNearby = 4,

    /// <summary>
    /// The character an item or nano function spawned the NPC on (<see cref="Entities.NpcCharacter.SpawnedOn"/>), while
    /// it is on the NPC's playfield instance: the player a cage was put around. RemoveNano only.
    /// </summary>
    SpawnedOn = 5
}

/// <summary>
/// One <see cref="ScriptOpCode.SpawnNpc"/>'s shape, kept in a program table because an op has four operands.
/// </summary>
/// <param name="Absolute">The centre vector is a world position; otherwise an offset in the NPC's frame.</param>
/// <param name="Count">NPCs to spawn; above one they stand evenly on a circle of <paramref name="Radius"/>.</param>
/// <param name="Radius">Circle radius in metres (0 with a count of one).</param>
/// <param name="LifetimeSeconds">Despawn after this long; 0 for no cap.</param>
/// <param name="OwnerDespawnDelaySeconds">
/// Despawn this long after the owner dies, resets or despawns (0 = at once); -1 leaves the spawn independent.
/// </param>
/// <param name="Level">Spawn level; 0 for the template's own (or <paramref name="LevelPercent"/>).</param>
/// <param name="JoinFight">The spawn takes the owner's current target as its first hate.</param>
/// <param name="LevelPercent">Spawn level as a percent of the owner's level, rounded, at least 1; 0 when unused.</param>
/// <param name="Tag">Index into <see cref="NpcScriptProgram.Tags"/> the spawns carry for AddDied; -1 for none.</param>
/// <param name="PerMember">One spawn more for each this many members of the raid group (0: none), read at the spawn.
/// With a <paramref name="Count"/> of 0 and PerMember 1, exactly one spawn per member.</param>
/// <param name="LevelFromGroup">The level comes from the raid group (<see cref="NpcScriptRunner.GroupSpawnLevel"/>): its
/// highest, a member's (<paramref name="LevelPerMember"/>) or its average (<paramref name="LevelAverage"/>), kept within
/// <paramref name="LevelMin"/>..<paramref name="LevelMax"/>; with nobody in the group, <paramref name="LevelMin"/>.</param>
/// <param name="GroupRange">The raid group counts members within this many metres of the spawning NPC.</param>
/// <param name="ServerOnly">The spawn is never on any client (<see cref="Entities.NpcCharacter.ServerOnly"/>): a helper
/// that only runs a script, such as a raid's ship fly-bys.</param>
/// <param name="LevelPerMember">LevelFromGroup's <c>"Use": "Member"</c>: the op's spawns take the raid group members'
/// levels in turn, from the first member (ordered by character id) at every op, so a wave of one spawn per member gives
/// each player one add at their own level.</param>
/// <param name="AttackOwner">The spawn goes for the NPC that spawned it: that NPC is its first hate and target (in place
/// of <paramref name="JoinFight"/>), as Alappaa's ambush waves go straight for Sheila Marlene, who fights back.</param>
/// <param name="LevelAverage">LevelFromGroup's <c>"Use": "Average"</c>: the group's average level.</param>
/// <param name="LevelAddTitleLevels">LevelFromGroup AddTitleLevels: every counted member's title level is added (a city
/// raid General: average level plus each player's TL).</param>
/// <param name="LevelOffsetPercent">LevelFromGroup OffsetPercent: the level is raised (or lowered) by this percent before
/// <paramref name="LevelOffset"/> is added.</param>
/// <param name="LevelSpreadPercent">LevelFromGroup SpreadPercent: the level is rolled evenly within this percent either
/// way (a city raid hacker: the highest level, plus or minus 10%).</param>
/// <param name="LevelFloorPercentOfHighest">LevelFromGroup FloorPercentOfHighest: the level is at least this percent of
/// the group's highest, so low-level members cannot drag an average-levelled spawn down; 0 for no floor.</param>
/// <param name="RoomItemSpawns">The spawn's equipment spawns, and theirs after them, are placed in this NPC's frame
/// (<see cref="Playfield.RoomItemSpawns"/>): an officers' ladder its death items run.</param>
/// <param name="SkipItems">Equipment spawn items (low ids) a <paramref name="RoomItemSpawns"/> spawn does not run.</param>
/// <param name="Aggressiveness">The spawn's Aggressiveness (BreedHostility, stat 204): above 0 it attacks players on
/// sight. -1 keeps its template's.</param>
/// <param name="Hashes">Two or more NPC hashes: each spawn takes one of them at random (the op's own hash is the
/// first); null for the op's single hash.</param>
public readonly record struct SpawnNpcSpec(
    bool Absolute,
    int Count,
    float Radius,
    int LifetimeSeconds,
    int OwnerDespawnDelaySeconds,
    int Level,
    bool JoinFight,
    int LevelPercent = 0,
    int Tag = -1,
    int PerMember = 0,
    bool LevelFromGroup = false,
    int LevelOffset = 0,
    int LevelMin = 1,
    int LevelMax = 300,
    float GroupRange = 150f,
    bool ServerOnly = false,
    bool LevelPerMember = false,
    bool AttackOwner = false,
    bool LevelAverage = false,
    bool LevelAddTitleLevels = false,
    double LevelOffsetPercent = 0,
    double LevelSpreadPercent = 0,
    int LevelFloorPercentOfHighest = 0,
    string[]? Hashes = null,
    int Aggressiveness = -1,
    bool RoomItemSpawns = false,
    int[]? SkipItems = null);

/// <summary>
/// What a SpawnNpc add remembers of the runner that spawned it, so its kill reaches that runner as AddDied. Only
/// allocated when the spawning program has an AddDied handler.
/// </summary>
/// <param name="Runner">The spawning runner (one program of the owner's chain).</param>
/// <param name="Tag">The spawn's tag id, or -1.</param>
/// <param name="Epoch">The runner's owner epoch at spawn; a death, reset or despawn of the owner moves it on.</param>
public sealed record NpcScriptAddLink(NpcScriptRunner Runner, int Tag, int Epoch);

public enum GfxAnchor
{
    /// <summary>Type 1 at the vector in C.</summary>
    AtPosition = 1,

    /// <summary>Type 2 on the NPC.</summary>
    OnSelf = 2,

    /// <summary>Type 3 from the vector in C to the vector in D.</summary>
    Between = 3,

    /// <summary>Type 4 on the NPC at the vector in C.</summary>
    OnSelfAtPosition = 4,

    /// <summary>Type 1 at the NPC's position plus the vector in C.</summary>
    AtOffset = 5
}

public enum ScriptPredicate
{
    VarEquals = 0,
    VarNotEquals = 1,
    VarLessThan = 2,
    VarGreaterThan = 3,
    HealthBelow = 4,
    HasTarget = 5,
    Chance = 6,

    /// <summary>The charge of the city controller nearest the NPC is below B percent (none near: false).</summary>
    ControllerChargeBelow = 7,

    /// <summary>
    /// The raid group (the team or raid of the player who started the raid this NPC runs, alive, on its playfield and
    /// within C metres) has at least B members.
    /// </summary>
    GroupSizeAtLeast = 8,

    /// <summary>
    /// A living player on the NPC's playfield stands within B metres of it across the ground and within
    /// <see cref="NpcScriptRunner.PlayerWithinHeight"/> metres up or down (so not on another floor).
    /// </summary>
    PlayerWithin = 9,

    /// <summary>
    /// The NPC places its equipment spawns in a room's frame (<see cref="Playfield.RoomItemSpawns"/>): a SpawnNpc
    /// RoomItemSpawns spawn, or one its item spawns brought in, as an alien ship's officers.
    /// </summary>
    RoomItemSpawns = 10
}

/// <summary>
/// One op. Value refs: a non-negative operand is a constant (or an index into a program table); a negative one
/// is a binding parameter, slot <c>-(v + 1)</c> (<see cref="ParamRef"/>).
/// </summary>
public readonly record struct ScriptOp(ScriptOpCode Code, int A = 0, int B = 0, int C = 0, int D = 0)
{
    public const int None = int.MinValue;

    public static int ParamRef(int slot) => -(slot + 1);

    public static bool IsParam(int value) => value < 0 && value != None;

    public static int ParamSlot(int value) => -(value + 1);
}

public readonly record struct ScriptHandler(
    NpcScriptTrigger Trigger,
    int Filter,
    int Filter2,
    int Start,
    int End,
    bool Once,
    int CooldownMs,
    byte ChancePercent,
    bool Interrupts,
    byte Priority);

public enum ScriptParamType
{
    Vector3Array,
    Vector3,
    ItemHash,
    SocialAction,
    Int,
    Gfx,
    Text,
    NpcHash
}

public readonly record struct ScriptParam(string Name, ScriptParamType Type);

/// <summary>A compiled program: shared by every NPC bound to it. Immutable after load.</summary>
public sealed class NpcScriptProgram
{
    public NpcScriptProgram(
        string id,
        string file,
        ScriptParam[] parameters,
        ScriptHandler[] handlers,
        ScriptOp[] ops,
        string[] strings,
        Vector3[] vectors,
        int[] jumps,
        SpawnNpcSpec[] spawns,
        string[]? tags = null,
        int[][]? nanoLists = null,
        string[][]? hashLists = null)
    {
        Tags = tags ?? Array.Empty<string>();
        NanoLists = nanoLists ?? Array.Empty<int[]>();
        HashLists = hashLists ?? Array.Empty<string[]>();
        Id = id;
        File = file;
        Params = parameters;
        Handlers = handlers;
        Ops = ops;
        Strings = strings;
        Vectors = vectors;
        Jumps = jumps;
        Spawns = spawns;
        uint mask = 0;
        bool timers = false;
        bool cooldowns = false;
        bool moves = false;
        int vars = 0;
        foreach (ScriptHandler handler in handlers)
        {
            mask |= 1u << (int)handler.Trigger;
            timers |= handler.Trigger == NpcScriptTrigger.Timer;
            cooldowns |= handler.CooldownMs > 0;
        }

        foreach (ScriptOp op in ops)
        {
            if (op.Code is ScriptOpCode.SetVar or ScriptOpCode.AddVar)
                vars = Math.Max(vars, op.A + 1);
            else if (op.Code == ScriptOpCode.If && op.A <= (int)ScriptPredicate.VarGreaterThan)
                vars = Math.Max(vars, op.B + 1);
            else if (op.Code is ScriptOpCode.MoveTo or ScriptOpCode.SetHome or ScriptOpCode.ReleaseMovement or ScriptOpCode.Teleport)
                moves = true;
        }

        TriggerMask = mask;
        HasTimers = timers;
        HasCooldowns = cooldowns;
        HasMovement = moves;
        VarCount = vars;
    }

    public string Id { get; }

    public string File { get; }

    /// <summary>
    /// How many live SpawnNpc adds one NPC running this program may own: the script's top-level "MaxOwnedNpcs" (a raid
    /// director lets a slow group be overrun), else <see cref="NpcScriptRunner.MaxOwnedNpcs"/>.
    /// </summary>
    public int MaxOwned { get; init; } = NpcScriptRunner.MaxOwnedNpcs;

    public ScriptParam[] Params { get; }

    /// <summary>Sorted by trigger, then by descending priority.</summary>
    public ScriptHandler[] Handlers { get; }

    public ScriptOp[] Ops { get; }

    public string[] Strings { get; }

    public Vector3[] Vectors { get; }

    /// <summary>Jump tables for <see cref="ScriptOpCode.Random"/>.</summary>
    public int[] Jumps { get; }

    /// <summary>Shapes of the program's <see cref="ScriptOpCode.SpawnNpc"/> ops.</summary>
    public SpawnNpcSpec[] Spawns { get; }

    /// <summary>SpawnNpc / AddDied tag names, indexed by tag id. Program-local.</summary>
    public string[] Tags { get; }

    /// <summary>The nano lists of <see cref="ScriptOpCode.CastNano"/> ops given an array: nano id value refs.</summary>
    public int[][] NanoLists { get; }

    /// <summary>NPC hash filters of <see cref="NpcScriptTarget.RandomNearby"/> casts and <see cref="ScriptOpCode.Signal"/> / <see cref="ScriptOpCode.AttackNpc"/> ops (ordinal).</summary>
    public string[][] HashLists { get; }

    public uint TriggerMask { get; }

    public bool HasTimers { get; }

    public bool HasCooldowns { get; }

    /// <summary>The program moves or re-posts its NPC, so it cannot be a feature overlay on another program.</summary>
    public bool HasMovement { get; }

    public int VarCount { get; }

    public const int MaxVars = 8;

    public bool Subscribes(NpcScriptTrigger trigger) => (TriggerMask & (1u << (int)trigger)) != 0;

    public int IndexOfParam(string name)
    {
        for (int i = 0; i < Params.Length; i++)
        {
            if (string.Equals(Params[i].Name, name, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }
}

/// <summary>A binding's compiled arguments, one slot per program parameter.</summary>
public sealed class ScriptArgs
{
    public static readonly ScriptArgs Empty = new(Array.Empty<Vector3[]?>(), Array.Empty<int>(), Array.Empty<string?>());

    public ScriptArgs(Vector3[]?[] vectors, int[] ints, string?[] strings)
    {
        Vectors = vectors;
        Ints = ints;
        Strings = strings;
    }

    /// <summary>
    /// These arguments with <paramref name="program"/>'s Vector3 parameters named in <paramref name="vectors"/> replaced; a
    /// name the program has no Vector3 parameter for is ignored.
    /// </summary>
    public ScriptArgs With(NpcScriptProgram program, IReadOnlyDictionary<string, Vector3>? vectors)
    {
        if (vectors is not { Count: > 0 })
            return this;
        var replaced = (Vector3[]?[])Vectors.Clone();
        foreach ((string name, Vector3 vector) in vectors)
        {
            int slot = program.IndexOfParam(name);
            if (slot >= 0 && slot < replaced.Length && program.Params[slot].Type == ScriptParamType.Vector3)
                replaced[slot] = [vector];
        }

        return new ScriptArgs(replaced, Ints, Strings);
    }

    /// <summary>Vector3[] and Vector3 (one element) parameters.</summary>
    public Vector3[]?[] Vectors { get; }

    /// <summary>SocialAction, Int and Gfx parameters.</summary>
    public int[] Ints { get; }

    /// <summary>ItemHash, NpcHash and Text parameters.</summary>
    public string?[] Strings { get; }
}

public sealed class ScriptPatrol
{
    public ScriptPatrol(Vector3[] waypoints, bool run, double[]? standSeconds = null)
    {
        Waypoints = waypoints;
        Run = run;
        StandSeconds = standSeconds;
    }

    public Vector3[] Waypoints { get; }

    public bool Run { get; }

    /// <summary>
    /// Movement.Patrol.StandSeconds: how long the NPC stands at each waypoint before the next leg, one entry per
    /// waypoint (0 = walk straight on). Null when the binding gives none, so every waypoint walks straight on.
    /// </summary>
    public double[]? StandSeconds { get; }
}

public sealed class ScriptWander
{
    public ScriptWander(float radius, double minPauseSeconds, double maxPauseSeconds)
    {
        Radius = radius;
        MinPauseSeconds = minPauseSeconds;
        MaxPauseSeconds = maxPauseSeconds;
    }

    public float Radius { get; }

    public double MinPauseSeconds { get; }

    public double MaxPauseSeconds { get; }
}

public enum ScriptBindingTarget
{
    Hash,
    SpawnPoint,
    NpcKey,

    /// <summary>
    /// Every NPC whose template has the <see cref="Mobs.NpcFeature"/> (MonsterCombatRules.json "Features"). Runs on
    /// top of the NPC's own program, so it may not move the NPC.
    /// </summary>
    Feature
}

/// <summary>Which NPCs run a program, with what arguments and optional plain movement.</summary>
public sealed class NpcScriptBinding
{
    public NpcScriptBinding(
        NpcScriptProgram? program,
        ScriptArgs args,
        ScriptBindingTarget target,
        string key,
        int? playfieldId,
        ScriptPatrol? patrol,
        ScriptWander? wander,
        string? provenance)
    {
        Program = program;
        Args = args;
        Target = target;
        Key = key;
        PlayfieldId = playfieldId;
        Patrol = patrol;
        Wander = wander;
        Provenance = provenance;
    }

    /// <summary>Null for a movement-only binding.</summary>
    public NpcScriptProgram? Program { get; }

    public ScriptArgs Args { get; }

    public ScriptBindingTarget Target { get; }

    /// <summary>The hash, spawn point key, NPC key or feature name.</summary>
    public string Key { get; }

    public int? PlayfieldId { get; }

    public ScriptPatrol? Patrol { get; }

    public ScriptWander? Wander { get; }

    public string? Provenance { get; }

    public string Describe()
        => (Program?.Id ?? "movement") + " -> " + Target + " " + Key + (PlayfieldId is int pf ? " pf " + pf : string.Empty);
}

/// <summary>One catalog build: counts and one line per problem, the Knubot shape.</summary>
public sealed record NpcScriptLoadResult(int Programs, int Bindings, IReadOnlyList<string> Problems);
