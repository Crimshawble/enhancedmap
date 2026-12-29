using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using ProtoBuf;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace EnhancedMap
{
    // Client to server: the top of the land in these chunk columns, please
    [ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
    public class EnhancedMapLandRequest
    {
        public int Batch;
        public bool Ground; // the ground's heights and kinds of land (GroundFill), not the top
        public int[] X, Z;
    }

    // Server to client: the answer (LandTop.Write, one after another; columns it doesn't have are left out)
    [ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
    public class EnhancedMapLand
    {
        public int Batch;
        public bool Refused; // the server doesn't allow it, or can't
        public bool Ground; // what's in it: see LandGround, or LandTop
        public byte[] Land;
    }

    // What the game's own map code reads of one chunk column to draw its picture, and no more: the highest block of
    // every spot, the few blocks beside or under them it looks at, the heights along the sides, and the climate.
    // With it, land that isn't loaded can be drawn in other colors without loading it.
    public class LandTop
    {
        const int Size = 32;
        public int X, Z;
        public ushort[] Heights;                 // Size * Size
        public int[] Top;                        // block IDs at those heights
        public ushort[] West, North;             // the heights along the neighbors' edges (null: no neighbor)
        public int Corner = -1;                  // and at the corner between them
        public int[] Climate = new int[4];       // at the four corners
        public readonly Dictionary<int, int> Others = new Dictionary<int, int>(); // other blocks looked at, by Key

        // A block near the column: lx and lz from -1 to Size
        static int Key(int lx, int y, int lz) => (y << 12) | ((lz + 1) << 6) | (lx + 1);

        public int BlockAt(int lx, int y, int lz)
        {
            if (lx >= 0 && lz >= 0 && lx < Size && lz < Size && Heights[lz * Size + lx] == y) return Top[lz * Size + lx];
            return Others.TryGetValue(Key(lx, y, lz), out int id) ? id : 0;
        }

        public void SetOther(int lx, int y, int lz, int id)
        {
            if (id != 0) Others[Key(lx, y, lz)] = id;
        }

        public int ClimateAt(int worldX, int worldZ)
        {
            float fx = Math.Clamp((worldX - X * Size) / (float)Size, 0, 1), fz = Math.Clamp((worldZ - Z * Size) / (float)Size, 0, 1);
            int result = 0;
            for (int shift = 0; shift < 24; shift += 8)
            {
                float a = (Climate[0] >> shift) & 255, b = (Climate[1] >> shift) & 255, c = (Climate[2] >> shift) & 255, d = (Climate[3] >> shift) & 255;
                float top = a + (b - a) * fx, bottom = c + (d - c) * fx;
                result |= (int)(top + (bottom - top) * fz + 0.5f) << shift;
            }
            return result;
        }

        public void Write(BinaryWriter to)
        {
            to.Write(X); to.Write(Z);
            foreach (ushort h in Heights) to.Write(h);
            foreach (int id in Top) to.Write7BitEncodedInt(id);
            to.Write((byte)((West != null ? 1 : 0) | (North != null ? 2 : 0)));
            if (West != null) foreach (ushort h in West) to.Write(h);
            if (North != null) foreach (ushort h in North) to.Write(h);
            to.Write(Corner);
            foreach (int c in Climate) to.Write(c);
            to.Write7BitEncodedInt(Others.Count);
            foreach (var pair in Others) { to.Write7BitEncodedInt(pair.Key); to.Write7BitEncodedInt(pair.Value); }
        }

        public static LandTop Read(BinaryReader from)
        {
            var land = new LandTop { X = from.ReadInt32(), Z = from.ReadInt32(), Heights = new ushort[Size * Size], Top = new int[Size * Size] };
            for (int i = 0; i < land.Heights.Length; i++) land.Heights[i] = from.ReadUInt16();
            for (int i = 0; i < land.Top.Length; i++) land.Top[i] = from.Read7BitEncodedInt();
            byte sides = from.ReadByte();
            if ((sides & 1) != 0) { land.West = new ushort[Size]; for (int i = 0; i < Size; i++) land.West[i] = from.ReadUInt16(); }
            if ((sides & 2) != 0) { land.North = new ushort[Size]; for (int i = 0; i < Size; i++) land.North[i] = from.ReadUInt16(); }
            land.Corner = from.ReadInt32();
            for (int i = 0; i < 4; i++) land.Climate[i] = from.ReadInt32();
            for (int n = from.Read7BitEncodedInt(); n > 0; n--) { int key = from.Read7BitEncodedInt(); land.Others[key] = from.Read7BitEncodedInt(); }
            return land;
        }

        public static byte[] Pack(List<LandTop> all)
        {
            using var bytes = new MemoryStream();
            using (var writer = new BinaryWriter(new DeflateStream(bytes, CompressionLevel.Fastest)))
            {
                writer.Write(all.Count);
                foreach (LandTop land in all) land.Write(writer);
            }
            return bytes.ToArray();
        }

        public static List<LandTop> Unpack(byte[] bytes)
        {
            using var reader = new BinaryReader(new BufferedStream(new DeflateStream(new MemoryStream(bytes), CompressionMode.Decompress), 16384));
            int count = reader.ReadInt32();
            var all = new List<LandTop>(Math.Min(count, 256));
            for (int i = 0; i < count; i++) all.Add(Read(reader));
            return all;
        }
    }

    // The ground's heights and kinds of land of one chunk column, as HeightStore records them
    public class LandGround
    {
        const int Values = HeightStore.PerChunk * HeightStore.PerChunk;
        public int X, Z;
        public readonly ushort[] Heights = new ushort[Values];
        public readonly byte[] Kinds = new byte[Values];

        public static byte[] Pack(List<LandGround> all)
        {
            using var bytes = new MemoryStream();
            using (var writer = new BinaryWriter(new DeflateStream(bytes, CompressionLevel.Fastest)))
            {
                writer.Write(all.Count);
                foreach (LandGround land in all)
                {
                    writer.Write(land.X); writer.Write(land.Z);
                    foreach (ushort h in land.Heights) writer.Write(h);
                    writer.Write(land.Kinds);
                }
            }
            return bytes.ToArray();
        }

        public static List<LandGround> Unpack(byte[] bytes)
        {
            using var reader = new BinaryReader(new BufferedStream(new DeflateStream(new MemoryStream(bytes), CompressionMode.Decompress), 16384));
            int count = reader.ReadInt32();
            var all = new List<LandGround>(Math.Clamp(count, 0, 256));
            for (int i = 0; i < count; i++)
            {
                var land = new LandGround { X = reader.ReadInt32(), Z = reader.ReadInt32() };
                for (int k = 0; k < Values; k++) land.Heights[k] = reader.ReadUInt16();
                if (reader.Read(land.Kinds, 0, Values) != Values) throw new EndOfStreamException();
                all.Add(land);
            }
            return all;
        }
    }

    // Reads the top of land straight from the save file, without loading it into the world: nothing is generated,
    // nothing wakes up, nothing is written. Used by one background thread at a time.
    public class LandTopReader : IDisposable
    {
        const int Size = 32;
        const int KeepChunks = 160;
        static readonly MethodInfo ChunkFromBytes = AccessTools.Method(AccessTools.TypeByName("Vintagestory.Server.ServerChunk"), "FromBytes");
        static readonly MethodInfo MapChunkFromBytes = AccessTools.Method(AccessTools.TypeByName("Vintagestory.Server.ServerMapChunk"), "FromBytes");
        static readonly MethodInfo RegionFromBytes = AccessTools.Method(AccessTools.TypeByName("Vintagestory.Server.ServerMapRegion"), "FromBytes");

        readonly ICoreServerAPI sapi;
        readonly IBlockAccessor loaded;
        readonly Microsoft.Data.Sqlite.SqliteConnection connection;
        readonly Microsoft.Data.Sqlite.SqliteCommand chunkCommand, mapChunkCommand, regionCommand;
        readonly object dataPool;
        readonly Dictionary<ulong, IWorldChunk> chunks = new Dictionary<ulong, IWorldChunk>();
        readonly List<IWorldChunk> own = new List<IWorldChunk>(); // read here, not the world's
        readonly Dictionary<ulong, ushort[]> heights = new Dictionary<ulong, ushort[]>();
        readonly Dictionary<ulong, IntDataMap2D> climates = new Dictionary<ulong, IntDataMap2D>();

        public LandTopReader(ICoreServerAPI sapi)
        {
            this.sapi = sapi;
            loaded = sapi.World.BlockAccessor;
            var path = (string)AccessTools.Method(sapi.World.GetType(), "GetSaveFilepath").Invoke(sapi.World, null);
            Type pool = ChunkFromBytes.GetParameters()[1].ParameterType;
            dataPool = Activator.CreateInstance(pool, Size, sapi.World);
            connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false
            }.ToString());
            connection.Open();
            chunkCommand = Command("chunk"); mapChunkCommand = Command("mapchunk"); regionCommand = Command("mapregion");
        }

        Microsoft.Data.Sqlite.SqliteCommand Command(string table)
        {
            var command = connection.CreateCommand();
            command.CommandText = "SELECT data FROM " + table + " WHERE position=$position";
            command.Parameters.Add("$position", Microsoft.Data.Sqlite.SqliteType.Integer);
            return command;
        }

        static byte[] Row(Microsoft.Data.Sqlite.SqliteCommand command, ulong position)
        {
            command.Parameters[0].Value = (long)position;
            return command.ExecuteScalar() as byte[];
        }

        static ulong At(int x, int y, int z) => (uint)x | ((ulong)(uint)z << 27) | ((ulong)(uint)y << 54);

        IWorldChunk Chunk(int x, int y, int z)
        {
            if (y < 0 || y * Size >= sapi.WorldManager.MapSizeY) return null;
            ulong at = At(x, y, z);
            if (chunks.TryGetValue(at, out IWorldChunk chunk)) return chunk;
            chunk = loaded.GetChunk(x, y, z); // land in use may have changed since it was last saved
            if (chunk == null)
            {
                byte[] row = Row(chunkCommand, at);
                if (row != null)
                {
                    chunk = (IWorldChunk)ChunkFromBytes.Invoke(null, new[] { row, dataPool, sapi.World });
                    own.Add(chunk);
                }
            }
            return chunks[at] = chunk;
        }

        ushort[] HeightsOf(int x, int z)
        {
            ulong at = At(x, 0, z);
            if (heights.TryGetValue(at, out ushort[] map)) return map;
            IMapChunk mapChunk = loaded.GetMapChunk(x, z);
            if (mapChunk == null && Row(mapChunkCommand, at) is byte[] row) mapChunk = (IMapChunk)MapChunkFromBytes.Invoke(null, new object[] { row });
            return heights[at] = (ushort[])mapChunk?.RainHeightMap?.Clone();
        }

        // The game's own default where there's no climate map
        const int NoClimate = 11842740;

        int ClimateAt(int worldX, int worldZ)
        {
            int region = sapi.WorldManager.RegionSize, rx = worldX / region, rz = worldZ / region;
            ulong at = At(rx, 0, rz);
            if (!climates.TryGetValue(at, out IntDataMap2D map))
            {
                IMapRegion mapRegion = loaded.GetMapRegion(rx, rz);
                if (mapRegion == null && Row(regionCommand, at) is byte[] row) mapRegion = (IMapRegion)RegionFromBytes.Invoke(null, new object[] { row });
                climates[at] = map = mapRegion?.ClimateMap;
            }
            if (map == null || map.InnerSize <= 0) return NoClimate;
            float scale = map.InnerSize / (float)region;
            return map.GetColorLerpedCorrectly(worldX % region * scale, worldZ % region * scale);
        }

        static bool IsLake(Block block) => block.BlockMaterial == EnumBlockMaterial.Water
            || block.BlockMaterial == EnumBlockMaterial.Ice && block.Code.Path != "glacierice";

        // Null if the save doesn't have the column
        public LandTop Read(int x, int z)
        {
            if (chunks.Count > KeepChunks) Forget();
            ushort[] own = HeightsOf(x, z);
            if (own == null || own.Length < Size * Size) return null;
            var land = new LandTop { X = x, Z = z, Heights = (ushort[])own.Clone(), Top = new int[Size * Size] };
            var column = new IWorldChunk[sapi.WorldManager.MapSizeY / Size];

            // Ponds cut off at a chunk border (see PondHeights) are put right here too
            for (int i = 0; i < Size * Size; i++)
            {
                int y = land.Heights[i];
                while (y + 1 < column.Length * Size && Block(column, x, z, i, y + 1, BlockLayersAccess.Fluid) != 0) y++;
                land.Heights[i] = (ushort)y;
                if (y >= column.Length * Size) continue; // (no height recorded: the game skips it too)
                int id = Block(column, x, z, i, y, BlockLayersAccess.FluidOrSolid);
                if (id < 0) return null;
                land.Top[i] = id;

                // Under snow, the ground; beside water, the neighbors (for the shoreline)
                Block block = sapi.World.Blocks[id];
                int lx = i % Size, lz = i / Size;
                if (block.BlockMaterial == EnumBlockMaterial.Snow && y > 0)
                {
                    y--;
                    id = Block(column, x, z, i, y, BlockLayersAccess.FluidOrSolid);
                    if (id < 0) return null;
                    land.SetOther(lx, y, lz, id);
                    block = sapi.World.Blocks[id];
                }
                if (!IsLake(block)) continue;
                Beside(land, column, lx - 1, y, lz); Beside(land, column, lx + 1, y, lz);
                Beside(land, column, lx, y, lz - 1); Beside(land, column, lx, y, lz + 1);
            }

            ushort[] west = HeightsOf(x - 1, z), north = HeightsOf(x, z - 1), corner = HeightsOf(x - 1, z - 1);
            if (west != null) { land.West = new ushort[Size]; for (int i = 0; i < Size; i++) land.West[i] = west[i * Size + Size - 1]; }
            if (north != null) { land.North = new ushort[Size]; for (int i = 0; i < Size; i++) land.North[i] = north[(Size - 1) * Size + i]; }
            if (corner != null) land.Corner = corner[Size * Size - 1];
            for (int i = 0; i < 4; i++) land.Climate[i] = ClimateAt((x + i % 2) * Size - i % 2, (z + i / 2) * Size - i / 2);
            return land;
        }

        // The ground under a column, for the drawn map. Null if the save doesn't have the column
        public LandGround ReadGround(int x, int z)
        {
            if (chunks.Count > KeepChunks) Forget();
            ushort[] own = HeightsOf(x, z);
            if (own == null || own.Length < Size * Size) return null;
            var column = new IWorldChunk[sapi.WorldManager.MapSizeY / Size];
            int Read(int lx, int y, int lz, int layer) => y < 0 || y >= column.Length * Size ? 0 : Block(column, x, z, lz * Size + lx, y, layer);
            var heights = (ushort[])own.Clone();
            for (int i = 0; i < Size * Size; i++) // (ponds cut off at a chunk border: see PondHeights)
                while (heights[i] + 1 < column.Length * Size && Block(column, x, z, i, heights[i] + 1, BlockLayersAccess.Fluid) != 0) heights[i]++;
            var land = new LandGround { X = x, Z = z };
            return HeightStore.Measure(sapi.World.Blocks, heights, Read, land.Heights, land.Kinds) ? land : null;
        }

        // The block at a spot of the column, or -1 if its chunk is missing
        int Block(IWorldChunk[] column, int x, int z, int i, int y, int layer)
        {
            IWorldChunk chunk = column[y / Size] ??= Chunk(x, y / Size, z);
            return chunk == null ? (layer == BlockLayersAccess.Fluid ? 0 : -1) : chunk.UnpackAndReadBlock(y % Size * Size * Size + i, layer);
        }

        void Beside(LandTop land, IWorldChunk[] column, int lx, int y, int lz)
        {
            bool inside = lx >= 0 && lz >= 0 && lx < Size && lz < Size;
            IWorldChunk chunk = inside ? column[y / Size] : Chunk(land.X + (lx < 0 ? -1 : lx >= Size ? 1 : 0), y / Size, land.Z + (lz < 0 ? -1 : lz >= Size ? 1 : 0));
            if (chunk == null) return;
            land.SetOther(lx, y, lz, chunk.UnpackAndReadBlock((y % Size * Size + (lz + Size) % Size) * Size + (lx + Size) % Size, BlockLayersAccess.FluidOrSolid));
        }

        // Lets go of what was read so far
        public void Forget()
        {
            foreach (IWorldChunk chunk in own) chunk.Dispose();
            own.Clear();
            chunks.Clear();
            if (heights.Count > 4096) heights.Clear();
            if (climates.Count > 64) climates.Clear();
        }

        public void Dispose()
        {
            Forget();
            chunkCommand.Dispose(); mapChunkCommand.Dispose(); regionCommand.Dispose();
            connection.Dispose();
        }
    }

    // Draws a LandTop with the game's own map code: while Current is set (on that thread only), the code reads its
    // chunks from there instead of from the world.
    [HarmonyPatch(typeof(ChunkMapLayer), nameof(ChunkMapLayer.GenerateChunkImage))]
    public static class LandTopPainter
    {
        const int Size = 32;
        [ThreadStatic] public static LandTop Current;
        [ThreadStatic] public static bool CurrentFullColor;

        // Map thread. Null if the game's code made nothing of it
        public static int[] Paint(ChunkMapLayer layer, LandTop land, bool fullColor)
        {
            Current = land; CurrentFullColor = fullColor;
            try { return layer.GenerateChunkImage(new FastVec2i(land.X, land.Z), MapChunkAt(null, land.X, land.Z), fullColor); }
            finally { Current = null; }
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            MethodInfo chunk = AccessTools.Method(typeof(IBlockAccessor), "GetChunk", new[] { typeof(int), typeof(int), typeof(int) });
            MethodInfo mapChunk = AccessTools.Method(typeof(IBlockAccessor), "GetMapChunk", new[] { typeof(int), typeof(int) });
            foreach (CodeInstruction op in code)
            {
                if (chunk != null && op.Calls(chunk)) { op.opcode = OpCodes.Call; op.operand = AccessTools.Method(typeof(LandTopPainter), nameof(ChunkAt)); }
                else if (mapChunk != null && op.Calls(mapChunk)) { op.opcode = OpCodes.Call; op.operand = AccessTools.Method(typeof(LandTopPainter), nameof(MapChunkAt)); }
                yield return op;
            }
        }

        public static IWorldChunk ChunkAt(IBlockAccessor world, int x, int y, int z)
        {
            LandTop land = Current;
            if (land == null) return world.GetChunk(x, y, z);
            if (Math.Abs(x - land.X) > 1 || Math.Abs(z - land.Z) > 1) return null;
            var chunk = DispatchProxy.Create<IClientChunk, StandInChunk>();
            var stand = (StandInChunk)(object)chunk;
            stand.Land = land; stand.X = (x - land.X) * Size; stand.Y = y * Size; stand.Z = (z - land.Z) * Size;
            return chunk;
        }

        public static IMapChunk MapChunkAt(IBlockAccessor world, int x, int z)
        {
            LandTop land = Current;
            if (land == null) return world.GetMapChunk(x, z);
            ushort[] heights = null;
            if (x == land.X && z == land.Z) heights = land.Heights;
            else if (x == land.X - 1 && z == land.Z && land.West != null)
            {
                heights = new ushort[Size * Size];
                for (int i = 0; i < Size; i++) heights[i * Size + Size - 1] = land.West[i];
            }
            else if (x == land.X && z == land.Z - 1 && land.North != null)
            {
                heights = new ushort[Size * Size];
                Array.Copy(land.North, 0, heights, (Size - 1) * Size, Size);
            }
            else if (x == land.X - 1 && z == land.Z - 1 && land.Corner >= 0)
            {
                heights = new ushort[Size * Size];
                heights[Size * Size - 1] = (ushort)land.Corner;
            }
            if (heights == null) return null;
            var map = DispatchProxy.Create<IMapChunk, StandInMapChunk>();
            ((StandInMapChunk)(object)map).Heights = heights;
            return map;
        }

        // Answers only what the map code asks of a chunk
        public class StandInChunk : DispatchProxy
        {
            public LandTop Land;
            public int X, Y, Z;

            protected override object Invoke(MethodInfo method, object[] args)
            {
                switch (method.Name)
                {
                    case "UnpackAndReadBlock":
                        int i = (int)args[0];
                        return Land.BlockAt(X + i % Size, Y + i / (Size * Size), Z + i / Size % Size);
                    case "get_LoadedFromServer": return true;
                }
                return method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
            }
        }

        public class StandInMapChunk : DispatchProxy
        {
            public ushort[] Heights;
            protected override object Invoke(MethodInfo method, object[] args)
            {
                if (method.Name == "get_RainHeightMap") return Heights;
                return method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
            }
        }
    }
}
