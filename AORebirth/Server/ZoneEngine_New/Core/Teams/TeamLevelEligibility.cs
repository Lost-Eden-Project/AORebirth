namespace ZoneEngine_New.Core.Teams;

using System;

using AORebirth.Core.Teams;
using AORebirth.Interfaces.Persistence.Teams;

/// <summary>
/// Zone wrapper over <see cref="ITeamLevelEligibilityDao"/> (GameData JSON).
/// Invitation policy remains in <see cref="TeamService"/>.
/// </summary>
internal sealed class TeamLevelEligibility
{
    internal readonly record struct LevelRange(int Level, int Minimum, int Maximum);

    /// <summary>The name the ranges reload under.</summary>
    internal const string ReloadName = "TeamLevelEligibility";

    internal const string RelativePath = "Teams/LevelEligibility.json";

    internal static TeamLevelEligibility Current { get; } =
        new(JsonTeamLevelEligibilityDao.Current);

    // Swapped whole by Reload; every check reads it once. Services hold this wrapper, so they see the new ranges.
    volatile ITeamLevelEligibilityDao _dao;

    TeamLevelEligibility(ITeamLevelEligibilityDao dao) => _dao = dao;

    /// <summary>Test helper: load an alternate JSON path.</summary>
    internal static TeamLevelEligibility Load(string path)
        => new(JsonTeamLevelEligibilityDao.Load(path));

    /// <summary>
    /// Reads <paramref name="gameDataRoot"/>'s Teams/LevelEligibility.json (the override folder's copy first) into this
    /// zone's ranges: the next invite, join and team XP check uses them; teams already formed stay formed. ChatEngine's
    /// looking-for-team search keeps its own copy until chat restarts. A file that fails to read or validate keeps the
    /// current ranges.
    /// </summary>
    internal AORebirth.Modules.Content.GameDataReloadResult Reload(string gameDataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDataRoot);
        JsonTeamLevelEligibilityDao loaded;
        try
        {
            loaded = JsonTeamLevelEligibilityDao.Load(AORebirth.Core.GameData.GameDataPaths.ResolveFile(gameDataRoot, RelativePath));
        }
        catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException
            or System.IO.InvalidDataException or FormatException or OverflowException)
        {
            return new AORebirth.Modules.Content.GameDataReloadResult(ReloadName, false, 0, [RelativePath + ": " + exception.Message]);
        }

        _dao = loaded;
        int levels = loaded.ClampToConfiguredLevel(int.MaxValue) - loaded.ClampToConfiguredLevel(int.MinValue) + 1;
        return new AORebirth.Modules.Content.GameDataReloadResult(ReloadName, true, levels, []);
    }

    internal LevelRange ForLevel(int level)
    {
        ITeamLevelEligibilityDao dao = _dao;
        int clamped = dao.ClampToConfiguredLevel(level);
        if (!dao.TryGetRange(clamped, out int minimum, out int maximum))
            throw new InvalidOperationException("Team eligibility has no range for level " + clamped + ".");
        return new LevelRange(clamped, minimum, maximum);
    }

    internal bool IsTooHighForMember(int memberLevel, int inviteeLevel)
        => _dao.IsTooHighForMember(memberLevel, inviteeLevel);

    internal bool IsTooLowForMember(int memberLevel, int inviteeLevel)
        => _dao.IsTooLowForMember(memberLevel, inviteeLevel);
}
