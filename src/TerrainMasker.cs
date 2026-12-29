using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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
        const int CleanCells = GridCells + 2; // the clean vanilla map: one more cell each side, for softening its edges
        // Everything else blends over more land: the cells of the chunks up to two away
        const int NearChunks = 2, ChunkCells = 4, Across = (NearChunks * 2 + 1) * ChunkCells, Reach = NearChunks * ChunkCells - GridOffset;

        class Piece
        {
            public int[] Original;
            public bool Brown;            // drawn in the game's brown map colors, not the blocks' real ones
            public long Signature;
            public volatile bool MissingNeighbors; // blurred without some neighbors loaded yet: redraw when they arrive
            public long DetachedAt; // when vanilla dropped the section showing it (0 while shown)
            // The last painted picture and what it was painted from, so the game handing over the same
            // picture again (it does, often, while the map is zoomed) costs nothing to show
            public long PaintedKey;
            public int[] Painted;
            public bool PaintedMissingNeighbors;
            // Pictures are painted by several threads: only the newest one asked for is shown (Turn; changed and shown under a
            // lock on the piece), and a chunk is painted by one thread at a time (Painting)
            public int Turn;
            public volatile int Done; // the turn of the picture last shown (0: none yet)
            public readonly object Painting = new object();
        }

        class PaintJob
        {
            public ChunkMapLayer Layer;
            public FastVec2i Cord, Land;
            public Piece Piece;
            public int Turn;
            public int[] Source;
            public float[] Covers, Dark;
            public bool Uniform;
            public long Signature;
        }

        // Painting faded land takes about a millisecond a chunk, and a zoomed-out map shows thousands: one after the other
        // on the map's thread, it took half a minute to fill. So a few threads of its own share the work (one on a computer with
        // four threads or fewer).
        readonly BlockingCollection<PaintJob> jobs = new BlockingCollection<PaintJob>();
        Thread[] painters;
        volatile bool disposed;
        public static int Workers => Math.Clamp(Environment.ProcessorCount / 4, 1, 4);

        // Set while a painted picture is handed to the game's map (which goes through the same hook again)
        [ThreadStatic] internal static bool Delivering;

        public void Dispose()
        {
            disposed = true;
            jobs.CompleteAdding();
        }

        void Paint()
        {
            foreach (PaintJob job in jobs.GetConsumingEnumerable())
            {
                if (disposed) return;
                Piece piece = job.Piece;
                int[] shown;
                try
                {
                    lock (piece.Painting)
                    {
                        if (Volatile.Read(ref piece.Turn) != job.Turn) continue; // (a newer one is on its way)
                        shown = Fade(job);
                    }
                }
                catch (Exception e)
                {
                    if (disposed) return;
                    Faults.Report(mod.ClientApi?.Logger, "fading the map", e);
                    shown = job.Source;
                }
                if (disposed) return;
                lock (piece)
                {
                    if (piece.Turn != job.Turn) continue;
                    if (piece.DetachedAt != 0) piece.DetachedAt = Environment.TickCount64; // (see OnPiece)
                    Delivering = true;
                    try { loadFromChunkPixels(job.Layer, job.Cord, shown); }
                    // (nothing else would catch it on this thread, and the game would close)
                    catch (Exception e) { if (!disposed) Faults.Report(mod.ClientApi?.Logger, "showing the painted map", e); }
                    finally { Delivering = false; }
                    piece.Done = job.Turn;
                }
            }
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

        [ThreadStatic] static float[] coverGrid, darkGrid;
        [ThreadStatic] static float[] rawGrid, rowGrid;
        [ThreadStatic] static float[] pixelCoverGrid, pixelDarkGrid;
        [ThreadStatic] static int[][] neighborGrid;

        public TerrainMasker(EnhancedMapModSystem mod)
        {
            this.mod = mod;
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

        // The chunks on the map drawn in brown, or those in full color; null if none
        public List<FastVec2i> PiecesIn(bool brown)
        {
            List<FastVec2i> found = null;
            foreach (var pair in pieces)
                if (pair.Value.Brown == brown && pair.Value.DetachedAt == 0) (found ??= new List<FastVec2i>()).Add(pair.Key);
            return found;
        }

        // Map thread: these chunks have new pictures (the map's colors changed). All are put in place before anything is
        // painted, since painting a chunk reads its neighbors' pictures too
        public void Replace(Dictionary<FastVec2i, int[]> pictures)
        {
            foreach (var pair in pieces)
            {
                if (!pictures.TryGetValue(pair.Key, out int[] picture)) continue;
                pair.Value.Original = picture;
                pair.Value.Brown = InkedMap.Is(picture);
            }
            RequestFullRedraw();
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

        // A chunk's ground heights and kinds of land were recorded or changed: its neighbors' painting reaches into it
        public void InvalidateAround(FastVec2i cord, bool self = true)
        {
            for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                    if ((self || dx != 0 || dz != 0) && pieces.TryGetValue(new FastVec2i(cord.X + dx, cord.Y + dz), out Piece near))
                        near.Signature = long.MinValue;
            redrawWaiting = true;
        }

        // The recorded kinds of land under a chunk and its neighbors, for the hand-drawn map; null if this
        // chunk's aren't recorded. Missing neighbors continue the chunk's own edge.
        [ThreadStatic] static byte[] kindGrid;
        [ThreadStatic] static bool[] kindPresent;
        byte[] KindsAround(FastVec2i cord)
        {
            HeightStore store = mod.Heights;
            const int per = HeightStore.PerChunk, across = 3 * per;
            byte[] grid = kindGrid ??= new byte[across * across];
            bool[] present = kindPresent ??= new bool[9];
            if (store == null || !store.ReadKinds(cord.X, cord.Y, grid, per * across + per, across)) return null;
            present[4] = true;
            for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                    if (dx != 0 || dz != 0)
                        present[(dz + 1) * 3 + dx + 1] = store.ReadKinds(cord.X + dx, cord.Y + dz, grid, (dz + 1) * per * across + (dx + 1) * per, across);
            for (int z = 0; z < across; z++)
                for (int x = 0; x < across; x++)
                    if (!present[(z / per) * 3 + x / per])
                        grid[z * across + x] = grid[Math.Clamp(z, per, 2 * per - 1) * across + Math.Clamp(x, per, 2 * per - 1)];
            return grid;
        }

        // The land a chunk's own colors are drawn from: the recorded kinds, with the ground's heights above sea level around
        // it. Where none are recorded yet, the kinds told from the game's own picture, all at the same low height; null
        // when that isn't possible either (the game's picture is then shown as it is).
        [ThreadStatic] static float[] heightGrid;
        byte[] LandFor(FastVec2i cord, int[][] neighbors, byte[] kinds, out float[] heights)
        {
            const int per = HeightStore.PerChunk, across = 3 * per;
            heights = heightGrid ??= new float[across * across];
            HeightStore store = mod.Heights;
            if (kinds == null || store == null || !store.Read(cord.X, cord.Y, heights, per * across + per, across))
            {
                kinds = kindGrid ??= new byte[across * across];
                Array.Fill(heights, 4);
                return LandColors.FromPicture(neighbors, kinds) ? kinds : null;
            }
            bool[] present = kindPresent;
            for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                    present[(dz + 1) * 3 + dx + 1] = dx == 0 && dz == 0 || store.Read(cord.X + dx, cord.Y + dz, heights, (dz + 1) * per * across + (dx + 1) * per, across);
            float sea = mod.ClientApi.World.SeaLevel;
            for (int z = 0; z < across; z++)
                for (int x = 0; x < across; x++)
                    if (present[(z / per) * 3 + x / per]) heights[z * across + x] -= sea;
            for (int z = 0; z < across; z++)
                for (int x = 0; x < across; x++)
                    if (!present[(z / per) * 3 + x / per])
                        heights[z * across + x] = heights[Math.Clamp(z, per, 2 * per - 1) * across + Math.Clamp(x, per, 2 * per - 1)];
            return kinds;
        }

        // How far above the sea the highest color is: about 70 blocks in a world 256 high, more in higher ones
        float HeightReach => Math.Max(30, (mod.ClientApi.World.BlockAccessor.MapSizeY - mod.ClientApi.World.SeaLevel) * 0.48f);

        // Map thread. Returns the picture to display for this chunk, or null if it's being painted: it's then shown when ready.
        public int[] OnPiece(ChunkMapLayer layer, FastVec2i cord, int[] original)
        {
            var key = new FastVec2i(cord.X, cord.Y);
            mod.MarkExplored(cord.X, cord.Y);
            if (mod.Store == null)
            {
                // Memory not loaded yet: show it as is for now and fade it once memory is ready
                pieces[key] = new Piece { Original = original, Signature = long.MinValue, Brown = InkedMap.Is(original), Turn = 1, Done = 1 };
                return original;
            }

            long signature = ReadCovers(cord.X, cord.Y, out float[] covers, out float[] dark, out bool allClear, out bool uniform);
            // Reuse the chunk's record when there is one: writing to the shared table takes a lock,
            // reading it doesn't (most pictures arrive for chunks already recorded)
            bool arriving = !pieces.TryGetValue(key, out Piece piece);
            // (a new picture, not one of ours being redrawn)
            bool fresh = arriving || !ReferenceEquals(piece.Original, original);
            bool brown = fresh ? InkedMap.Is(original) : piece.Brown;
            if (arriving)
            {
                piece = new Piece { Original = original, Signature = signature, Brown = brown };
                pieces[key] = piece;
                redrawWaiting = true; // newly explored land can reshape its neighbors' edges (clean vanilla map)
            }
            else
            {
                piece.Original = original;
                piece.Brown = brown;
                piece.Signature = signature;
                piece.MissingNeighbors = false;
                // Land coming back after a while off the map: its picture is on its way, so the record must last until it is
                // shown (which clears this). Let go in between, the land could never be repainted: a dark patch with
                // square edges in land just remembered (seen in 1.13.48).
                if (piece.DetachedAt != 0) piece.DetachedAt = Environment.TickCount64;
            }
            // While the chunk is loaded, note the ground's height and kinds of land for the drawn map and
            // icons (only while either is chosen, so the others cost nothing extra)
            HeightStore heights = mod.Heights;
            if (heights != null && mod.RecordsLand && heights.NeedsCapture(cord.X, cord.Y) && heights.Capture(mod.ClientApi, cord.X, cord.Y) && mod.Config.NeedsLand()) InvalidateAround(cord, false);

            // The storm's glitch: this chunk shows a neighbor's land instead (faded as this chunk is)
            int[] source = original;
            FastVec2i land = cord; // (whose recorded land it's drawn from)
            StormGlitch.State glitch = mod.Glitch?.Current;
            if (glitch != null && glitch.Displaced.TryGetValue(key, out FastVec2i from) && pieces.TryGetValue(from, out Piece other)
                && other.Original != null && other.Original.Length == original.Length)
            {
                source = other.Original;
                land = from;
                allClear = false; // never hand vanilla the neighbor's own array
            }
            int[] shown = Unpainted(source, covers, allClear, uniform);
            int turn;
            lock (piece)
            {
                turn = ++piece.Turn;
                if (shown != null) piece.Done = turn;
            }
            if (shown != null) piece.MissingNeighbors = false;
            else if (disposed) return original;
            else
            {
                var job = new PaintJob
                {
                    Layer = layer, Cord = key, Land = land, Piece = piece, Turn = turn, Source = source, Uniform = uniform, Signature = signature,
                    Covers = (float[])covers.Clone(), Dark = (float[])dark.Clone(), // (these are reused for the next chunk)
                };
                try { jobs.Add(job); }
                catch (InvalidOperationException) { return original; } // (the world is being left)
                if (painters == null)
                {
                    painters = new Thread[Workers];
                    for (int i = 0; i < painters.Length; i++)
                    {
                        painters[i] = new Thread(Paint) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "enhancedmap-paint" };
                        painters[i].Start();
                    }
                }
            }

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

        // The picture for land that needs no painting: remembered clearly, or gone altogether. Null for the rest.
        int[] Unpainted(int[] original, float[] covers, bool allClear, bool uniform)
        {
            if (allClear && !mod.Config.FantasyMap() && mod.Config.ColorScheme() < 0) return original;

            // Fully forgotten: nothing left to paint
            if (uniform && covers[0] >= 1)
            {
                int[] gone = new int[original.Length];
                for (int i = 0; i < original.Length; i++) gone[i] = original[i] & 0x00FFFFFF;
                return gone;
            }
            return null;
        }

        // Any of the painting threads
        int[] Fade(PaintJob job)
        {
            FastVec2i cord = job.Cord, land = job.Land;
            int[] original = job.Source;
            Piece piece = job.Piece;
            float[] covers = job.Covers, dark = job.Dark;
            bool uniform = job.Uniform;
            bool handDrawn = mod.Config.FantasyMap();
            bool detailed = mod.Config.AlwaysDetailed();
            int colors = mod.Config.ColorScheme();
            bool paintAll = handDrawn || colors >= 0;

            // Blurring needs the neighboring chunks' pictures for a seamless edge. (Marked as missing some before looking: one
            // that arrives meanwhile on the map's thread then has this chunk painted again.)
            piece.MissingNeighbors = true;
            Thread.MemoryBarrier();
            int[][] neighbors = neighborGrid ??= new int[9][];
            bool missing = false;
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    pieces.TryGetValue(new FastVec2i(cord.X + dx, cord.Y + dz), out Piece near);
                    neighbors[(dz + 1) * 3 + dx + 1] = near?.Original;
                    if (near == null) missing = true;
                }
            }
            neighbors[4] = original;
            if (!missing) piece.MissingNeighbors = false;

            // Painted before from the same pictures, memory and colors: show that again. The game only reads the
            // pictures it's handed (to load them onto the map), and a painted picture is never changed once made,
            // so the same one is handed over again rather than a copy
            long key = PaintKey(cord, land, neighbors, job.Signature);
            if (piece.Painted != null && piece.PaintedKey == key)
            {
                if (!piece.PaintedMissingNeighbors) piece.MissingNeighbors = false;
                return piece.Painted;
            }

            int[] faded = new int[original.Length];

            float[] pixelCover = pixelCoverGrid ??= new float[ChunkSize * ChunkSize];
            float[] pixelDark = pixelDarkGrid ??= new float[ChunkSize * ChunkSize];
            bool anyFading = FillPixelCovers(cord, covers, uniform, paintAll, pixelCover, dark, pixelDark);

            if (anyFading)
            {
                float restAt = mod.Config.FadesToSketch() ? Math.Clamp(mod.Config.NoFadeStopsAt, 0.01f, 0.95f) : 0;
                byte[] kinds = paintAll ? KindsAround(land) : null;
                float[] heights = null;
                if (colors >= 0) kinds = LandFor(land, neighbors, kinds, out heights);
                GhostPainter.Paint(neighbors, pixelCover, faded, cord.X * ChunkSize, cord.Y * ChunkSize, restAt, !detailed, handDrawn, kinds, pixelDark, colors, heights, HeightReach);
                piece.Painted = faded; // (never changed after this; see above)
                piece.PaintedKey = key;
                piece.PaintedMissingNeighbors = missing;
                return faded;
            }
            piece.MissingNeighbors = false;

            for (int i = 0; i < original.Length; i++)
            {
                float visible = pixelCover[i] >= 0.999f ? 0 : 1;
                int sourceAlpha = (original[i] >> 24) & 0xFF;
                faded[i] = WithAlpha(original[i], (int)(sourceAlpha * visible + 0.5f));
            }

            return faded;
        }

        // Each pixel's memory cover for a chunk, from its softened cell covers (ReadCovers), sampled through
        // noise so edges come out ragged. Returns whether any pixel is partly faded (or, painting everything
        // seen, any is seen at all). The darkness (dark, see ReadCovers) is sampled along with it, where wanted.
        bool FillPixelCovers(FastVec2i cord, float[] covers, bool uniform, bool paintSeen, float[] pixelCover, float[] dark = null, float[] pixelDark = null)
        {
            float rough = mod.Config.EdgeRoughness;
            int baseX = cord.X * ChunkSize, baseZ = cord.Y * ChunkSize;
            // World position of the center of the first memory cell in the grid
            float gridOriginX = (cord.X * 4 - GridOffset) * MemoryStore.CellSize + MemoryStore.CellSize / 2f;
            float gridOriginZ = (cord.Y * 4 - GridOffset) * MemoryStore.CellSize + MemoryStore.CellSize / 2f;

            bool anyFading = false;

            for (int lz = 0; lz < ChunkSize; lz++)
            {
                for (int lx = 0; lx < ChunkSize; lx++)
                {
                    int x = baseX + lx, z = baseZ + lz;
                    float cover, darkness = 0;

                    if (uniform)
                    {
                        cover = covers[0];
                        if (dark != null) darkness = dark[0];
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
                        if (dark != null)
                        {
                            top = dark[i0] + (dark[i0 + 1] - dark[i0]) * fx;
                            bottom = dark[i0 + GridCells] + (dark[i0 + GridCells + 1] - dark[i0 + GridCells]) * fx;
                            darkness = top + (bottom - top) * fz;
                        }
                    }

                    int index = lz * ChunkSize + lx;
                    pixelCover[index] = cover;
                    if (dark != null) pixelDark[index] = darkness;
                    // (the hand-drawn map paints all seen land, clear land included)
                    if ((cover > 0.001f || darkness > 0.001f || paintSeen) && cover < 0.999f) anyFading = true;
                }
            }

            return anyFading;
        }

        // ---------------------------------------------------------------- for maps drawn on paper (PaperMaps)

        // The land's average color around a spot as the map shows it now (forgetting's darkening included). False
        // while the map hasn't its picture.
        public bool ShownColor(float x, float z, out float r, out float g, out float b)
        {
            r = g = b = 0;
            int bx = (int)Math.Floor(x), bz = (int)Math.Floor(z);
            if (!pieces.TryGetValue(new FastVec2i(bx >> 5, bz >> 5), out Piece piece) || piece.Done == 0) return false;
            int[] pixels = piece.Painted ?? piece.Original;
            return pixels != null && AverageColor(pixels, ChunkSize, bx & 31, bz & 31, out r, out g, out b);
        }

        // Averaged over the 9 by 9 blocks around a spot of a square picture (every other one)
        internal static bool AverageColor(int[] pixels, int size, int px, int pz, out float r, out float g, out float b)
        {
            r = g = b = 0;
            int n = 0;
            for (int dz = -4; dz <= 4; dz += 2)
            {
                int z = pz + dz;
                if (z < 0 || z >= size) continue;
                for (int dx = -4; dx <= 4; dx += 2)
                {
                    int x = px + dx;
                    if (x < 0 || x >= size) continue;
                    int c = pixels[z * size + x];
                    r += c & 0xFF; g += (c >> 8) & 0xFF; b += (c >> 16) & 0xFF;
                    n++;
                }
            }
            if (n == 0) return false;
            r /= n; g /= n; b /= n;
            return true;
        }

        // The game's own picture of a chunk, if the map has it in hand
        public bool TryGetOriginal(int cx, int cz, out int[] pixels)
        {
            pixels = pieces.TryGetValue(new FastVec2i(cx, cz), out Piece piece) ? piece.Original : null;
            return pixels != null;
        }

        // Paints a chunk in your map style for drawing it on paper (any thread). neighbors: the 3 by 3 chunks'
        // pictures (the middle one required). Fills each pixel's memory cover; returns false when nothing of the
        // chunk is remembered at all. The land is painted as if remembered clearly: ink is either there or not, so
        // the paper leaves out what's too far gone instead of blurring it. paperCovers (a cover per block of the chunk, or null) is what the map
        // being drawn on already shows: each spot is drawn from whichever is clearer, that or your memory.
        public bool PaintForPaper(int cx, int cz, int[][] neighbors, int[] output, float[] pixelCover, float[] paperCovers = null)
        {
            var cord = new FastVec2i(cx, cz);
            ReadCovers(cx, cz, out float[] covers, out _, out _, out bool uniform);
            if (uniform && covers[0] >= 1 && paperCovers == null) return false;
            FillPixelCovers(cord, covers, uniform, true, pixelCover);
            bool anything = false;
            for (int i = 0; i < pixelCover.Length; i++)
            {
                if (paperCovers != null && paperCovers[i] < pixelCover[i]) pixelCover[i] = paperCovers[i];
                if (pixelCover[i] < 0.999f) anything = true;
            }
            if (!anything) return false;
            // Always in the Simple map's look, whatever style the map itself is set to. Land whose ground isn't recorded
            // takes its kinds from the picture, or is left bare
            byte[] kinds = KindsAround(cord);
            if (kinds == null)
            {
                kinds = kindGrid;
                if (!LandColors.FromPicture(neighbors, kinds)) Array.Fill(kinds, LandKind.Plains);
            }
            GhostPainter.Paint(neighbors, clearCovers ??= new float[ChunkSize * ChunkSize], output, cx * ChunkSize, cz * ChunkSize, 0.95f, true, true, kinds);
            return true;
        }

        [System.ThreadStatic] static float[] clearCovers; // all 0

        // Sums up everything a painted picture depends on: the chunk's picture and its neighbors' (the
        // painting reads a margin from them), the memory around it (signature) and the recorded land
        long PaintKey(FastVec2i cord, FastVec2i land, int[][] neighbors, long signature)
        {
            long h = signature * 1000003 + paintGeneration;
            h = (h * 31 + land.X - cord.X) * 31 + land.Y - cord.Y;
            h = h * 1000003 + HashOf(neighbors[4]);
            HeightStore heights = mod.Heights;
            if (heights != null)
                for (int dz = -1; dz <= 1; dz++)
                    for (int dx = -1; dx <= 1; dx++)
                        h = h * 31 + heights.Version(land.X + dx, land.Y + dz);
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dz == 0) continue;
                    int[] near = neighbors[(dz + 1) * 3 + dx + 1];
                    h = h * 1000003 + (near != null ? HashOf(near) : 17);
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
        // For the map's icons and shorelines (main thread): how dark the land around a chunk is shown, GridCells
        // across, the first cell's center at ((chunkX * 4 - GridOffset) * CellSize + CellSize / 2, likewise z)
        public void CoversFor(int chunkX, int chunkZ, float[] dst, out bool allClear)
        {
            ReadCovers(chunkX, chunkZ, out _, out float[] dark, out allClear, out _);
            Array.Copy(dark, dst, dark.Length);
        }
        public const int CoverCells = GridCells, CoverOffset = GridOffset;

        // covers: how far each spot is forgotten (0 clear to 1 gone), which decides how much of the detail shows. dark: the
        // same, blended over more land and running into land that's gone, which decides how dark it is.
        long ReadCovers(int chunkX, int chunkZ, out float[] covers, out float[] dark, out bool allClear, out bool uniform)
        {
            covers = coverGrid ??= new float[GridCells * GridCells];
            dark = darkGrid ??= new float[GridCells * GridCells];
            float[] raw = rawGrid ??= new float[Across * Across];
            StormGlitch.State glitch = mod.Glitch?.Current;
            if (glitch != null && !glitch.Any) glitch = null;

            if (mod.Config.CleanVanillaMap())
            {
                int cellX0 = chunkX * ChunkCells - GridOffset - 1, cellZ0 = chunkZ * ChunkCells - GridOffset - 1;
                RoundedExplored(chunkX, chunkZ, cellX0, cellZ0, raw);
                if (glitch != null) mod.Glitch.AdjustCovers(glitch, raw, cellX0, cellZ0, CleanCells);
                // Each cell blends with its neighbors, so the edges feather out
                for (int j = 0; j < GridCells; j++)
                {
                    for (int i = 0; i < GridCells; i++)
                    {
                        float sum = 0;
                        for (int dj = 0; dj < 3; dj++)
                        {
                            int row = (j + dj) * CleanCells + i;
                            sum += (dj == 1 ? 2 : 1) * (raw[row] + 2 * raw[row + 1] + raw[row + 2]);
                        }
                        dark[j * GridCells + i] = covers[j * GridCells + i] = sum / 16;
                    }
                }
            }
            else
            {
                for (int dz = 0; dz <= NearChunks * 2; dz++)
                {
                    for (int dx = 0; dx <= NearChunks * 2; dx++)
                    {
                        int at = CellsOf(chunkX - NearChunks + dx, chunkZ - NearChunks + dz), to = dz * ChunkCells * Across + dx * ChunkCells;
                        for (int j = 0; j < ChunkCells; j++) Array.Copy(readCells, at + j * ChunkCells, raw, to + j * Across, ChunkCells);
                    }
                }
                // The storm's glitches: forgotten land flickering back
                if (glitch != null) mod.Glitch.AdjustCovers(glitch, raw, (chunkX - NearChunks) * ChunkCells, (chunkZ - NearChunks) * ChunkCells, Across);
                Blend(raw, covers, dark);
            }

            // Covers move in steps of 1/32 so that a slowly fading memory redraws now and then, not constantly
            unchecked
            {
                long signature = (long)14695981039346656037UL;
                allClear = true;
                uniform = true;
                for (int i = 0; i < covers.Length; i++)
                {
                    int step = (int)(covers[i] * 32 + 0.5f), darkStep = (int)(dark[i] * 32 + 0.5f);
                    covers[i] = step / 32f;
                    dark[i] = darkStep / 32f;
                    if ((step | darkStep) != 0) allClear = false;
                    if (covers[i] != covers[0] || dark[i] != dark[0]) uniform = false;
                    signature = (signature ^ (step + darkStep * 64)) * 1099511628211L;
                }

                return signature;
            }
        }

        // Each cell blends with the land around it, so a sharp change in how well land was seen (trees or a ridge in
        // the way) doesn't leave a hard line between the detail and the sketch. Land that's gone, or was never seen,
        // isn't blended into that: its edge feathers out over the next cell only, so nothing shows that shouldn't.
        // The darkness does take it in, building up slowly toward it.
        static readonly float[] Soft = { 1 / 25f, 2 / 25f, 3 / 25f, 4 / 25f, 5 / 25f, 4 / 25f, 3 / 25f, 2 / 25f, 1 / 25f };
        static readonly float[] Softer = { 1 / 49f, 2 / 49f, 3 / 49f, 4 / 49f, 5 / 49f, 6 / 49f, 7 / 49f, 6 / 49f, 5 / 49f, 4 / 49f, 3 / 49f, 2 / 49f, 1 / 49f };
        static readonly float[] Feather = { 0.25f, 0.5f, 0.25f };
        [ThreadStatic] static float[] seenGrid, partGrid, soft, softSeen, softer, softerSeen, feather;

        static void Blend(float[] raw, float[] covers, float[] dark)
        {
            // Mostly the land is all clear or all gone for a good way around
            float first = raw[0];
            if ((first <= 0 || first >= 1) && raw.AsSpan().IndexOfAnyExcept(first) < 0)
            {
                Array.Fill(covers, first);
                Array.Fill(dark, first);
                return;
            }

            float[] seen = seenGrid ??= new float[Across * Across], part = partGrid ??= new float[Across * Across];
            bool allSeen = true;
            for (int i = 0; i < raw.Length; i++)
            {
                float s = raw[i] <= 0.85f ? 1 : 1 - SmoothStep(0.85f, 1, raw[i]);
                if (s < 1) allSeen = false;
                seen[i] = s;
                part[i] = s * raw[i];
            }
            Spread(part, Soft, ref soft);
            Spread(part, Softer, ref softer);
            if (allSeen)
            {
                Array.Copy(soft, covers, covers.Length);
                Array.Copy(softer, dark, dark.Length);
                return;
            }
            Spread(seen, Soft, ref softSeen);
            Spread(seen, Softer, ref softerSeen);
            Spread(seen, Feather, ref feather);
            for (int i = 0; i < covers.Length; i++)
            {
                float clear = softSeen[i] > 0.0001f ? 1 - soft[i] / softSeen[i] : 0;
                float bright = softerSeen[i] > 0.0001f ? 1 - softer[i] / softerSeen[i] : 0;
                covers[i] = GameMath.Clamp(1 - clear * feather[i], 0, 1);
                dark[i] = GameMath.Clamp(1 - bright * Math.Min(feather[i], softSeen[i]), 0, 1);
            }
        }

        // Weighs each cell of the middle (GridCells across) with its surroundings: along the rows, then down the columns
        static void Spread(float[] from, float[] weights, ref float[] into)
        {
            into ??= new float[GridCells * GridCells];
            float[] rows = rowGrid ??= new float[Across * GridCells];
            int half = weights.Length / 2;
            Array.Clear(rows);
            Array.Clear(into);
            for (int j = Reach - half; j < Reach + GridCells + half; j++)
            {
                Span<float> row = rows.AsSpan(j * GridCells, GridCells);
                for (int k = 0; k < weights.Length; k++)
                    AddTimes(from.AsSpan(j * Across + Reach - half + k, GridCells), weights[k], row);
            }
            for (int j = 0; j < GridCells; j++)
                for (int k = 0; k < weights.Length; k++)
                    AddTimes(rows.AsSpan((Reach + j - half + k) * GridCells, GridCells), weights[k], into.AsSpan(j * GridCells, GridCells));
        }

        static void AddTimes(ReadOnlySpan<float> from, float weight, Span<float> to)
        {
            var sum = System.Runtime.Intrinsics.Vector256.Create<float>(to) + System.Runtime.Intrinsics.Vector256.Create<float>(from) * weight;
            System.Runtime.Intrinsics.Vector256.CopyTo(sum, to);
        }

        // Each chunk's own cells as remembered now, read once and used for all the chunks around it. Kept only for the
        // moment (a pass over the map, or 50 ms), and never past a change to the memory.
        [ThreadStatic] static Dictionary<long, int> readAt;
        [ThreadStatic] static float[] readCells;
        [ThreadStatic] static long readTime;
        [ThreadStatic] static int readChanges;
        [ThreadStatic] static double readNow;

        static void StartReading() => readTime = 0;

        int CellsOf(int chunkX, int chunkZ)
        {
            const int size = ChunkCells * ChunkCells;
            readAt ??= new Dictionary<long, int>(PairKeys.Even);
            long time = Environment.TickCount64;
            int changes = mod.Store.VisibleChanges;
            if (readTime == 0 || time - readTime > 50 || changes != readChanges)
            {
                readAt.Clear();
                readTime = time;
                readChanges = changes;
                readNow = mod.DisplayNow;
            }
            long key = EnhancedMapModSystem.ChunkKey(chunkX, chunkZ);
            if (readAt.TryGetValue(key, out int at)) return at;
            at = readAt.Count * size;
            if (readCells == null || readCells.Length < at + size) Array.Resize(ref readCells, Math.Max(size * 256, at * 2));
            for (int j = 0; j < ChunkCells; j++)
                for (int i = 0; i < ChunkCells; i++)
                    readCells[at + j * ChunkCells + i] = mod.CellCover(chunkX * ChunkCells + i, chunkZ * ChunkCells + j, readNow, mod.HoursPerDay);
            FadeWhereMapEnds(chunkX, chunkZ, readCells, at);
            readAt[key] = at;
            return at;
        }

        // Remembered land can end at chunks the map has no picture of: the game never sent them (traveling fast, or the
        // edge of the view distance), so they were never seen either. Nothing can be shown there, and without this the
        // land would stop in chunk-sized steps. It fades out before them instead, in bays and points: narrowly where the land
        // is remembered clearly, widely where it is hazy anyway (as it nearly always is that far out).
        const float MapEndFade = 22, MapEndFadeHazy = 46, MapEndReach = 70; // blocks
        const int EndWindow = 3, EndSide = 7;        // chunks each side
        [ThreadStatic] static bool[] endWindow;
        // Chunks with pictures all around: nothing to do, for good (pictures are never taken away)
        readonly ConcurrentDictionary<long, byte> surrounded = new ConcurrentDictionary<long, byte>(PairKeys.Even);

        // The chunk's own cells, starting at raw[start]
        void FadeWhereMapEnds(int chunkX, int chunkZ, float[] raw, int start)
        {
            long key = EnhancedMapModSystem.ChunkKey(chunkX, chunkZ);
            if (surrounded.ContainsKey(key)) return;
            bool[] window = endWindow ??= new bool[EndSide * EndSide];
            bool all = true;
            for (int dz = 0; dz < EndSide; dz++)
                for (int dx = 0; dx < EndSide; dx++)
                    all &= window[dz * EndSide + dx] = mod.Explored.ContainsKey(EnhancedMapModSystem.ChunkKey(chunkX - EndWindow + dx, chunkZ - EndWindow + dz));
            if (all) { surrounded.TryAdd(key, 0); return; }

            int cellX0 = chunkX * ChunkCells, cellZ0 = chunkZ * ChunkCells;
            for (int j = 0; j < ChunkCells; j++)
            {
                for (int i = 0; i < ChunkCells; i++)
                {
                    int at = start + j * ChunkCells + i;
                    if (raw[at] >= 1) continue;
                    float x = (cellX0 + i) * MemoryStore.CellSize + MemoryStore.CellSize / 2f;
                    float z = (cellZ0 + j) * MemoryStore.CellSize + MemoryStore.CellSize / 2f;
                    float nearest = float.MaxValue;
                    for (int dz = 0; dz < EndSide; dz++)
                    {
                        float z0 = (chunkZ - EndWindow + dz) * ChunkSize;
                        float outZ = Math.Max(0, Math.Max(z0 - z, z - z0 - ChunkSize));
                        for (int dx = 0; dx < EndSide; dx++)
                        {
                            if (window[dz * EndSide + dx]) continue;
                            float x0 = (chunkX - EndWindow + dx) * ChunkSize;
                            float outX = Math.Max(0, Math.Max(x0 - x, x - x0 - ChunkSize));
                            nearest = Math.Min(nearest, outX * outX + outZ * outZ);
                        }
                    }
                    if (nearest >= MapEndReach * MapEndReach) continue;
                    float hazy = SmoothStep(0.15f, 0.5f, raw[at]);
                    float uneven = (ValueNoise(x / 64, z / 64, 61) - 0.5f) * (12 + 36 * hazy) + (ValueNoise(x / 22, z / 22, 62) - 0.5f) * (6 + 14 * hazy);
                    float away = (float)Math.Sqrt(nearest);
                    if (uneven > 0) uneven *= Math.Min(1, away / 28); // (a point must never reach the border itself: it would be cut off flat)
                    raw[at] = 1 - (1 - raw[at]) * SmoothStep(6, MapEndFade + (MapEndFadeHazy - MapEndFade) * hazy, away + uneven);
                }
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

            for (int j = 0; j < CleanCells; j++)
            {
                for (int i = 0; i < CleanCells; i++)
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
                    raw[j * CleanCells + i] = Math.Max(outline, hole);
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
                StartReading();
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
                StartReading();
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
                if (Environment.TickCount64 - detached > DetachedKeepMs && piece.Done == Volatile.Read(ref piece.Turn)) pieces.TryRemove(cord, out _);
                return;
            }

            long signature = ReadCovers(cord.X, cord.Y, out _, out _, out _, out _);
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
