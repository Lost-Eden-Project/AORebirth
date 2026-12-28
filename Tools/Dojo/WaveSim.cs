namespace Dojo;

using System.Diagnostics;
using System.Text.Json;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Metrics;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Playfield;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>One scripted wave: the NpcScripts file and tag its adds carry, and the players fighting it.</summary>
sealed class WaveOptions
{
    public int Playfield { get; set; }

    public string Script { get; set; } = "";

    public string Tag { get; set; } = "";

    /// <summary>Players in the fight, every one on every add's hate list.</summary>
    public int Players { get; set; } = 6;

    /// <summary>Metres per second the players circle at; 0 stands still.</summary>
    public double Speed { get; set; }

    public double Seconds { get; set; } = 20;

    public string? Gameplay { get; set; }

    public bool Verbose { get; set; }
}

/// <summary>
/// The tick cost of one wave of a scripted encounter. The script's own NPC stands where its last RunTo before the wave
/// ends, the wave's SpawnNpc lines place the adds, each add goes for that NPC (AttackOwner), and the players around it
/// hold hate on all of them. Nobody can die. Reports tick times, the searches run and what the worst ticks were spent on.
/// </summary>
sealed class WaveSim(DojoWorld world, WaveOptions options)
{
    const int BodyDevelopment = 2_000_000;
    const int NpcHealth = 50_000_000;
    const double Ring = 5;

    public int Run()
    {
        (string ownerHash, Vector3 stop, List<(string Hash, int Level, Vector3 At)> adds) = ReadWave();
        var players = new List<Player>();
        for (int i = 0; i < options.Players; i++)
            players.Add(world.AddPlayer("Fighter" + i, OnRing(stop, i, 0), 220, 0, hidden: false));
        world.OnTick(() =>
        {
            foreach (Player player in players)
            {
                player.Stats.Set(CharacterStat.Profession, 9);
                player.Stats.Set(CharacterStat.Breed, 1);
                player.Stats.Set(CharacterStat.TitleLevel, 7);
                player.Stats.Set(CharacterStat.BodyDevelopment, BodyDevelopment);
                MaxHealthCalculator.TryCompute(player.Stats, out int pool);
                player.Stats.Set(CharacterStat.MaxHealth, pool);
                player.Stats.Set(CharacterStat.Health, pool);
            }
        });
        world.WaitForSpawns(stop, 60, TimeSpan.FromSeconds(8));

        List<NpcCharacter> wave = [];
        world.OnTick(() =>
        {
            NpcCharacter owner = Spawn(ownerHash, null, stop);
            foreach ((string hash, int level, Vector3 at) in adds)
            {
                NpcCharacter add = Spawn(hash, level, at);
                add.Brain!.AddThreatFrom(owner, 1);
                if (add.FightingTarget.Instance == 0)
                    add.StartFighting(owner.Identity, 0);
                wave.Add(add);
            }
        });

        Console.WriteLine();
        Console.WriteLine($"Playfield {options.Playfield}, {options.Script} {options.Tag}: {wave.Count} adds on {ownerHash} at "
            + $"{stop.x:0.0}, {stop.z:0.0}; {options.Players} players, {(options.Speed > 0 ? $"circling at {options.Speed:0.#} m/s" : "standing")}");

        // The first seconds load navmesh tiles and compile code: not what a running fight costs.
        Fight(wave, players, stop, 4);
        TickProfiler.Reset();
        TickProfiler.OverrideThresholdMs = 5;
        TickProfiler.Start((int)Math.Ceiling(options.Seconds) + 5);
        Fight(wave, players, stop, options.Seconds);
        TickProfiler.Stop();
        Report(wave);
        TickProfiler.OverrideThresholdMs = 0;
        return world.Logger.Errors > 0 ? 1 : 0;
    }

    NpcCharacter Spawn(string hash, int? level, Vector3 at)
    {
        if (!world.Data.TryResolveMobTemplate(hash, level, out MobTemplate template))
            throw new DojoException("Mob " + hash + " does not resolve.");
        NpcCharacter npc = world.Playfield.GetRequiredService<SpawnService>().SpawnMob(template, world.Playfield.SnapNpcSpawn(at),
            level: level, spawnSource: SpawnSource.Command, spawnHash: hash);
        npc.Stats.Set(CharacterStat.MaxHealth, NpcHealth);
        npc.Stats.Set(CharacterStat.Health, NpcHealth);
        return npc;
    }

    void Fight(List<NpcCharacter> wave, List<Player> players, Vector3 stop, double seconds)
    {
        var clock = Stopwatch.StartNew();
        double nextHit = 0;
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            double now = clock.Elapsed.TotalSeconds;
            world.OnTick(() =>
            {
                for (int i = 0; i < players.Count; i++)
                {
                    players[i].Stats.Set(CharacterStat.Health, players[i].Stats.GetOrZero(CharacterStat.MaxHealth));
                    if (options.Speed > 0)
                        world.Stand(players[i], OnRing(stop, i, now * options.Speed / Ring));
                }

                if (now < nextHit)
                    return;
                nextHit = now + 1;
                foreach (NpcCharacter add in wave)
                    foreach (Player player in players)
                        add.ApplyDamage(player, 100, HitType.Normal);
            });
            Thread.Sleep(50);
        }
    }

    Vector3 OnRing(Vector3 centre, int index, double turn)
    {
        double angle = turn + (index * 2 * Math.PI / Math.Max(1, options.Players));
        return new Vector3(centre.x + (Ring * Math.Cos(angle)), centre.y, centre.z + (Ring * Math.Sin(angle)));
    }

    void Report(List<NpcCharacter> wave)
    {
        int pf = world.Playfield.Identity.Instance;
        foreach (TickSummary tick in TickProfiler.TickSummaries().Where(tick => tick.PlayfieldId == pf))
            Console.WriteLine($"Ticks: {tick.Stats}");
        Console.WriteLine($"Adds alive {wave.Count(add => !add.IsDead)}, hate entries per add {string.Join(", ", wave.Select(add => add.Brain!.Hate.Entries.Count))}");
        Console.WriteLine("Searches:");
        foreach (var stage in TickProfiler.PathSummaries(pf).GroupBy(path => path.Stage))
        {
            long searches = stage.Sum(path => path.Searches);
            double ms = stage.Sum(path => path.TotalMs);
            Console.WriteLine($"  {stage.Key}: {searches} searches ({searches / options.Seconds:0.0}/s), {stage.Sum(path => path.CacheHits)} cached, "
                + $"mean {ms / Math.Max(1, searches):0.00} ms, max {stage.Max(path => path.MaxMs):0.00} ms, total {ms:0} ms, "
                + $"up to {stage.Max(path => path.MaxIterations)} polygons, {stage.Sum(path => path.Failures)} without an answer");
        }
        Console.WriteLine("Stages:");
        foreach (StageSummary stage in TickProfiler.StageSummaries(pf).Take(6))
            Console.WriteLine($"  {stage}");
        IReadOnlyList<SlowTick> slow = TickProfiler.SlowTicks();
        Console.WriteLine($"Ticks over 5 ms (last {slow.Count}), slowest first:");
        foreach (SlowTick tick in slow.OrderByDescending(tick => tick.TickMs).Take(8))
            Console.WriteLine($"  {tick.TickMs:0.0} ms, worst {tick.WorstStage} {tick.WorstDynel} {tick.WorstStageMs:0.00} ms, gc {tick.GcPauseMs:0.0} ms");
    }

    /// <summary>The wave's adds from the script file, its owner's hash and the last place it ran to before them.</summary>
    (string Owner, Vector3 Stop, List<(string Hash, int Level, Vector3 At)> Adds) ReadWave()
    {
        string path = Path.Combine(((GameDataStore)world.Data).RootPath, "NpcScripts", options.Script + ".json");
        if (!File.Exists(path))
            throw new DojoException("No script at " + path + ".");
        using JsonDocument script = JsonDocument.Parse(File.ReadAllText(path));
        string owner = script.RootElement.GetProperty("Bindings")[0].GetProperty("Hash").GetString()!;
        foreach (JsonElement handler in script.RootElement.GetProperty("Handlers").EnumerateArray())
        {
            Vector3? stop = null;
            var adds = new List<(string, int, Vector3)>();
            foreach (JsonElement step in handler.GetProperty("Do").EnumerateArray())
            {
                if (step.TryGetProperty("RunTo", out JsonElement run) && adds.Count == 0)
                    stop = Point(run.ValueKind == JsonValueKind.Array ? run : run.GetProperty("To"));
                if (step.TryGetProperty("SpawnNpc", out JsonElement spawn) && spawn.TryGetProperty("Tag", out JsonElement tag)
                    && tag.GetString() == options.Tag)
                    adds.Add((spawn.GetProperty("Hash").GetString()!, spawn.GetProperty("Level").GetInt32(), Point(spawn.GetProperty("At"))));
            }

            if (stop is Vector3 at && adds.Count > 0)
                return (owner, at, adds);
        }

        throw new DojoException("No SpawnNpc tagged " + options.Tag + " in " + options.Script + ".");
    }

    static Vector3 Point(JsonElement at) => new(at[0].GetDouble(), at[1].GetDouble(), at[2].GetDouble());
}
