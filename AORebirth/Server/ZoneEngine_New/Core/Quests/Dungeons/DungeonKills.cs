namespace ZoneEngine_New.Core.Quests.Dungeons;

using System;
using System.Collections.Generic;
using System.Globalization;

using ZoneEngine_New.Core.Entities;

/// <summary>
/// The kills a mission dungeon's population has taken. The dungeon owns this in memory: every spawn slot the build
/// registers gets an ordinal, a kill marks its ordinal, and a killed slot does not spawn again while the dungeon is
/// loaded or after it is rebuilt from its seed. It is written as one mission flag (<see cref="Checkpoint"/>) moments after
/// a kill (kills close together share the write), when the dungeon unloads and when the quest completes. The token chance at completion is killed over total,
/// leaving out a Find Person objective, which is not an enemy.
/// <para>
/// The reward chance is each player's own: a kill credits the players who get kill credit for it (the killer and the
/// teammates near the kill, as for XP), and a player's chance counts only the kills credited to them. A
/// teammate who was outside does not gain from the team's kills, and starts at zero when they enter. Each player's
/// credit is one more mission flag under their own character (<see cref="CreditCheckpoint"/>).
/// </para>
/// <para>
/// Thread-safe: the dungeon tick records kills while a player's write-behind lane rolls their reward from the same
/// ledger (<see cref="QuestService"/>).
/// </para>
/// </summary>
public sealed class DungeonKills
{
    public const string ObjectiveSlot = "objective";

    /// <summary>A team mission's boss (<see cref="QuestDungeonParameters.TeamBoss"/>): registered by every build before the population.</summary>
    public const string TeamBossSlot = "teamboss";

    /// <summary>
    /// Ends a population checkpoint written since kill credit is per player. Without it the checkpoint is older: its
    /// kills were the whole team's, and they stay the owner's credit so a mission in progress keeps its chance.
    /// </summary>
    const string CreditMarker = "|c";

    readonly object _sync = new();
    readonly Dictionary<string, int> _ordinals = new(StringComparer.Ordinal);
    readonly HashSet<int> _killed = new();
    readonly Dictionary<NpcCharacter, string> _slots = new(ReferenceEqualityComparer.Instance);
    readonly bool _hasObjective;
    readonly bool _objectiveCounts;
    readonly bool _legacyCheckpoint;
    readonly Dictionary<int, HashSet<int>> _credited = new();
    readonly HashSet<int> _creditDirty = new();
    bool _dirty;
    int _version;
    int _saveQueued;

    /// <summary>Held across a save, so an older one never lands after a newer one.</summary>
    internal object SaveGate { get; } = new();

    /// <summary>True for the caller that should save soon: one save at a time is waiting for its moment.</summary>
    internal bool TryQueueSave() => System.Threading.Interlocked.Exchange(ref _saveQueued, 1) == 0;

    /// <summary>The waiting save starts: a kill from now on queues the next one.</summary>
    internal void SaveStarting() => System.Threading.Volatile.Write(ref _saveQueued, 0);

    /// <summary>Counts every change of a kill or a credit; read it before writing a checkpoint, and pass it to <see cref="MarkSaved"/>.</summary>
    internal int Version
    {
        get
        {
            lock (_sync)
                return _version;
        }
    }

    public DungeonKills(int ownerId, string questId, long assignedAtTicks, MissionTokenRewardPolicy? policy,
        bool hasObjective, bool objectiveCounts, string? checkpoint)
    {
        if (ownerId <= 0 || string.IsNullOrWhiteSpace(questId) || assignedAtTicks <= 0)
            throw new ArgumentException("Dungeon kills belong to an exact accepted mission.");
        OwnerId = ownerId;
        QuestId = questId;
        AssignedAtTicks = assignedAtTicks;
        Policy = policy;
        _hasObjective = hasObjective;
        _objectiveCounts = objectiveCounts;
        // The objective, when the mission has one, is always ordinal 0 so district slots keep their ordinals across
        // rebuilds whether or not the objective still spawns.
        if (hasObjective)
            RegisterSlot(ObjectiveSlot);
        foreach (int ordinal in ParseKilled(checkpoint))
            _killed.Add(ordinal);
        _legacyCheckpoint = IsLegacyCheckpoint(checkpoint);
    }

    public int OwnerId { get; }
    public string QuestId { get; }
    public long AssignedAtTicks { get; }

    /// <summary>The sided token policy frozen with the mission; null when the quest awards no tokens.</summary>
    public MissionTokenRewardPolicy? Policy { get; }

    /// <summary>Slots registered by the build: the population an untouched dungeon spawns.</summary>
    public int Total
    {
        get
        {
            lock (_sync)
                return _ordinals.Count;
        }
    }

    /// <summary>True when a kill happened since the last checkpoint.</summary>
    public bool Dirty
    {
        get
        {
            lock (_sync)
                return _dirty;
        }
    }

    /// <summary>Players whose kill credit changed since it was last saved (a snapshot).</summary>
    public IReadOnlyCollection<int> DirtyCredits
    {
        get
        {
            lock (_sync)
                return [.. _creditDirty];
        }
    }

    /// <summary>True when <paramref name="playerId"/>'s credit is in memory (loaded from their flag, or credited here).</summary>
    public bool HasCredit(int playerId)
    {
        lock (_sync)
            return _credited.ContainsKey(playerId);
    }

    /// <summary>
    /// Takes <paramref name="playerId"/>'s saved credit (<see cref="CreditCheckpoint"/>) unless it is already loaded.
    /// The owner of a mission checkpointed before per-player credit, with no credit flag, keeps the team's old kills.
    /// </summary>
    public void LoadCredit(int playerId, string? checkpoint)
    {
        lock (_sync)
        {
            if (_credited.ContainsKey(playerId))
                return;
            HashSet<int> credit;
            if (string.IsNullOrEmpty(checkpoint) && _legacyCheckpoint && playerId == OwnerId)
            {
                credit = new HashSet<int>(_killed);
                if (credit.Count > 0)
                    _creditDirty.Add(playerId);
            }
            else
            {
                credit = new HashSet<int>(ParseKilled(checkpoint));
            }
            _credited[playerId] = credit;
        }
    }

    /// <summary>True when a saved population checkpoint predates per-player credit (see <see cref="CreditMarker"/>).</summary>
    public static bool IsLegacyCheckpoint(string? checkpoint)
        => !string.IsNullOrEmpty(checkpoint) && !checkpoint.EndsWith(CreditMarker, StringComparison.Ordinal);

    /// <summary>The slot of the population's <paramref name="entry"/>-th room NPC in the placed room <paramref name="room"/>.</summary>
    public static string RoomNpcSlot(int room, int entry)
        => "roomnpc" + room.ToString(CultureInfo.InvariantCulture) + ":" + entry.ToString(CultureInfo.InvariantCulture);

    public static string Slot(string point, int branch) => point + ":" + branch.ToString(CultureInfo.InvariantCulture);

    /// <summary>Gives <paramref name="slot"/> its ordinal; the same build order always yields the same ordinals.</summary>
    internal void RegisterSlot(string slot)
    {
        lock (_sync)
        {
            if (!_ordinals.ContainsKey(slot))
                _ordinals[slot] = _ordinals.Count;
        }
    }

    /// <summary>Forgets every slot registered from <paramref name="firstOrdinal"/> on (a spawn point the grid refused).</summary>
    internal void RollbackSlots(int firstOrdinal)
    {
        lock (_sync)
        {
            var dropped = new List<string>();
            foreach ((string slot, int ordinal) in _ordinals)
                if (ordinal >= firstOrdinal)
                    dropped.Add(slot);
            foreach (string slot in dropped)
                _ordinals.Remove(slot);
        }
    }

    internal bool IsKilled(string slot)
    {
        lock (_sync)
            return _ordinals.TryGetValue(slot, out int ordinal) && _killed.Contains(ordinal);
    }

    /// <summary>The live actor now standing in <paramref name="slot"/> (a spawn, or a respawn after the cell slept).</summary>
    internal void Bind(NpcCharacter actor, string slot)
    {
        lock (_sync)
            _slots[actor] = slot;
    }

    /// <summary>
    /// True when <paramref name="npc"/> was one of this dungeon's population; its slot is dead from now on, and the kill
    /// is credited to <paramref name="credited"/> (load each one's saved credit first, <see cref="LoadCredit"/>).
    /// </summary>
    public bool TryRecordKill(NpcCharacter npc, IEnumerable<int> credited)
    {
        ArgumentNullException.ThrowIfNull(credited);
        lock (_sync)
        {
            if (!_slots.Remove(npc, out string? slot) || !_ordinals.TryGetValue(slot, out int ordinal))
                return false;
            _version++;
            if (_killed.Add(ordinal))
                _dirty = true;
            foreach (int playerId in credited)
            {
                if (!_credited.TryGetValue(playerId, out HashSet<int>? credit))
                    _credited[playerId] = credit = new HashSet<int>();
                if (credit.Add(ordinal))
                    _creditDirty.Add(playerId);
            }
            return true;
        }
    }

    /// <summary>The whole population's killed and total enemies; a Find Person objective is left out of both.</summary>
    public (int Killed, int Total) Chance()
    {
        lock (_sync)
            return Count(_killed);
    }

    /// <summary>
    /// <paramref name="playerId"/>'s own reward chance: the kills credited to them over the whole population. Zero kills
    /// when their credit is not loaded (<see cref="LoadCredit"/>).
    /// </summary>
    public (int Killed, int Total) Chance(int playerId)
    {
        lock (_sync)
            return Count(_credited.TryGetValue(playerId, out HashSet<int>? credit) ? credit : EmptyCredit);
    }

    static readonly HashSet<int> EmptyCredit = new();

    /// <summary>Under <see cref="_sync"/>.</summary>
    (int Killed, int Total) Count(HashSet<int> killedSet)
    {
        int killed = killedSet.Count;
        int total = _ordinals.Count;
        if (_hasObjective && !_objectiveCounts)
        {
            total--;
            if (killedSet.Contains(0))
                killed--;
        }
        return (Math.Max(0, killed), Math.Max(0, total));
    }

    /// <summary>The same chance read from a checkpoint alone, when the dungeon is not loaded.</summary>
    public static (int Killed, int Total) ChanceOf(QuestDungeonParameters parameters, string? checkpoint)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (string.IsNullOrEmpty(checkpoint))
            return (0, 0);
        int bar = checkpoint.IndexOf('|');
        if (bar <= 0 || !int.TryParse(checkpoint.AsSpan(0, bar), NumberStyles.None, CultureInfo.InvariantCulture, out int total))
            return (0, 0);
        var killed = new HashSet<int>(ParseKilled(checkpoint));
        bool hasObjective = parameters.ObjectiveNpc != null;
        if (hasObjective && parameters.MissionType != 0)
        {
            total--;
            killed.Remove(0);
        }
        return (Math.Max(0, Math.Min(killed.Count, Math.Max(0, total))), Math.Max(0, total));
    }

    /// <summary>
    /// "total|hex bitset of killed ordinals|c"; fits the mission flag value for any dungeon the generator makes. The
    /// trailing marker says credit is per player (<see cref="CreditMarker"/>).
    /// </summary>
    public string Checkpoint() => Checkpoint(stored: null);

    /// <summary>
    /// <see cref="Checkpoint()"/> with the kills of the checkpoint already <paramref name="stored"/>: after a move to
    /// another zone instance two copies of the ledger may be written, in either order, and neither may forget a kill of
    /// the other.
    /// </summary>
    internal string Checkpoint(string? stored)
    {
        lock (_sync)
            return Encode(Union(_killed, stored)) + CreditMarker;
    }

    /// <summary><paramref name="playerId"/>'s credited kills, "total|hex bitset" (read back by <see cref="ChanceOf"/>).</summary>
    public string CreditCheckpoint(int playerId) => CreditCheckpoint(playerId, stored: null);

    /// <summary><see cref="CreditCheckpoint(int)"/> with the credit already <paramref name="stored"/>.</summary>
    internal string CreditCheckpoint(int playerId, string? stored)
    {
        lock (_sync)
            return Encode(Union(_credited.TryGetValue(playerId, out HashSet<int>? credit) ? credit : EmptyCredit, stored));
    }

    static HashSet<int> Union(HashSet<int> held, string? stored)
    {
        if (string.IsNullOrEmpty(stored))
            return held;
        var union = new HashSet<int>(held);
        union.UnionWith(ParseKilled(stored));
        return union;
    }

    /// <summary>Under <see cref="_sync"/>.</summary>
    string Encode(HashSet<int> ordinals)
    {
        int max = -1;
        foreach (int ordinal in ordinals)
            max = Math.Max(max, ordinal);
        byte[] bits = new byte[max < 0 ? 0 : max / 8 + 1];
        foreach (int ordinal in ordinals)
            bits[ordinal / 8] |= (byte)(1 << (ordinal % 8));
        return _ordinals.Count.ToString(CultureInfo.InvariantCulture) + "|" + Convert.ToHexString(bits);
    }

    /// <summary>The checkpoint written at <paramref name="version"/> is stored; a kill since then stays to be saved.</summary>
    internal void MarkSaved(int version)
    {
        lock (_sync)
            if (_version == version)
                _dirty = false;
    }

    internal void MarkCreditSaved(int playerId, int version)
    {
        lock (_sync)
            if (_version == version)
                _creditDirty.Remove(playerId);
    }

    static IEnumerable<int> ParseKilled(string? checkpoint)
    {
        if (string.IsNullOrEmpty(checkpoint))
            yield break;
        int bar = checkpoint.IndexOf('|');
        string hex = bar < 0 ? string.Empty : checkpoint[(bar + 1)..];
        int end = hex.IndexOf('|');
        if (end >= 0)
            hex = hex[..end];
        if (hex.Length == 0 || hex.Length % 2 != 0)
            yield break;
        byte[] bits;
        try { bits = Convert.FromHexString(hex); }
        catch (FormatException) { yield break; }
        for (int i = 0; i < bits.Length; i++)
            for (int bit = 0; bit < 8; bit++)
                if ((bits[i] & (1 << bit)) != 0)
                    yield return i * 8 + bit;
    }
}
