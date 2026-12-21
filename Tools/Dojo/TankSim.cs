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
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Playfield;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>One healer-against-tank scenario: the mob, the heal nano, the taunt nano and how each player plays.</summary>
sealed class TankOptions
{
    public int Playfield { get; set; }

    public float[] At { get; set; } = [];

    public string? Mob { get; set; }

    public int? MobLevel { get; set; }

    public int HealNano { get; set; } = 223299;

    public int TauntNano { get; set; } = 270786;

    /// <summary>Who the healer heals: lowest (the one missing the most health), tank, self.</summary>
    public string HealTarget { get; set; } = "lowest";

    /// <summary>spam: cast whenever ready, overheal included; needed: only when the target misses at least the heal's low end.</summary>
    public string HealPolicy { get; set; } = "spam";

    /// <summary>Tank weapon damage per hit; each value runs its own fights.</summary>
    public int[] TankDamage { get; set; } = [0, 600];

    public double TankHitEvery { get; set; } = 2;

    /// <summary>off: the tank never taunts (the control group); on: casts the taunt nano whenever ready.</summary>
    public string[] Taunt { get; set; } = ["on", "off"];

    public int TankHealth { get; set; } = 30000;

    public int HealerHealth { get; set; } = 15000;

    public int Level { get; set; } = 220;

    /// <summary>The casters' nano skills (all six schools); decides heal size and whether the taunt lands.</summary>
    public int Skill { get; set; } = 3000;

    /// <summary>Both casters' Nano Init (NanoCInit), which shortens the cast bars as the client does.</summary>
    public int Init { get; set; } = 1200;

    /// <summary>Extra damage per second the mob deals to whoever it targets, on top of its own attacks (a hard hitter).</summary>
    public int MobDps { get; set; }

    public float HealerRange { get; set; } = 15f;

    public int Fights { get; set; } = 3;

    public double Seconds { get; set; } = 90;

    public float Spacing { get; set; } = 70f;

    public string? Gameplay { get; set; }

    public bool Verbose { get; set; }
}

/// <summary>
/// Healer aggro against a taunting tank on the real brain. Each arena is a fresh copy of the mob, a tank (the enforcer)
/// in melee and a healer (the doctor) HealerRange back. Both cast their nanos through the engine's own cast completion
/// (NanoRuntime.Complete), so the heal's HealThreat, the taunt's TauntNpc threat, recharges and line locks are the
/// engine's. The tank optionally lands weapon damage on a timer. The mob's real attacks take real health off whichever
/// player it targets, which is what the heals restore. Every 50 ms the mob's target is sampled.
/// </summary>
sealed class TankSim(DojoWorld world, TankOptions options)
{
    const int SampleMs = 50;
    const int MobHealth = 50_000_000;

    static readonly MethodInfo Complete = typeof(NanoRuntime).GetMethod("Complete", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new DojoException("NanoRuntime.Complete is not there any more; the dojo needs updating.");

    static readonly CharacterStat[] Schools =
    [
        CharacterStat.MaterialMetamorphosis, CharacterStat.BiologicalMetamorphosis, CharacterStat.PsychologicalModification,
        CharacterStat.MaterialCreation, CharacterStat.SpaceTime, CharacterStat.SensoryImprovement
    ];

    enum Who { None, Tank, Healer, Other }

    sealed class Arena
    {
        public required string Group { get; init; }
        public required int TankDamage { get; init; }
        public required bool Taunts { get; init; }
        public required Vector3 Center { get; init; }
        public NpcCharacter Mob = null!;
        public Player Tank = null!;
        public Player Healer = null!;
        public readonly List<(double At, Who Who)> Samples = new();
        public double NextHit, HealReadyAt, TauntReadyAt, LastStep;
        public double HealLandsAt = -1, TauntLandsAt = -1;
        public Player? HealOn;
        public double MobDamageDebt;
        public int Heals, Overheals, TauntCasts, TauntsLanded, Saves;
        public long Healed, HealThreat, TauntThreat, WeaponThreat;
        public double FirstHealerAggro = -1;
        public long TankThreatEnd, HealerThreatEnd;
    }

    public int Run()
    {
        NanoSpell heal = Spell(options.HealNano);
        NanoSpell taunt = Spell(options.TauntNano);
        Describe(heal, 0);
        Describe(taunt, 0);

        (string mobHash, int mobLevel, string mobName) = PickMob();
        var center = new Vector3(options.At[0], options.At.Length >= 3 ? options.At[1] : 0, options.At[^1]);
        var groups = (from damage in options.TankDamage from t in options.Taunt select (damage, t == "on")).ToList();
        int total = groups.Count * options.Fights;
        int side = (int)Math.Ceiling(Math.Sqrt(total));
        var arenas = new List<Arena>();
        int index = 0;
        foreach ((int damage, bool taunts) in groups)
        {
            for (int fight = 0; fight < options.Fights; fight++, index++)
            {
                float dx = (index % side - (side - 1) / 2f) * options.Spacing;
                float dz = (index / side - (side - 1) / 2f) * options.Spacing;
                arenas.Add(new Arena
                {
                    Group = $"tank hits {damage,4}/{options.TankHitEvery:0.#}s, taunt {(taunts ? "on " : "off")}",
                    TankDamage = damage,
                    Taunts = taunts,
                    Center = new Vector3(center.x + dx, center.y, center.z + dz)
                });
            }
        }

        Console.WriteLine();
        Console.WriteLine($"Playfield {options.Playfield}: mob {mobName} ({mobHash}) L{mobLevel}; players L{options.Level}, nano skills {options.Skill}");
        Console.WriteLine($"Cast bars at Nano Init {options.Init}: heal {CastTime(heal):0.##} s + {Cooldown(heal):0.##} s cooldown, "
            + $"taunt {CastTime(taunt):0.##} s + {Cooldown(taunt):0.##} s cooldown; extra mob damage {options.MobDps}/s to its target");
        Console.WriteLine($"Tank {options.TankHealth} HP in melee, healer {options.HealerHealth} HP {options.HealerRange:0} m back, heals {options.HealTarget} ({options.HealPolicy})");
        Console.WriteLine($"{arenas.Count} fights of {options.Seconds:0} s at once; heal threat {world.Gameplay.Threat?.HealThreatPercent}% of health restored, "
            + $"aggro decision every {world.Gameplay.AggroIntervalSeconds:0.##} s");

        world.OnTick(() =>
        {
            MobTemplate template = world.Data.TryResolveMobTemplate(mobHash, mobLevel, out MobTemplate found)
                ? found : throw new DojoException("Mob " + mobHash + " does not resolve.");
            var spawn = world.Playfield.GetRequiredService<SpawnService>();
            foreach (Arena arena in arenas)
            {
                arena.Mob = spawn.SpawnMob(template, world.Playfield.SnapNpcSpawn(arena.Center), level: mobLevel,
                    spawnSource: SpawnSource.Command, spawnHash: mobHash);
                arena.Mob.Stats.Set(CharacterStat.MaxHealth, MobHealth);
                arena.Mob.Stats.Set(CharacterStat.Health, MobHealth);
            }
        });

        foreach (Arena arena in arenas)
        {
            Vector3 mob = arena.Mob.Position;
            arena.Tank = world.AddPlayer("Enforcer", new Vector3(mob.x + 1.5f, mob.y, mob.z), options.Level, 0, hidden: false);
            arena.Healer = world.AddPlayer("Doctor", new Vector3(mob.x + options.HealerRange, mob.y, mob.z), options.Level, 0, hidden: false);
        }

        world.OnTick(() =>
        {
            foreach (Arena arena in arenas)
            {
                Setup(arena.Tank, 9, 4, options.TankHealth, taunt);
                Setup(arena.Healer, 10, 1, options.HealerHealth, heal);
                arena.Tank.SetTarget(arena.Mob.Identity);
                // The pull: the tank's first act, so the mob starts on the tank.
                if (arena.Taunts)
                    Cast(arena, arena.Tank, taunt, arena.Mob, DateTime.UtcNow, isTaunt: true);
                else
                    Hit(arena, Math.Max(1, arena.TankDamage));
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
                    Step(arena, now, heal, taunt);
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
                arena.TankThreatEnd = (long)arena.Mob.Brain!.Hate.ThreatOf(arena.Tank.Identity);
                arena.HealerThreatEnd = (long)arena.Mob.Brain.Hate.ThreatOf(arena.Healer.Identity);
            }
        });

        Report(arenas);

        world.OnTick(() =>
        {
            var spawn = world.Playfield.GetRequiredService<SpawnService>();
            foreach (Arena arena in arenas.Where(arena => !arena.Mob.IsDead))
                spawn.DespawnNpc(arena.Mob);
        });
        return world.Logger.Errors > 0 ? 1 : 0;
    }

    /// <summary>
    /// The player's health pool comes from the engine's own Life formula (MaxHealthCalculator): Body Development is
    /// chosen so the pool is <paramref name="health"/>, and a buff that recomputes MaxHealth (the heal's own +3000) adds
    /// on top as it would on a real character instead of resetting a hand-set pool.
    /// </summary>
    void Setup(Player player, int profession, int breed, int health, NanoSpell spell)
    {
        player.Stats.Set(CharacterStat.Profession, profession);
        player.Stats.Set(CharacterStat.Breed, breed);
        player.Stats.Set(CharacterStat.TitleLevel, 7);
        int bare = ZoneEngine_New.Core.Helpers.MaxHealthCalculator.Compute(breed, profession, 7, options.Level, 1);
        int perBody = ZoneEngine_New.Core.Helpers.MaxHealthCalculator.Compute(breed, profession, 7, options.Level, 2) - bare;
        player.Stats.Set(CharacterStat.BodyDevelopment, Math.Max(1, 1 + (health - bare) / Math.Max(1, perBody)));
        ZoneEngine_New.Core.Helpers.MaxHealthCalculator.TryCompute(player.Stats, out int pool);
        player.Stats.Set(CharacterStat.MaxHealth, pool);
        player.Stats.Set(CharacterStat.Health, pool);
        player.Stats.Set(CharacterStat.MaxNCU, 3000);
        player.Stats.Set(CharacterStat.MaxNanoEnergy, 100_000);
        player.Stats.Set(CharacterStat.CurrentNano, 100_000);
        foreach (CharacterStat school in Schools)
            player.Stats.Set(school, options.Skill);
        player.Stats.Set(CharacterStat.NanoCInit, options.Init);
        player.UploadedNanoIds.Add(spell.Id);
    }

    void Step(Arena arena, double now, NanoSpell heal, NanoSpell taunt)
    {
        NpcCharacter mob = arena.Mob;
        Character? target = mob.Brain?.ResolveCurrentTarget();
        Who who = target == null ? Who.None
            : ReferenceEquals(target, arena.Tank) ? Who.Tank
            : ReferenceEquals(target, arena.Healer) ? Who.Healer
            : Who.Other;
        arena.Samples.Add((now, who));
        if (who == Who.Healer && arena.FirstHealerAggro < 0)
            arena.FirstHealerAggro = now;

        DateTime utc = DateTime.UtcNow;
        if (arena.TankDamage > 0 && now >= arena.NextHit)
        {
            arena.NextHit = now + options.TankHitEvery;
            Hit(arena, arena.TankDamage);
        }

        // A cast bar runs its attack time, then the nano lands; the next bar can start after the recharge and the line
        // lock, both counted from the landing.
        if (arena.Taunts)
        {
            if (arena.TauntLandsAt >= 0 && now >= arena.TauntLandsAt)
            {
                arena.TauntLandsAt = -1;
                Cast(arena, arena.Tank, taunt, taunt.IsSelfOnly ? arena.Tank : mob, utc, isTaunt: true);
                arena.TauntReadyAt = now + Cooldown(taunt);
            }
            else if (arena.TauntLandsAt < 0 && now >= arena.TauntReadyAt)
                arena.TauntLandsAt = now + CastTime(taunt);
        }

        if (arena.HealLandsAt >= 0 && now >= arena.HealLandsAt)
        {
            arena.HealLandsAt = -1;
            if (arena.HealOn is Player patient)
                Cast(arena, arena.Healer, heal, patient, utc, isTaunt: false);
            arena.HealReadyAt = now + Cooldown(heal);
        }
        else if (arena.HealLandsAt < 0 && now >= arena.HealReadyAt && HealTarget(arena, heal) is Player next)
        {
            arena.HealOn = next;
            arena.HealLandsAt = now + CastTime(heal);
        }

        // A hard-hitting mob: extra damage to whichever player it targets.
        if (options.MobDps > 0 && target is Player victim)
        {
            arena.MobDamageDebt += options.MobDps * (now - arena.LastStep);
            int take = (int)arena.MobDamageDebt;
            arena.MobDamageDebt -= take;
            victim.Stats.Set(CharacterStat.Health, Math.Max(1, victim.Stats.GetOrZero(CharacterStat.Health) - take));
        }

        arena.LastStep = now;

        // Nobody dies: a player under 15% is put back to full, counted, and that restores no threat.
        foreach (Player player in new[] { arena.Tank, arena.Healer })
        {
            int max = player.Stats.GetOrZero(CharacterStat.MaxHealth);
            if (player.IsDead || player.Stats.GetOrZero(CharacterStat.Health) * 100 < max * 15)
            {
                player.Stats.Set(CharacterStat.Health, max);
                arena.Saves++;
            }

            player.Stats.Set(CharacterStat.CurrentNano, 100_000);
        }

        if (mob.Stats.GetOrZero(CharacterStat.Health) < MobHealth / 2)
            mob.Stats.Set(CharacterStat.Health, MobHealth);
    }

    double CastTime(NanoSpell spell)
        => Seconds(ZoneEngine_New.Core.Helpers.NanoDelayCalculator.AttackTimeCentiseconds(
            spell.AttackDelayCentiseconds, spell.AttackDelayCapCentiseconds, 0, options.Init));

    static double Cooldown(NanoSpell spell)
        => Seconds(Math.Max(spell.RechargeDelayCentiseconds, spell.NanoLineLockCentiseconds)) + 0.05;

    static double Seconds(int centiseconds) => Math.Max(0, centiseconds) / 100.0;

    Player? HealTarget(Arena arena, NanoSpell heal)
    {
        static int Missing(Player p) => p.Stats.GetOrZero(CharacterStat.MaxHealth) - p.Stats.GetOrZero(CharacterStat.Health);
        Player patient = options.HealTarget switch
        {
            "tank" => arena.Tank,
            "self" => arena.Healer,
            _ => Missing(arena.Tank) >= Missing(arena.Healer) ? arena.Tank : arena.Healer
        };
        if (heal.IsSelfOnly)
            patient = arena.Healer;
        if (options.HealPolicy == "needed" && Missing(patient) < 1000)
            return null;
        return patient;
    }

    void Hit(Arena arena, int damage)
    {
        float before = arena.Mob.Brain!.Hate.ThreatOf(arena.Tank.Identity);
        arena.Mob.ApplyDamage(arena.Tank, damage, HitType.Normal);
        arena.WeaponThreat += (long)(arena.Mob.Brain.Hate.ThreatOf(arena.Tank.Identity) - before);
    }

    void Cast(Arena arena, Player caster, NanoSpell spell, Character recipient, DateTime utc, bool isTaunt)
    {
        HateList hate = arena.Mob.Brain!.Hate;
        float before = hate.ThreatOf(caster.Identity);
        int healthBefore = recipient.Stats.GetOrZero(CharacterStat.Health);
        caster.SetTarget(recipient.Identity);
        Complete.Invoke(null, [caster, new PendingNanoCast(spell, recipient.Identity, 0, 0, utc), utc]);
        long gained = (long)(hate.ThreatOf(caster.Identity) - before);
        if (isTaunt)
        {
            arena.TauntCasts++;
            arena.TauntThreat += gained;
            if (gained > 1)
                arena.TauntsLanded++;
            if (options.Verbose)
            {
                NpcCharacter mob = arena.Mob;
                string land = "";
                foreach (ItemSpell function in spell.SpellList.Values.SelectMany(list => list))
                {
                    if (function.FunctionType == (int)FunctionType.AreaCastNano && function.TryReadInt(0, out int child))
                    {
                        ItemTemplate childTemplate = world.Items.CreateTemplate(child, child, quality: 1);
                        bool landed = ZoneEngine_New.Core.Helpers.DamageCalculator.ResolveNanoLand(caster, mob, childTemplate,
                            out int attack, out int defense, out int chance);
                        land = $", child {child} land roll {landed} ({attack} vs {defense}, {chance}%), attack skills [{string.Join(",", childTemplate.Attack.Keys)}]";
                    }
                }

                Console.WriteLine($"    taunt: threat +{gained} (tank {hate.ThreatOf(caster.Identity):0}), canAttack {ZoneEngine_New.Core.Helpers.CombatRules.CanAttack(caster, mob)}, "
                    + $"LOS {caster.HasLineOfSightTo(mob)}, distance {caster.Distance3D(mob):0.0}, tank buffs [{string.Join(",", caster.Buffs.Select(b => b.Id))}]{land}");
            }
            caster.SetTarget(arena.Mob.Identity);
            return;
        }

        arena.Heals++;
        int restored = recipient.Stats.GetOrZero(CharacterStat.Health) - healthBefore;
        arena.Healed += Math.Max(0, restored);
        if (restored <= 0)
            arena.Overheals++;
        arena.HealThreat += gained;
        if (options.Verbose && gained > 0)
            Console.WriteLine($"    heal on {recipient.Name}: restored {restored} (health {recipient.Stats.GetOrZero(CharacterStat.Health)}/{recipient.Stats.GetOrZero(CharacterStat.MaxHealth)}), healer threat +{gained} (now {hate.ThreatOf(caster.Identity):0}, tank {hate.ThreatOf(arena.Tank.Identity):0})");
    }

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

    void Report(List<Arena> arenas)
    {
        Console.WriteLine();
        foreach (var group in arenas.GroupBy(arena => arena.Group))
        {
            var ok = group.Where(arena => arena.Samples.Count > 1).ToList();
            Console.WriteLine($"== {group.Key}: {ok.Count} fights ==");
            if (ok.Count == 0)
                continue;
            double tank = 0, healer = 0, none = 0, other = 0, length = 0;
            int toHealer = 0;
            foreach (Arena arena in ok)
            {
                for (int i = 1; i < arena.Samples.Count; i++)
                {
                    double dt = arena.Samples[i].At - arena.Samples[i - 1].At;
                    length += dt;
                    switch (arena.Samples[i - 1].Who)
                    {
                        case Who.Tank: tank += dt; break;
                        case Who.Healer: healer += dt; break;
                        case Who.Other: other += dt; break;
                        default: none += dt; break;
                    }

                    if (arena.Samples[i].Who == Who.Healer && arena.Samples[i - 1].Who != Who.Healer)
                        toHealer++;
                }
            }

            double minutes = length / 60;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  Mob's target: tank {0:0.0}%  healer {1:0.0}%  nobody {2:0.0}%{3}   swaps to healer {4:0.0}/min   first healer aggro {5}",
                100 * tank / length, 100 * healer / length, 100 * none / length, other > 0 ? $"  other {100 * other / length:0.0}%" : "",
                toHealer / minutes,
                ok.All(a => a.FirstHealerAggro < 0) ? "never" : $"{ok.Where(a => a.FirstHealerAggro >= 0).Average(a => a.FirstHealerAggro):0.0} s avg"
                    + $" ({ok.Count(a => a.FirstHealerAggro >= 0)} of {ok.Count} fights)"));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  Heals: {0:0.0}/min, {1:0} restored per heal, {2:0.0}% restored nothing; threat per heal {3:0}, healer threat {4:0}/min",
                ok.Sum(a => a.Heals) / minutes, ok.Sum(a => a.Healed) / (double)Math.Max(1, ok.Sum(a => a.Heals)),
                100.0 * ok.Sum(a => a.Overheals) / Math.Max(1, ok.Sum(a => a.Heals)),
                ok.Sum(a => a.HealThreat) / (double)Math.Max(1, ok.Sum(a => a.Heals)), ok.Sum(a => a.HealThreat) / minutes));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  Taunts: {0:0.0}/min, {1} of {2} landed, threat per taunt {3:0}, taunt threat {4:0}/min; weapon threat {5:0}/min",
                ok.Sum(a => a.TauntCasts) / minutes, ok.Sum(a => a.TauntsLanded), ok.Sum(a => a.TauntCasts),
                ok.Sum(a => a.TauntThreat) / (double)Math.Max(1, ok.Sum(a => a.TauntCasts)), ok.Sum(a => a.TauntThreat) / minutes,
                ok.Sum(a => a.WeaponThreat) / minutes));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  Threat at end (avg): tank {0:0}  healer {1:0}   near-death top-ups {2}",
                ok.Average(a => a.TankThreatEnd), ok.Average(a => a.HealerThreatEnd), ok.Sum(a => a.Saves)));
            if (options.Verbose)
            {
                foreach (Arena arena in ok)
                    Console.WriteLine("    " + Timeline(arena));
            }
        }

        if (world.Logger.Errors > 0)
            Console.WriteLine($"The engine logged {world.Logger.Errors} error(s) during the run.");
    }

    /// <summary>One character per second: T tank, H healer, . nobody, x other.</summary>
    static string Timeline(Arena arena)
    {
        var line = new System.Text.StringBuilder();
        double next = arena.Samples[0].At;
        foreach ((double at, Who who) in arena.Samples)
        {
            if (at < next)
                continue;
            next += 1;
            line.Append(who switch { Who.Tank => 'T', Who.Healer => 'H', Who.Other => 'x', _ => '.' });
        }

        return line.ToString();
    }

    NanoSpell Spell(int id)
    {
        ItemTemplate template = world.Items.CreateTemplate(id, id, quality: 1);
        if (template.Id != id)
            throw new DojoException("Nano " + id + " is not in the GameData.");
        return NanoSpell.From(template);
    }

    void Describe(NanoSpell spell, int depth)
    {
        string pad = new(' ', depth * 4);
        Console.WriteLine(pad + $"Nano {spell.Id} {spell.Name}: hostile {spell.IsHostile}, buff {spell.IsBuff}, self-only {spell.IsSelfOnly}, "
            + $"attack {Seconds(spell.AttackDelayCentiseconds):0.##} s, recharge {Seconds(spell.RechargeDelayCentiseconds):0.##} s, "
            + $"duration {Seconds(spell.DurationCentiseconds):0.##} s, line lock {Seconds(spell.NanoLineLockCentiseconds):0.##} s");
        foreach ((EventType type, List<ItemSpell> spells) in spell.SpellList)
        {
            foreach (ItemSpell function in spells)
            {
                Console.WriteLine(pad + $"  {type}: {(FunctionType)function.FunctionType} target {function.Target} args [{string.Join(", ", function.Arguments)}]");
                if (depth < 2 && function.FunctionType is (int)FunctionType.CastNano or (int)FunctionType.AreaCastNano
                    && function.TryReadInt(0, out int child) && child > 0)
                    Describe(Spell(child), depth + 1);
            }
        }
    }

    (string Hash, int Level, string Name) PickMob()
    {
        if (options.Mob != null)
        {
            int level = options.MobLevel ?? options.Level;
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
}
