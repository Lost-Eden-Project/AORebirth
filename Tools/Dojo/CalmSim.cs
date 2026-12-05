namespace Dojo;

using System.Globalization;
using System.Reflection;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Nanos;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>One calm scenario: which calm is cast at which camp's mob, and how long each phase is watched.</summary>
sealed class CalmOptions
{
    public int Playfield { get; set; }

    /// <summary>The camp: x,z or x,y,z. The mob is the living NPC nearest to it.</summary>
    public float[] At { get; set; } = [];

    /// <summary>The calm nano; default Wandering Mind 100429 (Pacify).</summary>
    public int Nano { get; set; } = 100429;

    /// <summary>Seconds each phase is watched on the playfield's own heartbeat.</summary>
    public double Seconds { get; set; } = 45;

    /// <summary>The mob's health share when the phases start.</summary>
    public double StartShare { get; set; } = 0.5;

    /// <summary>The caster's value in each attack skill the calm names.</summary>
    public int Skill { get; set; } = 3000;

    public string? Gameplay { get; set; }

    public bool Verbose { get; set; }
}

/// <summary>
/// Bug #829: a calmed monster did not regenerate, so a player could calm it at half health, rest and finish it from
/// there. On a real camp's mob, running on the playfield's own heartbeat:
/// <list type="number">
/// <item>idle: the mob at <see cref="CalmOptions.StartShare"/> health, in no fight (the regen it should have);</item>
/// <item>attacking: the mob takes a player's threat and fights them (no regen expected: it is attacking);</item>
/// <item>calmed: the player casts the calm through the engine's cast completion, then stands still; the mob still
/// remembers its target but is pacified (regen expected, as live's).</item>
/// </list>
/// Health is sampled every second. A rise of the mob's own HealDelta per tick is regeneration; a jump to full health
/// would be a reset instead, and is reported as such.
/// </summary>
sealed class CalmSim(DojoWorld world, CalmOptions options)
{
    static readonly MethodInfo Complete = typeof(NanoRuntime).GetMethod("Complete", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new DojoException("NanoRuntime.Complete is not there any more; the dojo needs updating.");

    /// <summary>The passive health regen clock (seconds since the last tick); the engine holds it at 0 while the monster attacks.</summary>
    static readonly FieldInfo HealClock = typeof(Character).GetField("_healRegenElapsed", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new DojoException("Character._healRegenElapsed is not there any more; the dojo needs updating.");

    public int Run()
    {
        Vector3 at = new(options.At[0], options.At.Length >= 3 ? options.At[1] : 0, options.At[^1]);
        ItemTemplate template = world.Items.CreateTemplate(options.Nano, options.Nano, quality: 1);
        if (template.Id != options.Nano)
            throw new DojoException("Nano " + options.Nano + " is not in the GameData.");
        NanoSpell calm = NanoSpell.From(template);

        world.AddPlayer("Observer", at, 200, 0, hidden: true);
        if (world.WaitForSpawns(at, 30f, TimeSpan.FromSeconds(30)) == 0)
            throw new DojoException("Nothing spawned within 30 m of the camp.");

        NpcCharacter mob = world.OnTick(() => world.NpcsNear(at, 30f).FirstOrDefault(npc => npc.Attackable && !npc.IsPacified))
            ?? throw new DojoException("No attackable mob at the camp.");
        int level = world.OnTick(() => mob.Stats.GetOrOne(CharacterStat.Level));
        // Hidden until the attacking phase, so the mob does not notice it on its own during the idle phase.
        Player player = world.AddPlayer("Calmer", at, level, 0, hidden: true);

        int max = 0, start = 0, healDelta = 0;
        world.OnTick(() =>
        {
            max = mob.Stats.GetOrZero(CharacterStat.MaxHealth);
            start = Math.Max(1, (int)(max * options.StartShare));
            healDelta = mob.Stats.GetOrZero(CharacterStat.HealDelta);
            NanoRuntime.StripAllBuffs(mob);
            mob.Brain?.ClearHate();
            mob.Stats.Set(CharacterStat.Health, start);
            world.Stand(player, new Vector3(mob.Position.x + 8, mob.Position.y, mob.Position.z));
        });

        (int passiveDelta, double passiveInterval) = world.OnTick(() => (
            ZoneEngine_New.Core.Helpers.PassiveRegenCalculator.ComputeHealthDelta(mob.Stats.GetOrZero(CharacterStat.Breed),
                mob.Stats.GetOrZero(CharacterStat.BodyDevelopment), mob.Stats.GetOrZero(CharacterStat.HealDelta)),
            ZoneEngine_New.Core.Helpers.PassiveRegenCalculator.ComputeHealthIntervalSeconds(mob.Stats.GetOrZero(CharacterStat.Stamina), false)));
        Console.WriteLine($"Playfield {options.Playfield}: {mob.Name} L{level}, max health {max}, HealDelta {healDelta},"
            + $" stamina {world.OnTick(() => mob.Stats.GetOrZero(CharacterStat.Stamina))}; calm {calm.Id} {calm.Name}");
        Console.WriteLine($"Passive regen (the engine's calculator): +{passiveDelta} every {passiveInterval:0.#} s standing.");
        _passiveDelta = passiveDelta;
        Console.WriteLine($"Each phase starts the mob at {start} health ({options.StartShare:P0}) and watches {options.Seconds:0} s.");
        Console.WriteLine();

        Phase idle = Watch("idle (no fight)", mob, start);

        world.OnTick(() =>
        {
            player.HiddenFromPlayers = false;
            mob.Stats.Set(CharacterStat.Health, start);
            mob.Brain!.AddThreatFrom(player, 1, fromDamage: true);
        });
        WaitUntil(() => mob.FightingTarget == player.Identity, TimeSpan.FromSeconds(5));
        // The player never strikes back; a little threat each second keeps the mob on it, as a fight would.
        Phase attacking = Watch("attacking the player", mob, start, everySecond: () => mob.Brain!.AddThreatFrom(player, 1, fromDamage: true));

        string landed = CastCalm(player, mob, calm);
        Console.WriteLine("Calm: " + landed);
        Phase calmed = Watch("calmed", mob, start, resetFirst: true);

        Console.WriteLine();
        Report(idle, max);
        Report(attacking, max);
        Report(calmed, max);

        bool verified = calmed.Pacified && calmed.Regenerated && attacking.Held && idle.Regenerated;
        Console.WriteLine();
        Console.WriteLine(verified
            ? "VERIFIED: the calmed mob's passive regeneration runs (as idle); the attacking mob's is held."
              + " Other health gains in a phase come from other heals (buffs, its own nanos), not passive regeneration."
            : "NOT VERIFIED: see the phases above.");
        if (world.Logger.Errors > 0)
            Console.WriteLine($"The engine logged {world.Logger.Errors} error(s) during the run.");
        return verified && world.Logger.Errors == 0 ? 0 : 1;
    }

    /// <summary>Casts the calm as a finished cast bar lands it, until it is running on the mob (resists retried).</summary>
    string CastCalm(Player caster, NpcCharacter mob, NanoSpell calm)
    {
        for (int attempt = 1; attempt <= 20; attempt++)
        {
            bool pacified = world.OnTick(() =>
            {
                ItemTemplate template = world.Items.CreateTemplate(calm.Id, calm.Id, quality: 1);
                foreach (CharacterStat skill in template.Attack?.Keys.ToArray() ?? [])
                    caster.Stats.Set(skill, options.Skill);
                caster.UploadedNanoIds.Add(calm.Id);
                DateTime now = DateTime.UtcNow;
                Complete.Invoke(null, [caster, new PendingNanoCast(calm, mob.Identity, 0, 0, now), now]);
                return mob.IsPacified;
            });
            if (pacified)
                return $"landed on attempt {attempt}; the mob still remembers target {mob.FightingTarget.Instance}"
                    + $" (the player is {(mob.FightingTarget == caster.Identity ? "it" : "not it")})";
            Thread.Sleep(1100);
        }

        throw new DojoException("The calm never landed in 20 casts: pick a lower-level camp or another calm (--nano).");
    }

    int _passiveDelta;

    Phase Watch(string name, NpcCharacter mob, int start, bool resetFirst = false, Action? everySecond = null)
    {
        if (resetFirst)
            world.OnTick(() => mob.Stats.Set(CharacterStat.Health, start));

        var phase = new Phase(name) { PassiveDelta = _passiveDelta };
        phase.BuffsAtStart = world.OnTick(() => string.Join(", ", mob.Buffs.Select(buff =>
            buff.Id + " " + (world.Items.CreateTemplate(buff.Id, buff.Id, 1).Name ?? "?"))));
        int previous = world.OnTick(() => mob.Stats.GetOrZero(CharacterStat.Health));
        int max = world.OnTick(() => mob.Stats.GetOrZero(CharacterStat.MaxHealth));
        phase.Start = previous;
        DateTime until = DateTime.UtcNow + TimeSpan.FromSeconds(options.Seconds);
        int second = 0;
        bool pacifiedThroughout = true;
        double previousClock = world.OnTick(() => (double)HealClock.GetValue(mob)!);
        while (DateTime.UtcNow < until)
        {
            Thread.Sleep(1000);
            second++;
            if (everySecond != null)
                world.OnTick(everySecond);
            (int health, bool pacified, bool attacking, bool dead, double clock) = world.OnTick(() => (mob.Stats.GetOrZero(CharacterStat.Health),
                mob.IsPacified, mob.FightingTarget.Instance != 0 && !mob.IsPacified, mob.IsDead, (double)HealClock.GetValue(mob)!));
            if (dead)
                throw new DojoException("The mob died during phase '" + name + "'.");
            pacifiedThroughout &= pacified;
            phase.AttackingSeconds += attacking ? 1 : 0;
            phase.IdleSeconds += attacking ? 0 : 1;
            phase.ClockRunningSeconds += clock > 0 ? 1 : 0;
            // The clock starts over at each tick: a lower reading than the last one is a tick, whatever else healed.
            phase.PassiveTicks += clock < previousClock ? 1 : 0;
            previousClock = clock;
            if (health > previous)
            {
                phase.Rises.Add(health - previous);
                if (health >= max && health - previous > Math.Max(1, max / 4))
                    phase.ResetToFull = true;
            }
            else if (health < previous)
                phase.Drops.Add(previous - health);

            if (options.Verbose)
                Console.WriteLine($"  [{name}] {second,3}s health {health} {(pacified ? "calmed" : "")}{(attacking ? "attacking" : "")}");
            previous = health;
        }

        phase.End = previous;
        phase.Pacified = pacifiedThroughout;
        phase.BuffsAtEnd = world.OnTick(() => string.Join(", ", mob.Buffs.Select(buff =>
            buff.Id + " " + (world.Items.CreateTemplate(buff.Id, buff.Id, 1).Name ?? "?"))));
        return phase;
    }

    static void Report(Phase phase, int max)
    {
        string rises = phase.Rises.Count == 0 ? "none" : string.Join(", ", phase.Rises.GroupBy(r => r).Select(g => $"{g.Key} x{g.Count()}"));
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "{0,-22} health {1} -> {2} of {3} ({4:+0;-0;0}); regen ticks: {5}; attacking {6} s, calmed throughout {7}{8}{9}",
            phase.Name, phase.Start, phase.End, max, phase.End - phase.Start, rises,
            phase.AttackingSeconds, phase.Pacified,
            phase.Drops.Count > 0 ? "; took damage " + phase.Drops.Sum() : "",
            phase.ResetToFull ? "; RESET TO FULL (not regen)" : ""));
        Console.WriteLine($"{"",-22} passive regen clock running {phase.ClockRunningSeconds} of {phase.AttackingSeconds + phase.IdleSeconds} s,"
            + $" passive ticks (+{phase.PassiveDelta}): {phase.PassiveTicks};"
            + $" buffs at start [{phase.BuffsAtStart}], at end [{phase.BuffsAtEnd}]");
    }

    void WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        DateTime until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until && !world.OnTick(condition))
            Thread.Sleep(100);
    }

    sealed class Phase(string name)
    {
        public string Name { get; } = name;
        public int Start { get; set; }
        public int End { get; set; }
        public List<int> Rises { get; } = [];
        public List<int> Drops { get; } = [];
        public int AttackingSeconds { get; set; }
        public int IdleSeconds { get; set; }
        public bool Pacified { get; set; }
        public bool ResetToFull { get; set; }
        public int PassiveDelta { get; set; }

        /// <summary>Samples at which the passive regen clock was running (above 0).</summary>
        public int ClockRunningSeconds { get; set; }
        public string BuffsAtStart { get; set; } = "";
        public string BuffsAtEnd { get; set; } = "";

        /// <summary>Passive regen ticks: the engine's clock starting over.</summary>
        public int PassiveTicks { get; set; }

        /// <summary>Passive regeneration ran: its clock advanced for most of the phase and ticked at least once.</summary>
        public bool Regenerated => ClockRunningSeconds * 2 > AttackingSeconds + IdleSeconds && PassiveTicks > 0 && !ResetToFull;

        /// <summary>Passive regeneration was held: its clock never ran.</summary>
        public bool Held => ClockRunningSeconds == 0;
    }
}
