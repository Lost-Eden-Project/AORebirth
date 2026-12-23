namespace ZoneEngine_New.Core.Mobs;

using System;
using System.Collections.Generic;
using System.Linq;
using AORebirth.Core.GameData;
using LostEden.Protocol.GameData;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Trade;

/// <summary>Capabilities belong to a complete loaded content placement, never to an actor name.</summary>
internal sealed record NpcContentBinding(string PlacementIdentity, string SourceIdentity,
    string ContentNpcIdentity, int PlayfieldId, bool HasVendor);

internal sealed record ShopContentBinding(string PlacementIdentity, string SourceIdentity, int PlayfieldId);

/// <summary>One owner per playfield. Runtime identity reuse cannot inherit a placement's capabilities.</summary>
internal sealed class NpcContentActivationService(Playfield playfield, DynelRegistry registry,
    PlayfieldLocality locality, IItemBuilder items, IItemTemplateCatalog catalog, IGameData? gameData = null)
{
    readonly Dictionary<NpcCharacter, NpcContentBinding> _bindings = new();
    readonly Dictionary<VendingMachine, ShopContentBinding> _standaloneShops = new();
    readonly HashSet<string> _activated = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> _unavailableVendorEndpoints = new(StringComparer.Ordinal);
    internal IReadOnlyDictionary<string, string> UnavailableVendorEndpoints => _unavailableVendorEndpoints;
    bool _stopped;

    internal void Activate()
    {
        if (_stopped) return;
        // Content is authored per resource playfield; every proxy instance of a shop places the same NPCs.
        PlayfieldNpcContentCatalog playfieldContent = gameData?.GetPlayfieldNpcs(playfield.ResourceId)
            ?? PlayfieldNpcContentCatalog.Load(GameDataPaths.ResolveRuntimeRoot(), playfield.ResourceId);

        // NPCs come from the playfield's hash spawns (Spawns.json); the Npcs.json list is not placed, or every
        // vendor it shares with a spawn point stands there twice. Only its standalone shops are activated.
        ActivateStandaloneShops(playfieldContent);
    }

    void ActivateStandaloneShops(PlayfieldNpcContentCatalog playfieldContent)
    {
        foreach (var definition in playfieldContent.StandaloneShops)
        {
            if (_activated.Contains(definition.Key)) continue;
            if (!WorldNpcFactory.TryCreateShop(definition.Vendor, catalog, out var shop, out string failure, allowEmptyStock: true))
            {
                _unavailableVendorEndpoints[definition.Key] = failure;
                continue;
            }

            shop.Playfield = playfield;
            shop.Position = new(definition.Position[0], definition.Position[1], definition.Position[2]);
            shop.Rotation = new(definition.Rotation[0], definition.Rotation[1], definition.Rotation[2], definition.Rotation[3]);

            bool registered = false;
            VendingMachine bound = shop;
            if (registry.TryGet(shop.Identity, out var current))
            {
                if (current is not VendingMachine existing || !ReferenceEquals(existing.Playfield, playfield)
                    || existing.Template.Id != definition.Vendor.TemplateId || existing.OwnerNpc != null)
                    throw new InvalidOperationException("Standalone shop identity collision: " + definition.Key);

                bound = existing;
                bound.Position = shop.Position;
                bound.Rotation = shop.Rotation;
                if (!bound.Stock.IsConfiguredSnapshot && definition.Vendor.Stock.Length > 0)
                    bound.Stock.SetConfiguredSnapshot(ToStockSlots(definition.Vendor.Stock));
            }
            else
            {
                if (!registry.TryRegister(shop))
                    throw new InvalidOperationException("Standalone shop identity collision: " + definition.Key);
                registered = true;
            }

            try
            {
                if (registered)
                    locality.RegisterDynel(bound);
                _standaloneShops.Add(bound, new ShopContentBinding(definition.Key, definition.Provenance, definition.PlayfieldId));
                _activated.Add(definition.Key);
            }
            catch
            {
                _standaloneShops.Remove(bound);
                if (registered)
                {
                    locality.UnregisterDynel(bound);
                    registry.UnregisterExact(bound);
                }
                throw;
            }
        }
    }

    static ShopStockSlot[] ToStockSlots(IEnumerable<WorldVendorStock> stock)
        => stock.Select(row => new ShopStockSlot(row.LowId, row.HighId, row.Quality)).ToArray();

    // Only loaded content placement construction calls this in production. Packet handlers only query.
    internal void Bind(NpcCharacter npc, NpcContentBinding binding)
    {
        if (_stopped || binding.PlayfieldId != playfield.ResourceId
            || string.IsNullOrWhiteSpace(binding.PlacementIdentity)
            || !IsCurrent(npc)
            || _bindings.Values.Any(existing => existing.PlacementIdentity == binding.PlacementIdentity))
            throw new InvalidOperationException("Content NPC binding is incomplete, duplicate, or no longer current.");
        _bindings.Add(npc, binding);
    }

    internal bool TryGetBinding(NpcCharacter npc, out NpcContentBinding binding)
    {
        binding = null!;
        return !_stopped && IsCurrent(npc) && _bindings.TryGetValue(npc, out binding!);
    }

    bool IsCurrent(NpcCharacter npc) => !playfield.IsDisposed && npc != null && !npc.IsDead && ReferenceEquals(npc.Playfield, playfield)
        && registry.TryGet(npc.Identity, out var current) && ReferenceEquals(current, npc);

    internal bool TryGetShopBinding(VendingMachine shop, out ShopContentBinding binding)
    {
        binding = null!;
        if (_stopped || shop == null || !ReferenceEquals(shop.Playfield, playfield) || !shop.Stock.IsConfiguredSnapshot) return false;
        if (shop.OwnerNpc is { } owner)
        {
            if (!ReferenceEquals(owner.Shop, shop) || !TryGetBinding(owner, out var npcBinding) || !npcBinding.HasVendor) return false;
            binding = new(npcBinding.PlacementIdentity, npcBinding.SourceIdentity, npcBinding.PlayfieldId);
            return true;
        }
        return registry.TryGet(shop.Identity, out var current) && ReferenceEquals(current, shop)
            && _standaloneShops.TryGetValue(shop, out binding!);
    }

    internal void Tick()
    {
        // Dead actors retain the death subscription until the shared corpse swap fires. Gone entries are gathered
        // first (removal mutates the maps) into lists made only when there are any: this runs every tick.
        List<NpcCharacter>? detached = null;
        foreach (NpcCharacter npc in _bindings.Keys)
        {
            if (!IsCurrent(npc) && (!npc.IsDead
                || !registry.TryGet(npc.Identity, out var current) || !ReferenceEquals(current, npc)))
                (detached ??= []).Add(npc);
        }
        if (detached != null)
            foreach (NpcCharacter npc in detached)
                Detached(npc);

        List<VendingMachine>? goneShops = null;
        foreach (VendingMachine shop in _standaloneShops.Keys)
        {
            if (!ReferenceEquals(shop.Playfield, playfield)
                || !registry.TryGet(shop.Identity, out var current) || !ReferenceEquals(current, shop))
                (goneShops ??= []).Add(shop);
        }
        if (goneShops != null)
            foreach (VendingMachine shop in goneShops)
                _standaloneShops.Remove(shop);
    }

    internal void Detached(NpcCharacter npc)
    {
        if (!_bindings.Remove(npc)) return;
        npc.Died -= OnDied;
        if (npc.Shop is { } shop)
        {
            playfield.GetRequiredService<ZoneEngine_New.Core.Trade.TradeService>().CloseMachine(shop, "content vendor despawned");
            shop.Playfield = null;
        }
    }

    void OnDied(Character character)
    {
        if (character is not NpcCharacter npc) return;
        npc.Died -= OnDied;
        _bindings.Remove(npc);
        if (npc.Shop is { } shop && ReferenceEquals(shop.Playfield, playfield)) shop.Playfield = null;
        registry.UnregisterExact(npc);
        if (ReferenceEquals(npc.Playfield, playfield))
        {
            locality.UnregisterDynel(npc);
            npc.Playfield = null;
        }
    }

    internal void Shutdown()
    {
        _stopped = true;
        foreach (var npc in _bindings.Keys)
        {
            npc.Died -= OnDied;
            if (npc.Shop is { } shop)
            {
                playfield.GetRequiredService<ZoneEngine_New.Core.Trade.TradeService>().CloseMachine(shop, "playfield shutdown");
                shop.Playfield = null;
            }
        }
        _bindings.Clear();
        foreach (var shop in _standaloneShops.Keys)
        {
            playfield.GetRequiredService<ZoneEngine_New.Core.Trade.TradeService>().CloseMachine(shop, "playfield shutdown");
            shop.Playfield = null;
        }
        _standaloneShops.Clear();
        _unavailableVendorEndpoints.Clear();
    }
}
