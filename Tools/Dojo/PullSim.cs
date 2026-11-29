namespace Dojo;

using System.Globalization;
using System.Text;

using AORebirth.Enums;

using ZoneEngine_New.Core.Ai;
using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>One pull scenario: where the camp is, how it is pulled, how many times.</summary>
sealed class PullOptions
{
    public int Playfield { get; set; }

    /// <summary>The camp: x,z or x,y,z. The mob pulled is the living NPC nearest to it.</summary>
    public float[] At { get; set; } = [];

    /// <summary>Where the puller comes from and backs off to; x,z or x,y,z. Default: Approach m out, away from the pack.</summary>
    public float[]? From { get; set; }

    public string[] Pulls { get; set; } = ["face", "face-camp", "debuff", "taunt", "hit"];

    public int Trials { get; set; } = 10;

    /// <summary>The puller's level; default the pulled mob's.</summary>
    public int? Level { get; set; }

    /// <summary>neutral, clan or omni.</summary>
    public string Side { get; set; } = "neutral";

    /// <summary>Gameplay.json to run with; default the one beside the GameData, as the engine picks it.</summary>
    public string? Gameplay { get; set; }

    /// <summary>How far round the camp counts as its pack, and the area each trial respawns.</summary>
    public float CampRadius { get; set; } = 30f;

    /// <summary>Default distance of the puller's start and camp spot from the pulled mob.</summary>
    public float Approach { get; set; } = 40f;

    /// <summary>How far from the mob a debuff, taunt or hit is used.</summary>
    public float PullRange { get; set; } = 25f;

    /// <summary>face-camp: how long the pulled mob has to reach the camp before the first hit.</summary>
    public float ChaseSeconds { get; set; } = 20f;

    public bool Verbose { get; set; }
}

/// <summary>What one pull brought: who noticed or was pulled, and who answered its call.</summary>
sealed record PullTrial(
    string Pull,
    bool Landed,
    NpcCharacter? Caller,
    bool CallerIsTarget,
    int AssistanceRadius,
    float CallRadius,
    int PackSize,
    IReadOnlyList<(string Name, int Level, double Distance)> Joined,
    string? Note,
    IReadOnlyList<double>? PackDistances = null);

/// <summary>
/// Pulls a real camp the ways a player does, on the engine's own brain and social-aggro code, and counts who comes.
/// face: walks in from the puller's start until an NPC notices (every NPC's proximity check, nearest first, each 0.5 m).
/// face-camp: the face pull, then the puller backs off to its start, the engine's AI brings the mob, and the first hit
/// lands there. debuff / taunt / hit: from PullRange away, a hostile nano's threat, the Aggression Enhancer (its real
/// item template, TauntNpc) or a first damage hit. Each trial respawns the camp first, so scattered spawns re-roll.
/// </summary>
sealed class PullSim(DojoWorld world, PullOptions options)
{
    const int AggressionEnhancer = 83920;
    const float FirstHitDamage = 50f;
    const float FaceStep = 0.5f;

    public int Run()
    {
        Vector3 at = Point(options.At, "at");
        int side = options.Side.ToLowerInvariant() switch
        {
            "neutral" => 0,
            "clan" => 1,
            "omni" => 2,
            _ => throw new DojoException("--side must be neutral, clan or omni")
        };
        float resetRadius = Math.Max(options.CampRadius, options.Approach) + 20f;

        Console.WriteLine($"Playfield {options.Playfield}, camp at {Format(at)}, Gameplay {world.GameplayPath}");
        GameplaySocialAggro social = world.Gameplay.SocialAggro;
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "socialAggro: radiusPercent {0}, proximity {1}%, threat {2}%, taunt {3}%, maxRadius {4}, sameClanOnly {5}, lineOfSight {6}",
            social.RadiusPercent, social.ProximityRadiusPercent, social.ThreatOnlyRadiusPercent, social.TauntRadiusPercent,
            social.MaxRadius, social.SameClanOnly, social.RequireLineOfSight));

        // A hidden observer at the camp keeps its cells hot, so the playfield's own spawn system fills them.
        world.AddPlayer("Observer", at, 200, side, hidden: true);
        int spawned = world.WaitForSpawns(at, options.CampRadius, TimeSpan.FromSeconds(30));
        if (spawned == 0)
            throw new DojoException("Nothing spawned within " + options.CampRadius + " m of " + Format(at) + ".");
        Console.WriteLine($"{spawned} NPCs up within {options.CampRadius} m.");

        if (!world.Templates.TryGet(AggressionEnhancer, out ItemTemplate? enhancer))
            enhancer = null;

        var results = new Dictionary<string, List<PullTrial>>(StringComparer.OrdinalIgnoreCase);
        foreach (string pull in options.Pulls)
        {
            var trials = new List<PullTrial>();
            results[pull] = trials;
            for (int trial = 0; trial < options.Trials; trial++)
            {
                // A new player each trial: no cooldown (the Aggression Enhancer locks its skill) or hate carried over.
                Player puller = world.AddPlayer("Puller", at, 1, side, hidden: true);
                PullTrial result = pull.ToLowerInvariant() switch
                {
                    "face" => FacePull(puller, at, chaseToCamp: false),
                    "face-camp" => FacePull(puller, at, chaseToCamp: true),
                    "debuff" => RangedPull(puller, at, pull, SocialCall.Threat, (target, from) =>
                    {
                        target.Brain!.AddThreatFrom(from, NpcAiRules.ProximityHate);
                        return null;
                    }),
                    "taunt" => RangedPull(puller, at, pull, SocialCall.Taunt, (target, from) =>
                    {
                        if (enhancer == null)
                            throw new DojoException("Item template " + AggressionEnhancer + " (Aggression Enhancer) is not in the GameData.");
                        return enhancer.ExecuteSpells(EventType.OnUse, target, world.Inventory, world.Items, source: from)
                            ? null
                            : "the Aggression Enhancer's use did not run on the mob";
                    }),
                    "hit" => RangedPull(puller, at, pull, SocialCall.Damage, (target, from) =>
                    {
                        target.Brain!.AddThreatFrom(from, FirstHitDamage, fromDamage: true);
                        return null;
                    }),
                    _ => throw new DojoException("Unknown pull '" + pull + "': face, face-camp, debuff, taunt or hit.")
                };
                trials.Add(result);
                if (options.Verbose)
                    Console.WriteLine("  " + Describe(trial + 1, result));
                world.OnTick(() =>
                {
                    world.RemovePlayer(puller);
                    world.ResetCamp(at, resetRadius);
                });
            }
        }

        Console.WriteLine();
        Report(results);
        if (world.Logger.Errors > 0)
            Console.WriteLine($"The engine logged {world.Logger.Errors} error(s) during the run.");
        return world.Logger.Errors > 0 ? 1 : 0;
    }

    /// <summary>The camp's mob nearest <paramref name="at"/>: living, attackable, with a brain. Tick only.</summary>
    NpcCharacter? Target(Vector3 at)
        => world.NpcsNear(at, options.CampRadius).FirstOrDefault(npc => npc.Attackable && npc.Brain != null && !npc.IsPacified);

    /// <summary>The target's pack: NPCs round the camp of its side and clan that could answer a call. Tick only.</summary>
    List<NpcCharacter> Pack(NpcCharacter target, Vector3 at)
    {
        int side = target.Stats.GetOrZero(CharacterStat.Side);
        int clan = target.Stats.GetOrZero(CharacterStat.Clan);
        return world.NpcsNear(at, options.CampRadius).Where(npc => !ReferenceEquals(npc, target) && npc.Attackable
            && npc.Brain != null && npc.Stats.GetOrZero(CharacterStat.Side) == side
            && npc.Stats.GetOrZero(CharacterStat.Clan) == clan).ToList();
    }

    /// <summary>Where the puller starts and backs off to: --from, or Approach m from the mob on the side away from its pack.</summary>
    Vector3 Start(NpcCharacter target, List<NpcCharacter> pack)
    {
        if (options.From != null)
            return Point(options.From, "from");

        double dx = 1, dz = 0;
        if (pack.Count > 0)
        {
            double cx = pack.Average(npc => npc.Position.x), cz = pack.Average(npc => npc.Position.z);
            dx = target.Position.x - cx;
            dz = target.Position.z - cz;
            double length = Math.Sqrt(dx * dx + dz * dz);
            if (length < 0.01)
                (dx, dz) = (1, 0);
            else
                (dx, dz) = (dx / length, dz / length);
        }

        return new Vector3(target.Position.x + dx * options.Approach, target.Position.y, target.Position.z + dz * options.Approach);
    }

    PullTrial FacePull(Player puller, Vector3 at, bool chaseToCamp)
    {
        string pull = chaseToCamp ? "face-camp" : "face";
        NpcCharacter? caller = null;
        NpcCharacter? target = null;
        Vector3 start = at;
        int packSize = 0;
        bool landed = world.OnTick(() =>
        {
            target = Target(at);
            if (target == null)
                return false;
            List<NpcCharacter> pack = Pack(target, at);
            packSize = pack.Count;
            start = Start(target, pack);
            puller.Stats.Set(CharacterStat.Level, options.Level ?? target.Stats.GetOrOne(CharacterStat.Level));
            puller.HiddenFromPlayers = false;

            // Walk straight in from the start; at each step every NPC near the puller gets its proximity check.
            double total = DojoWorld.Flat(start, target.Position);
            for (double walked = 0; walked <= total; walked += FaceStep)
            {
                double t = walked / total;
                world.Stand(puller, new Vector3(start.x + (target.Position.x - start.x) * t, start.y + (target.Position.y - start.y) * t,
                    start.z + (target.Position.z - start.z) * t));
                foreach (NpcCharacter npc in world.NpcsNear(puller.Position, 60f))
                {
                    if (npc.Brain == null)
                        continue;
                    npc.Brain.TryProximityAggro(puller);
                    if (npc.Brain.Hate.Contains(puller.Identity))
                    {
                        caller = npc;
                        return true;
                    }
                }
            }

            return false;
        });

        if (target == null)
            return new PullTrial(pull, false, null, false, 0, 0, 0, [], "no mob at the camp");
        if (!landed || caller == null)
            return new PullTrial(pull, false, null, false, 0, 0, packSize, [], "walked up to the mob and nothing noticed");

        if (!chaseToCamp)
            return world.OnTick(() => Outcome(pull, caller, target, puller, SocialCall.Proximity, packSize, null));

        // Back off to the start: the engine's AI brings the mob (and whatever the face pull called), then the first hit.
        world.OnTick(() => world.Stand(puller, start));
        DateTime until = DateTime.UtcNow + TimeSpan.FromSeconds(options.ChaseSeconds);
        bool arrived = false;
        while (DateTime.UtcNow < until)
        {
            arrived = world.OnTick(() => caller.IsDead || caller.GetEdgeDistanceTo(puller) <= 5.0
                || !caller.Brain!.Hate.Contains(puller.Identity));
            if (arrived)
                break;
            Thread.Sleep(100);
        }

        return world.OnTick(() =>
        {
            if (caller.IsDead || !caller.Brain!.Hate.Contains(puller.Identity))
                return new PullTrial(pull, false, caller, ReferenceEquals(caller, target), 0, 0, packSize, [],
                    "the pulled mob gave up before reaching camp");
            string? note = arrived ? null : "the mob had not reached camp after " + options.ChaseSeconds + " s; hit where it was";
            caller.Brain.AddThreatFrom(puller, FirstHitDamage, fromDamage: true);
            return Outcome(pull, caller, target, puller, SocialCall.Damage, packSize, note);
        });
    }

    PullTrial RangedPull(Player puller, Vector3 at, string pull, SocialCall call, Func<NpcCharacter, Player, string?> act)
        => world.OnTick(() =>
        {
            NpcCharacter? target = Target(at);
            if (target == null)
                return new PullTrial(pull, false, null, false, 0, 0, 0, [], "no mob at the camp");
            List<NpcCharacter> pack = Pack(target, at);
            Vector3 start = Start(target, pack);
            double length = DojoWorld.Flat(start, target.Position);
            double t = length > 0.01 ? Math.Min(1.0, options.PullRange / length) : 0;
            world.Stand(puller, new Vector3(target.Position.x + (start.x - target.Position.x) * t, start.y,
                target.Position.z + (start.z - target.Position.z) * t));
            puller.Stats.Set(CharacterStat.Level, options.Level ?? target.Stats.GetOrOne(CharacterStat.Level));
            puller.HiddenFromPlayers = false;
            string? refused = act(target, puller);
            if (!target.Brain!.Hate.Contains(puller.Identity))
                return new PullTrial(pull, false, target, true, 0, 0, pack.Count, [], refused ?? "the mob took no threat"
                    + (target.Brain.Hate.IsEmpty ? "" : " (it was already fighting someone)"));
            return Outcome(pull, target, target, puller, call, pack.Count, null);
        });

    /// <summary>Who hates the puller now besides the caller, with their distance from it. Tick only.</summary>
    PullTrial Outcome(string pull, NpcCharacter caller, NpcCharacter target, Player puller, SocialCall call, int packSize, string? note)
    {
        var joined = new List<(string, int, double)>();
        foreach (NpcCharacter npc in world.NpcsNear(caller.Position, 200f))
        {
            if (!ReferenceEquals(npc, caller) && npc.Brain?.Hate.Contains(puller.Identity) == true)
                joined.Add((npc.Name ?? "?", npc.Stats.GetOrZero(CharacterStat.Level), npc.Distance3D(caller)));
        }

        int ar = world.AssistanceRadius(caller) ?? 0;
        float radius = world.Gameplay.SocialAggro.RadiusFor(ar, call: call);
        // How far the caller's own kind stands from it: why a call did or did not reach them.
        List<double> pack = Pack(caller, caller.Position).Select(npc => npc.Distance3D(caller))
            .Order().Take(4).ToList();
        return new PullTrial(pull, true, caller, ReferenceEquals(caller, target), ar, radius, packSize, joined, note, pack);
    }

    void Report(Dictionary<string, List<PullTrial>> results)
    {
        Console.WriteLine("Pull        Trials  Landed  Wrong mob  Pack  Call radius  Joined avg  min-max");
        foreach ((string pull, List<PullTrial> trials) in results)
        {
            List<PullTrial> landed = trials.Where(trial => trial.Landed).ToList();
            string joined = landed.Count == 0 ? "-" : landed.Average(trial => trial.Joined.Count).ToString("0.0", CultureInfo.InvariantCulture);
            string range = landed.Count == 0 ? "-" : landed.Min(trial => trial.Joined.Count) + "-" + landed.Max(trial => trial.Joined.Count);
            string radius = landed.Count == 0 ? "-" : landed.Average(trial => trial.CallRadius).ToString("0.0", CultureInfo.InvariantCulture) + " m";
            string pack = trials.Count == 0 ? "-" : trials.Average(trial => trial.PackSize).ToString("0.0", CultureInfo.InvariantCulture);
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0,-10}  {1,6}  {2,6}  {3,9}  {4,4}  {5,11}  {6,10}  {7}",
                pull, trials.Count, landed.Count, landed.Count(trial => !trial.CallerIsTarget), pack, radius, joined, range));
        }

        foreach ((string pull, List<PullTrial> trials) in results)
        {
            foreach (string note in trials.Where(trial => trial.Note != null).Select(trial => trial.Note!).Distinct())
                Console.WriteLine($"  {pull}: {note} ({trials.Count(trial => trial.Note == note)}x)");
        }
    }

    static string Describe(int number, PullTrial trial)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"{trial.Pull} #{number}: ");
        if (trial.Caller == null || !trial.Landed)
            return text.Append(trial.Note ?? "did not land").ToString();
        text.Append(CultureInfo.InvariantCulture,
            $"{trial.Caller.Name} L{trial.Caller.Stats.GetOrZero(CharacterStat.Level)} AR {trial.AssistanceRadius} call {trial.CallRadius:0.0} m");
        if (!trial.CallerIsTarget)
            text.Append(" (not the mob nearest the camp)");
        text.Append(", joined ").Append(trial.Joined.Count);
        foreach ((string name, int level, double distance) in trial.Joined)
            text.Append(CultureInfo.InvariantCulture, $" [{name} L{level} {Math.Max(0, distance):0.0} m]");
        if (trial.PackDistances is { Count: > 0 } pack)
            text.Append("; its kind stands at ").Append(string.Join(", ",
                pack.Select(distance => distance.ToString("0.0", CultureInfo.InvariantCulture)))).Append(" m");
        if (trial.Note != null)
            text.Append(" - ").Append(trial.Note);
        return text.ToString();
    }

    static Vector3 Point(float[] values, string name) => values.Length switch
    {
        2 => new Vector3(values[0], 0, values[1]),
        3 => new Vector3(values[0], values[1], values[2]),
        _ => throw new DojoException("--" + name + " takes x,z or x,y,z")
    };

    static string Format(Vector3 at) => string.Format(CultureInfo.InvariantCulture, "({0:0.0}, {1:0.0}, {2:0.0})", at.x, at.y, at.z);
}
