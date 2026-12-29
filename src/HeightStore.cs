using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace EnhancedMap
{
    // The ground's height and the kind of land under each part of the map, for the hand-drawn map (its
    // colors, and where it draws trees, grass, dunes and mountains). The game's map pictures hold only
    // colors, and the blocks are only there while a chunk is loaded, so both are recorded whenever a chunk
    // is drawn or shown while loaded, and saved beside the memory files (heights_<x>_<z>.bin.gz, 16 by 16
    // chunks each).
    //
    // Kept at half the map's resolution (one value per 2 by 2 blocks): the height is the average, in
    // quarter blocks, measured to the ground (through tree leaves, logs, plants and thin snow, so forests
    // don't show as hills); the kind is the most common of the four. Land seen before this was recorded
    // is filled in from the save by the server (GroundFill), or gets its symbols when it's seen again.
    public class HeightStore
    {
        public const int PerChunk = 16;            // values across a chunk
        const int ChunksPerRegion = 16;
        const int RegionValues = PerChunk * PerChunk * ChunksPerRegion * ChunksPerRegion;
        const int FileVersion = 4;   // 4 adds each chunk's kind rules; 3 is read (its chunks are recorded again when next
                                     // loaded); older files (no kinds; 1.12.20's stopped under tree crowns) are recorded again
        const byte KindRules = 7;    // bumped when the way kinds are told apart changes (2: gravel is rock, not desert;
                                     // 3: jungle, savanna, cacti and hot springs; 4: buildings are walked through to
                                     // the ground under them, and built stone and wood count as buildings; 5: a chunk
                                     // read as air is no longer recorded 64 blocks deep; 6: packed chunks are unpacked
                                     // first, so they aren't read as air at all; 7: birch woods are their own kind)
        const int MaxWalkDown = 64;

        sealed class Region
        {
            public readonly ushort[] Heights = new ushort[RegionValues]; // quarter blocks; 0 = not recorded
            public readonly byte[] Kinds = new byte[RegionValues];        // LandKind
            public readonly int[] Versions = new int[ChunksPerRegion * ChunksPerRegion];
            public readonly byte[] Rules = new byte[ChunksPerRegion * ChunksPerRegion]; // KindRules each chunk was recorded with
            public readonly float[] Low = new float[ChunksPerRegion * ChunksPerRegion];  // each chunk's low ground (worked out when asked)
            public readonly int[] LowVersion = new int[ChunksPerRegion * ChunksPerRegion];
            public bool Dirty;
        }

        readonly string folder;
        readonly ILogger logger;
        readonly ConcurrentDictionary<long, Region> regions = new ConcurrentDictionary<long, Region>(PairKeys.Even);
        readonly object sync = new object();
        [ThreadStatic] static ushort[] scratch;
        [ThreadStatic] static byte[] kindScratch;
        [ThreadStatic] static IWorldChunk[] columnScratch;
        [ThreadStatic] static bool[] lookedScratch;
        [ThreadStatic] static bool[] groundTable;
        [ThreadStatic] static int groundTableFor;

        public HeightStore(string folder, ILogger logger)
        {
            this.folder = folder;
            this.logger = logger;
        }

        static long Key(int x, int z) => ((long)x << 32) | (uint)z;
        static int FloorDiv(int a, int b) => a >= 0 ? a / b : (a - b + 1) / b;

        string PathOf(int rx, int rz) => Path.Combine(folder, "heights_" + rx + "_" + rz + ".bin.gz");

        Region RegionOf(int chunkX, int chunkZ, bool create)
        {
            int rx = FloorDiv(chunkX, ChunksPerRegion), rz = FloorDiv(chunkZ, ChunksPerRegion);
            long key = Key(rx, rz);
            // (a region with no file is remembered as null, so it isn't looked for on disk again and again)
            if (regions.TryGetValue(key, out Region region) && (region != null || !create)) return region;
            lock (sync)
            {
                if (regions.TryGetValue(key, out region) && (region != null || !create)) return region;
                region ??= Load(rx, rz);
                if (region == null && !create)
                {
                    regions[key] = null;
                    return null;
                }
                region ??= new Region();
                regions[key] = region;
                return region;
            }
        }

        Region Load(int rx, int rz)
        {
            string path = PathOf(rx, rz);
            if (!File.Exists(path)) return null;
            try
            {
                using var file = File.OpenRead(path);
                using var gzip = new GZipStream(file, CompressionMode.Decompress);
                using var reader = new BinaryReader(gzip);
                int version = reader.ReadInt32();
                if (version != FileVersion && version != 3) return null;
                var region = new Region();
                byte[] bytes = reader.ReadBytes(RegionValues * 2);
                if (bytes.Length != RegionValues * 2) throw new EndOfStreamException();
                Buffer.BlockCopy(bytes, 0, region.Heights, 0, bytes.Length);
                byte[] kinds = reader.ReadBytes(RegionValues);
                if (kinds.Length != RegionValues) throw new EndOfStreamException();
                Buffer.BlockCopy(kinds, 0, region.Kinds, 0, kinds.Length);
                if (version >= 4)
                {
                    byte[] rules = reader.ReadBytes(region.Rules.Length);
                    if (rules.Length != region.Rules.Length) throw new EndOfStreamException();
                    Buffer.BlockCopy(rules, 0, region.Rules, 0, rules.Length);
                }
                else Array.Fill(region.Rules, (byte)1);
                for (int c = 0; c < region.Versions.Length; c++)
                    if (region.Heights[c * PerChunk * PerChunk] != 0) region.Versions[c] = 1;
                return region;
            }
            catch (Exception e)
            {
                logger.Warning("[enhancedmap] Could not read {0}, its heights will be recorded again: {1}", path, e.Message);
                return null;
            }
        }

        static int ChunkIndex(int chunkX, int chunkZ)
            => (chunkZ - FloorDiv(chunkZ, ChunksPerRegion) * ChunksPerRegion) * ChunksPerRegion
             + (chunkX - FloorDiv(chunkX, ChunksPerRegion) * ChunksPerRegion);

        // Changes whenever the chunk's heights change; 0 while none are recorded
        public int Version(int chunkX, int chunkZ)
        {
            Region region = RegionOf(chunkX, chunkZ, false);
            return region == null ? 0 : region.Versions[ChunkIndex(chunkX, chunkZ)];
        }

        public bool Has(int chunkX, int chunkZ) => Version(chunkX, chunkZ) != 0;

        // Not recorded yet, or recorded under older rules for telling kinds of land apart (kept and shown
        // until the chunk is loaded again and can be recorded anew)
        public bool NeedsCapture(int chunkX, int chunkZ)
        {
            Region region = RegionOf(chunkX, chunkZ, false);
            if (region == null) return true;
            int c = ChunkIndex(chunkX, chunkZ);
            return region.Versions[c] == 0 || region.Rules[c] < KindRules;
        }

        // The chunk's low ground, in blocks: the height a tenth of it lies below (so a single pit doesn't
        // count); NaN while none is recorded
        public float Low(int chunkX, int chunkZ)
        {
            Region region = RegionOf(chunkX, chunkZ, false);
            if (region == null) return float.NaN;
            int c = ChunkIndex(chunkX, chunkZ);
            int version = region.Versions[c];
            if (version == 0) return float.NaN;
            if (region.LowVersion[c] == version) return region.Low[c];
            Span<ushort> values = stackalloc ushort[PerChunk * PerChunk];
            new ReadOnlySpan<ushort>(region.Heights, c * PerChunk * PerChunk, values.Length).CopyTo(values);
            values.Sort();
            float low = values[values.Length / 10] * 0.25f;
            region.Low[c] = low;
            region.LowVersion[c] = version;
            return low;
        }

        // Copies the chunk's heights (in blocks) into dst at the given offset and row width; false if none
        public bool Read(int chunkX, int chunkZ, float[] dst, int offset, int rowWidth)
        {
            Region region = RegionOf(chunkX, chunkZ, false);
            if (region == null) return false;
            int c = ChunkIndex(chunkX, chunkZ);
            if (region.Versions[c] == 0) return false;
            int start = c * PerChunk * PerChunk;
            for (int z = 0; z < PerChunk; z++)
                for (int x = 0; x < PerChunk; x++)
                    dst[offset + z * rowWidth + x] = region.Heights[start + z * PerChunk + x] * 0.25f;
            return true;
        }

        // Copies the chunk's kinds of land into dst at the given offset and row width; false if none
        public bool ReadKinds(int chunkX, int chunkZ, byte[] dst, int offset, int rowWidth)
        {
            Region region = RegionOf(chunkX, chunkZ, false);
            if (region == null) return false;
            int c = ChunkIndex(chunkX, chunkZ);
            if (region.Versions[c] == 0) return false;
            int start = c * PerChunk * PerChunk;
            for (int z = 0; z < PerChunk; z++)
                Buffer.BlockCopy(region.Kinds, start + z * PerChunk, dst, offset + z * rowWidth, PerChunk);
            return true;
        }

        // Map thread: records a loaded chunk's ground heights and kinds of land. Returns true if they are new
        // or changed.
        public bool Capture(ICoreClientAPI capi, int chunkX, int chunkZ)
        {
            IBlockAccessor blocks = capi.World.GetLockFreeBlockAccessor();
            IMapChunk mapChunk = blocks.GetMapChunk(chunkX, chunkZ);
            ushort[] rain = mapChunk?.RainHeightMap;
            if (rain == null) return false;
            int surfaceY = rain[16 * 32 + 16];
            if (!(blocks.GetChunk(chunkX, surfaceY / 32, chunkZ) is IClientChunk chunk && chunk.LoadedFromServer)) return false;

            // Blocks are read the way the game's own map reads them (unpacking the chunk first): the game packs
            // chunks nobody has touched for a while, and a plain read of a packed chunk sees only air
            int chunkCount = capi.World.BlockAccessor.MapSizeY / 32;
            IWorldChunk[] column = columnScratch ??= new IWorldChunk[64];
            bool[] looked = lookedScratch ??= new bool[64];
            Array.Clear(looked);
            int Read(int lx, int y, int lz, int layer)
            {
                int cy = y / 32;
                if (y < 0 || cy >= chunkCount || cy >= column.Length) return 0;
                if (!looked[cy]) { column[cy] = blocks.GetChunk(chunkX, cy, chunkZ); looked[cy] = true; }
                IWorldChunk c = column[cy];
                return c == null ? -1 : c.UnpackAndReadBlock(((y % 32) * 32 + lz) * 32 + lx, layer);
            }
            ushort[] values = scratch ??= new ushort[PerChunk * PerChunk];
            byte[] kinds = kindScratch ??= new byte[PerChunk * PerChunk];
            bool measured = Measure(capi.World.Blocks, rain, Read, values, kinds);
            Array.Clear(column); // don't keep the chunks alive
            return measured && Put(chunkX, chunkZ, values, kinds);
        }

        // The block at a spot of a chunk column, 0 above and below the world, -1 where its chunk is missing
        public delegate int BlockReader(int lx, int y, int lz, int layer);

        // Works out a chunk's ground heights and kinds of land from its blocks (the client's or the server's). False if
        // they can't be told now.
        public static bool Measure(IList<Block> blockList, ushort[] rain, BlockReader reader, ushort[] values, byte[] kinds)
        {
            bool[] skip = GroundTable(blockList);
            byte[] kindOf = kindTable;
            bool missing = false;
            int Read(int lx, int y, int lz, int layer)
            {
                int id = reader(lx, y, lz, layer);
                if (id < 0) missing = true;
                return id;
            }
            Span<int> votes = stackalloc int[LandKind.Count];
            int unreached = 0;
            for (int hz = 0; hz < PerChunk; hz++)
            {
                for (int hx = 0; hx < PerChunk; hx++)
                {
                    int sum = 0;
                    votes.Clear();
                    for (int dz = 0; dz < 2; dz++)
                    {
                        for (int dx = 0; dx < 2; dx++)
                        {
                            int lx = hx * 2 + dx, lz = hz * 2 + dz;
                            int y = rain[lz * 32 + lx];
                            int top = y;
                            // Water (or lava) at the top: its surface is the ground
                            int fluidId = Read(lx, y, lz, BlockLayersAccess.Fluid);
                            Block fluid = fluidId > 0 && fluidId < blockList.Count ? blockList[fluidId] : null;
                            if (fluid != null && fluid.IsLiquid())
                            {
                                votes[fluid.LiquidCode == "lava" ? LandKind.Lava : LandKind.Water]++;
                                sum += y;
                                continue;
                            }
                            // Down through leaves, logs, plants and thin snow to the ground, noting trees
                            byte tree = 0;
                            bool cactus = false, spring = false, built = false, reached = false;
                            int id = 0, builtTop = -1;
                            for (int step = 0; step < MaxWalkDown && y > 1; step++)
                            {
                                id = Read(lx, y, lz, BlockLayersAccess.Default);
                                if (missing) break;
                                if (id < 0 || id >= skip.Length || !skip[id]) { reached = true; break; }
                                byte k = kindOf[id];
                                if (k == LandKind.Settlement && !built) { built = true; builtTop = y; }
                                if (tree == 0 && LandKind.IsTrees(k)) tree = k;
                                cactus |= k == LandKind.Cactus;
                                spring |= k == LandKind.HotSpring; // its bacteria mat, a thin layer on the ground
                                y--;
                            }
                            // A building too deep to see the bottom of (a buried ruin): its top is the ground
                            if (!reached && built) { y = builtTop; id = 0; }
                            // Nothing but air all the way down (a rare deep overhang, or blocks not readable yet):
                            // keep the top
                            else if (!reached) { y = top; id = 0; unreached++; }
                            byte ground = id > 0 && id < kindOf.Length ? kindOf[id] : LandKind.Plains;
                            if (built && ground != LandKind.Water) ground = LandKind.Settlement;
                            if (ground == LandKind.Water)
                            {
                                // Ice on a lake (a water kind of block that isn't liquid)
                            }
                            else if (spring) ground = LandKind.HotSpring;
                            else if (cactus) ground = LandKind.Cactus;
                            else if (tree != 0 && ground != LandKind.Snow) ground = tree;
                            else if (LandKind.IsTrees(ground)) ground = LandKind.Plains; // a log lying on the ground
                            votes[ground]++;
                            sum += y;
                        }
                    }
                    values[hz * PerChunk + hx] = (ushort)Math.Max(1, sum); // the sum of four is the height in quarters
                    int best = LandKind.Plains;
                    for (int k = 1; k < LandKind.Count; k++)
                        if (votes[k] > votes[best] || (votes[k] == votes[best] && best == LandKind.Plains && votes[k] > 0)) best = k;
                    // Small things that matter on a map win with a single column of the four
                    if (votes[LandKind.HotSpring] > 0) best = LandKind.HotSpring;
                    else if (votes[LandKind.Cactus] > 0 && best != LandKind.Water) best = LandKind.Cactus;
                    kinds[hz * PerChunk + hx] = (byte)best;
                }
            }
            // A chunk of the column missing, or many columns with no ground found: leave it to be recorded later
            // (recording it now would put flat land 64 blocks deep and make everything around it look high)
            return !missing && unreached <= 32 * 32 / 8;
        }

        // Map thread: records a chunk's ground heights and kinds of land. Returns true if they are new or changed.
        // stopgap: only a guess, to be recorded properly as soon as the land is seen (see NeedsCapture)
        public bool Put(int chunkX, int chunkZ, ushort[] values, byte[] kinds, bool stopgap = false)
        {
            Region region = RegionOf(chunkX, chunkZ, true);
            int c = ChunkIndex(chunkX, chunkZ);
            int start = c * PerChunk * PerChunk;
            bool changed = region.Versions[c] == 0;
            for (int i = 0; i < values.Length && !changed; i++) changed = region.Heights[start + i] != values[i] || region.Kinds[start + i] != kinds[i];
            byte rules = (byte)(stopgap ? 1 : KindRules);
            if (region.Rules[c] != rules)
            {
                region.Rules[c] = rules;
                region.Dirty = true;
            }
            if (!changed) return false;
            lock (sync)
            {
                Array.Copy(values, 0, region.Heights, start, values.Length);
                Array.Copy(kinds, 0, region.Kinds, start, kinds.Length);
                region.Versions[c]++;
                region.Dirty = true;
            }
            return true;
        }

        // Which blocks the ground lies under: air, leaves, logs, plants and thin snow (snow on the ground or
        // on the trees; full snow blocks, as on glaciers, count as ground). Also each block's kind of land,
        // the way the game's own map sorts blocks (a block's mapColorCode, else by its material).
        [ThreadStatic] static byte[] kindTable;
        static readonly string[] ConiferWoods = { "pine", "larch", "spruce", "fir", "redwood", "cedar", "cypress", "hemlock", "sequoia", "yew" };

        static bool[] GroundTable(IList<Block> list)
        {
            if (groundTable != null && groundTableFor == list.Count) return groundTable;
            var table = new bool[list.Count];
            var kinds = new byte[list.Count];
            for (int id = 0; id < list.Count; id++)
            {
                Block block = list[id];
                if (block == null) continue;
                kinds[id] = KindOf(block);
                EnumBlockMaterial m = block.BlockMaterial;
                // (buildings too: the ground is what they stand on, so a tower can't read as a rock pillar)
                table[id] = id == 0 || m is EnumBlockMaterial.Leaves or EnumBlockMaterial.Plant or EnumBlockMaterial.Air
                    || (m == EnumBlockMaterial.Wood && LandKind.IsTrees(kinds[id]))
                    || (m == EnumBlockMaterial.Snow && !IsFullBlock(block))
                    || kinds[id] == LandKind.Settlement;
            }
            groundTable = table;
            kindTable = kinds;
            groundTableFor = list.Count;
            return table;
        }

        static byte KindOf(Block block)
        {
            string code = block.Attributes?["mapColorCode"]?.AsString();
            string path = block.Code?.Path ?? "";
            if (path.StartsWith("hotspringbacteria") || path.StartsWith("sludgygravel")) return LandKind.HotSpring;
            if (path.StartsWith("saguarocactus") || path.StartsWith("barrelcactus") || path.StartsWith("silvertorchcactus")) return LandKind.Cactus;
            if (path.StartsWith("ferntree") || path.StartsWith("bamboo")) return LandKind.Jungle;
            // The game's map counts gravel as desert; on a drawn map it's bare stony ground, not dunes
            if (path.StartsWith("gravel") || block.BlockMaterial == EnumBlockMaterial.Gravel) return LandKind.Rock;
            switch (code)
            {
                case "forest": return TreeKind(path);
                case "desert": return LandKind.Desert;
                case "lake": case "ocean": return LandKind.Water;
                case "glacier": return LandKind.Snow;
                case "settlement": case "road": return LandKind.Settlement;
                case "devastation": return LandKind.Devastation;
                case "lava": return LandKind.Lava;
                case "land": case "plant": case "wetland": return LandKind.Plains;
            }
            switch (block.BlockMaterial)
            {
                case EnumBlockMaterial.Leaves: return TreeKind(path);
                // logs and branches of trees; planks, beams, doors and other woodwork are buildings
                case EnumBlockMaterial.Wood: return GrownWood(path) ? TreeKind(path) : LandKind.Settlement;
                case EnumBlockMaterial.Sand: return LandKind.Desert;
                case EnumBlockMaterial.Stone: return Built(path) ? LandKind.Settlement : LandKind.Rock;
                case EnumBlockMaterial.Ore: return LandKind.Rock;
                case EnumBlockMaterial.Snow: return LandKind.Snow;
                case EnumBlockMaterial.Ice: return path.Contains("lakeice") ? LandKind.Water : LandKind.Snow;
                case EnumBlockMaterial.Water: return LandKind.Water;
                case EnumBlockMaterial.Lava: return LandKind.Lava;
                case EnumBlockMaterial.Brick:
                case EnumBlockMaterial.Ceramic:
                case EnumBlockMaterial.Metal:
                case EnumBlockMaterial.Cloth:
                case EnumBlockMaterial.Glass: return LandKind.Settlement;
                default: return LandKind.Plains;
            }
        }

        // Wood that grows: logs (not the placed ones builders use), branches and the like
        static bool GrownWood(string path)
            => !path.Contains("placed") && (path.StartsWith("log") || path.Contains("leaves") || path.Contains("branch")
                || path.Contains("trunk") || path.StartsWith("ferntree") || path.StartsWith("bamboo"));

        // Stone that was worked by someone, as its code tells (natural rock is rock-, crackedrock-, ore- and the like)
        static readonly string[] BuiltStone = { "polished", "brick", "slab", "stair", "wall", "fence", "pillar", "plaster",
            "tile", "cobble", "chisel", "microblock", "carved", "statue", "path", "roof", "door", "window", "aged", "drystone",
            "altar", "coffin", "quern", "forge" };
        static bool Built(string path)
        {
            if (path.StartsWith("rock-") || path.StartsWith("crackedrock")) return false;
            foreach (string word in BuiltStone) if (path.Contains(word)) return true;
            return false;
        }

        static readonly string[] JungleWoods = { "kapok", "ebony", "purpleheart", "mahogany", "teak", "rubber", "banana", "palm" };

        static byte TreeKind(string path)
        {
            foreach (string wood in ConiferWoods) if (path.Contains(wood)) return LandKind.Conifer;
            foreach (string wood in JungleWoods) if (path.Contains(wood)) return LandKind.Jungle;
            if (path.Contains("acacia")) return LandKind.Savanna;
            if (path.Contains("birch")) return LandKind.Birch;
            return LandKind.Forest;
        }

        static bool IsFullBlock(Block block)
        {
            var boxes = block.CollisionBoxes;
            if (boxes == null || boxes.Length == 0) return false;
            float top = 0;
            foreach (var box in boxes) top = Math.Max(top, box.Y2);
            return top > 0.9f;
        }

        // Saving: copies the changed regions, then compresses and writes them on a background task
        Task saving = Task.CompletedTask;

        public void SaveDirty(bool wait = false)
        {
            var snapshots = new List<(int X, int Z, ushort[] Heights, byte[] Kinds, byte[] Rules)>();
            lock (sync)
            {
                foreach (var pair in regions)
                {
                    if (pair.Value == null || !pair.Value.Dirty) continue;
                    pair.Value.Dirty = false;
                    snapshots.Add(((int)(pair.Key >> 32), (int)pair.Key, (ushort[])pair.Value.Heights.Clone(), (byte[])pair.Value.Kinds.Clone(), (byte[])pair.Value.Rules.Clone()));
                }
                if (snapshots.Count > 0) saving = saving.ContinueWith(_ => Write(snapshots), TaskScheduler.Default);
            }
            if (wait) saving.Wait();
        }

        void Write(List<(int X, int Z, ushort[] Heights, byte[] Kinds, byte[] Rules)> snapshots)
        {
            try
            {
                Directory.CreateDirectory(folder);
            }
            catch (Exception e)
            {
                logger.Warning("[enhancedmap] Could not create {0}: {1}", folder, e.Message);
                return;
            }
            foreach (var snap in snapshots)
            {
                string path = PathOf(snap.X, snap.Z);
                try
                {
                    var bytes = new byte[snap.Heights.Length * 2];
                    Buffer.BlockCopy(snap.Heights, 0, bytes, 0, bytes.Length);
                    using var mem = new MemoryStream();
                    using (var gzip = new GZipStream(mem, CompressionLevel.Optimal, true))
                    using (var writer = new BinaryWriter(gzip))
                    {
                        writer.Write(FileVersion);
                        writer.Write(bytes);
                        writer.Write(snap.Kinds);
                        writer.Write(snap.Rules);
                    }
                    File.WriteAllBytes(path + ".tmp", mem.ToArray());
                    File.Move(path + ".tmp", path, true);
                }
                catch (Exception e)
                {
                    logger.Warning("[enhancedmap] Could not save {0}: {1}", path, e.Message);
                }
            }
        }
    }

    // Kinds of land on the hand-drawn map (saved in the height files; don't renumber)
    public static class LandKind
    {
        public const byte None = 0, Plains = 1, Forest = 2, Conifer = 3, Desert = 4, Water = 5, Snow = 6, Rock = 7,
            Settlement = 8, Lava = 9, Devastation = 10, Jungle = 11, Savanna = 12, Cactus = 13, HotSpring = 14, Birch = 15;
        public const int Count = 16;

        // Land under trees of any kind
        public static bool IsTrees(byte k) => k == Forest || k == Conifer || k == Jungle || k == Savanna || k == Birch;
        // Sandy desert, with or without cacti
        public static bool IsDesert(byte k) => k == Desert || k == Cactus;
    }
}
