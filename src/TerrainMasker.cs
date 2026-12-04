using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace EnhancedMap
{
    // Fades the vanilla terrain map by making forgotten pixels transparent, so the map's own
    // background shows through exactly as it does for land never visited.
    //
    // Every chunk picture the vanilla map is about to display passes through OnPiece (a Harmony
    // prefix on ChunkMapLayer.loadFromChunkPixels). The original picture is kept here and a faded
    // copy is displayed; the original is never changed, so the vanilla map database stays intact.
    // When a chunk's memory changes, its original is fed through vanilla again to redraw it.
    public class TerrainMasker
    {
        const int ChunkSize = 32;
        const int GridCells = 8;  // memory cells used around a chunk: 4 across it plus a margin of 2 each side
        const int GridOffset = 2;
        const int RawCells = GridCells + 2; // one more cell each side, for softening the edges

        class Piece
        {
            public int[] Original;
            public long Signature;
            public bool MissingNeighbors; // blurred without some neighbors loaded yet: redraw when they arrive
            public long DetachedAt; // when vanilla dropped the section showing it (0 while shown)
            // The last painted picture and what it was painted from, so the game handing over the same
            // picture again (it does, often, while the map is zoomed) costs nothing to show
            public long PaintedKey;
            public int[] Painted;
            public bool PaintedMissingNeighbors;
        }

        const long DetachedKeepMs = 60_000;

        readonly EnhancedMapModSystem mod;
        readonly ConcurrentDictionary<FastVec2i, Piece> pieces = new ConcurrentDictionary<FastVec2i, Piece>();
        readonly Action<ChunkMapLayer, FastVec2i, int[]> loadFromChunkPixels;

        float viewTimer, fullTimer;
        volatile bool fullScanRequested;
        int checkedChanges = -1;
        volatile bool redrawWaiting; // a neighbor arrived for a chunk blurred without it

        // The part of the map on screen, in chunks, set by the main thread while the map is drawn
        volatile int viewX1, viewZ1, viewX2 = -1, viewZ2 = -1;

        [ThreadStatic] static float[] coverGrid;
        [ThreadStatic] static float[] rawGrid;
        [ThreadStatic] static float[] pixelCoverGrid;
        [ThreadStatic] static int[][] neighborGrid;

        // The world's main kinds of land, for the sketch a fading memory turns into
        public readonly LandPalette Palette = new LandPalette();

        public TerrainMasker(EnhancedMapModSystem mod)
        {
            this.mod = mod;
            Palette.Changed += RequestFullRedraw;
            var method = AccessTools.Method(typeof(ChunkMapLayer), "loadFromChunkPixels");
            if (method != null) loadFromChunkPixels = AccessTools.MethodDelegate<Action<ChunkMapLayer, FastVec2i, int[]>>(method);
        }

        public bool Ready => loadFromChunkPixels != null;

        // A full redraw (settings changed, colors learned) also forgets every painted picture
        public void RequestFullRedraw()
        {
            paintGeneration++;
            fullScanRequested = true;
        }
        volatile int paintGeneration;

        // Main thread
        public void SetView(Cuboidd blocks)
        {
            viewX1 = (int)Math.Floor(blocks.X1 / ChunkSize) - 1;
            viewZ1 = (int)Math.Floor(blocks.Z1 / ChunkSize) - 1;
            viewX2 = (int)Math.Floor(blocks.X2 / ChunkSize) + 1;
            viewZ2 = (int)Math.Floor(blocks.Z2 / ChunkSize) + 1;
        }

        bool InView(FastVec2i cord) => cord.X >= viewX1 && cord.X <= viewX2 && cord.Y >= viewZ1 && cord.Y <= viewZ2;

        // Whether a map was open at the last map-thread tick
        public bool MapOpen => mapOpenNow;
        volatile bool mapOpenNow;

        public bool TryGetView(out int x1, out int z1, out int x2, out int z2)
        {
            x1 = viewX1; z1 = viewZ1; x2 = viewX2; z2 = viewZ2;
            return x2 >= x1 && z2 >= z1;
        }

        // Main thread: these chunks look different now (the storm's glitches); redraw them
        public void Invalidate(IEnumerable<FastVec2i> chunks)
        {
            foreach (FastVec2i cord in chunks)
            {
                if (pieces.TryGetValue(cord, out Piece piece)) piece.Signature = long.MinValue;
            }
            redrawWaiting = true;
        }

        // Map thread. Returns the picture to display for this chunk.
        public int[] OnPiece(FastVec2i cord, int[] original)
        {
            var key = new FastVec2i(cord.X, cord.Y);
            mod.MarkExplored(cord.X, cord.Y);
            if (mod.Store == null)
            {
                // Memory not loaded yet: show it as is for now and fade it once memory is ready
                pieces[key] = new Piece { Original = original, Signature = long.MinValue };
                return original;
            }

            long signature = ReadCovers(cord.X, cord.Y, out float[] covers, out bool allClear, out bool uniform);
            // Reuse the chunk's record when there is one: writing to the shared table takes a lock,
            // reading it doesn't (most pictures arrive for chunks already recorded)
            bool arriving = !pieces.TryGetValue(key, out Piece piece);
            // A new picture (not one of ours being redrawn) teaches the palette the map's colors
            if (arriving || !ReferenceEquals(piece.Original, original)) Palette.Sample(original, mod.Store.Folder);
            if (arriving)
            {
                piece = new Piece { Original = original, Signature = signature };
                pieces[key] = piece;
                redrawWaiting = true; // newly explored land can reshape its neighbors' edges (clean vanilla map)
            }
            else
            {
                piece.Original = original;
                piece.Signature = signature;
                piece.MissingNeighbors = false;
            }
            // The storm's glitch: this chunk shows a neighbor's land instead (faded as this chunk is)
            int[] source = original;
            StormGlitch.State glitch = mod.Glitch?.Current;
            if (glitch != null && glitch.Displaced.TryGetValue(key, out FastVec2i from) && pieces.TryGetValue(from, out Piece other)
                && other.Original != null && other.Original.Length == original.Length)
            {
                source = other.Original;
                allClear = false; // never hand vanilla the neighbor's own array
            }
            int[] shown = Fade(cord, source, covers, allClear, uniform, piece, signature);

            // Neighbors that were blurred without this chunk get redrawn now that it is here, so no
            // hard edge stays along their shared border
            if (arriving)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if ((dx != 0 || dz != 0) && pieces.TryGetValue(new FastVec2i(cord.X + dx, cord.Y + dz), out Piece near) && near.MissingNeighbors)
                        {
                            near.Signature = long.MinValue;
                            redrawWaiting = true;
                        }
                    }
                }
            }
            return shown;
        }

        int[] Fade(FastVec2i cord, int[] original, float[] covers, bool allClear, bool uniform, Piece piece, long signature)
        {
            if (allClear) return original;

            int[] faded = new int[original.Length];

            // Fully forgotten: nothing left to paint
            if (uniform && covers[0] >= 1)
            {
                for (int i = 0; i < original.Length; i++) faded[i] = original[i] & 0x00FFFFFF;
                return faded;
            }

            // Painted before from the same pictures, memory and colors: show that again
            long key = PaintKey(cord, original, signature);
            if (piece.Painted != null && piece.PaintedKey == key)
            {
                piece.MissingNeighbors = piece.PaintedMissingNeighbors;
                Array.Copy(piece.Painted, faded, faded.Length);
                return faded;
            }

            float rough = mod.Config.EdgeRoughness;
            int baseX = cord.X * ChunkSize, baseZ = cord.Y * ChunkSize;
            // World position of the center of the first memory cell in the grid
            float gridOriginX = (cord.X * 4 - GridOffset) * MemoryStore.CellSize + MemoryStore.CellSize / 2f;
            float gridOriginZ = (cord.Y * 4 - GridOffset) * MemoryStore.CellSize + MemoryStore.CellSize / 2f;

            float[] pixelCover = pixelCoverGrid ??= new float[ChunkSize * ChunkSize];
            bool anyFading = false;

            for (int lz = 0; lz < ChunkSize; lz++)
            {
                for (int lx = 0; lx < ChunkSize; lx++)
                {
                    int x = baseX + lx, z = baseZ + lz;
                    float cover;

                    if (uniform)
                    {
                        cover = covers[0];
                    }
                    else
                    {
                        // Push the sample point around with noise so edges come out ragged and natural
                        float wx = x + 0.5f + Warp(x, z, 11, rough);
                        float wz = z + 0.5f + Warp(x, z, 23, rough);

                        float gx = GameMath.Clamp((wx - gridOriginX) / MemoryStore.CellSize, 0, GridCells - 1.001f);
                        float gz = GameMath.Clamp((wz - gridOriginZ) / MemoryStore.CellSize, 0, GridCells - 1.001f);
                        int ix = (int)gx, iz = (int)gz;
                        float fx = gx - ix, fz = gz - iz;

                        int i0 = iz * GridCells + ix;
                        float top = covers[i0] + (covers[i0 + 1] - covers[i0]) * fx;
                        float bottom = covers[i0 + GridCells] + (covers[i0 + GridCells + 1] - covers[i0 + GridCells]) * fx;
                        cover = top + (bottom - top) * fz;
                    }

                    int index = lz * ChunkSize + lx;
                    pixelCover[index] = cover;
                    if (cover > 0.001f && cover < 0.999f) anyFading = true;
                }
            }

            if (anyFading)
            {
                // Blurring needs the neighboring chunks' pictures for a seamless edge
                int[][] neighbors = neighborGrid ??= new int[9][];
                for (int dz = -1; dz <= 1; dz++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        pieces.TryGetValue(new FastVec2i(cord.X + dx, cord.Y + dz), out Piece near);
                        neighbors[(dz + 1) * 3 + dx + 1] = near?.Original;
                        if (near == null) piece.MissingNeighbors = true;
                    }
                }
                neighbors[4] = original;
                float restAt = mod.Config.FadesToSketch() ? Math.Clamp(mod.Config.NoFadeStopsAt, 0.01f, 0.95f) : 0;
                GhostPainter.Paint(neighbors, pixelCover, Palette.Colors, faded, restAt);
                piece.Painted = (int[])faded.Clone();
                piece.PaintedKey = key;
                piece.PaintedMissingNeighbors = piece.MissingNeighbors;
                return faded;
            }

            for (int i = 0; i < original.Length; i++)
            {
                float visible = pixelCover[i] >= 0.999f ? 0 : 1;
                int sourceAlpha = (original[i] >> 24) & 0xFF;
                faded[i] = WithAlpha(original[i], (int)(sourceAlpha * visible + 0.5f));
            }

            return faded;
        }

        // Sums up everything a painted picture depends on: the chunk's picture and its neighbors' (the
        // painting reads a margin from them), the memory around it (signature) and the world's colors
        long PaintKey(FastVec2i cord, int[] source, long signature)
        {
            long h = (signature * 1000003 + Palette.Version) * 1000003 + paintGeneration;
            h = h * 1000003 + HashOf(source);
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dz == 0) continue;
                    pieces.TryGetValue(new FastVec2i(cord.X + dx, cord.Y + dz), out Piece near);
                    h = h * 1000003 + (near?.Original != null ? HashOf(near.Original) : 17);
                }
            }
            return h;
        }

        static long HashOf(int[] pixels)
        {
            long h = 1469598103934665603;
            for (int i = 0; i < pixels.Length; i++) h = (h ^ pixels[i]) * 1099511628211;
            return h;
        }

        static int WithAlpha(int pixel, int alpha) => (pixel & 0x00FFFFFF) | (GameMath.Clamp(alpha, 0, 255) << 24);

        // Reads the memory cells around a chunk and sums them up into a signature that changes
        // whenever the displayed picture would change.
        long ReadCovers(int chunkX, int chunkZ, out float[] covers, out bool allClear, out bool uniform)
        {
            covers = coverGrid ??= new float[GridCells * GridCells];
            float[] raw = rawGrid ??= new float[RawCells * RawCells];
            double now = mod.DisplayNow;
            float hoursPerDay = mod.HoursPerDay;
            int cellX0 = chunkX * 4 - GridOffset - 1, cellZ0 = chunkZ * 4 - GridOffset - 1;

            if (mod.Config.CleanVanillaMap())
            {
                RoundedExplored(chunkX, chunkZ, cellX0, cellZ0, raw);
            }
            else
            {
                for (int j = 0; j < RawCells; j++)
                {
                    for (int i = 0; i < RawCells; i++)
                    {
                        raw[j * RawCells + i] = mod.CellCover(cellX0 + i, cellZ0 + j, now, hoursPerDay);
                    }
                }
            }

            // The storm's glitches: forgotten land flickering back
            StormGlitch.State glitchState = mod.Glitch?.Current;
            if (glitchState != null && glitchState.Any) mod.Glitch.AdjustCovers(glitchState, raw, cellX0, cellZ0, RawCells);

            // Soften: each cell blends with its neighbors, so memory edges feather out like fog
            for (int j = 0; j < GridCells; j++)
            {
                for (int i = 0; i < GridCells; i++)
                {
                    float sum = 0;
                    for (int dj = 0; dj < 3; dj++)
                    {
                        int row = (j + dj) * RawCells + i;
                        float weight = dj == 1 ? 2 : 1;
                        sum += weight * (raw[row] + 2 * raw[row + 1] + raw[row + 2]);
                    }
                    covers[j * GridCells + i] = sum / 16;
                }
            }

            // Covers move in steps of 1/32 so that a slowly fading memory redraws now and then, not constantly
            unchecked
            {
                long signature = (long)14695981039346656037UL;
                allClear = true;
                uniform = true;
                for (int i = 0; i < covers.Length; i++)
                {
                    int step = (int)(covers[i] * 32 + 0.5f);
                    covers[i] = step / 32f;
                    if (step != 0) allClear = false;
                    if (covers[i] != covers[0]) uniform = false;
                    signature = (signature ^ step) * 1099511628211L;
                }

                return signature;
            }
        }

        // "Off - smooth edges only": what the game has a picture of shows, but the outline is rounded
        // instead of following chunk squares. Each cell looks at how much of the land within
        // RoundRadius blocks around it is explored (nearer chunks counting more). The outline has to
        // sit just inside the explored land, where that share is still high: nothing past the
        // pictures can be shown, so a line drawn outside them leaves the chunk steps visible. Inside,
        // it trims the stair-step corners into curves, at the cost of a little edge land.
        const float RoundRadius = 80;
        const float HoleRadius = 44;
        const int RoundWindow = 4; // chunks each side of this chunk that can reach a cell's radius
        [ThreadStatic] static bool[] exploredWindow;

        void RoundedExplored(int chunkX, int chunkZ, int cellX0, int cellZ0, float[] raw)
        {
            const int side = RoundWindow * 2 + 1;
            bool[] window = exploredWindow ??= new bool[side * side];
            for (int dz = 0; dz < side; dz++)
                for (int dx = 0; dx < side; dx++)
                    window[dz * side + dx] = mod.Explored.ContainsKey(EnhancedMapModSystem.ChunkKey(chunkX - RoundWindow + dx, chunkZ - RoundWindow + dz));

            for (int j = 0; j < RawCells; j++)
            {
                for (int i = 0; i < RawCells; i++)
                {
                    // Cell center in blocks
                    float cx = (cellX0 + i) * MemoryStore.CellSize + MemoryStore.CellSize / 2f;
                    float cz = (cellZ0 + j) * MemoryStore.CellSize + MemoryStore.CellSize / 2f;
                    float sum = 0, total = 0, nearSum = 0, nearTotal = 0;
                    for (int dz = 0; dz < side; dz++)
                    {
                        float kz = (chunkZ - RoundWindow + dz) * ChunkSize + ChunkSize / 2f - cz;
                        for (int dx = 0; dx < side; dx++)
                        {
                            float kx = (chunkX - RoundWindow + dx) * ChunkSize + ChunkSize / 2f - cx;
                            float d = (float)Math.Sqrt(kx * kx + kz * kz);
                            bool explored = window[dz * side + dx];
                            float w = 1 - d / RoundRadius;
                            if (w > 0)
                            {
                                total += w;
                                if (explored) sum += w;
                            }
                            // Close by: a lone missing chunk inside explored land
                            float nw = 1 - d / HoleRadius;
                            if (nw > 0)
                            {
                                nearTotal += nw;
                                if (explored) nearSum += nw;
                            }
                        }
                    }
                    float share = total > 0 ? sum / total : 0;
                    float nearShare = nearTotal > 0 ? nearSum / nearTotal : 0;
                    float outline = 1 - SmoothStep(0.62f, 0.88f, share);
                    // Land next to a missing chunk fades into it, so the hole is a soft, round patch
                    // rather than a dark square
                    float hole = 1 - SmoothStep(0.70f, 0.97f, nearShare);
                    raw[j * RawCells + i] = Math.Max(outline, hole);
                }
            }
        }

        // Map thread, every 20 ms. Redraws chunks whose memory changed since they were drawn.
        public void OffThreadTick(float dt, bool mapOpen, ChunkMapLayer chunkLayer)
        {
            viewTimer += dt;
            fullTimer += dt;
            mapOpenNow = mapOpen;
            if (!mapOpen || chunkLayer == null || loadFromChunkPixels == null) return;

            if (fullScanRequested || fullTimer >= 5)
            {
                fullTimer = 0;
                viewTimer = 0;
                if (fullScanRequested)
                {
                    // Settings or colors changed: every picture may look different even where memory
                    // didn't change (No Fade's brightness, for one), so all of them are redrawn. Ones
                    // off the map now are redrawn when they are next shown.
                    fullScanRequested = false;
                    foreach (var pair in pieces) pair.Value.Signature = long.MinValue;
                }
                foreach (var pair in pieces) Refresh(pair.Key, pair.Value, chunkLayer);
            }
            else if (viewTimer >= 0.1f)
            {
                // What is on screen: where seeing changes things. Skipped while nothing that could
                // change the map's look was written since the last check.
                viewTimer = 0;
                int changes = mod.Store?.VisibleChanges ?? 0;
                if (changes == checkedChanges && !redrawWaiting) return;
                checkedChanges = changes;
                redrawWaiting = false;
                foreach (var pair in pieces)
                {
                    if (InView(pair.Key)) Refresh(pair.Key, pair.Value, chunkLayer);
                }
            }
        }

        void Refresh(FastVec2i cord, Piece piece, ChunkMapLayer chunkLayer)
        {
            long detached = piece.DetachedAt;
            if (detached != 0)
            {
                // Not on the map now: keep it a while in case it is drawn again, then let it go
                if (Environment.TickCount64 - detached > DetachedKeepMs) pieces.TryRemove(cord, out _);
                return;
            }

            long signature = ReadCovers(cord.X, cord.Y, out _, out _, out _);
            if (signature == piece.Signature) return;

            // Goes through the Harmony prefix again, which fades it with the current memory
            loadFromChunkPixels(chunkLayer, cord, piece.Original);
        }

        // Main thread: the vanilla map dropped the textures of a 3 by 3 chunk block. The records are
        // only marked, not removed: a picture already on its way may still be drawn into a new block,
        // and without its record it could never be redrawn (it stayed as it was faded, for good: a
        // see-through square seen in 1.8.2). Drawing it again clears the mark.
        public void OnComponentDisposed(FastVec2i baseChunk)
        {
            long now = Environment.TickCount64;
            for (int dz = 0; dz < MultiChunkMapComponent.ChunkLen; dz++)
            {
                for (int dx = 0; dx < MultiChunkMapComponent.ChunkLen; dx++)
                {
                    if (pieces.TryGetValue(new FastVec2i(baseChunk.X + dx, baseChunk.Y + dz), out Piece piece)) piece.DetachedAt = now;
                }
            }
        }

        // Main thread: vanilla is putting this chunk's picture on the map. One that is still waiting
        // for a redraw (a full redraw while it was off the map) gets it on the next check.
        public void OnChunkShown(int chunkX, int chunkZ)
        {
            if (pieces.TryGetValue(new FastVec2i(chunkX, chunkZ), out Piece piece))
            {
                piece.DetachedAt = 0;
                if (piece.Signature == long.MinValue) redrawWaiting = true;
            }
        }

        // Noise, tied to world position so the pattern never shimmers as you move

        internal static float Warp(int x, int z, int seed, float amplitude)
        {
            float large = ValueNoise(x / 24f, z / 24f, seed) - 0.5f;
            float small = ValueNoise(x / 9f, z / 9f, seed + 101) - 0.5f;
            return (large * 2 + small * 0.66f) * amplitude;
        }

        internal static float SmoothStep(float edge0, float edge1, float x)
        {
            float t = GameMath.Clamp((x - edge0) / (edge1 - edge0), 0, 1);
            return t * t * (3 - 2 * t);
        }

        internal static float ValueNoise(float x, float z, int seed)
        {
            int x0 = (int)Math.Floor(x), z0 = (int)Math.Floor(z);
            float fx = x - x0, fz = z - z0;
            fx = fx * fx * (3 - 2 * fx);
            fz = fz * fz * (3 - 2 * fz);

            float a = Hash(x0, z0, seed), b = Hash(x0 + 1, z0, seed);
            float c = Hash(x0, z0 + 1, seed), d = Hash(x0 + 1, z0 + 1, seed);
            float top = a + (b - a) * fx;
            float bottom = c + (d - c) * fx;
            return top + (bottom - top) * fz;
        }

        internal static float Hash(int x, int z, int seed)
        {
            unchecked
            {
                uint h = (uint)(x * 374761393 + z * 668265263 + seed * 1442695041);
                h = (h ^ (h >> 13)) * 1274126177u;
                h ^= h >> 16;
                return (h & 0xFFFFFF) / 16777215f;
            }
        }
    }
}
