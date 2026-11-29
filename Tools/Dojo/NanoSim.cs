namespace Dojo;

using System.Globalization;
using System.Reflection;

using AORebirth.Enums;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Nanos;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>One nano scenario: which nano is cast at which camp's mob, how many times.</summary>
sealed class NanoOptions
{
    public int Playfield { get; set; }

    /// <summary>The camp: x,z or x,y,z. The nano is cast at the living NPC nearest to it.</summary>
    public float[] At { get; set; } = [];

    public int Nano { get; set; }

    public int Trials { get; set; } = 100;

    /// <summary>The caster's level; default the mob's.</summary>
    public int? Level { get; set; }

    /// <summary>The caster's value in each attack skill the nano names; it decides how often the cast beats the mob's nano defense.</summary>
    public int Skill { get; set; } = 2000;

    /// <summary>How far from the mob the caster stands.</summary>
    public float Range { get; set; } = 10f;

    public string? Gameplay { get; set; }

    public bool Verbose { get; set; }
}

/// <summary>
/// Casts a nano at a real camp's mob the way a finished cast bar lands it: the engine's own cast completion (target
/// legality, the strain and nano-defense resist rolls, then the nano's OnUse functions, CastChance included). Before
/// each trial the mob's buffs, hate and health are reset and a new caster stands in, so no recharge, NCU or stun carries
/// over. The mob's health is raised so the damage never kills it. Reports how often the cast landed and, of those, which
/// nanos it left running on the mob (a CastChance child such as a stun shows here) and whether the mob was stunned.
/// </summary>
sealed class NanoSim(DojoWorld world, NanoOptions options)
{
    const int MobHealth = 1_000_000;

    static readonly MethodInfo Complete = typeof(NanoRuntime).GetMethod("Complete", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new DojoException("NanoRuntime.Complete is not there any more; the dojo needs updating.");

    public int Run()
    {
        Vector3 at = new(options.At[0], options.At.Length >= 3 ? options.At[1] : 0, options.At[^1]);
        ItemTemplate template = world.Items.CreateTemplate(options.Nano, options.Nano, quality: 1);
        if (template.Id != options.Nano)
            throw new DojoException("Nano " + options.Nano + " is not in the GameData.");
        NanoSpell spell = NanoSpell.From(template);

        Console.WriteLine($"Playfield {options.Playfield}, camp at ({at.x:0.0}, {at.z:0.0}), nano {spell.Id} {spell.Name}"
            + $" (hostile {spell.IsHostile}, buff {spell.IsBuff}), caster attack skills {options.Skill}");
        foreach ((EventType type, List<ItemSpell> spells) in spell.SpellList)
        {
            foreach (ItemSpell function in spells)
                Console.WriteLine($"  {type}: {(FunctionType)function.FunctionType} target {function.Target} args [{string.Join(", ", function.Arguments)}]");
        }

        world.AddPlayer("Observer", at, 200, 0, hidden: true);
        int spawned = world.WaitForSpawns(at, 30f, TimeSpan.FromSeconds(30));
        if (spawned == 0)
            throw new DojoException("Nothing spawned within 30 m of the camp.");

        int landed = 0, stunned = 0;
        long damageMin = long.MaxValue, damageMax = 0, damageTotal = 0;
        var children = new Dictionary<int, int>();
        var resisted = 0;
        string? mob = null;

        for (int trial = 0; trial < options.Trials; trial++)
        {
            Player caster = world.AddPlayer("Caster", at, 1, 0, hidden: true);
            string line = world.OnTick(() =>
            {
                NpcCharacter? target = world.NpcsNear(at, 30f).FirstOrDefault(npc => npc.Attackable && !npc.IsPacified);
                if (target == null)
                    return "no mob at the camp";
                mob ??= $"{target.Name} L{target.Stats.GetOrZero(CharacterStat.Level)}";

                NanoRuntime.StripAllBuffs(target);
                target.Brain?.ClearHate();
                target.Stats.Set(CharacterStat.MaxHealth, MobHealth);
                target.Stats.Set(CharacterStat.Health, MobHealth);

                Vector3 away = new(target.Position.x + options.Range, target.Position.y, target.Position.z);
                world.Stand(caster, away);
                caster.Stats.Set(CharacterStat.Level, options.Level ?? target.Stats.GetOrOne(CharacterStat.Level));
                foreach (CharacterStat skill in template.Attack?.Keys.ToArray() ?? [])
                    caster.Stats.Set(skill, options.Skill);
                caster.UploadedNanoIds.Add(spell.Id);
                caster.HiddenFromPlayers = false;

                DateTime now = DateTime.UtcNow;
                Complete.Invoke(null, [caster, new PendingNanoCast(spell, target.Identity, 0, 0, now), now]);

                long damage = MobHealth - target.Stats.GetOrZero(CharacterStat.Health);
                var running = target.Buffs.Select(buff => buff.Id).ToList();
                bool hit = damage > 0 || running.Count > 0;
                if (!hit)
                {
                    resisted++;
                    if (!options.Verbose)
                        return "resisted";
                    bool canAttack = ZoneEngine_New.Core.Helpers.CombatRules.CanAttack(caster, target);
                    ZoneEngine_New.Core.Helpers.DamageCalculator.ResolveNanoLand(caster, target, template,
                        out int attack, out int defense, out int chance);
                    return $"did not land: canAttack {canAttack}, strain resist {target.ResistsNanoStrain(spell.NanoStrain)},"
                        + $" attack {attack} vs defense {defense} land {chance}%, evading {target.IsEvading},"
                        + $" caster stunned {caster.IsStunned}, distance {caster.Distance3D(target):0.0},"
                        + $" ncu {target.Stats.GetOrZero(CharacterStat.MaxNCU)}, buff decision "
                        + target.TryApplyBuff(spell, caster.Identity, now, out _, out _);
                }

                landed++;
                if (damage > 0)
                {
                    damageMin = Math.Min(damageMin, damage);
                    damageMax = Math.Max(damageMax, damage);
                    damageTotal += damage;
                }

                foreach (int id in running)
                    children[id] = children.GetValueOrDefault(id) + 1;
                if (target.IsStunned)
                    stunned++;
                return $"landed, {damage} damage, running [{string.Join(", ", running)}], stunned {target.IsStunned}";
            });

            if (options.Verbose)
                Console.WriteLine($"  #{trial + 1}: {line}");
            world.OnTick(() => world.RemovePlayer(caster));
        }

        Console.WriteLine();
        Console.WriteLine($"Mob: {mob ?? "-"}");
        Console.WriteLine($"Casts {options.Trials}, landed {landed}, resisted {resisted}");
        if (landed > 0)
        {
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Damage per landed cast: {0}-{1}, avg {2:0}",
                damageMin == long.MaxValue ? 0 : damageMin, damageMax, (double)damageTotal / landed));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Stunned after landing: {0} of {1} ({2:0.0}%)",
                stunned, landed, 100.0 * stunned / landed));
            foreach ((int id, int count) in children.OrderByDescending(entry => entry.Value))
            {
                string name = world.Items.CreateTemplate(id, id, quality: 1).Name ?? "?";
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "  nano {0} {1} running on the mob: {2} of {3} ({4:0.0}%)",
                    id, name, count, landed, 100.0 * count / landed));
            }
        }

        if (world.Logger.Errors > 0)
            Console.WriteLine($"The engine logged {world.Logger.Errors} error(s) during the run.");
        return world.Logger.Errors > 0 ? 1 : 0;
    }
}
