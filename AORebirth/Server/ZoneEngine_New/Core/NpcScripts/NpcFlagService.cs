namespace ZoneEngine_New.Core.NpcScripts;

using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Threading;

using AORebirth.Interfaces.Persistence.Characters;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Playfield;

/// <summary>
/// Timed flags NPCs keep whatever happens to the NPC: Elliot Fairlane offers his reward for 15 hours after a hand-in,
/// through playfield unloads, zone restarts and swaps. Kept by playfield, NPC hash and name with a real end time, so they
/// also run out while nobody is there; script variables (<see cref="NpcScriptRunner.ReadVar"/>) stay with the living NPC.
/// <para>
/// A dialog's <c>{npcflag}</c> stores one in the transaction that takes its item, and it is set here once that has
/// committed: a hand-in that was never stored opens nothing. An end only ever moves later, so order does not matter.
/// Zone-wide and safe from any thread; bounded by the flags the content names.
/// </para>
/// </summary>
public sealed class NpcFlagService(INpcFlagStore store, IZoneLogger logger, Func<DateTime>? utcNow = null)
{
    public const int MaxNameLength = 32;

    /// <summary>Thirty days.</summary>
    public const int MaxSeconds = 30 * 24 * 60 * 60;

    readonly Func<DateTime> _utcNow = utcNow ?? (() => DateTime.UtcNow);
    readonly ConcurrentDictionary<(int Playfield, string Hash, string Name), long> _ends = new();

    public static bool IsValidName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
            return false;
        foreach (char c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Reads the playfield's stored flags, before its NPCs spawn. A failed read is logged and leaves what this zone
    /// remembers: a database outage never stops a playfield from loading.
    /// </summary>
    public void Load(int playfieldId)
    {
        try
        {
            foreach (NpcFlagData flag in store.Load(playfieldId, _utcNow().Ticks))
                Stored(flag);
        }
        catch (Exception exception)
        {
            logger.Error(exception, "NPC flags not loaded playfield=" + playfieldId.ToString(CultureInfo.InvariantCulture));
        }
    }

    int _refreshing;
    bool _refreshFailed;

    /// <summary>
    /// Reads every stored flag again, off the tick (<see cref="PlayfieldManager"/>'s sweep, every 30 s). It finds the ones
    /// this zone was never told of: a commit whose answer was lost, a playfield loaded while the database was down, a
    /// hand-in the old zone stored after a swap. An outage is logged once.
    /// </summary>
    public void Refresh()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) != 0)
            return;
        try
        {
            foreach (NpcFlagData flag in store.LoadAll(_utcNow().Ticks))
                Stored(flag);
            _refreshFailed = false;
        }
        catch (Exception exception)
        {
            if (!_refreshFailed)
                logger.Error(exception, "NPC flags not refreshed; trying again every sweep");
            _refreshFailed = true;
        }
        finally
        {
            Volatile.Write(ref _refreshing, 0);
        }
    }

    /// <summary>True when the NPC can keep flags: not on a dungeon or a copy, whose id another group gets next.</summary>
    public static bool CanKeep(NpcCharacter npc) => TryKey(npc, out _, out _);

    /// <summary>When the NPC's flag ends, or null when it is not set.</summary>
    public DateTime? EndOf(NpcCharacter npc, string name)
        => TryKey(npc, out int playfield, out string hash) && _ends.TryGetValue((playfield, hash, name), out long end) && end > _utcNow().Ticks
            ? new DateTime(end, DateTimeKind.Utc)
            : null;

    /// <summary>The flag set from now for <paramref name="seconds"/>, to store; null when the NPC cannot keep one.</summary>
    public NpcFlagData? Plan(NpcCharacter npc, string name, int seconds)
        => TryKey(npc, out int playfield, out string hash)
            ? new NpcFlagData { PlayfieldId = playfield, NpcHash = hash, Name = name, ExpiresAtUtcTicks = _utcNow().AddSeconds(seconds).Ticks }
            : null;

    /// <summary>The flag is in storage: set it here.</summary>
    public void Stored(NpcFlagData flag)
    {
        ArgumentNullException.ThrowIfNull(flag);
        _ends.AddOrUpdate((flag.PlayfieldId, flag.NpcHash, flag.Name), flag.ExpiresAtUtcTicks, (_, held) => Math.Max(held, flag.ExpiresAtUtcTicks));
    }

    static bool TryKey(NpcCharacter npc, out int playfieldId, out string hash)
    {
        playfieldId = 0;
        hash = npc.SpawnHash ?? npc.MobTemplate?.Hash ?? string.Empty;
        if (hash.Length is 0 or > 32 || npc.Playfield is not Playfield playfield || playfield is AcgDungeonPlayfield
            || playfield.ClientPlayfieldId != playfield.Identity.Instance)
            return false;
        playfieldId = playfield.Identity.Instance;
        return true;
    }
}
