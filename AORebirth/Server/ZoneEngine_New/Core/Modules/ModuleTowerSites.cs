namespace ZoneEngine_New.Core.Modules
{
    using System;

    using AORebirth.Modules.World;

    using ZoneEngine_New.Core.LandControl;

    /// <summary><see cref="ITowerSites"/> over the zone's land control, resolved on first use: modules load before it exists.</summary>
    internal sealed class ModuleTowerSites(Func<LandControlService>? landControl) : ITowerSites
    {
        public TowerSiteSnapshot Read(int? playfieldId = null)
            => (landControl?.Invoke() ?? throw new InvalidOperationException("This zone has no land control service."))
                .ReadSites(playfieldId, DateTime.UtcNow);
    }

    /// <summary>Reading needs <c>read-tower-sites</c>.</summary>
    internal sealed class GatedTowerSites(ITowerSites sites, CapabilityGate gate) : ITowerSites
    {
        public TowerSiteSnapshot Read(int? playfieldId = null)
        {
            gate.Require(ModuleCapabilities.ReadTowerSites);
            return sites.Read(playfieldId);
        }
    }
}
