using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace EnhancedMap
{
    // Which land around you is actually in view, so you only remember what you could see: the far
    // side of a ridge, a valley behind a hill, the world outside your house walls stay unremembered.
    //
    // Near you (NearSightRadius), sight lines are traced block by block: full opaque blocks and leaves
    // block them; glass, ice, water, doors, slabs, fences and plants don't. Beyond that, rays run over
    // the game's height map (the top block that stops rain, so terrain, trees and buildings), the
    // standard terrain "viewshed" method: land is visible where its surface rises above the steepest
    // angle the ray has passed. The near part of each far ray is traced block by block too, so a tree
    // overhead or a wall beside you blocks what it really blocks.
    //
    // Runs on a background thread with the game's lock-free block reader; a new pass starts when you
    // have moved a little or a few seconds have passed. Each pass times itself, and the next one waits
    // long enough to keep line of sight within LineOfSightBudget of one core: on a fast computer passes
    // take a few milliseconds and the limit is never reached; on a slow one they are simply spaced out. Each memory cell gets the share of its sample
    // points that were visible (0 to 1), so partly hidden land is hazier rather than a hard hole.
    public class LineOfSight
    {
        const int Step = 2;               // blocks between height samples along a far ray
        const float BlocksPerRay = 6;     // perimeter blocks per far ray, so every edge cell is hit
        const double RecomputeMoved = 1;  // blocks moved before a new pass
        const float RecomputeSeconds = 3; // and at least this often, for changed blocks

        public class Result
        {
            public int CellX0, CellZ0, Size;
            public float[] Visible;     // per cell, 0 to 1; -1 where nothing was sampled
            public double X, Z;
            public float VisibleShare;  // of all sampled land in reach, for .enhancedmap
            // Per cell, how far its highest visible point rises above your eyes (blocks), out to the
            // high-land reach; NegativeInfinity where nothing in it was in view
            public float[] Rise;

            public float RiseAt(int cx, int cz)
            {
                int i = cx - CellX0, j = cz - CellZ0;
                if (Rise == null || i < 0 || j < 0 || i >= Size || j >= Size) return float.NegativeInfinity;
                return Rise[j * Size + i];
            }

            public float At(int cx, int cz)
            {
                int i = cx - CellX0, j = cz - CellZ0;
                if (i < 0 || j < 0 || i >= Size || j >= Size) return -1;
                return Visible[j * Size + i];
            }
        }

        readonly ICoreClientAPI capi;
        readonly EnhancedMapModSystem mod;
        bool[] blocksSight;
        volatile Result latest;
        Task running = Task.CompletedTask;
        double lastX = double.MinValue, lastZ, lastY;
        float lastFar, lastOuter, sinceLast;
        bool warned;

        // Self-throttling, and what .enhancedmap reports about it
        public volatile float LastPassMs;
        public float MinIntervalSeconds { get; private set; }
        public int Passes { get; private set; }
        public int SkippedByBudget { get; private set; }
        // For testing on a fast computer: each pass is computed this many times, as a slower one would take
        public volatile int SimulatedSlowdown = 1;

        public Result Latest => latest;

        float[] seenWork, totalWork;

        public LineOfSight(ICoreClientAPI capi, EnhancedMapModSystem mod)
        {
            this.capi = capi;
            this.mod = mod;
        }

        // Main thread, once blocks are loaded: which block ids stop a sight line
        void EnsureBlockTable()
        {
            if (blocksSight != null) return;
            IList<Block> blocks = capi.World.Blocks;
            var table = new bool[blocks.Count];
            for (int id = 0; id < blocks.Count; id++)
            {
                Block block = blocks[id];
                if (block == null || block.Id == 0) continue;
                EnumBlockMaterial material = block.BlockMaterial;
                if (material == EnumBlockMaterial.Leaves) table[id] = true;
                else if (material is EnumBlockMaterial.Glass or EnumBlockMaterial.Ice or EnumBlockMaterial.Water
                    or EnumBlockMaterial.Lava or EnumBlockMaterial.Plant or EnumBlockMaterial.Air) table[id] = false;
                else table[id] = block.AllSidesOpaque;
            }
            blocksSight = table;
        }

        // Main thread, from seeing: starts a new pass in the background when one is due. Rays run out
        // to outerRadius (the high-land reach, at least farRadius); past farRadius they only note how
        // high the land in view rises above you.
        public void Request(double x, double eyeY, double z, float farRadius, float outerRadius, float dt)
        {
            sinceLast += dt;
            if (!running.IsCompleted) return;
            double movedSq = (x - lastX) * (x - lastX) + (z - lastZ) * (z - lastZ) + (eyeY - lastY) * (eyeY - lastY);
            bool due = latest == null || movedSq >= RecomputeMoved * RecomputeMoved || sinceLast >= RecomputeSeconds
                || Math.Abs(farRadius - lastFar) > 8 || Math.Abs(outerRadius - lastOuter) > 8;
            if (!due) return;
            if (latest != null && sinceLast < MinIntervalSeconds)
            {
                SkippedByBudget++;
                return;
            }

            EnsureBlockTable();
            Passes++;
            lastX = x; lastZ = z; lastY = eyeY; lastFar = farRadius; lastOuter = outerRadius = Math.Max(outerRadius, farRadius); sinceLast = 0;
            float near = Math.Min(mod.Config.NearSightRadius, farRadius);
            float tolerance = mod.Config.SightBumpTolerance;
            IBlockAccessor blocks = capi.World.GetLockFreeBlockAccessor();
            int repeat = Math.Max(1, SimulatedSlowdown);
            float budget = GameMath.Clamp(mod.Config.LineOfSightBudget, 0.005f, 1);
            running = Task.Run(() =>
            {
                try
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    Result result = null;
                    for (int i = 0; i < repeat; i++) result = Compute(blocks, x, eyeY, z, near, farRadius, outerRadius, tolerance);
                    latest = result;
                    double seconds = watch.Elapsed.TotalSeconds;
                    LastPassMs = (float)(seconds * 1000);
                    // A pass that took this long earns this much rest, so passes use at most the budget's
                    // share of one core (capped at 10 s, so sight never goes stale for long)
                    MinIntervalSeconds = (float)Math.Min(10, seconds / budget);
                }
                catch (Exception e)
                {
                    if (!warned) capi.Logger.Warning("[enhancedmap] Line of sight failed, showing all land in reach meanwhile: {0}", e);
                    warned = true;
                }
            });
        }

        Result Compute(IBlockAccessor blocks, double x, double eyeY, double z, float near, float far, float outer, float tolerance)
        {
            int cellSize = MemoryStore.CellSize;
            int cellRange = (int)Math.Ceiling(outer / cellSize) + 1;
            int pcx = (int)Math.Floor(x) >> MemoryStore.CellShift, pcz = (int)Math.Floor(z) >> MemoryStore.CellShift;
            int size = cellRange * 2 + 1;
            var result = new Result { CellX0 = pcx - cellRange, CellZ0 = pcz - cellRange, Size = size, X = x, Z = z, Visible = new float[size * size], Rise = new float[size * size] };
            Array.Fill(result.Rise, float.NegativeInfinity);
            // Working arrays are kept between passes (only one pass runs at a time)
            if (seenWork == null || seenWork.Length < size * size) { seenWork = new float[size * size]; totalWork = new float[size * size]; }
            var seen = seenWork;
            var total = totalWork;
            Array.Clear(seen, 0, size * size);
            Array.Clear(total, 0, size * size);
            var heights = new HeightCache(blocks, (int)Math.Floor(x), (int)Math.Floor(z), (int)Math.Ceiling(outer) + cellSize);
            var eye = new Vec3d(x, eyeY, z);
            int mapHeight = blocks.MapSizeY;
            var scratch = new BlockPos(0, 0, 0, 0); // dimension 0, the normal world

            void Add(int bx, int bz, bool visible)
            {
                int i = (bx >> MemoryStore.CellShift) - result.CellX0, j = (bz >> MemoryStore.CellShift) - result.CellZ0;
                if (i < 0 || j < 0 || i >= size || j >= size) return;
                total[j * size + i]++;
                if (visible) seen[j * size + i]++;
            }

            void NoteRise(int bx, int bz, double rise)
            {
                int i = (bx >> MemoryStore.CellShift) - result.CellX0, j = (bz >> MemoryStore.CellShift) - result.CellZ0;
                if (i < 0 || j < 0 || i >= size || j >= size) return;
                if (rise > result.Rise[j * size + i]) result.Rise[j * size + i] = (float)rise;
            }

            // Near: each cell within reach, a few points (2 by 2) at its surface, or at eye height where
            // the surface is above you (under a roof or canopy you look across, not up at it)
            float nearSq = near * near;
            int nearRange = (int)Math.Ceiling(near / cellSize) + 1;
            for (int cz = pcz - nearRange; cz <= pcz + nearRange; cz++)
            {
                for (int cx = pcx - nearRange; cx <= pcx + nearRange; cx++)
                {
                    for (int sz = 0; sz < 2; sz++)
                    {
                        for (int sx = 0; sx < 2; sx++)
                        {
                            int bx = (cx << MemoryStore.CellShift) + 2 + sx * 4;
                            int bz = (cz << MemoryStore.CellShift) + 2 + sz * 4;
                            double ddx = bx + 0.5 - x, ddz = bz + 0.5 - z;
                            if (ddx * ddx + ddz * ddz > nearSq) continue;
                            int h = heights.Get(bx, bz);
                            if (h < 0) continue;
                            double ty = Math.Min(h + 1.2, eyeY);
                            Add(bx, bz, Clear(blocks, scratch, eye, bx + 0.5, ty, bz + 0.5, cx, cz, mapHeight));
                        }
                    }
                }
            }

            // Far: rays over the height map from the near edge outward. The near part of each ray is
            // traced block by block once per height band the ray's targets fall in.
            int rays = Math.Max(64, (int)Math.Ceiling(2 * Math.PI * outer / BlocksPerRay));
            var nearClear = new Dictionary<int, bool>();
            for (int r = 0; r < rays; r++)
            {
                double angle = 2 * Math.PI * r / rays;
                double dirX = Math.Cos(angle), dirZ = Math.Sin(angle);
                nearClear.Clear();
                double maxSlope = double.NegativeInfinity;

                // The height map's own occlusion starts at the near edge; closer in, the block traces decide
                for (double d = Math.Max(Step, near); d <= outer; d += Step)
                {
                    int bx = (int)Math.Floor(x + dirX * d), bz = (int)Math.Floor(z + dirZ * d);
                    int h = heights.Get(bx, bz);
                    if (h < 0) break; // not loaded: nothing beyond it can be judged

                    double top = h + 1;
                    bool visible = (top + tolerance - eyeY) / d >= maxSlope;
                    if (visible)
                    {
                        // Through what is near you, toward this point (bands of half a degree)
                        double elevation = Math.Atan2(top - eyeY, d);
                        int band = (int)Math.Round(elevation * 360 / Math.PI);
                        if (!nearClear.TryGetValue(band, out bool clear))
                        {
                            double e = band * Math.PI / 360;
                            clear = Clear(blocks, scratch, eye, x + dirX * near * Math.Cos(e), eyeY + near * Math.Sin(e), z + dirZ * near * Math.Cos(e),
                                int.MinValue, int.MinValue, mapHeight);
                            nearClear[band] = clear;
                        }
                        visible = clear;
                    }
                    // Within the far glimpse every point counts; beyond it only how high the land in
                    // view rises (mountains stand out from afar, low land is lost in the distance)
                    if (d <= far) Add(bx, bz, visible);
                    if (visible) NoteRise(bx, bz, top - eyeY);
                    maxSlope = Math.Max(maxSlope, (top - eyeY) / d);
                }
            }

            float seenSum = 0, totalSum = 0;
            for (int i = 0; i < result.Visible.Length; i++)
            {
                result.Visible[i] = total[i] > 0 ? seen[i] / total[i] : -1;
                seenSum += seen[i]; totalSum += total[i];
            }
            result.VisibleShare = totalSum > 0 ? seenSum / totalSum : 1;
            return result;
        }

        // Whether a sight line from the eye reaches the target without passing through a block that
        // stops sight. The eye's own block is ignored, and so is everything inside the target's memory
        // cell (targetCellX/Z), so a hillside, a wall or a roof counts as seen when you face it.
        // The target is passed as numbers, not a Vec3d: this runs for every sight line, and a new object
        // each time was most of line of sight's memory use
        bool Clear(IBlockAccessor blocks, BlockPos scratch, Vec3d from, double toX, double toY, double toZ, int targetCellX, int targetCellZ, int mapHeight)
        {
            double dx = toX - from.X, dy = toY - from.Y, dz = toZ - from.Z;
            double length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (length < 0.001) return true;
            dx /= length; dy /= length; dz /= length;

            int x = (int)Math.Floor(from.X), y = (int)Math.Floor(from.Y), z = (int)Math.Floor(from.Z);
            int stepX = Math.Sign(dx), stepY = Math.Sign(dy), stepZ = Math.Sign(dz);
            double tDeltaX = dx != 0 ? Math.Abs(1 / dx) : double.MaxValue;
            double tDeltaY = dy != 0 ? Math.Abs(1 / dy) : double.MaxValue;
            double tDeltaZ = dz != 0 ? Math.Abs(1 / dz) : double.MaxValue;
            double tMaxX = dx != 0 ? ((stepX > 0 ? x + 1 - from.X : from.X - x) * tDeltaX) : double.MaxValue;
            double tMaxY = dy != 0 ? ((stepY > 0 ? y + 1 - from.Y : from.Y - y) * tDeltaY) : double.MaxValue;
            double tMaxZ = dz != 0 ? ((stepZ > 0 ? z + 1 - from.Z : from.Z - z) * tDeltaZ) : double.MaxValue;
            bool[] table = blocksSight;

            while (true)
            {
                // Step into the next block along the line
                double t;
                if (tMaxX < tMaxY && tMaxX < tMaxZ) { x += stepX; t = tMaxX; tMaxX += tDeltaX; }
                else if (tMaxY < tMaxZ) { y += stepY; t = tMaxY; tMaxY += tDeltaY; }
                else { z += stepZ; t = tMaxZ; tMaxZ += tDeltaZ; }
                if (t >= length) return true;

                if ((x >> MemoryStore.CellShift) == targetCellX && (z >> MemoryStore.CellShift) == targetCellZ) return true;
                if (y < 0 || y >= mapHeight) continue;
                scratch.Set(x, y, z);
                int id = blocks.GetBlockId(scratch);
                if (id > 0 && id < table.Length && table[id]) return false;
            }
        }

        // The height map of the chunk columns around you, looked up once per pass
        sealed class HeightCache
        {
            const int ChunkSize = GlobalConstants.ChunkSize;
            readonly ushort[][] maps;
            readonly int chunkX0, chunkZ0, across;

            public HeightCache(IBlockAccessor blocks, int x, int z, int reach)
            {
                chunkX0 = (int)Math.Floor((x - reach) / (double)ChunkSize);
                chunkZ0 = (int)Math.Floor((z - reach) / (double)ChunkSize);
                across = (int)Math.Floor((x + reach) / (double)ChunkSize) - chunkX0 + 1;
                maps = new ushort[across * across][];
                for (int j = 0; j < across; j++)
                    for (int i = 0; i < across; i++)
                        maps[j * across + i] = blocks.GetMapChunk(chunkX0 + i, chunkZ0 + j)?.RainHeightMap;
            }

            // The top block's height, or -1 where the chunk isn't loaded
            public int Get(int x, int z)
            {
                int cx = (int)Math.Floor(x / (double)ChunkSize) - chunkX0, cz = (int)Math.Floor(z / (double)ChunkSize) - chunkZ0;
                if (cx < 0 || cz < 0 || cx >= across || cz >= across) return -1;
                ushort[] map = maps[cz * across + cx];
                if (map == null) return -1;
                int lx = x - (cx + chunkX0) * ChunkSize, lz = z - (cz + chunkZ0) * ChunkSize;
                return map[lz * ChunkSize + lx];
            }
        }
    }
}
