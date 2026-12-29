using System;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace EnhancedMap
{
    // The game's map draws each spot from its chunk's stored "highest block" (RainHeightMap). When a pond is
    // generated across a chunk border, the game puts the water into the neighboring chunk too, but leaves that
    // chunk's stored heights at the pond's floor. The map then shows dry ground there, so the pond looks cut off in
    // a straight line on the border. The highest block can never have a fluid right above it, so any spot that does
    // is put right just before a chunk's picture is made.
    // The map's colors (the MapColors setting) are chosen here as well.
    [HarmonyPatch(typeof(ChunkMapLayer), nameof(ChunkMapLayer.GenerateChunkImage))]
    public static class PondHeights
    {
        const int Size = 32;
        [ThreadStatic] static IWorldChunk[] column;
        static bool warned;

        static void Prefix(ChunkMapLayer __instance, FastVec2i __0, IMapChunk __1, ref bool __2)
        {
            if (LandTopPainter.Current != null) return; // land that isn't loaded, drawn in chosen colors already
            // Brown or full color, as chosen in the settings (every picture passes through here, the game's own too)
            EnhancedMapModSystem mod = EnhancedMapModSystem.ClientInstance;
            if (mod?.Recolor != null) __2 = mod.Recolor.FullColor(__2);

            ushort[] heights = __1?.RainHeightMap;
            if (heights == null || heights.Length < Size * Size) return;
            ICoreAPI api = Api(__instance);
            if (api == null) return;
            try
            {
                IBlockAccessor blocks = api.World.BlockAccessor;
                int count = blocks.MapSizeY / Size;
                if (column == null || column.Length < count) column = new IWorldChunk[count];
                for (int cy = 0; cy < count; cy++)
                {
                    column[cy] = blocks.GetChunk(__0.X, cy, __0.Y);
                    if (column[cy] == null) return; // not all here yet; the game makes no picture either
                }
                Correct(heights, column, count * Size);
            }
            catch (Exception e)
            {
                if (warned) return;
                warned = true;
                api.Logger.Warning("[enhancedmap] Could not check a chunk's heights for ponds: {0}", e.Message);
            }
            finally
            {
                if (column != null) Array.Clear(column);
            }
        }

        static readonly AccessTools.FieldRef<MapLayer, ICoreAPI> ApiOf = AccessTools.FieldRefAccess<MapLayer, ICoreAPI>("api");
        static ICoreAPI Api(ChunkMapLayer layer) => ApiOf(layer);

        // Raises every height that has a fluid right above it to that fluid's surface; returns how many
        public static int Correct(ushort[] heights, IWorldChunk[] chunks, int mapHeight)
        {
            int raised = 0;
            for (int i = 0; i < Size * Size; i++)
            {
                int y = heights[i];
                while (y + 1 < mapHeight
                    && chunks[(y + 1) / Size].UnpackAndReadBlock((y + 1) % Size * Size * Size + i, BlockLayersAccess.Fluid) != 0) y++;
                if (y == heights[i]) continue;
                heights[i] = (ushort)y;
                raised++;
            }
            return raised;
        }
    }
}
