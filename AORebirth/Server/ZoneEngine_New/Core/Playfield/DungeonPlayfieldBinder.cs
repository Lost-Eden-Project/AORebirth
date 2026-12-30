namespace ZoneEngine_New.Core.Playfield
{
    using System;
    using System.Collections.Generic;

    using AORebirth.World.Collision;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Logging;

    internal static class DungeonPlayfieldBinder
    {
        public static DungeonWorldLayout? TryBuild(
            string gameDataRoot,
            int playfieldId,
            AcgBuildingGenerator? generator,
            IZoneLogger logger)
        {
            ArgumentNullException.ThrowIfNull(logger);
            try
            {
                if (generator != null)
                    return DungeonCollisionBuilder.BuildLayout(gameDataRoot, generator);

                // No door in the place leads to another room: a shop, a house, the player market. It has a floor like any
                // other, but its rooms are not told apart (DungeonCollisionBuilder.BuildFloor).
                if (DungeonPlayfieldKinds.IsStyleTemplate(gameDataRoot, playfieldId))
                    return DungeonCollisionBuilder.TryBuildFloor(gameDataRoot, playfieldId, out DungeonWorldLayout? floor) ? floor : null;

                if (!DungeonCollisionBuilder.TryBuildStatic(gameDataRoot, playfieldId, out DungeonWorldLayout? layout))
                    return null;

                return layout;
            }
            catch (Exception exception)
            {
                logger.Warn(
                    "Dungeon layout failed playfield="
                    + playfieldId
                    + ": "
                    + exception.Message);
                return null;
            }
        }

        public static PlayfieldGeometryData WithDungeonCollision(
            int playfieldId,
            PlayfieldGeometryData geometry,
            DungeonWorldLayout? layout)
        {
            ArgumentNullException.ThrowIfNull(geometry);
            if (layout == null || (!layout.Collision.HasCollision && layout.Collision.RoomWater == null))
                return geometry;

            PlayfieldCollisionSet? existing = geometry.Collision;
            if (existing == null || !existing.HasCollision)
            {
                return new PlayfieldGeometryData
                {
                    Walls = geometry.Walls,
                    Dynels = geometry.Dynels,
                    Doors = geometry.Doors,
                    Collision = layout.Collision
                };
            }

            var meshes = new List<CollisionTriangleMesh>(
                existing.SurfaceMeshes.Count + layout.Collision.SurfaceMeshes.Count);
            meshes.AddRange(existing.SurfaceMeshes);
            meshes.AddRange(layout.Collision.SurfaceMeshes);
            return new PlayfieldGeometryData
            {
                Walls = geometry.Walls,
                Dynels = geometry.Dynels,
                Doors = geometry.Doors,
                Collision = new PlayfieldCollisionSet(
                    playfieldId > 0 ? playfieldId : layout.Collision.PlayfieldId,
                    meshes,
                    existing.Terrain ?? layout.Collision.Terrain,
                    water: existing.Water.Count > 0 ? existing.Water : layout.Collision.Water,
                    roomWater: layout.Collision.RoomWater ?? existing.RoomWater)
            };
        }
    }
}
