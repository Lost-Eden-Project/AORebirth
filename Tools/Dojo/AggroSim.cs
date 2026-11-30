namespace Dojo;

using System.Diagnostics;
using System.Globalization;
using System.Reflection;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;

using ZoneEngine_New.Core.Ai;
using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Pets;
using ZoneEngine_New.Core.Playfield;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>One pet-aggro scenario: which pet fights which mob, how the owner plays, how long, how many fights.</summary>
sealed class AggroOptions
{
    public int Playfield { get; set; }

    /// <summary>Where the arenas are laid out (x,z). The mob is the spawn point nearest here unless Mob is given.</summary>
    public float[] At { get; set; } = [];

    /// <summary>Mob hash to fight; default the spawn point nearest At.</summary>
    public string? Mob { get; set; }

    public int? MobLevel { get; set; }

    /// <summary>The pet nano (its SummonPet function gives the pet hash and level).</summary>
    public int? PetNano { get; set; }

    /// <summary>Or a pet hash straight away, at PetLevel.</summary>
    public string? PetHash { get; set; }

    public int? PetLevel { get; set; }

    /// <summary>Pet Aggressiveness values to try (pet trimmers); each runs its own fights.</summary>
    public int[] Aggressiveness { get; set; } = [0];

    /// <summary>Owner styles to try: idle (stands back), heal (heals the pet), nuke (damages the mob).</summary>
    public string[] Owner { get; set; } = ["idle"];

    public int Fights { get; set; } = 4;

    public double Seconds { get; set; } = 120;

    /// <summary>How far from the mob the owner stands.</summary>
    public float OwnerRange { get; set; } = 12f;

    public double HealEvery { get; set; } = 4;

    public int HealAmount { get; set; } = 1500;

    public double NukeEvery { get; set; } = 4;

    public int NukeDamage { get; set; } = 800;

    /// <summary>Metres between arenas.</summary>
    public float Spacing { get; set; } = 70f;

    public string? Gameplay { get; set; }

    public bool Verbose { get; set; }
}

/// <summary>
/// Pet tanking on the real brain: each arena is a fresh copy of the mob, a Metaphysicist (or any) owner standing
/// OwnerRange back, and the real summoned pet sent at the mob. All arenas fight at once on the playfield's heartbeat
/// for Seconds, so the aggro decisions (Gameplay.json aggroIntervalSeconds), the pet/owner flicker roll
/// (pets.ownerAggroChance) and threat from the owner's heals or nukes are the engine's own. Every 50 ms each mob's
/// current target and the health owner and pet lost are sampled. The mob cannot die; a pet about to die is topped up
/// (counted), so every fight runs its full length. Wild NPCs near the arenas are cleared as they spawn.
/// </summary>
sealed class AggroSim(DojoWorld world, AggroOptions options)
{
    const int SampleMs = 50;
    const int MobHealth = 50_000_000;

    static readonly MethodInfo HealThreatApply =
        typeof(NpcBrain).Assembly.GetType("ZoneEngine_New.Core.Ai.HealThreat")?.GetMethod("Apply", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new DojoException("HealThreat.Apply is not there any more; the dojo needs updating.");

    enum Who { None, Owner, Pet, Other }

    sealed class Arena
    {
        public required string Group { get; init; }
        public required string Style { get; init; }
        public required int Aggressiveness { get; init; }
        public required Vector3 Center { get; init; }
        public NpcCharacter Mob = null!;
        public Player Owner = null!;
        public NpcCharacter? Pet;
        public string? Failed;
        public readonly List<(double At, Who Who)> Samples = new();
        public long OwnerDamage, PetDamage;
        public int OwnerHits, PetHits, PetSaves, Crosstalk;
        public long OwnerThreat, PetThreat;
        public int LastOwnerHealth, LastPetHealth;
        public double NextHeal, NextNuke;
        public long Healed, Nuked;
    }

    public int Run()
    {
        (string mobHash, int mobLevel, string mobName) = PickMob();
        (string petHash, int petLevel, string petName) = PickPet();
        var center = new Vector3(options.At[0], options.At.Length >= 3 ? options.At[1] : 0, options.At[^1]);

        var groups = (from aggr in options.Aggressiveness from style in options.Owner select (aggr, style)).ToList();
        int total = groups.Count * options.Fights;
        int side = (int)Math.Ceiling(Math.Sqrt(total));
        var arenas = new List<Arena>();
        int index = 0;
        foreach ((int aggr, string style) in groups)
        {
            for (int fight = 0; fight < options.Fights; fight++, index++)
            {
                float dx = (index % side - (side - 1) / 2f) * options.Spacing;
                float dz = (index / side - (side - 1) / 2f) * options.Spacing;
                arenas.Add(new Arena
                {
                    Group = $"aggr {aggr,3} / {style}",
                    Style = style,
                    Aggressiveness = aggr,
                    Center = new Vector3(center.x + dx, center.y, center.z + dz)
                });
            }
        }

        double chancePercent = world.Gameplay.Pets.OwnerAggroChance.PercentFor(0);
        Console.WriteLine($"Playfield {options.Playfield}: mob {mobName} ({mobHash}) L{mobLevel}, pet {petName} ({petHash}) L{petLevel}");
        Console.WriteLine($"{arenas.Count} fights of {options.Seconds:0} s at once, owner {options.OwnerRange:0} m back, "
            + $"aggro decision every {world.Gameplay.AggroIntervalSeconds:0.##} s, owner share of pet threat {world.Gameplay.Pets.OwnerThreatSharePercent}%");
        Console.WriteLine("Flicker chance per decision (pet on top): " + string.Join(", ",
            options.Aggressiveness.Select(a => $"aggr {a} = {world.Gameplay.Pets.OwnerAggroChance.PercentFor(a):0.0}%")));

        world.OnTick(() =>
        {
            MobTemplate template = world.Data.TryResolveMobTemplate(mobHash, mobLevel, out MobTemplate found)
                ? found : throw new DojoException("Mob " + mobHash + " does not resolve.");
            var spawn = world.Playfield.GetRequiredService<SpawnService>();
            foreach (Arena arena in arenas)
            {
                Vector3 at = world.Playfield.SnapNpcSpawn(arena.Center);
                arena.Mob = spawn.SpawnMob(template, at, level: mobLevel, spawnSource: SpawnSource.Command, spawnHash: mobHash);
                arena.Mob.Stats.Set(CharacterStat.MaxHealth, MobHealth);
                arena.Mob.Stats.Set(CharacterStat.Health, MobHealth);
            }
        });

        foreach (Arena arena in arenas)
        {
            Vector3 ownerAt = new(arena.Mob.Position.x + options.OwnerRange, arena.Mob.Position.y, arena.Mob.Position.z);
            arena.Owner = world.AddPlayer("Owner", ownerAt, mobLevel, 0, hidden: false);
        }

        world.OnTick(() =>
        {
            var pets = world.Playfield.GetRequiredService<PetService>();
            foreach (Arena arena in arenas)
            {
                arena.Owner.Stats.Set(CharacterStat.Profession, 12);
                arena.Pet = pets.Summon(arena.Owner, petHash, petLevel, 0);
                if (arena.Pet == null)
                {
                    arena.Failed = "the pet did not summon";
                    continue;
                }

                arena.Pet.Stats.Set(CharacterStat.Aggressiveness, arena.Aggressiveness);
                arena.Owner.SetTarget(arena.Mob.Identity);
                pets.Command(arena.Owner, PetCommandCode.Attack, [arena.Pet.Identity]);
                arena.LastOwnerHealth = arena.Owner.Stats.GetOrZero(CharacterStat.Health);
                arena.LastPetHealth = arena.Pet.Stats.GetOrZero(CharacterStat.Health);
            }
        });

        var clock = Stopwatch.StartNew();
        double lastReport = 0;
        while (clock.Elapsed.TotalSeconds < options.Seconds)
        {
            double now = clock.Elapsed.TotalSeconds;
            world.OnTick(() =>
            {
                ClearWild(arenas);
                foreach (Arena arena in arenas)
                    Sample(arena, now);
            });
            if (now - lastReport >= 15)
            {
                lastReport = now;
                Console.WriteLine($"  {now,5:0} s ...");
            }

            Thread.Sleep(SampleMs);
        }

        world.OnTick(() =>
        {
            foreach (Arena arena in arenas)
            {
                arena.OwnerThreat = (long)arena.Mob.Brain!.Hate.ThreatOf(arena.Owner.Identity);
                arena.PetThreat = arena.Pet == null ? 0 : (long)arena.Mob.Brain.Hate.ThreatOf(arena.Pet.Identity);
            }
        });

        Report(arenas, chancePercent);

        world.OnTick(() =>
        {
            var spawn = world.Playfield.GetRequiredService<SpawnService>();
            foreach (Arena arena in arenas)
            {
                if (arena.Pet is { IsDead: false } pet)
                    world.Playfield.GetRequiredService<PetService>().Dismiss(pet, "dojo done");
                if (!arena.Mob.IsDead)
                    spawn.DespawnNpc(arena.Mob);
            }
        });
        return world.Logger.Errors > 0 ? 1 : 0;
    }

    void Sample(Arena arena, double now)
    {
        if (arena.Failed != null || arena.Pet == null)
            return;
        NpcCharacter mob = arena.Mob;
        NpcCharacter pet = arena.Pet;
        Player owner = arena.Owner;
        if (pet.IsDead)
        {
            arena.Failed ??= $"the pet died at {now:0} s";
            return;
        }

        Character? target = mob.Brain?.ResolveCurrentTarget();
        Who who = target == null ? Who.None
            : ReferenceEquals(target, owner) ? Who.Owner
            : ReferenceEquals(target, pet) ? Who.Pet
            : Who.Other;
        arena.Samples.Add((now, who));

        foreach (HateEntry entry in mob.Brain!.Hate.Entries)
        {
            if (entry.Identity != owner.Identity && entry.Identity != pet.Identity)
                arena.Crosstalk++;
        }

        int ownerHealth = owner.Stats.GetOrZero(CharacterStat.Health);
        if (ownerHealth < arena.LastOwnerHealth)
        {
            arena.OwnerDamage += arena.LastOwnerHealth - ownerHealth;
            arena.OwnerHits++;
        }

        int petHealth = pet.Stats.GetOrZero(CharacterStat.Health);
        if (petHealth < arena.LastPetHealth)
        {
            arena.PetDamage += arena.LastPetHealth - petHealth;
            arena.PetHits++;
        }

        // The owner never dies here; their 1M health is topped up so every hit reads.
        owner.Stats.Set(CharacterStat.Health, owner.Stats.GetOrZero(CharacterStat.MaxHealth));

        int petMax = Math.Max(1, pet.Stats.GetOrZero(CharacterStat.MaxHealth));
        if (arena.Style == "heal" && now >= arena.NextHeal)
        {
            arena.NextHeal = now + options.HealEvery;
            int restored = Math.Min(options.HealAmount, petMax - petHealth);
            if (restored > 0)
            {
                pet.Stats.Set(CharacterStat.Health, petHealth + restored);
                HealThreatApply.Invoke(null, [owner, pet, restored]);
                arena.Healed += restored;
                petHealth += restored;
            }
        }

        if (arena.Style == "nuke" && now >= arena.NextNuke)
        {
            arena.NextNuke = now + options.NukeEvery;
            int before = mob.Stats.GetOrZero(CharacterStat.Health);
            mob.ApplyDamage(owner, options.NukeDamage, HitType.Normal);
            arena.Nuked += before - mob.Stats.GetOrZero(CharacterStat.Health);
        }

        // The fight must run its length: a pet about to die is healed in full, and that is counted.
        if (petHealth * 4 < petMax)
        {
            pet.Stats.Set(CharacterStat.Health, petMax);
            petHealth = petMax;
            arena.PetSaves++;
        }

        if (mob.Stats.GetOrZero(CharacterStat.Health) < MobHealth / 2)
            mob.Stats.Set(CharacterStat.Health, MobHealth);

        arena.LastOwnerHealth = owner.Stats.GetOrZero(CharacterStat.Health);
        arena.LastPetHealth = petHealth;
    }

    /// <summary>Wild NPCs (not an arena's mob, not a pet) near any arena leave, so only the arena fights count.</summary>
    void ClearWild(List<Arena> arenas)
    {
        var spawn = world.Playfield.GetRequiredService<SpawnService>();
        var mine = new HashSet<NpcCharacter>(arenas.Select(arena => arena.Mob));
        foreach (Dynel dynel in world.Registry.Dynels().ToArray())
        {
            if (dynel is not NpcCharacter { IsDead: false } npc || npc.PetOwner != null || mine.Contains(npc) || !npc.Attackable)
                continue;
            if (arenas.Any(arena => DojoWorld.Flat(npc.Position, arena.Center) < options.Spacing / 2 + 15))
                spawn.DespawnNpc(npc);
        }
    }

    void Report(List<Arena> arenas, double chance)
    {
        Console.WriteLine();
        foreach (var group in arenas.GroupBy(arena => arena.Group))
        {
            var ok = group.Where(arena => arena.Samples.Count > 1).ToList();
            Console.WriteLine($"== {group.Key}: {ok.Count} of {group.Count()} fights ran ==");
            foreach (Arena failed in group.Where(arena => arena.Failed != null))
                Console.WriteLine("  note: " + failed.Failed);
            if (ok.Count == 0)
                continue;

            var ownerSpells = new List<double>();
            var petSpells = new List<double>();
            double ownerTime = 0, petTime = 0, noneTime = 0, otherTime = 0, fightTime = 0, firstOwner = 0;
            int switches = 0, neverOwner = 0;
            foreach (Arena arena in ok)
            {
                var runs = Runs(arena.Samples);
                foreach ((Who who, double length) in runs)
                {
                    switch (who)
                    {
                        case Who.Owner: ownerTime += length; ownerSpells.Add(length); break;
                        case Who.Pet: petTime += length; petSpells.Add(length); break;
                        case Who.Other: otherTime += length; break;
                        default: noneTime += length; break;
                    }
                }

                switches += runs.Where(run => run.Who is Who.Owner or Who.Pet).Zip(runs.Where(run => run.Who is Who.Owner or Who.Pet).Skip(1))
                    .Count(pair => pair.First.Who != pair.Second.Who);
                fightTime += arena.Samples[^1].At - arena.Samples[0].At;
                int firstIndex = arena.Samples.FindIndex(sample => sample.Who == Who.Owner);
                if (firstIndex < 0)
                    neverOwner++;
                else
                    firstOwner += arena.Samples[firstIndex].At - arena.Samples[0].At;
            }

            long ownerDamage = ok.Sum(arena => arena.OwnerDamage), petDamage = ok.Sum(arena => arena.PetDamage);
            double minutes = fightTime / 60;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  Mob's target:  owner {0:0.0}%   pet {1:0.0}%   nobody {2:0.0}%{3}",
                100 * ownerTime / fightTime, 100 * petTime / fightTime, 100 * noneTime / fightTime,
                otherTime > 0 ? $"   other {100 * otherTime / fightTime:0.0}%" : ""));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  Damage taken:  owner {0:0.0}% ({1:0}/min, {2:0.0} hits/min)   pet {3:0.0}% ({4:0}/min, {5:0.0} hits/min)",
                ownerDamage + petDamage == 0 ? 0 : 100.0 * ownerDamage / (ownerDamage + petDamage), ownerDamage / minutes,
                ok.Sum(a => a.OwnerHits) / minutes,
                ownerDamage + petDamage == 0 ? 0 : 100.0 * petDamage / (ownerDamage + petDamage), petDamage / minutes,
                ok.Sum(a => a.PetHits) / minutes));
            Console.WriteLine("  Owner aggro spells: " + Spells(ownerSpells, minutes));
            Console.WriteLine("  Pet aggro spells:   " + Spells(petSpells, minutes));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  Pet <-> owner switches: {0:0.0}/min   first owner aggro after {1}   pet top-ups {2}   crosstalk samples {3}",
                switches / minutes,
                neverOwner == ok.Count ? "never" : $"{firstOwner / Math.Max(1, ok.Count - neverOwner):0.0} s avg"
                    + (neverOwner > 0 ? $" ({neverOwner} fights never)" : ""),
                ok.Sum(a => a.PetSaves), ok.Sum(a => a.Crosstalk)));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  Threat at end (avg): owner {0:0}  pet {1:0}{2}{3}",
                ok.Average(a => a.OwnerThreat), ok.Average(a => a.PetThreat),
                ok.Any(a => a.Healed > 0) ? $"   healed {ok.Average(a => a.Healed):0}/fight" : "",
                ok.Any(a => a.Nuked > 0) ? $"   nuked {ok.Average(a => a.Nuked):0}/fight" : ""));
            if (options.Verbose)
            {
                foreach (Arena arena in ok)
                    Console.WriteLine("    " + Timeline(arena));
            }
        }

        if (world.Logger.Errors > 0)
            Console.WriteLine($"The engine logged {world.Logger.Errors} error(s) during the run.");
    }

    /// <summary>The sample stream as runs of one target, each with its length in seconds.</summary>
    static List<(Who Who, double Length)> Runs(List<(double At, Who Who)> samples)
    {
        var runs = new List<(Who, double)>();
        int start = 0;
        for (int i = 1; i <= samples.Count; i++)
        {
            if (i < samples.Count && samples[i].Who == samples[start].Who)
                continue;
            double end = i < samples.Count ? samples[i].At : samples[^1].At;
            runs.Add((samples[start].Who, end - samples[start].At));
            start = i;
        }

        return runs;
    }

    static string Spells(List<double> spells, double minutes)
    {
        if (spells.Count == 0)
            return "none";
        spells.Sort();
        double median = spells[spells.Count / 2];
        return string.Format(CultureInfo.InvariantCulture,
            "{0:0.0}/min   avg {1:0.0} s   median {2:0.0} s   longest {3:0.0} s   >=6 s: {4:0}%",
            spells.Count / minutes, spells.Average(), median, spells[^1], 100.0 * spells.Count(s => s >= 6) / spells.Count);
    }

    /// <summary>One character per second: O owner, p pet, . nobody, x other.</summary>
    static string Timeline(Arena arena)
    {
        var line = new System.Text.StringBuilder();
        double next = arena.Samples[0].At;
        foreach ((double at, Who who) in arena.Samples)
        {
            if (at < next)
                continue;
            next += 1;
            line.Append(who switch { Who.Owner => 'O', Who.Pet => 'p', Who.Other => 'x', _ => '.' });
        }

        return line.ToString();
    }

    (string Hash, int Level, string Name) PickMob()
    {
        if (options.Mob != null)
        {
            int level = options.MobLevel ?? 100;
            return world.Data.TryResolveMobTemplate(options.Mob, level, out MobTemplate template)
                ? (options.Mob, level, template.Name)
                : throw new DojoException("Mob hash " + options.Mob + " does not resolve.");
        }

        PlayfieldSpawnEntry? best = null;
        double bestDistance = double.MaxValue;
        foreach (PlayfieldSpawnEntry entry in world.Data.GetPlayfieldSpawns(options.Playfield).Spawns ?? [])
        {
            if (entry.Position is not { Length: >= 3 } p || string.IsNullOrEmpty(entry.HashText))
                continue;
            double dx = p[0] - options.At[0], dz = p[2] - options.At[^1];
            if (dx * dx + dz * dz < bestDistance)
                (best, bestDistance) = (entry, dx * dx + dz * dz);
        }

        if (best == null)
            throw new DojoException("No spawn point in playfield " + options.Playfield + "; pass --mob.");
        int mobLevel = options.MobLevel ?? Math.Max(1, best.MinLevel);
        var templates = new List<MobTemplate>();
        world.Data.CollectMobSpawns(best.HashText, mobLevel, templates);
        return (best.HashText, mobLevel, templates.Count > 0 ? templates[0].Name : "?");
    }

    (string Hash, int Level, string Name) PickPet()
    {
        if (options.PetHash != null)
            return (options.PetHash, options.PetLevel ?? 0, options.PetHash);
        if (options.PetNano is not int nano)
            throw new DojoException("--pet-nano id or --pet-hash HASH is required (dojo pets lists the summon nanos).");
        if (!world.Templates.TryGet(nano, out ItemTemplate template))
            throw new DojoException("Nano " + nano + " is not in the GameData.");
        foreach (ItemSpell spell in template.SpellList.Values.SelectMany(list => list))
        {
            if (spell.Is(FunctionType.SummonPet) && spell.TryReadString(0, out string hash))
            {
                int level = options.PetLevel ?? (spell.TryReadInt(1, out int l) ? l : 0);
                return (hash, level, template.Name);
            }
        }

        throw new DojoException("Nano " + nano + " " + template.Name + " does not summon a pet.");
    }

    /// <summary>dojo pets: the summon nanos and items, filtered by name and/or profession.</summary>
    public static int ListPets(IItemTemplateCatalog templates, string? filter, int? profession)
    {
        var rows = new List<(int Id, string Name, string Hash, int Level, int Prof)>();
        foreach (ItemTemplate template in templates.Templates)
        {
            if (filter != null && !template.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;
            int prof = template.Actions.SelectMany(action => action.Requirements)
                .FirstOrDefault(requirement => requirement.StatNumber == (int)CharacterStat.Profession)?.Value ?? 0;
            if (profession != null && prof != profession)
                continue;
            foreach (ItemSpell spell in template.SpellList.Values.SelectMany(list => list))
            {
                if (spell.Is(FunctionType.SummonPet) && spell.TryReadString(0, out string hash))
                {
                    rows.Add((template.Id, template.Name, hash, spell.TryReadInt(1, out int level) ? level : 0, prof));
                    break;
                }
            }
        }

        foreach (var row in rows.OrderBy(row => row.Level))
            Console.WriteLine($"{row.Id,7}  L{row.Level,-4} {row.Hash,-6} prof {row.Prof,-3} {row.Name}");
        Console.WriteLine($"{rows.Count} summon(s).");
        return 0;
    }
}
