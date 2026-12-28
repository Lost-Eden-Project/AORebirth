namespace Dojo;

using System.Globalization;
using System.Text.Json;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;

using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Mobs;

static class Program
{
    const string Usage = """
        The dojo: real playfields from the runtime GameData (AO_REBIRTH_GAMEDATA_PATH) on the real zone engine.

          dojo camps <playfield> [--top 20]
              Spawn points that call for help (AssistanceRadius > 0), most neighbours within their call first.

          dojo pull <playfield> --at x,z [--from x,z] [--pulls face,face-camp,debuff,taunt,hit] [--trials 10]
                    [--level N] [--side neutral|clan|omni] [--gameplay path] [--camp-radius 30] [--approach 40]
                    [--pull-range 25] [--chase-seconds 20] [--verbose]
              Pulls the camp at --at each way, --trials times (respawning the camp between trials), and reports who came.

          dojo nano <playfield> --at x,z --nano id [--trials 100] [--skill 2000] [--level N] [--range 10] [--verbose]
              Casts the nano at the camp's mob --trials times through the engine's cast completion (resists, then its
              functions, CastChance included) and reports how often it landed and which nanos it left on the mob.

          dojo calm <playfield> --at x,z [--nano 100429] [--seconds 45] [--start-share 0.5] [--skill 3000] [--verbose]
              Watches the camp's mob regenerate on the real heartbeat: idle, attacking a player, then calmed by the
              nano cast through the engine's cast completion (bug #829: a calmed mob must regenerate).

          dojo pets [--name text] [--profession 12]
              Summon nanos and items: id, pet level, pet hash, profession, name.

          dojo aggro <playfield> --at x,z (--pet-nano id | --pet-hash HASH [--pet-level N]) [--mob HASH --mob-level N]
                    [--aggressiveness 0,45,90] [--owner idle,heal,nuke] [--fights 4] [--seconds 120] [--owner-range 12]
                    [--heal-every 4 --heal-amount 1500] [--nuke-every 4 --nuke-damage 800] [--spacing 70] [--verbose]
              Pet tanking: fresh copies of the mob each fight the owner's real pet at once on the real brain, and the
              report gives how much of the fight the mob spent on the owner and the pet, aggro spell lengths and the
              damage split.

          dojo tank <playfield> --at x,z [--mob HASH --mob-level N] [--heal-nano 223299] [--taunt-nano 270786]
                    [--heal-target lowest|tank|self] [--heal-policy spam|needed] [--tank-damage 0,600] [--tank-hit-every 2]
                    [--taunt on,off] [--tank-health 30000] [--healer-health 15000] [--level 220] [--skill 3000]
                    [--init 1200] [--mob-dps 0]
                    [--healer-range 15] [--fights 3] [--seconds 90] [--verbose]
              Healer aggro: a doctor heals with the heal nano while an enforcer taunts with the taunt nano (and hits), both
              cast through the engine's cast completion; reports how much of the fight the mob spent on each, and the
              threat per heal and per taunt.

          dojo wave <playfield> --script name --tag tag [--players 6] [--speed 0] [--seconds 20] [--gameplay path] [--verbose]
              What one SpawnNpc wave of an NpcScripts encounter costs the tick, with players fighting it: tick times,
              path searches and the slowest ticks.

          dojo swings <playfield> --at x,z --mob HASH [--mob-level N] [--mob-init N] [--level 220] [--seconds 40]
              A mob's auto-attack timeline against a tank it cannot kill: every armed weapon with its base and effective
              attack/recharge phases, then each swing's time and the gaps between swings.

          dojo run <scenario.json>
              A pull scenario saved as JSON: the pull options by name, e.g.
              { "Playfield": 585, "At": [ 1234, 2345 ], "Pulls": [ "face", "taunt" ], "Trials": 20 }
        """;

    static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip };

    static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
            {
                Console.WriteLine(Usage);
                return args.Length == 0 ? 2 : 0;
            }

            return args[0].ToLowerInvariant() switch
            {
                "camps" => Camps(args),
                "pull" => Pull(ParsePull(args)),
                "run" => Pull(LoadScenario(args)),
                "nano" => Nano(args),
                "calm" => Calm(args),
                "aggro" => Aggro(args),
                "tank" => Tank(args),
                "swings" => Swings(args),
                "wave" => Wave(args),
                "pets" => Pets(args),
                "nanos" => Nanos(args),
                _ => throw new DojoException("Unknown command '" + args[0] + "'.\n" + Usage)
            };
        }
        catch (DojoException error)
        {
            Console.Error.WriteLine(error.Message);
            return 2;
        }
    }

    static int Nano(string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[1], out int playfield))
            throw new DojoException("dojo nano <playfield> --at x,z --nano id ...");
        var options = new NanoOptions
        {
            Playfield = playfield,
            At = Floats(Option(args, "--at") ?? throw new DojoException("--at x,z is required")),
            Nano = int.Parse(Option(args, "--nano") ?? throw new DojoException("--nano id is required"), CultureInfo.InvariantCulture),
            Level = Option(args, "--level") is string level ? int.Parse(level, CultureInfo.InvariantCulture) : null,
            Gameplay = Option(args, "--gameplay"),
            Verbose = args.Contains("--verbose")
        };
        if (Option(args, "--trials") is string trials)
            options.Trials = int.Parse(trials, CultureInfo.InvariantCulture);
        if (Option(args, "--skill") is string skill)
            options.Skill = int.Parse(skill, CultureInfo.InvariantCulture);
        if (Option(args, "--range") is string range)
            options.Range = float.Parse(range, CultureInfo.InvariantCulture);

        using DojoWorld world = DojoWorld.Open(options.Playfield, options.Gameplay, options.Verbose);
        options.At = WithFloorHeight(world.Data, options.Playfield, options.At);
        return new NanoSim(world, options).Run();
    }

    static int Calm(string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[1], out int playfield))
            throw new DojoException("dojo calm <playfield> --at x,z ...");
        var options = new CalmOptions
        {
            Playfield = playfield,
            At = Floats(Option(args, "--at") ?? throw new DojoException("--at x,z is required")),
            Gameplay = Option(args, "--gameplay"),
            Verbose = args.Contains("--verbose")
        };
        if (Option(args, "--nano") is string nano)
            options.Nano = int.Parse(nano, CultureInfo.InvariantCulture);
        if (Option(args, "--seconds") is string seconds)
            options.Seconds = double.Parse(seconds, CultureInfo.InvariantCulture);
        if (Option(args, "--start-share") is string share)
            options.StartShare = double.Parse(share, CultureInfo.InvariantCulture);
        if (Option(args, "--skill") is string skill)
            options.Skill = int.Parse(skill, CultureInfo.InvariantCulture);

        using DojoWorld world = DojoWorld.Open(options.Playfield, options.Gameplay, options.Verbose);
        options.At = WithFloorHeight(world.Data, options.Playfield, options.At);
        return new CalmSim(world, options).Run();
    }

    static int Pets(string[] args)
    {
        var logger = new DojoLogger(verbose: false);
        var data = new GameDataStore(logger);
        var templates = new ZoneEngine_New.Core.Inventory.ItemTemplateCatalog(data, logger);
        return AggroSim.ListPets(templates, Option(args, "--name"),
            Option(args, "--profession") is string prof ? int.Parse(prof, CultureInfo.InvariantCulture) : null);
    }

    /// <summary>Names the nanos and lists their stat-modifying functions, for reading a capture's cast list.</summary>
    static int Nanos(string[] args)
    {
        var logger = new DojoLogger(verbose: false);
        var data = new GameDataStore(logger);
        var templates = new ZoneEngine_New.Core.Inventory.ItemTemplateCatalog(data, logger);
        string ids = Option(args, "--ids") ?? throw new DojoException("dojo nanos --ids 1,2,3 [--stats 118,119,120]");
        HashSet<int>? stats = Option(args, "--stats") is string st
            ? st.Split(',', StringSplitOptions.TrimEntries).Select(t => int.Parse(t, CultureInfo.InvariantCulture)).ToHashSet() : null;
        foreach (string text in ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int id = int.Parse(text, CultureInfo.InvariantCulture);
            if (!templates.TryGet(id, out ZoneEngine_New.Core.Inventory.ItemTemplate template))
            {
                Console.WriteLine($"{id}: not in the GameData");
                continue;
            }
            var functions = new List<string>();
            foreach ((EventType type, List<ItemSpell> spells) in template.SpellList)
            {
                foreach (ItemSpell function in spells)
                {
                    bool statHit = function.TryReadInt(0, out int stat) && (stats == null || stats.Contains(stat));
                    if (stats != null && !statHit)
                        continue;
                    functions.Add($"{type}:{(FunctionType)function.FunctionType}[{string.Join(",", function.Arguments)}]");
                }
            }
            ZoneEngine_New.Core.Nanos.NanoSpell spell = ZoneEngine_New.Core.Nanos.NanoSpell.From(template);
            Console.WriteLine($"{id} {template.Name} strain {spell.NanoStrain} stacking {spell.StackingOrder} duration {spell.DurationCentiseconds / 100.0:0.#} s "
                + $"({template.SpellList.Sum(pair => pair.Value.Count)} functions): {string.Join(" ", functions)}");
        }
        return 0;
    }

    static int Aggro(string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[1], out int playfield))
            throw new DojoException("dojo aggro <playfield> --at x,z --pet-nano id ...");
        static int[] Ints(string text) => text.Split(',', StringSplitOptions.TrimEntries).Select(t => int.Parse(t, CultureInfo.InvariantCulture)).ToArray();
        var options = new AggroOptions
        {
            Playfield = playfield,
            At = Floats(Option(args, "--at") ?? throw new DojoException("--at x,z is required")),
            Mob = Option(args, "--mob"),
            MobLevel = Option(args, "--mob-level") is string ml ? int.Parse(ml, CultureInfo.InvariantCulture) : null,
            PetNano = Option(args, "--pet-nano") is string pn ? int.Parse(pn, CultureInfo.InvariantCulture) : null,
            PetHash = Option(args, "--pet-hash"),
            PetLevel = Option(args, "--pet-level") is string pl ? int.Parse(pl, CultureInfo.InvariantCulture) : null,
            Gameplay = Option(args, "--gameplay"),
            Verbose = args.Contains("--verbose")
        };
        if (Option(args, "--aggressiveness") is string aggr)
            options.Aggressiveness = Ints(aggr);
        if (Option(args, "--owner") is string owner)
            options.Owner = owner.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (options.Owner.Any(style => style is not ("idle" or "heal" or "nuke")))
            throw new DojoException("--owner takes idle, heal and/or nuke.");
        if (Option(args, "--fights") is string fights)
            options.Fights = int.Parse(fights, CultureInfo.InvariantCulture);
        if (Option(args, "--seconds") is string seconds)
            options.Seconds = double.Parse(seconds, CultureInfo.InvariantCulture);
        if (Option(args, "--owner-range") is string range)
            options.OwnerRange = float.Parse(range, CultureInfo.InvariantCulture);
        if (Option(args, "--heal-every") is string he)
            options.HealEvery = double.Parse(he, CultureInfo.InvariantCulture);
        if (Option(args, "--heal-amount") is string ha)
            options.HealAmount = int.Parse(ha, CultureInfo.InvariantCulture);
        if (Option(args, "--nuke-every") is string ne)
            options.NukeEvery = double.Parse(ne, CultureInfo.InvariantCulture);
        if (Option(args, "--nuke-damage") is string nd)
            options.NukeDamage = int.Parse(nd, CultureInfo.InvariantCulture);
        if (Option(args, "--spacing") is string spacing)
            options.Spacing = float.Parse(spacing, CultureInfo.InvariantCulture);

        using DojoWorld world = DojoWorld.Open(options.Playfield, options.Gameplay, options.Verbose);
        options.At = WithFloorHeight(world.Data, options.Playfield, options.At);
        return new AggroSim(world, options).Run();
    }

    static int Wave(string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[1], out int playfield))
            throw new DojoException("dojo wave <playfield> --script name --tag tag [--players 6] [--speed 0] [--seconds 20]");
        var options = new WaveOptions
        {
            Playfield = playfield,
            Script = Option(args, "--script") ?? throw new DojoException("--script name is required"),
            Tag = Option(args, "--tag") ?? throw new DojoException("--tag tag is required"),
            Gameplay = Option(args, "--gameplay"),
            Verbose = args.Contains("--verbose")
        };
        if (Option(args, "--players") is string players)
            options.Players = int.Parse(players, CultureInfo.InvariantCulture);
        if (Option(args, "--speed") is string speed)
            options.Speed = double.Parse(speed, CultureInfo.InvariantCulture);
        if (Option(args, "--seconds") is string seconds)
            options.Seconds = double.Parse(seconds, CultureInfo.InvariantCulture);

        using DojoWorld world = DojoWorld.Open(options.Playfield, options.Gameplay, options.Verbose);
        return new WaveSim(world, options).Run();
    }

    static int Swings(string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[1], out int playfield))
            throw new DojoException("dojo swings <playfield> --at x,z --mob HASH [--mob-level N] [--mob-init N] [--level 220] [--seconds 40]");
        var options = new SwingOptions
        {
            Playfield = playfield,
            At = Floats(Option(args, "--at") ?? throw new DojoException("--at x,z is required")),
            Mob = Option(args, "--mob"),
            MobLevel = Option(args, "--mob-level") is string ml ? int.Parse(ml, CultureInfo.InvariantCulture) : null,
            Gameplay = Option(args, "--gameplay"),
            Verbose = args.Contains("--verbose")
        };
        if (Option(args, "--level") is string level)
            options.Level = int.Parse(level, CultureInfo.InvariantCulture);
        if (Option(args, "--seconds") is string seconds)
            options.Seconds = double.Parse(seconds, CultureInfo.InvariantCulture);
        if (Option(args, "--mob-init") is string init)
            options.MobInit = int.Parse(init, CultureInfo.InvariantCulture);

        using DojoWorld world = DojoWorld.Open(options.Playfield, options.Gameplay, options.Verbose);
        options.At = WithFloorHeight(world.Data, options.Playfield, options.At);
        return new SwingSim(world, options).Run();
    }

    static int Tank(string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[1], out int playfield))
            throw new DojoException("dojo tank <playfield> --at x,z ...");
        static int[] Ints(string text) => text.Split(',', StringSplitOptions.TrimEntries).Select(t => int.Parse(t, CultureInfo.InvariantCulture)).ToArray();
        static int Int(string text) => int.Parse(text, CultureInfo.InvariantCulture);
        static double Num(string text) => double.Parse(text, CultureInfo.InvariantCulture);
        var o = new TankOptions
        {
            Playfield = playfield,
            At = Floats(Option(args, "--at") ?? throw new DojoException("--at x,z is required")),
            Mob = Option(args, "--mob"),
            MobLevel = Option(args, "--mob-level") is string ml ? Int(ml) : null,
            Gameplay = Option(args, "--gameplay"),
            Verbose = args.Contains("--verbose")
        };
        if (Option(args, "--heal-nano") is string hn) o.HealNano = Int(hn);
        if (Option(args, "--taunt-nano") is string tn) o.TauntNano = Int(tn);
        if (Option(args, "--heal-target") is string ht) o.HealTarget = ht;
        if (Option(args, "--heal-policy") is string hp) o.HealPolicy = hp;
        if (Option(args, "--tank-damage") is string td) o.TankDamage = Ints(td);
        if (Option(args, "--tank-hit-every") is string te) o.TankHitEvery = Num(te);
        if (Option(args, "--taunt") is string t) o.Taunt = t.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (Option(args, "--tank-health") is string th) o.TankHealth = Int(th);
        if (Option(args, "--healer-health") is string hh) o.HealerHealth = Int(hh);
        if (Option(args, "--level") is string lv) o.Level = Int(lv);
        if (Option(args, "--skill") is string sk) o.Skill = Int(sk);
        if (Option(args, "--init") is string ni) o.Init = Int(ni);
        if (Option(args, "--mob-dps") is string md) o.MobDps = Int(md);
        if (Option(args, "--healer-range") is string hr) o.HealerRange = (float)Num(hr);
        if (Option(args, "--fights") is string f) o.Fights = Int(f);
        if (Option(args, "--seconds") is string s) o.Seconds = Num(s);
        if (Option(args, "--spacing") is string sp) o.Spacing = (float)Num(sp);
        if (o.Taunt.Any(value => value is not ("on" or "off")))
            throw new DojoException("--taunt takes on and/or off.");

        using DojoWorld world = DojoWorld.Open(o.Playfield, o.Gameplay, o.Verbose);
        o.At = WithFloorHeight(world.Data, o.Playfield, o.At);
        return new TankSim(world, o).Run();
    }

    static int Pull(PullOptions options)
    {
        using DojoWorld world = DojoWorld.Open(options.Playfield, options.Gameplay, options.Verbose);
        options.At = WithFloorHeight(world.Data, options.Playfield, options.At);
        if (options.From != null)
            options.From = WithFloorHeight(world.Data, options.Playfield, options.From);
        return new PullSim(world, options).Run();
    }

    /// <summary>An x,z point gets the height of the nearest spawn point, so it lands on the camp's floor.</summary>
    static float[] WithFloorHeight(IGameData data, int playfield, float[] point)
    {
        if (point.Length != 2)
            return point;

        float y = 0;
        double best = double.MaxValue;
        foreach (PlayfieldSpawnEntry entry in data.GetPlayfieldSpawns(playfield).Spawns ?? [])
        {
            if (entry.Position is not { Length: >= 3 } position)
                continue;
            double dx = position[0] - point[0], dz = position[2] - point[1];
            double distance = dx * dx + dz * dz;
            if (distance < best)
                (best, y) = (distance, position[1]);
        }

        return [point[0], y, point[1]];
    }

    static int Camps(string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[1], out int playfield))
            throw new DojoException("dojo camps <playfield> [--top 20]");
        int top = int.Parse(Option(args, "--top") ?? "20", CultureInfo.InvariantCulture);

        var logger = new DojoLogger(verbose: false);
        var data = new GameDataStore(logger);
        PlayfieldSpawnEntry[] spawns = (data.GetPlayfieldSpawns(playfield).Spawns ?? [])
            .Where(entry => entry.Position is { Length: >= 3 } && !string.IsNullOrEmpty(entry.HashText)).ToArray();
        if (spawns.Length == 0)
            throw new DojoException("Playfield " + playfield + " has no spawn points in " + data.RootPath + ".");

        var templates = new List<MobTemplate>();
        var rows = new List<(PlayfieldSpawnEntry Entry, int Neighbours, string Name)>();
        foreach (PlayfieldSpawnEntry entry in spawns.Where(entry => entry.AssistanceRadius > 0))
        {
            float reach = Math.Min(entry.AssistanceRadius, 30);
            int neighbours = spawns.Count(other => !ReferenceEquals(other, entry) && Distance(entry, other) <= reach);
            templates.Clear();
            data.CollectMobSpawns(entry.HashText, entry.MinLevel, templates);
            rows.Add((entry, neighbours, templates.Count > 0 ? templates[0].Name : "?"));
        }

        Console.WriteLine($"Playfield {playfield}: {spawns.Length} spawn points, {rows.Count} with AssistanceRadius > 0.");
        Console.WriteLine("    x        z      AR  Levels   Points in reach  Mob");
        foreach (var row in rows.OrderByDescending(row => row.Neighbours).ThenByDescending(row => row.Entry.AssistanceRadius).Take(top))
        {
            float[] p = row.Entry.Position;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0,7:0.0}  {1,7:0.0}  {2,4}  {3,3}-{4,-3}  {5,15}  {6} ({7})",
                p[0], p[2], row.Entry.AssistanceRadius, row.Entry.MinLevel, row.Entry.MaxLevel, row.Neighbours, row.Name, row.Entry.HashText));
        }

        return 0;
    }

    static double Distance(PlayfieldSpawnEntry a, PlayfieldSpawnEntry b)
    {
        double dx = a.Position[0] - b.Position[0], dz = a.Position[2] - b.Position[2];
        return Math.Sqrt(dx * dx + dz * dz);
    }

    static PullOptions ParsePull(string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[1], out int playfield))
            throw new DojoException("dojo pull <playfield> --at x,z ...");

        var options = new PullOptions
        {
            Playfield = playfield,
            At = Floats(Option(args, "--at") ?? throw new DojoException("--at x,z is required")),
            From = Option(args, "--from") is string from ? Floats(from) : null,
            Level = Option(args, "--level") is string level ? int.Parse(level, CultureInfo.InvariantCulture) : null,
            Side = Option(args, "--side") ?? "neutral",
            Gameplay = Option(args, "--gameplay"),
            Verbose = args.Contains("--verbose")
        };
        if (Option(args, "--pulls") is string pulls)
            options.Pulls = pulls.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (Option(args, "--trials") is string trials)
            options.Trials = int.Parse(trials, CultureInfo.InvariantCulture);
        if (Option(args, "--camp-radius") is string camp)
            options.CampRadius = float.Parse(camp, CultureInfo.InvariantCulture);
        if (Option(args, "--approach") is string approach)
            options.Approach = float.Parse(approach, CultureInfo.InvariantCulture);
        if (Option(args, "--pull-range") is string range)
            options.PullRange = float.Parse(range, CultureInfo.InvariantCulture);
        if (Option(args, "--chase-seconds") is string chase)
            options.ChaseSeconds = float.Parse(chase, CultureInfo.InvariantCulture);
        return options;
    }

    static PullOptions LoadScenario(string[] args)
    {
        if (args.Length < 2)
            throw new DojoException("dojo run <scenario.json>");
        string path = Path.GetFullPath(args[1]);
        if (!File.Exists(path))
            throw new DojoException("No scenario at " + path + ".");
        PullOptions options = JsonSerializer.Deserialize<PullOptions>(File.ReadAllText(path), Json)
            ?? throw new DojoException("The scenario at " + path + " is empty.");
        if (options.Playfield <= 0 || options.At.Length < 2)
            throw new DojoException("A scenario needs Playfield and At.");
        // A relative Gameplay path in a scenario is beside the scenario.
        if (options.Gameplay != null && !Path.IsPathRooted(options.Gameplay))
            options.Gameplay = Path.Combine(Path.GetDirectoryName(path)!, options.Gameplay);
        options.Verbose |= args.Contains("--verbose");
        return options;
    }

    static string? Option(string[] args, string name)
    {
        int index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    static float[] Floats(string text)
        => text.Split(',', StringSplitOptions.TrimEntries).Select(part => float.Parse(part, CultureInfo.InvariantCulture)).ToArray();
}
