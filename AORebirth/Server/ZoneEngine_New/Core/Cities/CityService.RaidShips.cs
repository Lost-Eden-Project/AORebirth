namespace ZoneEngine_New.Core.Cities
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Entities;

    using PlayfieldInstance = ZoneEngine_New.Core.Playfield.Playfield;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    public sealed partial class CityService
    {
        /// <summary>
        /// A ship opens at this percent of its raid group's highest level when the group's average is lower, as the raid's
        /// General is spawned (CityRaid_Director.json FloorPercentOfHighest).
        /// </summary>
        const int RaidShipFloorPercentOfHighest = 75;

        /// <summary>
        /// NPC script OpenRaidShip: <paramref name="director"/>'s raid was won, so its raid group (the team of the character
        /// who started it, everyone of it on this playfield, alive or not) gets mission <paramref name="mission"/>'s ship,
        /// its door at <paramref name="at"/> standing <paramref name="doorLifetime"/>. Nothing opens when the group has
        /// fewer than <paramref name="minMembers"/> here. The ship's level is the group's average level, but at least
        /// <see cref="RaidShipFloorPercentOfHighest"/>% of its highest.
        /// </summary>
        public void OpenRaidShip(NpcCharacter director, Vector3 at, string mission, TimeSpan doorLifetime, int minMembers)
        {
            ArgumentNullException.ThrowIfNull(director);
            if (director.Playfield is not PlayfieldInstance playfield)
            {
                _logger.Warn("City raid ship not opened director=" + director.Identity.Instance + ": the director is on no playfield");
                return;
            }

            if (!_raidInitiators.TryGetValue(director.Identity.Instance, out int initiatorId))
            {
                _logger.Warn(string.Format(CultureInfo.InvariantCulture,
                    "City raid ship not opened director={0} playfield={1}: no raid of this director is running (not started by a raid, or stopped)",
                    director.Identity.Instance, playfield.Identity.Instance));
                return;
            }

            var roster = new List<int>();
            int highest = 0, levelSum = 0;
            if (_playfields.Value.FindPlayer(initiatorId, out Player initiator))
            {
                IEnumerable<int> ids = initiator.Playfield?.GetService<Teams.TeamService>()?.GetTeam(initiator) is { } team
                    ? team.MemberIds
                    : new[] { initiatorId };
                foreach (int id in ids)
                {
                    if (!_playfields.Value.FindPlayer(id, out Player member) || !ReferenceEquals(member.Playfield, playfield))
                        continue;
                    roster.Add(id);
                    int level = member.Stats.GetOrOne(CharacterStat.Level);
                    highest = Math.Max(highest, level);
                    levelSum += level;
                }
            }

            if (roster.Count < minMembers)
            {
                _logger.Info(string.Format(CultureInfo.InvariantCulture,
                    "City raid ship not opened director={0} playfield={1}: raid group of {2} here, {3} needed",
                    director.Identity.Instance, playfield.Identity.Instance, roster.Count, minMembers));
                return;
            }

            int average = (int)Math.Round(levelSum / (double)roster.Count, MidpointRounding.AwayFromZero);
            int shipLevel = Math.Max(average, (int)Math.Round(highest * RaidShipFloorPercentOfHighest / 100.0, MidpointRounding.AwayFromZero));
            if (playfield.GetService<CityRaidShipService>() is not { } ships)
            {
                _logger.Warn(string.Format(CultureInfo.InvariantCulture,
                    "City raid ship not opened director={0} playfield={1}: the playfield has no raid ship service",
                    director.Identity.Instance, playfield.Identity.Instance));
                return;
            }
            string? refused = ships.Open(playfield, at, roster, shipLevel, mission, doorLifetime);
            if (refused != null)
                _logger.Warn("City raid ship not opened director=" + director.Identity.Instance + ": " + refused);
        }
    }
}
