using System.Collections.Generic;
using HarmonyLib;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.GameContent;

namespace EnhancedMap
{
    // The game makes each waypoint and prospecting icon a small square texture that wraps around at its edges.
    // Icons drawn right out to their corners (the pickaxes, drawn diagonally) then bleed their opaque edge pixels
    // onto the opposite edge whenever the icon sits between pixels, which it does all the time while the map
    // scrolls: a faint square outline that shimmers as you move, plain to see on the drawn map's parchment.
    // These textures are only ever drawn whole, once each, so clamping them at their edges changes nothing else.
    static class MarkerIconEdges
    {
        internal static void Clamp(LoadedTexture texture)
        {
            if (texture == null || texture.TextureId == 0) return;
            try
            {
                GL.GetInteger(GetPName.TextureBinding2D, out int previous);
                GL.BindTexture(TextureTarget.Texture2D, texture.TextureId);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
                GL.BindTexture(TextureTarget.Texture2D, previous);
            }
            catch (System.Exception)
            {
                // Without a graphics context (or with a game that does it differently) leave the icon as it was
            }
        }
    }

    [HarmonyPatch(typeof(WaypointMapLayer), "ensureIconTexturesLoaded")]
    public static class WaypointIconEdgesPatch
    {
        static void Postfix(Dictionary<string, LoadedTexture> ___texturesByIcon)
        {
            if (___texturesByIcon == null) return;
            foreach (var texture in ___texturesByIcon.Values) MarkerIconEdges.Clamp(texture);
        }
    }

    [HarmonyPatch(typeof(OreMapLayer), "ensureIconTexturesLoaded")]
    public static class ProspectingIconEdgesPatch
    {
        static void Postfix(LoadedTexture ___oremapTexture) => MarkerIconEdges.Clamp(___oremapTexture);
    }
}
