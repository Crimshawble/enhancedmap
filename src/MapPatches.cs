using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Server;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace EnhancedMap
{
    // Every chunk picture the vanilla map displays passes through here. The array is replaced, never
    // changed in place: vanilla also saves that same array to its map database.
    [HarmonyPatch(typeof(ChunkMapLayer), "loadFromChunkPixels")]
    public static class LoadFromChunkPixelsPatch
    {
        public static void Prefix(FastVec2i cord, ref int[] pixels)
        {
            var mod = EnhancedMapModSystem.ClientInstance;
            if (mod?.Masker == null || pixels == null) return;
            pixels = mod.Masker.OnPiece(cord, pixels);
        }
    }

    // Vanilla draws each new chunk picture over the old one in its 3 by 3 chunk texture and never
    // clears it, so a picture that became more transparent (a memory fading) left the old one
    // showing. When vanilla replaces a chunk that is already drawn, the section's texture is now
    // cleared and all nine chunks are drawn again, using vanilla's own drawing code.
    // Chunks drawn into an empty spot (most of them, while a world loads) need none of that.
    [HarmonyPatch(typeof(MultiChunkMapComponent), nameof(MultiChunkMapComponent.setChunk))]
    public static class MultiChunkSetChunkPatch
    {
        internal class Slots
        {
            public readonly int[][] Pixels = new int[MultiChunkMapComponent.ChunkLen * MultiChunkMapComponent.ChunkLen][];
            public bool Replaced;
        }

        internal static readonly ConditionalWeakTable<MultiChunkMapComponent, Slots> Current = new ConditionalWeakTable<MultiChunkMapComponent, Slots>();

        public static void Prefix(MultiChunkMapComponent __instance, int dx, int dz, int[] pixels)
        {
            if (EnhancedMapModSystem.ClientInstance == null) return;
            if (dx < 0 || dx >= MultiChunkMapComponent.ChunkLen || dz < 0 || dz >= MultiChunkMapComponent.ChunkLen) return;
            EnhancedMapModSystem.ClientInstance.Masker?.OnChunkShown(__instance.chunkCoord.X + dx, __instance.chunkCoord.Y + dz);
            Slots slots = Current.GetValue(__instance, _ => new Slots());
            int i = dz * MultiChunkMapComponent.ChunkLen + dx;
            if (slots.Pixels[i] != null) slots.Replaced = true;
            slots.Pixels[i] = pixels;
        }
    }

    [HarmonyPatch(typeof(MultiChunkMapComponent), nameof(MultiChunkMapComponent.FinishSetChunks))]
    public static class MultiChunkFinishPatch
    {
        const int SectionSize = MultiChunkMapComponent.ChunkLen * 32;
        static readonly int[] emptyPixels = new int[SectionSize * SectionSize];

        public static void Prefix(MultiChunkMapComponent __instance, int[][] ___pixelsToSet, ICoreClientAPI ___capi)
        {
            if (EnhancedMapModSystem.ClientInstance == null || ___pixelsToSet == null) return;
            if (!MultiChunkSetChunkPatch.Current.TryGetValue(__instance, out var slots) || !slots.Replaced) return;
            slots.Replaced = false;

            // Redraw every chunk this section holds, not just the changed ones
            for (int i = 0; i < ___pixelsToSet.Length && i < slots.Pixels.Length; i++)
            {
                if (___pixelsToSet[i] == null) ___pixelsToSet[i] = slots.Pixels[i];
            }

            // Clear the texture in place. (Disposing it and letting vanilla make a new one did the
            // same, but deleting a texture the graphics card may still be drawing stalls the main
            // thread: it was most of Enhanced Map's main-thread time when measured.)
            LoadedTexture texture = __instance.Texture;
            if (texture == null || texture.Disposed || texture.Width != SectionSize || texture.Height != SectionSize) return;
            ___capi.Render.LoadOrUpdateTextureFromRgba(emptyPixels, false, 0, ref texture);
            __instance.Texture = texture;
        }
    }

    // Vanilla closes its map database here; the last pictures of land you saw are saved first
    [HarmonyPatch(typeof(ChunkMapLayer), nameof(ChunkMapLayer.OnShutDown))]
    public static class ChunkMapShutDownPatch
    {
        public static void Prefix(ChunkMapLayer __instance)
        {
            EnhancedMapModSystem.ClientInstance?.Drawer?.Save(__instance);
        }
    }

    // During temporal distortion the map sections are drawn warped, as one bending surface.
    // Otherwise they are drawn as vanilla does, but with neighboring sections sharing exact pixel
    // edges: vanilla rounds each section's position and size down separately, so at some zoom levels
    // neighbors overlap by a pixel. With opaque land that never shows, but hazy and fading land is
    // partly see-through, and the doubled row shows as a light line across the map (seen on the
    // minimap in 1.5.0).
    [HarmonyPatch(typeof(MultiChunkMapComponent), nameof(MultiChunkMapComponent.Render))]
    public static class MultiChunkRenderPatch
    {
        static readonly Vec3d worldPos = new Vec3d();
        static Vec2f viewPos = new Vec2f();

        public static bool Prefix(MultiChunkMapComponent __instance, GuiElementMap map)
        {
            var mod = EnhancedMapModSystem.ClientInstance;
            if (mod == null) return true;
            if (mod.Storm != null && StormEffect.WarpLevel > 0) return mod.Storm.RenderSection(__instance, map);

            LoadedTexture texture = __instance.Texture;
            if (texture == null || texture.Disposed || mod.ClientApi == null) return true;

            worldPos.Set(__instance.chunkCoord.X * GlobalConstants.ChunkSize, 0, __instance.chunkCoord.Y * GlobalConstants.ChunkSize);
            map.TranslateWorldPosToViewPos(worldPos, ref viewPos);
            double left = map.Bounds.renderX + viewPos.X, top = map.Bounds.renderY + viewPos.Y;
            int x0 = (int)Math.Floor(left), y0 = (int)Math.Floor(top);
            float zoom = PixelsPerBlock(map);
            int x1 = (int)Math.Floor(left + texture.Width * zoom);
            int y1 = (int)Math.Floor(top + texture.Height * zoom);
            // Vanilla draws every loaded section each frame, including those kept off screen for
            // 30 seconds and those outside the small minimap; skip what can't show
            ElementBounds b = map.Bounds;
            if (x1 <= b.renderX || y1 <= b.renderY || x0 >= b.renderX + b.OuterWidth || y0 >= b.renderY + b.OuterHeight) return false;
            mod.ClientApi.Render.Render2DTexture(texture.TextureId, x0, y0, x1 - x0, y1 - y0, __instance.renderZ);
            return false;
        }

        // Screen pixels per block on this map. From the map's own view (what vanilla's position
        // math uses), not its zoom field: 1.23 multiplies the zoom by the screen's scale setting
        // (ScaledZoomLevel), and this gives the right size on 1.22 and 1.23 alike.
        public static float PixelsPerBlock(GuiElementMap map)
        {
            double blocks = map.CurrentBlockViewBounds == null ? 0 : map.CurrentBlockViewBounds.X2 - map.CurrentBlockViewBounds.X1;
            return blocks > 0 ? (float)(map.Bounds.InnerWidth / blocks) : map.ZoomLevel;
        }
    }

    [HarmonyPatch(typeof(MultiChunkMapComponent), nameof(MultiChunkMapComponent.ActuallyDispose))]
    public static class MultiChunkDisposePatch
    {
        public static void Postfix(MultiChunkMapComponent __instance)
        {
            EnhancedMapModSystem.ClientInstance?.Masker?.OnComponentDisposed(__instance.chunkCoord);
        }
    }

    // Waypoints in forgotten places are not drawn, hovered or clickable. They stay saved as they
    // are and come back once the place is remembered again.
    [HarmonyPatch(typeof(WaypointMapComponent), nameof(WaypointMapComponent.Render))]
    public static class WaypointRenderPatch
    {
        public static bool Prefix(Waypoint ___waypoint) => !EnhancedMapModSystem.IsWaypointForgotten(___waypoint);
    }

    [HarmonyPatch(typeof(WaypointMapComponent), nameof(WaypointMapComponent.OnMouseMove))]
    public static class WaypointHoverPatch
    {
        public static bool Prefix(Waypoint ___waypoint) => !EnhancedMapModSystem.IsWaypointForgotten(___waypoint);
    }

    [HarmonyPatch(typeof(WaypointMapComponent), nameof(WaypointMapComponent.OnMouseUpOnElement))]
    public static class WaypointClickPatch
    {
        public static bool Prefix(Waypoint ___waypoint) => !EnhancedMapModSystem.IsWaypointForgotten(___waypoint);
    }

    // Creature and item markers (vanilla's entity map layer, and mods built on its marker such as
    // Mobs Radar) follow memory like waypoints: shown where you remember the land, hidden where it is
    // forgotten or never seen. Players are left alone, so "you are here" and other players show
    // as the game draws them.
    [HarmonyPatch(typeof(EntityMapComponent), nameof(EntityMapComponent.Render))]
    public static class EntityMarkerRenderPatch
    {
        public static bool Prefix(Entity ___entity) => !EnhancedMapModSystem.IsEntityForgotten(___entity);
    }

    [HarmonyPatch(typeof(EntityMapComponent), nameof(EntityMapComponent.OnMouseMove))]
    public static class EntityMarkerHoverPatch
    {
        public static bool Prefix(Entity ___entity) => !EnhancedMapModSystem.IsEntityForgotten(___entity);
    }

    // Mobs Radar replaces the marker's hover text with its own; only patched when it is installed
    [HarmonyPatch]
    public static class MobsRadarHoverPatch
    {
        static readonly AccessTools.FieldRef<EntityMapComponent, Entity> EntityOf = AccessTools.FieldRefAccess<EntityMapComponent, Entity>("entity");

        static bool Prepare() => AccessTools.TypeByName("MobsRadar.RadarMapComponent") != null;
        static System.Reflection.MethodBase TargetMethod() => AccessTools.Method(AccessTools.TypeByName("MobsRadar.RadarMapComponent"), "OnMouseMove");

        public static bool Prefix(EntityMapComponent __instance) => !EnhancedMapModSystem.IsEntityForgotten(EntityOf(__instance));
    }

    // Creatures you own (a tamed elk, for example; vanilla's "Owned Creatures" layer) follow memory
    // too, judged where the creature is now if it is loaded, else where the game last knew it to be
    [HarmonyPatch(typeof(OwnedEntityMapComponent), nameof(OwnedEntityMapComponent.Render))]
    public static class OwnedCreatureRenderPatch
    {
        public static bool Prefix(EntityOwnership ___entity) => !IsForgotten(___entity);

        internal static bool IsForgotten(EntityOwnership owned)
        {
            if (owned == null) return false;
            var pos = EnhancedMapModSystem.ClientInstance?.ClientApi?.World?.GetEntityById(owned.EntityId)?.Pos ?? owned.Pos;
            return pos != null && EnhancedMapModSystem.IsPositionForgotten(pos.X, pos.Z);
        }
    }

    [HarmonyPatch(typeof(OwnedEntityMapComponent), nameof(OwnedEntityMapComponent.OnMouseMove))]
    public static class OwnedCreatureHoverPatch
    {
        public static bool Prefix(EntityOwnership ___entity) => !OwnedCreatureRenderPatch.IsForgotten(___entity);
    }

    // Prospecting readings (vanilla's ore map markers) follow memory like waypoints
    [HarmonyPatch(typeof(OreMapComponent), nameof(OreMapComponent.Render))]
    public static class OreReadingRenderPatch
    {
        public static bool Prefix(PropickReading ___reading) => ___reading?.Position == null || !EnhancedMapModSystem.IsPositionForgotten(___reading.Position.X, ___reading.Position.Z);
    }

    [HarmonyPatch(typeof(OreMapComponent), nameof(OreMapComponent.OnMouseMove))]
    public static class OreReadingHoverPatch
    {
        public static bool Prefix(PropickReading ___reading) => ___reading?.Position == null || !EnhancedMapModSystem.IsPositionForgotten(___reading.Position.X, ___reading.Position.Z);
    }

    [HarmonyPatch(typeof(OreMapComponent), nameof(OreMapComponent.OnMouseUpOnElement))]
    public static class OreReadingClickPatch
    {
        public static bool Prefix(PropickReading ___reading) => ___reading?.Position == null || !EnhancedMapModSystem.IsPositionForgotten(___reading.Position.X, ___reading.Position.Z);
    }

    // Prospect Together's colored chunk overlay: each chunk's square is hidden once the middle of
    // that chunk is forgotten. Only patched when Prospect Together is installed.
    [HarmonyPatch]
    public static class ProspectTogetherOverlayPatch
    {
        const string TypeName = "ProspectTogether.Client.ProspectorOverlayMapComponent";
        static System.Reflection.FieldInfo coordsField, xField, zField;

        static bool Prepare()
        {
            var type = AccessTools.TypeByName(TypeName);
            coordsField = type == null ? null : AccessTools.Field(type, "_chunkCoordinates");
            xField = coordsField == null ? null : AccessTools.Field(coordsField.FieldType, "X");
            zField = coordsField == null ? null : AccessTools.Field(coordsField.FieldType, "Z");
            return xField != null && zField != null;
        }

        static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            var type = AccessTools.TypeByName(TypeName);
            foreach (string name in new[] { "Render", "OnMouseMove", "OnMouseUpOnElement" })
            {
                var method = AccessTools.DeclaredMethod(type, name);
                if (method != null) yield return method;
            }
        }

        public static bool Prefix(object __instance)
        {
            object coords = coordsField.GetValue(__instance);
            int size = Vintagestory.API.Config.GlobalConstants.ChunkSize;
            double x = (int)xField.GetValue(coords) * size + size / 2.0;
            double z = (int)zField.GetValue(coords) * size + size / 2.0;
            return !EnhancedMapModSystem.IsPositionForgotten(x, z);
        }
    }

    // Gives the mod a hook on the vanilla map thread, tells it which part of the map is on screen,
    // and draws the temporal distortion. It sits directly above the terrain (below waypoints and
    // players) and shares the terrain tab, so switching terrain off switches this off with it.
    public class EnhancedMapLayer : MapLayer
    {
        public EnhancedMapLayer(Vintagestory.API.Common.ICoreAPI api, IWorldMapManager mapSink) : base(api, mapSink) { }

        public override string Title => "Memory";
        public override string LayerGroupCode => "terrain";
        public override EnumMapAppSide DataSide => EnumMapAppSide.Client;

        ChunkMapLayer chunkLayer;
        bool searched;

        public override void OnOffThreadTick(float dt)
        {
            var mod = EnhancedMapModSystem.ClientInstance;
            if (api.Side != Vintagestory.API.Common.EnumAppSide.Client || mod?.Masker == null || mod.Store == null) return;

            if (!searched && mapSink is WorldMapManager manager)
            {
                searched = true;
                foreach (var layer in manager.MapLayers)
                {
                    if (layer is ChunkMapLayer found) { chunkLayer = found; break; }
                }
                if (chunkLayer == null)
                {
                    api.Logger.Warning("[enhancedmap] The vanilla terrain map layer is missing (another mod has probably replaced it), so the map will not fade. Waypoints still follow your memory.");
                }
            }

            mod.Masker.OffThreadTick(dt, mapSink.IsOpened, chunkLayer);
            mod.Drawer?.OffThreadTick(dt, chunkLayer, mapSink);
        }

        public override void Render(GuiElementMap mapElem, float dt)
        {
            var mod = EnhancedMapModSystem.ClientInstance;
            mod?.Masker?.SetView(mapElem.CurrentBlockViewBounds);
            if (Active) mod?.Storm?.Render(mapElem, dt);
        }
    }

    // Server: a player reads a location map or a lore letter (both are ItemLocatorMap). Vanilla
    // works out the marker's position and adds the waypoint (or says it's already marked); this
    // works out the same position the same way and tells the player's Enhanced Map to remember the
    // area around it, every time the map is read.
    [HarmonyPatch(typeof(ItemLocatorMap), nameof(ItemLocatorMap.OnHeldInteractStart))]
    public static class LocatorMapReadPatch
    {
        static readonly AccessTools.FieldRef<ItemLocatorMap, LocatorProps> Props = AccessTools.FieldRefAccess<ItemLocatorMap, LocatorProps>("props");
        static readonly AccessTools.FieldRef<ItemLocatorMap, GenStoryStructures> Story = AccessTools.FieldRefAccess<ItemLocatorMap, GenStoryStructures>("storyStructures");
        static readonly System.Reflection.MethodInfo StructureCenter = AccessTools.Method(typeof(ItemLocatorMap), "getStructureCenter");

        public static void Postfix(ItemLocatorMap __instance, ItemSlot slot, EntityAgent byEntity, bool firstEvent)
        {
            var mod = EnhancedMapModSystem.ServerInstance;
            if (mod == null || !firstEvent || slot?.Itemstack == null) return;
            if ((byEntity as EntityPlayer)?.Player is not IServerPlayer player) return;
            if (!byEntity.World.Config.GetBool("allowMap", true)) return;

            try
            {
                Vec3d marker = MarkerPosition(__instance, slot.Itemstack.Attributes);
                if (marker != null) mod.SendRecall(player, marker);
            }
            catch (System.Exception e)
            {
                byEntity.World.Logger.Warning("[enhancedmap] Could not work out a location map's marker (the game's map code may have changed): {0}", e.Message);
            }
        }

        // The same steps as vanilla's ItemLocatorMap.OnHeldInteractStart
        static Vec3d MarkerPosition(ItemLocatorMap map, ITreeAttribute attr)
        {
            LocatorProps props = Props(map);
            Vec3d pos = null;
            if (attr.HasAttribute("structureIndex") || attr.HasAttribute("positionX"))
            {
                pos = StructureCenter?.Invoke(map, new object[] { attr }) as Vec3d;
            }
            if (pos == null && props != null)
            {
                var story = Story(map)?.Structures.Get(props.SchematicCode);
                if (story != null) pos = story.CenterPos.ToVec3d().Add(0.5, 0.5, 0.5);
            }
            if (pos == null) return null;
            if (props?.Offset != null) pos.Add(props.Offset);
            pos.X += attr.GetFloat("randomX");
            pos.Z += attr.GetFloat("randomZ");
            return pos;
        }
    }
}
