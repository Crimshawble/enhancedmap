using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace EnhancedMap
{
    // Tells buried structures (underground rooms and lakes, crystal pockets, buried treasure) from ones you can see.
    // World generation records them all alike, but its structure files say how each kind is placed.
    public static class BuriedStructures
    {
        // Structure code to whether every kind of that code is placed underground. A code used for both (Better Ruins'
        // surface and buried "gates") is false here, and its height decides.
        static Dictionary<string, bool> underground = new Dictionary<string, bool>();

        // Reads the files as plain text values: the game's own classes for them differ between 1.22 and 1.23
        public static void Load(ICoreServerAPI sapi)
        {
            var found = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var file in sapi.Assets.GetMany<JObject>(sapi.Logger, "worldgen/structures.json"))
                {
                    if (file.Value?.GetValue("structures", StringComparison.OrdinalIgnoreCase) is not JArray list) continue;
                    foreach (JToken entry in list)
                    {
                        if (entry is not JObject o) continue;
                        string code = o.GetValue("code", StringComparison.OrdinalIgnoreCase)?.ToString();
                        if (string.IsNullOrEmpty(code)) continue;
                        string placement = o.GetValue("placement", StringComparison.OrdinalIgnoreCase)?.ToString();
                        bool below = string.Equals(placement, "underground", StringComparison.OrdinalIgnoreCase);
                        found[code] = below && (!found.TryGetValue(code, out bool sofar) || sofar);
                    }
                }
            }
            catch (Exception e)
            {
                sapi.Logger.Warning("[enhancedmap] Couldn't read the world's structure files, so only height tells buried places apart: {0}", e.Message);
            }
            underground = found;
        }

        // Whether nobody can see it from the surface, or null while the land around it isn't loaded
        public static bool? Is(IBlockAccessor blocks, GeneratedStructure structure)
        {
            // Recorded as "schematic/code", or the code alone
            string code = structure.Code ?? "";
            int slash = code.LastIndexOf('/');
            if (underground.TryGetValue(slash < 0 ? code : code.Substring(slash + 1), out bool below) && below) return true;

            // Its top has to rise above the ground (as it was before anything was built) at its middle or a corner
            Cuboidi box = structure.Location;
            var pos = new BlockPos(0, 0, 0, 0);
            bool visible = false;
            for (int i = 0; i < 5; i++)
            {
                pos.Set(i == 4 ? (box.X1 + box.X2) / 2 : (i & 1) == 0 ? box.X1 : box.X2, 0, i == 4 ? (box.Z1 + box.Z2) / 2 : i < 2 ? box.Z1 : box.Z2);
                if (blocks.GetMapChunkAtBlockPos(pos) == null) return null;
                visible |= box.Y2 > blocks.GetTerrainMapheightAt(pos);
            }
            return !visible;
        }
    }
}
