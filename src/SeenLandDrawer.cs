using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace EnhancedMap
{
    // Vanilla only draws land onto the map while the big map or the minimap is open, and only the
    // part on screen. Land seen with every map closed (or beyond the minimap's edge) never got a
    // picture, so there was nothing to remember. This draws what you see into the vanilla map
    // database, with vanilla's own drawing code, whether a map is open or not. Vanilla shows those
    // pictures as usual when the map is opened over them. Vanilla also keeps the pictures it has
    // shown for 30 seconds after they leave the screen and reuses them unchecked, so a redrawn
    // chunk it still holds is handed to it as well.
    public class SeenLandDrawer
    {
        const int ChunkSize = GlobalConstants.ChunkSize;
        const int DrawsPerPass = 16;
        const float PassSeconds = 0.1f;
        const float SaveSeconds = 2;

        static readonly AccessTools.FieldRef<ChunkMapLayer, MapDB> MapDbOf = AccessTools.FieldRefAccess<ChunkMapLayer, MapDB>("mapdb");
        static readonly AccessTools.FieldRef<ChunkMapLayer, ConcurrentDictionary<FastVec2i, MultiChunkMapComponent>> ShownOf =
            AccessTools.FieldRefAccess<ChunkMapLayer, ConcurrentDictionary<FastVec2i, MultiChunkMapComponent>>("loadedMapData");
        static readonly Action<ChunkMapLayer, FastVec2i, int[]> LoadFromChunkPixels =
            AccessTools.MethodDelegate<Action<ChunkMapLayer, FastVec2i, int[]>>(AccessTools.Method(typeof(ChunkMapLayer), "loadFromChunkPixels"));

        readonly ICoreClientAPI capi;
        readonly EnhancedMapModSystem mod;
        readonly object sync = new object();

        // Chunk columns drawn since they last loaded or changed, and those waiting to be drawn
        readonly HashSet<FastVec2i> drawn = new HashSet<FastVec2i>();
        // Chunk columns whose blocks changed (not merely loaded) since they were last drawn
        readonly HashSet<FastVec2i> changed = new HashSet<FastVec2i>();
        // Chunk columns seen before they had finished loading (flying fast, for example): drawn as
        // soon as they arrive, rather than only if they happen to be seen again
        readonly HashSet<FastVec2i> pending = new HashSet<FastVec2i>();
        readonly HashSet<FastVec2i> queuedSet = new HashSet<FastVec2i>();
        readonly Queue<FastVec2i> queue = new Queue<FastVec2i>();
        // Chunk columns beside land you saw, not seen themselves (yet): drawn as well, so the seen land's edge can fade
        // into them instead of stopping at the chunk's border
        readonly HashSet<FastVec2i> beside = new HashSet<FastVec2i>();

        readonly Dictionary<FastVec2i, MapPieceDB> toSave = new Dictionary<FastVec2i, MapPieceDB>();
        float passTimer, saveTimer;
        volatile bool colorAccurate; // the world's own setting
        volatile bool worldKnown;

        // Whether map pictures are drawn in full color right now
        public bool FullColor => mod.Recolor.FullColor(colorAccurate);

        // The whole map was drawn again in other colors: land in view gets a fresh picture when next seen
        public void OnRecolored()
        {
            lock (sync) drawn.Clear();
        }

        // Land on the map in the other colors than those shown now: drawn again while it's loaded, nearest first
        const float RecolorSeconds = 1;
        readonly HashSet<FastVec2i> recolor = new HashSet<FastVec2i>();
        readonly HashSet<FastVec2i> recolored = new HashSet<FastVec2i>(); // tried once per choice
        bool recoloredTo;
        float recolorTimer;

        public int DrawnThisSession { get; private set; }

        public SeenLandDrawer(ICoreClientAPI capi, EnhancedMapModSystem mod)
        {
            this.capi = capi;
            this.mod = mod;
            capi.Event.ChunkDirty += OnChunkDirty;
        }

        // Main thread, after the game world is ready
        public void OnWorldReady(string memoryFolder, string mapPath)
        {
            string[] privileges = capi.World.Player?.Privileges ?? Array.Empty<string>();
            colorAccurate = capi.World.Config.GetAsBool("colorAccurateWorldmap", false) || Array.IndexOf(privileges, "colorAccurateWorldmap") >= 0;
            mod.Recolor.OnWorldReady(colorAccurate, memoryFolder, mapPath);
            worldKnown = true;
        }

        // Main thread: every chunk column touching the circle you see is drawn once, then again
        // only after it changes or reloads
        public void QueueSeen(double x, double z, float radius)
        {
            if (!mod.Config.DrawSeenLand) return;

            int minX = (int)Math.Floor((x - radius) / ChunkSize), maxX = (int)Math.Floor((x + radius) / ChunkSize);
            int minZ = (int)Math.Floor((z - radius) / ChunkSize), maxZ = (int)Math.Floor((z + radius) / ChunkSize);
            double radiusSq = (double)radius * radius;

            lock (sync)
            {
                for (int cz = minZ; cz <= maxZ; cz++)
                {
                    for (int cx = minX; cx <= maxX; cx++)
                    {
                        // Distance from you to the nearest point of the chunk
                        double dx = Math.Max(0, Math.Max(cx * ChunkSize - x, x - (cx + 1) * ChunkSize));
                        double dz = Math.Max(0, Math.Max(cz * ChunkSize - z, z - (cz + 1) * ChunkSize));
                        if (dx * dx + dz * dz > radiusSq) continue;

                        var cord = new FastVec2i(cx, cz);
                        if (beside.Remove(cord) && drawn.Contains(cord)) QueueBeside(cord);
                        if (drawn.Contains(cord) || !queuedSet.Add(cord)) continue;
                        queue.Enqueue(cord);
                    }
                }
            }
        }

        // Main thread: these chunk columns had land in view (line of sight decides which); each is
        // drawn once, then again only after it changes or reloads
        public void QueueChunks(IEnumerable<long> chunkKeys)
        {
            if (!mod.Config.DrawSeenLand) return;
            lock (sync)
            {
                foreach (long key in chunkKeys)
                {
                    var cord = new FastVec2i((int)(key >> 32), (int)key);
                    if (beside.Remove(cord) && drawn.Contains(cord)) QueueBeside(cord);
                    if (drawn.Contains(cord) || !queuedSet.Add(cord)) continue;
                    queue.Enqueue(cord);
                }
            }
        }

        // A chunk was loaded or changed (a block placed or broken): draw it again next time it is seen
        void OnChunkDirty(Vec3i chunkCoord, IWorldChunk chunk, EnumChunkDirtyReason reason)
        {
            var cord = new FastVec2i(chunkCoord.X, chunkCoord.Z);
            lock (sync)
            {
                drawn.Remove(cord);
                if (reason == EnumChunkDirtyReason.MarkedDirty)
                {
                    changed.Add(cord);
                    mod.Recolor?.OnBlocksChanged(cord);
                }
                else if (pending.Remove(cord) && queuedSet.Add(cord)) queue.Enqueue(cord);
            }
        }

        // Map thread, the same thread vanilla draws and saves its own map pictures on
        public void OffThreadTick(float dt, ChunkMapLayer chunkLayer, IWorldMapManager mapSink)
        {
            if (chunkLayer == null || mapSink.IsShuttingDown) return;

            mod.Recolor?.OffThreadTick(chunkLayer);
            mod.Ground?.OffThreadTick();
            passTimer += dt;
            saveTimer += dt;
            recolorTimer += dt;
            if (recolorTimer >= RecolorSeconds)
            {
                recolorTimer = 0;
                QueueRecolor();
            }
            if (passTimer >= PassSeconds)
            {
                passTimer = 0;
                DrawSome(chunkLayer);
            }
            if (saveTimer >= SaveSeconds)
            {
                saveTimer = 0;
                Save(chunkLayer);
            }
        }

        void QueueRecolor()
        {
            if (!worldKnown || mod.Masker == null || mod.Store == null) return;
            bool full = FullColor;
            if (full != recoloredTo)
            {
                recoloredTo = full;
                recolored.Clear();
                lock (sync) drawn.Clear(); // land off the map is drawn again when next seen
            }
            List<FastVec2i> wrong = mod.Masker.PiecesIn(brown: full);
            if (wrong == null) return;
            wrong.RemoveAll(cord => recolored.Contains(cord) || capi.World.BlockAccessor.GetMapChunk(cord.X, cord.Y) == null);
            if (wrong.Count == 0) return;
            int px = mod.PlayerChunkX, pz = mod.PlayerChunkZ;
            wrong.Sort((a, b) => Far(a).CompareTo(Far(b)));
            long Far(FastVec2i c) => (long)(c.X - px) * (c.X - px) + (long)(c.Y - pz) * (c.Y - pz);
            lock (sync)
            {
                foreach (FastVec2i cord in wrong)
                {
                    recolored.Add(cord);
                    recolor.Add(cord);
                    if (queuedSet.Add(cord)) queue.Enqueue(cord);
                }
            }
        }

        void DrawSome(ChunkMapLayer chunkLayer)
        {
            for (int i = 0; i < DrawsPerPass; i++)
            {
                FastVec2i cord;
                lock (sync)
                {
                    if (queue.Count == 0) return;
                    cord = queue.Dequeue();
                    queuedSet.Remove(cord);
                }

                IMapChunk mapChunk = capi.World.BlockAccessor.GetMapChunk(cord.X, cord.Y);
                int[] pixels = mapChunk == null ? null : chunkLayer.GenerateChunkImage(cord, mapChunk, colorAccurate);
                if (pixels == null)
                {
                    // Not loaded, or not fully arrived from the server yet: drawn when it arrives
                    if (capi.World.BlockAccessor.IsValidPos(new BlockPos(cord.X * ChunkSize, 1, cord.Y * ChunkSize, 0)))
                    {
                        lock (sync) pending.Add(cord);
                    }
                    continue;
                }

                bool blocksChanged, recoloring;
                lock (sync)
                {
                    drawn.Add(cord);
                    if (!beside.Contains(cord)) QueueBeside(cord);
                    pending.Remove(cord);
                    blocksChanged = changed.Remove(cord);
                    recoloring = recolor.Remove(cord);
                    toSave[cord] = new MapPieceDB { Pixels = pixels };
                }
                DrawnThisSession++;
                mod.MarkExplored(cord.X, cord.Y);
                // The ground's height and kinds of land too, for the fantasy map (again after blocks change)
                if (mod.Heights != null && mod.RecordsLand && (blocksChanged || mod.Heights.NeedsCapture(cord.X, cord.Y)) && mod.Heights.Capture(capi, cord.X, cord.Y) && mod.Config.NeedsLand())
                    mod.Masker?.InvalidateAround(cord);

                // Its blocks (or the map's colors) changed and vanilla's display still holds the older picture: replace it
                // (this passes through the fading like any picture vanilla loads). A chunk that only
                // loaded is left to vanilla, which draws it itself when it is on screen.
                if ((blocksChanged || recoloring) && IsShown(chunkLayer, cord)) LoadFromChunkPixels(chunkLayer, cord, pixels);
            }
        }

        // (holding sync)
        void QueueBeside(FastVec2i cord)
        {
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    var near = new FastVec2i(cord.X + dx, cord.Y + dz);
                    if (mod.Explored.ContainsKey(EnhancedMapModSystem.ChunkKey(near.X, near.Y)) || drawn.Contains(near) || !queuedSet.Add(near)) continue;
                    beside.Add(near);
                    queue.Enqueue(near);
                }
            }
        }

        static bool IsShown(ChunkMapLayer chunkLayer, FastVec2i cord)
        {
            int len = MultiChunkMapComponent.ChunkLen;
            var shown = ShownOf(chunkLayer);
            return shown != null
                && shown.TryGetValue(new FastVec2i(cord.X / len, cord.Y / len), out var section)
                && section.IsChunkSet(cord.X % len, cord.Y % len);
        }

        // Also called from vanilla's shutdown, just before it closes its map database
        public void Save(ChunkMapLayer chunkLayer)
        {
            Dictionary<FastVec2i, MapPieceDB> batch;
            lock (sync)
            {
                if (toSave.Count == 0) return;
                batch = new Dictionary<FastVec2i, MapPieceDB>(toSave);
                toSave.Clear();
            }

            try
            {
                MapDbOf(chunkLayer)?.SetMapPieces(batch);
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[enhancedmap] Could not save {0} map pictures of land you saw: {1}", batch.Count, e.Message);
            }
        }

        public void Dispose()
        {
            capi.Event.ChunkDirty -= OnChunkDirty;
        }
    }
}
