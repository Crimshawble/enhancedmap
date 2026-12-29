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
        // (false: the picture is being painted, and comes through here again when it's ready)
        public static bool Prefix(ChunkMapLayer __instance, FastVec2i cord, ref int[] pixels)
        {
            var mod = EnhancedMapModSystem.ClientInstance;
            if (mod?.Masker == null || pixels == null || TerrainMasker.Delivering) return true;
            try
            {
                int[] shown = mod.Masker.OnPiece(__instance, cord, pixels);
                if (shown == null) return false;
                pixels = shown;
            }
            catch (System.Exception e) { Faults.Report(mod.ClientApi?.Logger, "fading the map", e); }
            return true;
        }
    }

    // Other mods' map layers can be built from sections of their own kind: those are theirs, not the terrain's
    static class Terrain
    {
        public static bool Is(MultiChunkMapComponent section) => section.GetType() == typeof(MultiChunkMapComponent);
    }

    // Keeps every chunk picture a section (3 by 3 chunks) holds, so the whole section can be put together again when
    // one changes: a picture that became more transparent (a memory fading) can't be drawn over the old one, which
    // would show through.
    [HarmonyPatch(typeof(MultiChunkMapComponent), nameof(MultiChunkMapComponent.setChunk))]
    public static class MultiChunkSetChunkPatch
    {
        internal class Slots
        {
            public readonly int[][] Pixels = new int[MultiChunkMapComponent.ChunkLen * MultiChunkMapComponent.ChunkLen][];
            public bool Waiting; // changed since it was last sent to the graphics card
        }

        internal static readonly ConditionalWeakTable<MultiChunkMapComponent, Slots> Current = new ConditionalWeakTable<MultiChunkMapComponent, Slots>();

        public static void Prefix(MultiChunkMapComponent __instance, int dx, int dz, int[] pixels)
        {
            if (EnhancedMapModSystem.ClientInstance == null || !Terrain.Is(__instance)) return;
            if (dx < 0 || dx >= MultiChunkMapComponent.ChunkLen || dz < 0 || dz >= MultiChunkMapComponent.ChunkLen) return;
            EnhancedMapModSystem.ClientInstance.Masker?.OnChunkShown(__instance.chunkCoord.X + dx, __instance.chunkCoord.Y + dz);
            Slots slots = Current.GetValue(__instance, _ => new Slots());
            int i = dz * MultiChunkMapComponent.ChunkLen + dx;
            slots.Pixels[i] = pixels;
        }
    }

    // The game puts a section (3 by 3 chunks) together on the graphics card: for every changed chunk it uploads the
    // chunk's picture, switches to a framebuffer on the section's texture, draws the chunk into it and switches back.
    // Those switches make the graphics driver wait: zooming the big map, they were a tenth of the main thread's time and
    // most of the freezes. All of a section's pictures are kept here anyway (a faded picture can't just be drawn over
    // the old one, which would show through), so the section is put together in memory and sent once. The result is
    // the same, pixel for pixel: each chunk lands at its place unblended, all but fully see-through pixels dropped.
    // It's sent when the section is next drawn, not at once: while a map loads in, a section changes many times over,
    // and hundreds change together. So each is sent once for several changes, only if it's on screen, and only a few
    // milliseconds' worth a frame (opening a zoomed-out map froze for up to 0.4 seconds before).
    [HarmonyPatch(typeof(MultiChunkMapComponent), nameof(MultiChunkMapComponent.FinishSetChunks))]
    public static class MultiChunkFinishPatch
    {
        const int Len = MultiChunkMapComponent.ChunkLen, Chunk = 32, SectionSize = Len * Chunk;
        static readonly int[] section = new int[SectionSize * SectionSize]; // (main thread only)

        public static bool Prefix(MultiChunkMapComponent __instance, ref int[][] ___pixelsToSet, ICoreClientAPI ___capi)
        {
            if (EnhancedMapModSystem.ClientInstance == null || ___pixelsToSet == null || !Terrain.Is(__instance)) return true;
            if (!MultiChunkSetChunkPatch.Current.TryGetValue(__instance, out var slots)) return true;

            ___pixelsToSet = null;
            // (an empty texture until it's sent; the game can draw and dispose of the section only if it has one)
            if (__instance.Texture == null || __instance.Texture.Disposed) __instance.Texture = new LoadedTexture(___capi, 0, SectionSize, SectionSize);
            slots.Waiting = true;
            if (!MultiChunkRenderPatch.Drawing) Send(__instance, slots, ___capi); // (nothing would send it later)
            return false;
        }

        const double BudgetMs = 4;
        static long budgetFrame = -1, spent;

        // Before a section on screen is drawn: sends it if it changed. True if there's something to draw.
        public static bool Ready(MultiChunkMapComponent component, EnhancedMapModSystem mod, bool atOnce)
        {
            if (!MultiChunkSetChunkPatch.Current.TryGetValue(component, out var slots) || !slots.Waiting) return true;
            if (component.Texture == null || component.Texture.Disposed) return false; // (thrown away before it was sent)
            long frame = mod.Storm?.FrameNumber ?? -1;
            if (frame != budgetFrame || frame < 0) { budgetFrame = frame; spent = 0; }
            if (atOnce || spent * 1000.0 / System.Diagnostics.Stopwatch.Frequency < BudgetMs)
            {
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                Send(component, slots, mod.ClientApi);
                spent += System.Diagnostics.Stopwatch.GetTimestamp() - start;
            }
            return component.Texture.TextureId != 0;
        }

        static void Send(MultiChunkMapComponent component, MultiChunkSetChunkPatch.Slots slots, ICoreClientAPI capi)
        {
            slots.Waiting = false;
            Join(slots.Pixels, section);
            LoadedTexture texture = component.Texture;
            // (an existing texture is updated in place: deleting one the graphics card may still be drawing stalls too)
            SectionTexture.Send(capi, section, SectionSize, ref texture);
            component.Texture = texture;
        }

        // Puts up to nine chunk pictures into one section picture
        public static void Join(int[][] chunks, int[] into)
        {
            for (int i = 0; i < chunks.Length; i++)
            {
                int[] from = chunks[i];
                int at = i / Len * Chunk * SectionSize + i % Len * Chunk;
                for (int row = 0; row < Chunk; row++, at += SectionSize)
                {
                    if (from == null || from.Length < Chunk * Chunk)
                    {
                        System.Array.Clear(into, at, Chunk);
                        continue;
                    }
                    for (int col = 0; col < Chunk; col++)
                    {
                        int color = from[row * Chunk + col];
                        into[at + col] = (uint)color >> 24 <= 1 ? 0 : color; // (the game drops alpha up to 0.005)
                    }
                }
            }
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
        // Whether this is drawing the sections (MultiChunkFinishPatch leaves changed ones for it to send)
        public static bool Drawing { get; private set; }

        public static bool Prefix(MultiChunkMapComponent __instance, GuiElementMap map)
        {
            var mod = EnhancedMapModSystem.ClientInstance;
            if (mod?.ClientApi == null) return true;
            Drawing = true;
            bool terrain = Terrain.Is(__instance);
            if (mod.Storm != null && StormEffect.WarpLevel > 0)
            {
                // (a storm's changes show at once: they last only moments)
                if (terrain && !MultiChunkFinishPatch.Ready(__instance, mod, true)) return false;
                try { return mod.Storm.RenderSection(__instance, map); }
                catch (System.Exception e)
                {
                    Faults.Report(mod.ClientApi?.Logger, "bending the map in a storm", e);
                    return true;
                }
            }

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
            if (terrain && !MultiChunkFinishPatch.Ready(__instance, mod, false)) return false;
            texture = __instance.Texture;
            Draw(mod, map, terrain, texture.TextureId, x0, y0, x1 - x0, y1 - y0, __instance.renderZ);
            return false;
        }

        // The game sets all of its shader's values, and the matrices, for each picture it draws. A zoomed-out map shows
        // hundreds of sections, one after another, so only the first goes the game's way; for the rest only what differs is
        // set: which picture, and where.
        static GuiElementMap setUpFor;
        static long setUpFrame = -1;
        static MeshRef quad;
        static readonly float[] view = new float[16], place = new float[16];

        static void Draw(EnhancedMapModSystem mod, GuiElementMap map, bool terrain, int textureId, float x, float y, float width, float height, float z)
        {
            IRenderAPI render = mod.ClientApi.Render;
            long frame = mod.Storm?.FrameNumber ?? -1;
            if (!terrain || frame < 0 || setUpFrame != frame || !ReferenceEquals(setUpFor, map))
            {
                render.Render2DTexture(textureId, x, y, width, height, z);
                if (!terrain || frame < 0) { setUpFor = null; return; }
                quad ??= render.UploadMesh(QuadMeshUtil.GetQuad());
                Array.Copy(render.CurrentModelviewMatrix, view, 16);
                setUpFor = map;
                setUpFrame = frame;
                return;
            }
            IShaderProgram gui = render.GetEngineShader(EnumShaderProgram.Gui);
            gui.BindTexture2D("tex2d", textureId, 0);
            Place(view, x, y, width, height, z, place);
            gui.UniformMatrix("modelViewMatrix", place);
            render.RenderMesh(quad);
        }

        // Where the quad (from -1 to 1 both ways) lands: the view, moved to the picture's middle and scaled to half its size
        internal static void Place(float[] m, float x, float y, float width, float height, float z, float[] into)
        {
            float hw = width / 2, hh = height / 2, mx = x + hw, my = y + hh;
            for (int i = 0; i < 4; i++)
            {
                into[i] = m[i] * hw;
                into[4 + i] = m[4 + i] * hh;
                into[8 + i] = 0;
                into[12 + i] = m[i] * mx + m[4 + i] * my + m[8 + i] * z + m[12 + i];
            }
        }

        public static void Dispose()
        {
            quad?.Dispose();
            quad = null;
            setUpFor = null;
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
            if (Terrain.Is(__instance)) EnhancedMapModSystem.ClientInstance?.Masker?.OnComponentDisposed(__instance.chunkCoord);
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

            try { mod.Masker.OffThreadTick(dt, mapSink.IsOpened, chunkLayer); }
            catch (System.Exception e) { Faults.Report(api.Logger, "fading the map", e); }
            try { mod.Drawer?.OffThreadTick(dt, chunkLayer, mapSink); }
            catch (System.Exception e) { Faults.Report(api.Logger, "drawing the land you see", e); }
        }

        public override void Render(GuiElementMap mapElem, float dt)
        {
            var mod = EnhancedMapModSystem.ClientInstance;
            mod?.Masker?.SetView(mapElem.CurrentBlockViewBounds);
            if (!Active) return;
            mod?.Symbols?.Render(mapElem, dt);
            try { mod?.Storm?.Render(mapElem, dt); }
            catch (System.Exception e) { Faults.Report(api.Logger, "the storm on the map", e); }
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
