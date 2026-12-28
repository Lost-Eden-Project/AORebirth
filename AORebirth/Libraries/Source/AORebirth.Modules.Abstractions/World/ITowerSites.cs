namespace AORebirth.Modules.World
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// The Notum Wars tower sites of the whole planet (module API 1.27), whichever zone instance runs their playfield. Safe
    /// from any thread, but not during <see cref="IZoneModule.Initialize"/>. Needs <c>read-tower-sites</c>.
    /// </summary>
    public interface ITowerSites
    {
        /// <summary>
        /// Every site, or one playfield's, by playfield and site number, as this instance knows them now. A change made by
        /// another instance is seen within about ten seconds. Reads memory only, never the database.
        /// </summary>
        TowerSiteSnapshot Read(int? playfieldId = null);
    }

    /// <summary>
    /// The sites as of <paramref name="AsOfUtc"/>, the server's clock: count timers down from it, not from the reader's own.
    /// <paramref name="LandControlEnabled"/> is false, and <paramref name="Sites"/> empty, while land control is off.
    /// </summary>
    public sealed record TowerSiteSnapshot(bool LandControlEnabled, DateTime AsOfUtc, IReadOnlyList<TowerSiteInfo> Sites);

    /// <summary>When a planted site's daily gas cycle starts.</summary>
    public enum TowerSiteTiming
    {
        /// <summary>At the time of day its Control Tower was planted.</summary>
        Dynamic,

        /// <summary>At a fixed US hour, on the plant's minute and second.</summary>
        StaticUS,

        /// <summary>At a fixed European hour, on the plant's minute and second.</summary>
        StaticEurope
    }

    /// <summary>One tower site.</summary>
    /// <param name="PlayfieldId">The playfield it is on.</param>
    /// <param name="PlayfieldName">That playfield's name; its id as text when the site data names none.</param>
    /// <param name="Shadowlands">Whether the playfield is in the Shadowlands rather than on Rubi-Ka.</param>
    /// <param name="Site">The site number players know it by, from 1 on each playfield.</param>
    /// <param name="Name">The field's name.</param>
    /// <param name="MinQl">The lowest tower QL it takes.</param>
    /// <param name="MaxQl">The highest tower QL it takes.</param>
    /// <param name="X">The site's centre.</param>
    /// <param name="Z">The site's centre.</param>
    /// <param name="Timing">When its gas cycle starts once planted.</param>
    /// <param name="Open">False for a site switched off by the server: nothing can be planted and the two below are null.</param>
    /// <param name="ControlTower">The standing Control Tower; null while the site is free or one is still being planted.</param>
    /// <param name="Vacancy">Who had the site last and when it can be planted; null while it is held or was never lost.</param>
    public sealed record TowerSiteInfo(
        int PlayfieldId,
        string PlayfieldName,
        bool Shadowlands,
        int Site,
        string Name,
        int MinQl,
        int MaxQl,
        float X,
        float Z,
        TowerSiteTiming Timing,
        bool Open,
        ControlTowerInfo? ControlTower,
        TowerSiteVacancy? Vacancy);

    /// <summary>A standing Control Tower, its owners and its suppression gas. Sides are 0 neutral, 1 clan, 2 omni.</summary>
    /// <param name="Ql">The Control Tower's QL.</param>
    /// <param name="FieldType">The field type that QL gives, 1 (I) to 7 (VII).</param>
    /// <param name="OrgId">The owning organization.</param>
    /// <param name="OrgName">Its name.</param>
    /// <param name="Side">Its side when the tower was planted.</param>
    /// <param name="X">Where the tower stands.</param>
    /// <param name="Z">Where the tower stands.</param>
    /// <param name="OtherTowers">The other towers standing on the site.</param>
    /// <param name="PlantedAtUtc">When it was planted.</param>
    /// <param name="GasPercent">The gas now: 75 (no attacks), 25 (other sides may attack) or 5 (every other organization may).</param>
    /// <param name="NextGasPercent">What it changes to next; null when it never changes.</param>
    /// <param name="NextGasChangeUtc">When it changes to that; null when it never changes.</param>
    /// <param name="AttackPenaltyUntilUtc">While its owners' own attack elsewhere keeps this site from 75%, when that ends; else null.</param>
    /// <param name="ShieldDown">Whether its defense shield has been taken down.</param>
    public sealed record ControlTowerInfo(
        int Ql,
        int FieldType,
        int OrgId,
        string OrgName,
        int Side,
        float X,
        float Z,
        int OtherTowers,
        DateTime PlantedAtUtc,
        int GasPercent,
        int? NextGasPercent,
        DateTime? NextGasChangeUtc,
        DateTime? AttackPenaltyUntilUtc,
        bool ShieldDown);

    /// <summary>A free site that was held before.</summary>
    /// <param name="FreedAtUtc">When its Control Tower fell or was terminated.</param>
    /// <param name="Terminated">Whether its owners took it down themselves.</param>
    /// <param name="LastOrgId">The organization that held it, when known.</param>
    /// <param name="LastSide">That organization's side.</param>
    /// <param name="OthersMayPlantAtUtc">From when an organization the loss does not hold back may plant (a terminated site holds back the last owners' whole side).</param>
    /// <param name="EveryoneMayPlantAtUtc">From when anyone may, the last owners included.</param>
    public sealed record TowerSiteVacancy(
        DateTime FreedAtUtc,
        bool Terminated,
        int? LastOrgId,
        int LastSide,
        DateTime OthersMayPlantAtUtc,
        DateTime EveryoneMayPlantAtUtc);
}
