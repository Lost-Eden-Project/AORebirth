namespace ZoneEngine_New.Core.Cities
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;

    using MySqlConnector;

    using ZoneEngine_New.Core.Entities;

    using PlayfieldInstance = ZoneEngine_New.Core.Playfield.Playfield;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// GM <c>.city</c>: reads a district's controller, forces its raid and cloak, bypassing what a player's window
    /// requires (the cloak, its cooldown, the raid charge), and takes it from its owner. Every method runs on the GM's playfield's tick, which is the
    /// district's: a GM acts on the controller of the playfield it stands on.
    /// </summary>
    public sealed partial class CityService
    {
        /// <summary>The district controller on <paramref name="playfield"/> nearest <paramref name="at"/>; false when it has none.</summary>
        public bool TryFindControllerForGm(PlayfieldInstance playfield, Vector3 at, out CityControllerDefinition controller, out float distance)
        {
            controller = null!;
            distance = 0f;
            if (NearestController(playfield, at) is not { } found)
                return false;
            controller = found.Controller;
            double dx = found.Dynel.Position.xf - at.xf, dz = found.Dynel.Position.zf - at.zf;
            distance = (float)Math.Sqrt(dx * dx + dz * dz);
            return true;
        }

        /// <summary>What <c>.city info</c> shows of a district: owner, charge, cloak, raid and houses, as this instance holds them.</summary>
        public IReadOnlyList<string> DescribeForGm(CityControllerDefinition controller, float distance)
        {
            CityPlotState state = Plot(controller.PlayfieldId, controller.Index);
            DateTime now = DateTime.UtcNow;
            CityRules rules = Rules;
            var lines = new List<string>
            {
                string.Format(CultureInfo.InvariantCulture, "City controller {0} of {1} (playfield {2}, dynel {3}), {4:0.0} m away",
                    controller.Index, PlayfieldName(controller), controller.PlayfieldId, controller.DynelInstance, distance),
                !state.IsOwned
                    ? "Owner: none (for sale)"
                    : string.Format(CultureInfo.InvariantCulture, "Owner: {0} ({1}){2}", state.OrganizationName, state.OrganizationId,
                        state.ClaimPending ? ", purchase not stored yet" : string.Empty),
                string.Format(CultureInfo.InvariantCulture, "Charge: {0:0.#}% (a cloak-lowered raid needs {1:0.#}%)",
                    state.ControllerCharge * 100f, rules.Raid.MinCharge * 100f)
            };

            bool device = state.HasStandingType(_catalog, CityPlacement.IsCloakingDevice);
            string cooldown = state.CloakToggledAtUtc is { } toggled && toggled + rules.CloakToggleCooldown > now
                ? "players may toggle in " + FormatSpan(toggled + rules.CloakToggleCooldown - now)
                : "players may toggle now";
            lines.Add(string.Format(CultureInfo.InvariantCulture, "Cloak: {0}, cloaking device {1}, {2}",
                state.CloakState != 0 ? "up" : "down", device ? "standing" : "none", cooldown));

            if (_raids.TryGetValue((controller.PlayfieldId, controller.Index), out NpcCharacter? director)
                && !director.IsDead && director.Playfield != null)
            {
                int initiator = _raidInitiators.TryGetValue(director.Identity.Instance, out int id) ? id : 0;
                lines.Add(string.Format(CultureInfo.InvariantCulture, "Raid: running, director {0}, raid group of character {1}",
                    director.Identity.Instance, initiator));
            }
            else
            {
                lines.Add(string.Format(CultureInfo.InvariantCulture, "Raid: none (rules {0}, director hash {1})",
                    rules.Raid.Enabled ? "enabled" : "disabled", rules.Raid.DirectorHash));
            }

            lines.Add(_catalog.RaidLandings.TryGet(controller.PlayfieldId, controller.Index, out Vector3 landing)
                ? string.Format(CultureInfo.InvariantCulture, "Raid landing: {0:0.0}, {1:0.0}, {2:0.0}", landing.x, landing.y, landing.z)
                : "Raid landing: default");
            lines.Add(string.Format(CultureInfo.InvariantCulture, "Houses: {0} standing of {1}",
                state.StandingHouses.Count(), state.Houses.Count));
            return lines;
        }

        /// <summary>
        /// <c>.city raid start</c>: the raid director spawns at the controller as when the cloak goes down, with no cloak,
        /// charge or Raid.Enabled check; its raid group is <paramref name="initiatorId"/>'s. The district must be owned (a
        /// raid is on an organization's city). Null when it started; otherwise why not.
        /// </summary>
        public string? GmStartRaid(PlayfieldInstance playfield, CityControllerDefinition controller, int initiatorId)
        {
            if (!Plot(controller.PlayfieldId, controller.Index).IsOwned)
                return "No organization owns this district; a raid needs an owner.";
            return StartRaid(playfield, controller, initiatorId, out _);
        }

        /// <summary>
        /// <c>.city raid stop</c>: the raid director leaves and every add it spawned leaves on its next tick, as a GM
        /// despawn (no corpse, loot or XP). Music and ship scripts already sent play out on the clients. Null when stopped
        /// (<paramref name="adds"/> is how many adds went); otherwise why not.
        /// </summary>
        public string? GmStopRaid(PlayfieldInstance playfield, CityControllerDefinition controller, out int adds)
        {
            adds = 0;
            var key = (controller.PlayfieldId, controller.Index);
            if (!_raids.TryGetValue(key, out NpcCharacter? director) || director.IsDead || director.Playfield == null)
            {
                if (director != null)
                    Forget(key, director);
                return "No raid is running on this district.";
            }

            if (!ReferenceEquals(director.Playfield, playfield))
                return "The raid director is on another playfield instance.";
            adds = director.Scripts?.ReleaseOwnedNow() ?? 0;
            director.DespawnAsDeath();
            Forget(key, director);
            _logger.Info("City raid stopped by GM playfield=" + controller.PlayfieldId + " controller=" + controller.Index
                + " director=" + director.Identity.Instance + " adds=" + adds);
            return null;
        }

        void Forget((int, int) key, NpcCharacter director)
        {
            _raids.TryRemove(new KeyValuePair<(int, int), NpcCharacter>(key, director));
            _raidInitiators.TryRemove(director.Identity.Instance, out _);
            _raidDistricts.TryRemove(director.Identity.Instance, out _);
        }

        /// <summary>
        /// <c>.city cloak enable|disable</c>: the district's cloak goes up or down at once, without its cooldown, manage
        /// permission or cloaking device, and its cooldown is cleared. No raid follows (<c>.city raid start</c> does that).
        /// The store write is off the tick; <paramref name="reply"/> runs on <paramref name="gm"/>'s tick with the outcome.
        /// Null when queued; otherwise why not.
        /// </summary>
        public string? GmSetCloak(Player gm, CityControllerDefinition controller, bool cloaked, Action<string> reply)
        {
            ArgumentNullException.ThrowIfNull(reply);
            if (!Plot(controller.PlayfieldId, controller.Index).IsActive)
                return "No organization owns this district (or its purchase is not stored yet); there is no cloak to set.";
            var key = (controller.PlayfieldId, controller.Index);
            Queue(key, () =>
            {
                string outcome;
                try
                {
                    CityPlotState? state = _store.SetCloak(key.PlayfieldId, key.Index, cloaked ? 1 : 0);
                    if (state == null)
                    {
                        outcome = "The district is no longer owned; the cloak was not set.";
                        Refresh(key.PlayfieldId, key.Index);
                    }
                    else
                    {
                        Publish(state);
                        outcome = "Cloak " + (cloaked ? "up" : "down") + " on " + PlayfieldName(controller) + " controller "
                            + controller.Index.ToString(CultureInfo.InvariantCulture) + "; the toggle cooldown is cleared.";
                        _logger.Info("City cloak set by GM " + gm.Identity.Instance + " playfield=" + key.PlayfieldId
                            + " controller=" + key.Index + " cloak=" + state.CloakState);
                    }
                }
                catch (Exception exception) when (exception is MySqlException or InvalidOperationException or TimeoutException)
                {
                    _logger.Error(exception, "GM city cloak write failed " + key.PlayfieldId + "/" + key.Index);
                    outcome = "The cloak could not be stored: " + exception.Message;
                }

                Dispatch(gm, () => reply(outcome));
            });
            return null;
        }

        /// <summary>
        /// <c>.city release</c>: the organization loses the district and everything built on it, and the district is for sale
        /// again. Nothing is refunded: not the price, not the house items. Its raid, if one runs, ends with it. The store write
        /// is off the tick and releases only the purchase seen here, never a later buyer's; <paramref name="reply"/> runs on
        /// <paramref name="gm"/>'s tick with the outcome. Null when queued; otherwise why not.
        /// </summary>
        public string? GmRelease(Player gm, PlayfieldInstance playfield, CityControllerDefinition controller, Action<string> reply)
        {
            ArgumentNullException.ThrowIfNull(reply);
            CityPlotState seen = Plot(controller.PlayfieldId, controller.Index);
            if (!seen.IsOwned || seen.OrganizationId is not int organizationId)
                return "No organization owns this district; there is nothing to release.";
            var key = (controller.PlayfieldId, controller.Index);
            Queue(key, () =>
            {
                string outcome;
                try
                {
                    CityPlotState? state = _store.ReleasePlot(key.PlayfieldId, key.Index, seen.OwnershipId);
                    if (state == null)
                    {
                        outcome = "The district changed hands meanwhile; nothing was released.";
                        Refresh(key.PlayfieldId, key.Index);
                    }
                    else
                    {
                        Publish(state);
                        // Behind any raid start a cloak toggle queued before the release.
                        playfield.Dispatch(() => GmStopRaid(playfield, controller, out _));
                        NotifyMembersText(organizationId, "Your organization's city district in " + PlayfieldName(controller)
                            + " has been released by a game master.");
                        outcome = string.Format(CultureInfo.InvariantCulture, "Released {0} controller {1} from {2} ({3}); it is for sale again.",
                            PlayfieldName(controller), controller.Index, seen.OrganizationName, organizationId);
                        _logger.Info(string.Format(CultureInfo.InvariantCulture,
                            "City district released by GM {0} playfield={1} controller={2} org={3} houses={4}",
                            gm.Identity.Instance, key.PlayfieldId, key.Index, organizationId, seen.Houses.Count));
                    }
                }
                catch (Exception exception) when (exception is MySqlException or InvalidOperationException or TimeoutException)
                {
                    _logger.Error(exception, "GM city release failed " + key.PlayfieldId + "/" + key.Index);
                    outcome = "The district could not be released: " + exception.Message;
                }

                Dispatch(gm, () => reply(outcome));
            });
            return null;
        }

        static string FormatSpan(TimeSpan span)
            => span.TotalHours >= 1
                ? string.Format(CultureInfo.InvariantCulture, "{0}h {1:00}m", (int)span.TotalHours, span.Minutes)
                : string.Format(CultureInfo.InvariantCulture, "{0}m {1:00}s", (int)span.TotalMinutes, span.Seconds);
    }
}
