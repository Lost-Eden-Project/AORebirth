namespace Dojo;

using System.Diagnostics;
using System.Globalization;
using System.Text;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Playfield;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>One swing-timeline scenario: the mob and a tank standing in its melee range.</summary>
sealed class SwingOptions
{
    public int Playfield { get; set; }

    public float[] At { get; set; } = [];

    public string? Mob { get; set; }

    public int? MobLevel { get; set; }

    public int Level { get; set; } = 220;

    /// <summary>Sets the mob's three initiative skills (the live overlay's values) when the loaded template differs.</summary>
    public int? MobInit { get; set; }

    public double Seconds { get; set; } = 40;

    public string? Gameplay { get; set; }

    public bool Verbose { get; set; }
}

/// <summary>
/// A mob's auto-attack timeline against a tank it cannot kill: every weapon it arms, each weapon's base and effective
/// attack/recharge phases, and the moment each swing left (the weapon's own Attacked event, which is the engine's
/// swing). Shows how several attack bars interleave: bursts, gaps and the swings per second they add up to.
/// </summary>
sealed class SwingSim(DojoWorld world, SwingOptions options)
{
    const int MobHealth = 50_000_000;
    const int TankBodyDevelopment = 2_000_000;

    readonly List<(double At, WeaponSlot Slot)> _swings = new();
    readonly HashSet<CharacterWeapon> _wired = new(ReferenceEqualityComparer.Instance);
    readonly Stopwatch _clock = new();

    public int Run()
    {
        (string mobHash, int mobLevel, string mobName) = PickMob();
        var center = new Vector3(options.At[0], options.At.Length >= 3 ? options.At[1] : 0, options.At[^1]);

        NpcCharacter mob = world.OnTick(() =>
        {
            MobTemplate template = world.Data.TryResolveMobTemplate(mobHash, mobLevel, out MobTemplate found)
                ? found : throw new DojoException("Mob " + mobHash + " does not resolve.");
            var spawn = world.Playfield.GetRequiredService<SpawnService>();
            NpcCharacter spawned = spawn.SpawnMob(template, world.Playfield.SnapNpcSpawn(center), level: mobLevel,
                spawnSource: SpawnSource.Command, spawnHash: mobHash);
            spawned.Stats.Set(CharacterStat.MaxHealth, MobHealth);
            spawned.Stats.Set(CharacterStat.Health, MobHealth);
            if (options.MobInit is int init)
            {
                spawned.Stats.Set(CharacterStat.MeleeInit, init);
                spawned.Stats.Set(CharacterStat.RangedInit, init);
                spawned.Stats.Set(CharacterStat.PhysicalInit, init);
            }
            return spawned;
        });

        Vector3 at = mob.Position;
        Player tank = world.AddPlayer("Tank", new Vector3(at.x + 1.5f, at.y, at.z), options.Level, 0, hidden: false);
        // The tank must outlive the whole run. Its pool comes from the engine's own Life formula (a stat rebase would
        // recompute a hand-set MaxHealth and cap Health to it): Body Development is set so the pool is enormous.
        world.OnTick(() =>
        {
            tank.Stats.Set(CharacterStat.Profession, 9);
            tank.Stats.Set(CharacterStat.Breed, 1);
            tank.Stats.Set(CharacterStat.TitleLevel, 7);
            tank.Stats.Set(CharacterStat.BodyDevelopment, TankBodyDevelopment);
            ZoneEngine_New.Core.Helpers.MaxHealthCalculator.TryCompute(tank.Stats, out int pool);
            tank.Stats.Set(CharacterStat.MaxHealth, pool);
            tank.Stats.Set(CharacterStat.Health, pool);
        });

        Console.WriteLine();
        Console.WriteLine($"Playfield {options.Playfield}: mob {mobName} ({mobHash}) L{mobLevel}; tank L{options.Level} in melee");
        world.OnTick(() =>
        {
            Console.WriteLine($"Mob inits: melee {mob.Stats.GetOrZero(CharacterStat.MeleeInit)}, ranged {mob.Stats.GetOrZero(CharacterStat.RangedInit)}, "
                + $"physical {mob.Stats.GetOrZero(CharacterStat.PhysicalInit)}; AggDef {mob.Stats.Get(CharacterStat.AggDef)}");
            DescribeWeapons(mob);
            Wire(mob);
            tank.SetTarget(mob.Identity);
            // The pull: the tank's first act, so the mob starts on the tank.
            mob.ApplyDamage(tank, 1, HitType.Normal);
            _clock.Start();
        });

        double lastReport = 0, lastSample = -1, lastPoke = 0;
        while (_clock.Elapsed.TotalSeconds < options.Seconds)
        {
            double now = _clock.Elapsed.TotalSeconds;
            world.OnTick(() =>
            {
                ClearWild(mob);
                // A stat rebase re-arms the weapons: pick up the new instances.
                Wire(mob);
                tank.Stats.Set(CharacterStat.Health, tank.Stats.GetOrZero(CharacterStat.MaxHealth));
                // The tank keeps hitting (1 damage a second), so the mob keeps its fight and hate on it.
                if (now - lastPoke >= 1)
                {
                    lastPoke = now;
                    mob.ApplyDamage(tank, 5000, HitType.Normal);
                }
                if (options.Verbose && now - lastSample >= 0.5)
                {
                    lastSample = now;
                    Console.WriteLine(State(mob, tank, now));
                }
            });
            if (!options.Verbose && now - lastReport >= 10)
            {
                lastReport = now;
                Console.WriteLine($"  {now,5:0} s ... {_swings.Count} swings");
            }

            Thread.Sleep(20);
        }

        world.OnTick(() =>
        {
            Console.WriteLine();
            Console.WriteLine("Effective phases at the end (AggDef {0}):", mob.Stats.Get(CharacterStat.AggDef));
            DescribeWeapons(mob);
            var spawn = world.Playfield.GetRequiredService<SpawnService>();
            if (!mob.IsDead)
                spawn.DespawnNpc(mob);
        });

        Report();
        return world.Logger.Errors > 0 ? 1 : 0;
    }

    /// <summary>One line of what could be holding the weapons: cast, stun, calm, target, range, and each bar's state.</summary>
    static string State(NpcCharacter mob, Player tank, double now)
    {
        var line = new StringBuilder();
        line.Append(CultureInfo.InvariantCulture, $"  {now,6:0.00} s target {mob.FightingTarget.Instance} brain {mob.Brain?.ResolveCurrentTarget()?.Identity.Instance}");
        line.Append(CultureInfo.InvariantCulture, $" cast {(mob.IsCastingNano ? 'Y' : '-')} stun {(mob.IsStunned ? 'Y' : '-')} calm {(mob.IsPacified ? 'Y' : '-')}");
        line.Append(CultureInfo.InvariantCulture, $" tank hp {tank.Stats.GetOrZero(CharacterStat.Health)}/{tank.Stats.GetOrZero(CharacterStat.MaxHealth)}");
        line.Append(CultureInfo.InvariantCulture, $" dist {mob.GetEdgeDistanceTo(tank):0.0} los {(mob.HasLineOfSightTo(tank) ? 'Y' : '-')} aggdef {mob.Stats.Get(CharacterStat.AggDef)} bars");
        foreach ((WeaponSlot slot, CharacterWeapon weapon) in mob.Weapons.OrderBy(pair => pair.Key))
        {
            if (weapon == null)
                continue;
            line.Append(' ').Append(weapon.State == WeaponState.Attacking ? (weapon.IsFullyCharged ? 'F' : 'a') : 'r');
            line.Append(weapon.CanHitNow() ? '+' : '-');
        }
        return line.ToString();
    }

    /// <summary>
    /// Despawns every other wild NPC within 60 m: the playfield's own spawn point for the mob wakes beside the copy once
    /// the tank stands there, and a second mob (or its summons) would fight and kill the tank unseen by this report.
    /// </summary>
    void ClearWild(NpcCharacter mob)
    {
        var spawn = world.Playfield.GetRequiredService<SpawnService>();
        foreach (ZoneEngine_New.Core.Entities.Dynel dynel in world.Registry.Dynels().ToArray())
        {
            if (dynel is not NpcCharacter { IsDead: false } npc || ReferenceEquals(npc, mob) || npc.PetOwner == mob)
                continue;
            if (DojoWorld.Flat(npc.Position, mob.Position) < 60)
                spawn.DespawnNpc(npc);
        }
    }

    void Wire(NpcCharacter mob)
    {
        foreach ((WeaponSlot slot, CharacterWeapon weapon) in mob.Weapons)
        {
            if (weapon == null || !_wired.Add(weapon))
                continue;
            WeaponSlot captured = slot;
            weapon.Attacked += () => _swings.Add((_clock.Elapsed.TotalSeconds, captured));
        }
    }

    static void DescribeWeapons(NpcCharacter mob)
    {
        foreach ((WeaponSlot slot, CharacterWeapon weapon) in mob.Weapons.OrderBy(pair => pair.Key))
        {
            if (weapon == null)
                continue;
            ZoneEngine_New.Core.Inventory.Item? item = weapon.Item;
            string name = item?.Definition?.Name ?? "?";
            int attackDelay = item?.GetStat(CharacterStat.AttackDelay) ?? 0;
            int rechargeDelay = item?.GetStat(CharacterStat.RechargeDelay) ?? 0;
            Console.WriteLine($"  {slot,-5} {name} ({item?.LowId}/{item?.HighId}) tag {weapon.SawTagName,-4} {(weapon.IsRanged() ? "ranged" : "melee ")} "
                + $"range {weapon.GetAttackRange():0.#} m; item AttackDelay {attackDelay} RechargeDelay {rechargeDelay} -> "
                + $"base {weapon.BaseAttackSpeed:0.00}/{weapon.BaseRechargeSpeed:0.00} s, effective {weapon.AttackSpeed:0.00}/{weapon.RechargeSpeed:0.00} s, "
                + $"init skill {weapon.InitiativeSkill()}");
        }
    }

    void Report()
    {
        Console.WriteLine();
        Console.WriteLine($"{_swings.Count} swings in {options.Seconds:0} s = {_swings.Count / options.Seconds:0.00} swings/s");
        if (_swings.Count == 0)
            return;

        var line = new StringBuilder();
        double previous = -1;
        foreach ((double at, WeaponSlot slot) in _swings)
        {
            string gap = previous < 0 ? "     " : (at - previous).ToString("+0.00", CultureInfo.InvariantCulture);
            line.Append(CultureInfo.InvariantCulture, $"  {at,6:0.00} s  {gap,6}  {slot}\n");
            previous = at;
        }
        Console.Write(line);

        // One letter per 250 ms: a swing in that slice, or a dot.
        var strip = new StringBuilder();
        int slices = (int)Math.Ceiling(options.Seconds * 4);
        for (int i = 0; i < slices; i++)
        {
            double from = i / 4.0, to = from + 0.25;
            int count = _swings.Count(s => s.At >= from && s.At < to);
            strip.Append(count == 0 ? '.' : count == 1 ? 'x' : (char)('0' + Math.Min(9, count)));
            if ((i + 1) % 40 == 0)
                strip.Append('\n');
        }
        Console.WriteLine();
        Console.WriteLine("Timeline (250 ms per character, 10 s per line):");
        Console.WriteLine(strip);

        var gaps = new List<double>();
        for (int i = 1; i < _swings.Count; i++)
            gaps.Add(_swings[i].At - _swings[i - 1].At);
        gaps.Sort();
        Console.WriteLine($"Gaps between swings: min {gaps.Min():0.00} s, median {gaps[gaps.Count / 2]:0.00} s, max {gaps.Max():0.00} s; "
            + $"{gaps.Count(g => g < 0.5):0} gaps under 0.5 s, {gaps.Count(g => g >= 2):0} of 2 s or more");
    }

    (string Hash, int Level, string Name) PickMob()
    {
        if (options.Mob == null)
            throw new DojoException("--mob HASH is required");
        int level = options.MobLevel ?? options.Level;
        return world.Data.TryResolveMobTemplate(options.Mob, level, out MobTemplate template)
            ? (options.Mob, level, template.Name)
            : throw new DojoException("Mob hash " + options.Mob + " does not resolve.");
    }
}
