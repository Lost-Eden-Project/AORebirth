namespace ZoneEngine_New.Core.Playfield
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Mobs;

    using Quaternion = AORebirth.Core.Vector.Quaternion;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// DelayedSpawnNpc (53220) on an NPC's equipment: the stock way a monster brings others into the world. OnWear runs
    /// when the NPC spawns (Master of Biological Metamorphoses' EP3_HealTower 262910 puts a Regeneration Conduit 19 m
    /// either side of it; the Coccoon Attendant's EP3_CoccoonRoomFill items lay out its 43 cocoons), OnTerminate when it
    /// is killed (an Alien Coccoon's EP3_CoccoonSurprise 262886 leaves a Fresh Recruit where it died). Arguments, as the
    /// stock items write them: [hash, level, x, y, z, heading, delay ms, mode, flags]. The level is interpolated with the item's
    /// QL like any argument (1 on the QL 1 item, 250 on the QL 250 one), so the spawn follows the spawner's level; the
    /// offset is on world axes from the spawner; a death spawn starts on the killer when it may attack them. The mode
    /// (0 heal towers, 2 death spawns, 10 room fill) decides only the heading. Flags bit 1 makes x, y, z a point of the
    /// playfield instead of an offset, faced by argument 5 in degrees: Botanicus_wallknocker 286149 opens the way behind
    /// Sister Botanicus with three Immortal Guardians and The Secretary at fixed spots, wherever she died, and
    /// Christmas2019 304805 lays out a whole cave (team request #184).
    /// </summary>
    /// <summary>
    /// Equipment spawns placed in a room's frame, as the alien ships' officers chain into each other (AI2_FP_1_001 on a
    /// Fighter Pilot brings the Squadron Leader 60 s after its death at [9, 0, -15]; captures 2026-12-05: 59 s, at that
    /// spot whatever spot the Fighter Pilot died on). An NPC carrying one measures its item offsets from where it was
    /// spawned (<see cref="NpcCharacter.ItemSpawnOrigin"/>), turned by <paramref name="FrameYaw"/>; waits argument 7 in
    /// seconds (argument 6 in milliseconds when 7 is 0), times the playfield's script time percent; faces argument 5 in
    /// degrees, turned with the frame; and passes the frame to its spawns, which are at least
    /// <paramref name="Aggressiveness"/> aggressive. Items in <paramref name="SkipItems"/> (low ids) do not run.
    /// </summary>
    public sealed record RoomItemSpawns(double FrameYaw, int Aggressiveness, IReadOnlySet<int> SkipItems);

    public sealed partial class SpawnService
    {
        /// <summary>Spawns waiting for their delay on this playfield; more are dropped with a warning.</summary>
        const int MaxPendingItemSpawns = 256;

        const int MaxItemSpawnDelayMs = 60_000;

        /// <summary>The longest wait a room-frame item spawn takes (AI2_FC_2_001's Admiral wave: 300 s).</summary>
        const int MaxRoomItemSpawnDelayMs = 600_000;

        /// <summary>Room-frame item spawn generations: the ships' ladder is ten officers deep.</summary>
        const int MaxRoomItemSpawnDepth = 24;

        const int HeadingArgument = 5;

        const int SecondsArgument = 7;

        const int LevelArgument = 1;

        const int DelayArgument = 6;

        const int ModeArgument = 7;

        const int FlagsArgument = 8;

        /// <summary>DelayedSpawnNpc flags bit: the offset is a world position (as SpawnMonster2's flag of the same value).</summary>
        const int AtWorldPosition = 1;

        readonly List<PendingItemSpawn> _pendingItemSpawns = new();
        readonly List<Item> _spawnItems = new();
        readonly Dictionary<string, int> _spawnItemVariants = new(StringComparer.Ordinal);
        bool _itemSpawnOverflowWarned;

        /// <summary>
        /// Death spawns one lineage may chain: a placed boss whose death brings the next boss, whose death brings the
        /// next, up to this many. Each generation takes a kill, so a long chain (an event's string of bosses) cannot run
        /// away the way spawns on spawn could; those stay at <see cref="NpcScripts.NpcScriptRunner.MaxSpawnDepth"/>.
        /// </summary>
        public const int MaxDeathSpawnDepth = 32;

        /// <param name="Spawner">The equipped NPC: its spawn generation and (OnWear) whether it is still here.</param>
        /// <param name="DeathSpawn">From the spawner's death (OnTerminate): it need not stand, and it counts as a death generation.</param>
        readonly record struct PendingItemSpawn(
            long DueMs,
            string Hash,
            int Level,
            Vector3 At,
            Quaternion Heading,
            NpcCharacter Spawner,
            bool DeathSpawn,
            Identity Enemy,
            RoomItemSpawns? Room = null);

        /// <summary>
        /// Whether <paramref name="npc"/> may still spawn: a death spawn while fewer than <see cref="MaxDeathSpawnDepth"/>
        /// death generations stand behind it, any other while it is fewer SpawnNpc generations deep than a script may go
        /// (<see cref="NpcScripts.NpcScriptRunner.MaxSpawnDepth"/>, or <see cref="MaxRoomItemSpawnDepth"/> in a room's
        /// frame), so spawns that spawn each other always stop.
        /// </summary>
        static bool MayStillSpawn(NpcCharacter npc, bool deathSpawn, RoomItemSpawns? room)
            => deathSpawn
                ? npc.DeathSpawnDepth < MaxDeathSpawnDepth
                : npc.ScriptSpawnDepth < (room != null ? MaxRoomItemSpawnDepth : NpcScripts.NpcScriptRunner.MaxSpawnDepth);

        /// <summary>
        /// Queues every DelayedSpawnNpc on <paramref name="npc"/>'s equipment for <paramref name="trigger"/>. Spawn items
        /// whose names differ only in a variant number (EP3_CoccoonRoomFill1_001 / 2 / 3) are alternative layouts the
        /// NPC wears together: one of them, picked at random, runs. Nothing for a pet, or for an NPC already as many
        /// generations deep as <see cref="MayStillSpawn"/> allows.
        /// </summary>
        public void ScheduleEquipmentSpawns(NpcCharacter npc, EventType trigger, Character? enemy = null)
        {
            ArgumentNullException.ThrowIfNull(npc);
            RoomItemSpawns? room = npc.RoomItemSpawns;
            if (npc.Pet != null || npc.SpawnSource == SpawnSource.Summoned
                || !MayStillSpawn(npc, trigger == EventType.OnTerminate, room))
                return;

            List<Item> items = _spawnItems;
            items.Clear();
            foreach (KeyValuePair<int, Item> slot in npc.Equipment.EnumerateSlots())
            {
                if (HasSpawn(slot.Value, trigger) && (room == null || !room.SkipItems.Contains(slot.Value.LowId)))
                    items.Add(slot.Value);
            }

            if (items.Count == 0)
                return;

            // Alternatives: count each variant stem, then keep one item per stem by reservoir pick.
            Dictionary<string, int> variants = _spawnItemVariants;
            variants.Clear();
            for (int i = 0; i < items.Count; i++)
            {
                string stem = VariantStem(items[i]);
                variants[stem] = variants.TryGetValue(stem, out int seen) ? seen + 1 : 1;
            }

            long now = Environment.TickCount64;
            // Each stem's count becomes the index of the one to keep; counting it down below finds that item.
            foreach (string stem in new List<string>(variants.Keys))
                variants[stem] = Random.Shared.Next(variants[stem]);

            for (int i = 0; i < items.Count; i++)
            {
                string stem = VariantStem(items[i]);
                int pick = variants[stem];
                variants[stem] = pick - 1;
                if (pick != 0)
                    continue;

                if (!Enqueue(npc, items[i], trigger, enemy, now))
                    break;
            }

            items.Clear();
        }

        /// <summary>
        /// The item's spawn functions as its QL 1 template writes them. The QL 300 template lists the same spawns in a
        /// different order (EP3_CoccoonRoomFill2_001 starts with the Accelerator's cocoon at [-11, 0, -9], _300 with it at
        /// [13, 0, -10]), so interpolating the two entry by entry blends unrelated offsets and scatters the field. The
        /// QL 1 list is the one the retail capture matches; only the level is read from the interpolated item.
        /// </summary>
        List<ItemSpell>? LowSpawnSpells(Item item, EventType trigger)
        {
            if (item.LowId <= 0 || item.LowId == item.HighId)
                return null;

            if (!_lowSpawnSpells.TryGetValue((item.LowId, trigger), out List<ItemSpell>? spells))
            {
                ItemTemplate low = _items.CreateTemplate(item.LowId, item.LowId, item.Quality);
                spells = low.SpellList.TryGetValue(trigger, out List<ItemSpell>? found) ? found : null;
                _lowSpawnSpells[(item.LowId, trigger)] = spells;
            }

            return spells;
        }

        readonly Dictionary<(int LowId, EventType Trigger), List<ItemSpell>?> _lowSpawnSpells = new();

        /// <summary>Queues one item's DelayedSpawnNpc functions; false when the queue is full.</summary>
        bool Enqueue(NpcCharacter npc, Item item, EventType trigger, Character? enemy, long now)
        {
            List<ItemSpell> spells = item.SpellList[trigger];
            List<ItemSpell>? placement = LowSpawnSpells(item, trigger);
            if (placement != null && placement.Count != spells.Count)
                placement = null;

            for (int i = 0; i < spells.Count; i++)
            {
                ItemSpell levelled = spells[i];
                ItemSpell spell = placement?[i] ?? levelled;
                if (!spell.Is(FunctionType.DelayedSpawnNpc)
                    || !spell.TryReadString(0, out string hash) || hash.Length == 0
                    || !_gameData.CanResolveMobHash(hash))
                    continue;

                if (_pendingItemSpawns.Count >= MaxPendingItemSpawns)
                {
                    if (!_itemSpawnOverflowWarned)
                    {
                        _itemSpawnOverflowWarned = true;
                        _logger.Warn("Item spawns: " + MaxPendingItemSpawns + " waiting on playfield "
                            + _playfield.Identity.Instance.ToString(CultureInfo.InvariantCulture) + "; further ones are dropped");
                    }

                    return false;
                }

                int level = levelled.TryReadInt(LevelArgument, out int argument) && argument > 0
                    ? argument
                    : Math.Max(1, npc.Stats.GetOrOne(CharacterStat.Level));
                RoomItemSpawns? room = npc.RoomItemSpawns;
                Vector3 at;
                int delay;
                Quaternion heading;
                if (room != null)
                {
                    var turned = (Vector3)YawHeading(room.FrameYaw).RotateVector3(
                        new Vector3(ReadNumber(spell, 2), ReadNumber(spell, 3), ReadNumber(spell, 4)));
                    Vector3 origin = npc.ItemSpawnOrigin;
                    at = new Vector3(origin.x + turned.x, origin.y + turned.y, origin.z + turned.z);
                    long wait = spell.TryReadInt(SecondsArgument, out int seconds) && seconds > 0 ? seconds * 1000L
                        : spell.TryReadInt(DelayArgument, out int roomMs) ? roomMs : 0;
                    int percent = _playfield is AcgDungeonPlayfield acg ? acg.ScriptTimePercent : 100;
                    delay = (int)Math.Clamp(wait * percent / 100, 0, MaxRoomItemSpawnDelayMs);
                    double degrees = spell.TryReadInt(HeadingArgument, out int yaw) ? yaw : 0;
                    heading = YawHeading(room.FrameYaw + degrees * Math.PI / 180.0);
                }
                else
                {
                    // World axes, not the spawner's frame: Master of Biological Metamorphoses faced -90 degrees with its
                    // conduits at world x +/-19, and the cocoons stood at the item offsets on world axes (captures 2026-11-09).
                    bool world = spell.TryReadInt(FlagsArgument, out int flags) && (flags & AtWorldPosition) != 0;
                    Vector3 origin = world ? new Vector3(0, 0, 0) : npc.Position;
                    at = new Vector3(origin.x + ReadNumber(spell, 2), origin.y + ReadNumber(spell, 3), origin.z + ReadNumber(spell, 4));
                    delay = spell.TryReadInt(DelayArgument, out int ms) ? Math.Clamp(ms, 0, MaxItemSpawnDelayMs) : 0;

                    // Heading, as the captures show it, never the spawner's: mode 0 (the heal towers) stands at heading 0
                    // whatever way its boss faces; mode 10 (room fill cocoons) and mode 2 (a cocoon's hatchling) each get
                    // their own random yaw. A fixed spot has its own.
                    heading = world ? YawHeading(ReadNumber(spell, HeadingArgument) * Math.PI / 180.0)
                        : spell.TryReadInt(ModeArgument, out int mode) && mode != 0
                        ? YawHeading(Random.Shared.NextDouble() * Math.PI * 2.0)
                        : new Quaternion(0, 0, 0, 1);
                }

                _pendingItemSpawns.Add(new PendingItemSpawn(now + delay, hash, level, at, heading, npc,
                    DeathSpawn: trigger == EventType.OnTerminate, enemy?.Identity ?? Identity.None, room));
            }

            return true;
        }

        /// <summary>A heading turned <paramref name="yaw"/> radians about the vertical axis.</summary>
        static Quaternion YawHeading(double yaw) => new(0, Math.Sin(yaw / 2.0), 0, Math.Cos(yaw / 2.0));

        static bool HasSpawn(Item item, EventType trigger)
        {
            if (!item.SpellList.TryGetValue(trigger, out List<ItemSpell>? spells) || spells == null)
                return false;
            for (int i = 0; i < spells.Count; i++)
            {
                if (spells[i].Is(FunctionType.DelayedSpawnNpc))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// The item's name with the variant number before its trailing _NNN taken out ("EP3_CoccoonRoomFill#_001"); an
        /// item without one is its own stem. Unnamed items stand alone by instance.
        /// </summary>
        static string VariantStem(Item item)
        {
            string? name = item.Definition?.Name;
            if (string.IsNullOrEmpty(name))
                return "#" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(item).ToString(CultureInfo.InvariantCulture);

            int suffix = name.LastIndexOf('_');
            int end = suffix > 0 ? suffix : name.Length;
            int start = end;
            while (start > 0 && char.IsAsciiDigit(name[start - 1]))
                start--;
            return start == end ? name : string.Concat(name.AsSpan(0, start), "#", name.AsSpan(end));
        }

        /// <summary>
        /// Spawns the queued item spawns that are due, after running the equipment casts that are
        /// (<see cref="RunDueEquipmentCasts"/>). Called from <see cref="Tick"/>.
        /// </summary>
        void SpawnDueItemSpawns()
        {
            RunDueEquipmentCasts(Environment.TickCount64);
            if (_pendingItemSpawns.Count == 0)
                return;

            long now = Environment.TickCount64;
            for (int i = 0; i < _pendingItemSpawns.Count; i++)
            {
                PendingItemSpawn pending = _pendingItemSpawns[i];
                if (pending.DueMs > now)
                    continue;

                _pendingItemSpawns.RemoveAt(i--);
                NpcCharacter spawner = pending.Spawner;
                if (!pending.DeathSpawn && (spawner.IsDead || !ReferenceEquals(spawner.Playfield, _playfield)))
                    continue;

                // Read now, not when queued: an OnWear entry is queued inside SpawnMob, before the caller sets it.
                if (!MayStillSpawn(spawner, pending.DeathSpawn, pending.Room))
                    continue;

                int level = pending.Level;
                if (!_gameData.TryResolveMobTemplate(pending.Hash, level, out MobTemplate template)
                    || !NpcTemplateValidation.CanSpawn(template))
                    continue;

                NpcCharacter add;
                try
                {
                    // Set before the NPC's script starts: its Spawned handler may ask If RoomItemSpawns.
                    RoomItemSpawns? frame = pending.Room;
                    Vector3 origin = pending.At;
                    add = SpawnMob(template, pending.At, pending.Heading, level, SpawnSource.ItemSpawn, spawnHash: pending.Hash,
                        configure: frame == null ? null : npc =>
                        {
                            npc.RoomItemSpawns = frame;
                            npc.ItemSpawnOrigin = origin;
                            if (npc.Stats.GetOrZero(CharacterStat.BreedHostility) < frame.Aggressiveness)
                                npc.Stats.Set(CharacterStat.BreedHostility, frame.Aggressiveness);
                        });
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or KeyNotFoundException)
                {
                    _logger.Warn("Item spawn of '" + pending.Hash + "' from " + spawner.Name + " failed: " + exception.Message);
                    continue;
                }

                // A death spawn stands in for the NPC that died: its own adds and on-spawn spawns start again, as a
                // placed NPC's would, and only its death generation goes on. Anything else is one SpawnNpc deeper.
                if (pending.DeathSpawn)
                {
                    add.DeathSpawnDepth = spawner.DeathSpawnDepth + 1;
                    add.StandsInFor(spawner);
                }
                else
                {
                    add.ScriptSpawnDepth = spawner.ScriptSpawnDepth + 1;
                    add.DeathSpawnDepth = spawner.DeathSpawnDepth;
                }

                add.ItemSpawner = spawner;
                if (pending.Enemy.Instance != 0 && _registry.TryGet(pending.Enemy, out Dynel? dynel)
                    && dynel is Character { IsDead: false } enemy && ReferenceEquals(enemy.Playfield, _playfield)
                    && CombatRules.CanAttack(add, enemy))
                    add.Brain?.AddThreat(enemy.Identity, NpcAiRules.ProximityHate);
            }
        }

        /// <summary>A numeric argument (stock items write offsets as integers or floats); 0 when absent.</summary>
        static double ReadNumber(ItemSpell spell, int index)
        {
            if (index < 0 || index >= spell.Arguments.Count)
                return 0;

            return spell.Arguments[index] switch
            {
                int i => i,
                long l => l,
                short s => s,
                byte b => b,
                uint u => u,
                float f when float.IsFinite(f) => f,
                double d when double.IsFinite(d) => d,
                _ => 0
            };
        }
    }
}
