namespace ZoneEngine_New.Core.Inventory
{
    using AORebirth.Enums;

    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    /// <summary>
    /// The rows of a world object's own OnUse / OnUseItemOn that name the object (ApplyOn User), as the vicinity pads
    /// already read them (<see cref="PlayfieldWorldSimulation"/>): a Set that ends it (TimeExist, Health to 0) and its
    /// GfxEffect. The Sector 7 ship items (team request #93) end each use that way: the Strange Device 287902, the Alien
    /// Distress Beacon 288073 and the Empty Power Core Slot 287981 play their effect and leave the world (live capture
    /// 2026-12-05: gone 2-3 s after the use). Every other row still runs on the user.
    /// </summary>
    internal static class UsedObjectRows
    {
        /// <summary>
        /// Runs <paramref name="spell"/> on <paramref name="criteria"/>'s used object when it is one of the object's own
        /// rows; true when it was (nothing then runs on the user). An ending row only marks
        /// <see cref="SpellCriteria.UsedObjectEnds"/>: the caller removes the object once every row has run.
        /// </summary>
        public static bool TryRun(ItemSpell spell, SpellCriteria criteria)
        {
            if (criteria.UsedObject is not StaticDynel used || spell.Target != (int)ItemTarget.User)
                return false;

            if (spell.Is(FunctionType.Set))
            {
                if (!PlayfieldWorldSimulation.IsSelfDestruct(spell))
                    return false;
                criteria.UsedObjectEnds = true;
                return true;
            }

            return spell.Is(FunctionType.GfxEffect) && ShowGfx(used, spell);
        }

        /// <summary>
        /// Takes out an object its own use ended: a spawn point's object waits for its point's respawn timer
        /// (Spawns.json respawnTime), a spawned world item just goes, and a Dynels.dat placement stays, as for a pad.
        /// </summary>
        public static void EndIfUsedUp(SpellCriteria criteria)
        {
            if (criteria.UsedObjectEnds && criteria.UsedObject is { Playfield: Playfield.Playfield playfield } used)
                PlayfieldWorldSimulation.DestroyVicinityOwner(playfield, used.Identity);
        }

        /// <summary>GfxEffect [gfx id, life, size, colour...]: the effect plays at the object for everyone who sees it.</summary>
        static bool ShowGfx(StaticDynel used, ItemSpell spell)
        {
            if (!spell.TryReadInt(0, out int gfx) || gfx <= 0 || gfx == GfxTriggerMessage.NoGfx
                || used.Playfield?.GetService<PlayfieldLocality>() is not PlayfieldLocality locality)
                return false;

            locality.Announce(used, new GfxTriggerMessage
            {
                Identity = used.Identity,
                GfxId = gfx,
                Type = GfxTriggerMessage.TypeAtPosition,
                Position = used.Position
            }, includeSelf: true);
            return true;
        }
    }
}
