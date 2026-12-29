using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace EnhancedMap
{
    // The hand-drawn map's symbols, like a hand-drawn fantasy map: bunches of trees in forests (round
    // ones, or pointed ones in conifer forests), tufts of grass on plains, dunes in deserts, hills and
    // mountains where the land rises, and little waves out on open water.
    //
    // They are drawn as a layer over the map (not into its pictures, which have one pixel per block), so
    // they stay crisp at any zoom. Each chunk's symbols are worked out once from the kinds of land and
    // heights HeightStore recorded, at spots fixed to the world. Zoomed out, symbols keep their size on
    // screen and fewer are shown (each has a rank; the farther out, the fewer ranks pass), so the map
    // never turns to mush. Each symbol fades and darkens with the memory of the land under it, the same
    // way the land does, and rides the storm's warp.
    public partial class MapSymbols : IDisposable
    {
        // Sprites in the atlas, by index
        const int TreeRound = 0, TreeRoundCount = 6;
        const int Conifer = 6, ConiferCount = 5;
        const int Mountain = 11, MountainCount = 8;
        const int SnowMountain = 19, SnowMountainCount = 4;
        const int Hill = 23, HillCount = 4;
        const int Tuft = 27, TuftCount = 5;
        const int Dune = 32, DuneCount = 4;
        const int Wave = 36, WaveCount = 2;
        const int Bush = 38, BushCount = 2;
        const int Rocks = 40, RocksCount = 2;
        const int Spire = 42, SpireCount = 2;          // and three more at SpireMore
        const int SpireMore = 59, SpireMoreCount = 3, CragVariants = SpireCount + SpireMoreCount;
        const int JungleTree = 44, JungleTreeCount = 3;
        const int FernTree = 47, FernTreeCount = 2;
        const int Bamboo = 49, BambooCount = 1;
        const int Acacia = 50, AcaciaCount = 2;
        const int Saguaro = 52, SaguaroCount = 2;
        const int BarrelCactus = 54, BarrelCactusCount = 1;
        const int Skull = 55, SkullCount = 2;
        const int HotSpringPool = 57, HotSpringPoolCount = 2;
        // Added in 1.13.19: more kinds of trees, rocks and hot springs
        const int Oak = 62, OakCount = 2;
        const int Poplar = 64;
        const int Birch = 65, BirchCount = 2;
        const int Snag = 67;
        const int RocksMore = 68, RocksMoreCount = 3;
        const int HotSpringMore = 71, HotSpringMoreCount = 2;
        const int SpriteCount = 73;
        const int AtlasColumns = 8, AtlasRows = 10;
        const int SmallCell = 32, MediumCell = 64, LargeCell = 128;
        const float AnchorX = 0.5f, AnchorY = 0.8f; // where in its cell a sprite stands on the land

        const int Per = HeightStore.PerChunk, Across = 3 * Per; // recorded values: 2 blocks each
        const int ChunkSize = 32;

        public struct Symbol
        {
            public float X, Z;     // world position it stands on
            public float Size;     // its cell's height, in blocks
            public float Stretch;  // its width as a share of that
            public byte Sprite;
            public byte R, G, B;   // a tint, so no two look quite alike
            public float Rank;     // shown while the zoom lets this rank through
        }

        sealed class ChunkSymbols
        {
            public Symbol[] List;     // sorted by rank
            public float[] Coast;     // shorelines: x1, z1, x2, z2, line (0 the shore, 1 and 2 echoes out in the water)
            public float[] Cliffs;    // cliff lines: x1, z1, x2, z2, line, drop, big, and where its brink is
            public ulong[] Brinks;    // which 2 by 2 block cells of the chunk its brink line runs through
            public float[] Hachures;  // strokes down each cliff: 4 points along the fall of the land, then how dark
            public long Key;          // the recorded data it was worked out from
            public double CheckedAt;  // when the key was last compared
            public float[] Covers;
            public bool CoversClear;
            public double CoversAt = double.MinValue;
            public double UsedAt;
            // Each symbol's fading, worked out from the covers and kept until they, the zoom or the list change
            public byte[] Shade, Alpha;
            public int[] Land;        // the land's color under each (r, g, b), for ink icons away from parchment
            public bool LandMissing;    // some of them aren't known yet: asked again from LandAgainAt
            public double LandAgainAt;
            public double FadedAt = double.NaN;
            public float FadedQ = float.NaN, FadedRest = float.NaN;
            public Symbol[] FadedList;
            public int FadedCount;    // how many of the list (those the zoom has let through) have their fading
        }

        struct Visible
        {
            public float X, Y, Size, Width;
            public byte Sprite;
            public byte R, G, B, Alpha;
            public float SortZ, SortX;
        }

        readonly ICoreClientAPI capi;
        readonly EnhancedMapModSystem mod;
        readonly Dictionary<long, ChunkSymbols> chunks = new Dictionary<long, ChunkSymbols>(PairKeys.Even);
        readonly List<Visible> visible = new List<Visible>();
        long[] sortKeys = new long[1024];
        int[] sortOrder = new int[1024];
        // The icons drawn at three sizes (so none is enlarged much, which blurs it, nor shrunk much, which makes thin
        // lines flicker), all in one texture so every icon is drawn in one batch, back to front: with a texture per
        // size, the bigger icons' batch covered smaller ones standing in front of them (a tree's crown cut off by
        // the hill behind it)
        LoadedTexture atlas;
        DynamicMesh symbolMesh;
        const int AtlasWidth = LargeCell * AtlasColumns;
        const int LargeTop = 0, MediumTop = LargeCell * AtlasRows, SmallTop = MediumTop + MediumCell * AtlasRows;
        const int AtlasHeight = SmallTop + SmallCell * AtlasRows;
        readonly Vec4f white = new Vec4f(1, 1, 1, 1);
        readonly Matrixf mv = new Matrixf();
        double lastCleanup;
        volatile bool failed, disposed;

        // Working out chunks' symbols happens on a background thread, with its own copy of this class for scratch
        // space: the main thread asks (newest first, so what's on screen now comes first) and picks up results,
        // and a chunk keeps showing its previous symbols until the new ones arrive
        readonly ConcurrentBag<MapSymbols> builders = new ConcurrentBag<MapSymbols>();
        readonly ConcurrentStack<(int Cx, int Cz, long Key)> requests = new ConcurrentStack<(int, int, long)>();
        readonly ConcurrentQueue<BuiltChunk> results = new ConcurrentQueue<BuiltChunk>();
        readonly HashSet<long> pending = new HashSet<long>(PairKeys.Even);
        int working;

        sealed class BuiltChunk
        {
            public int Cx, Cz;
            public long Key;
            public Symbol[] List;
            public float[] Coast, Cliffs, Hachures;
            public bool Same;         // the recorded data hadn't changed
        }

        // Scratch for working out a chunk's symbols (each background builder's own)
        readonly byte[] kinds = new byte[Across * Across];
        readonly float[] heights = new float[Across * Across];
        readonly float[] tmp = new float[Across * Across];
        readonly float[] relief = new float[Across * Across];
        readonly int[] desertSum = new int[(Across + 1) * (Across + 1)];
        readonly int[] waterSum = new int[(Across + 1) * (Across + 1)];
        readonly bool[] present = new bool[9];
        readonly List<Symbol> building = new List<Symbol>();

        public MapSymbols(ICoreClientAPI capi, EnhancedMapModSystem mod)
        {
            this.capi = capi;
            this.mod = mod;
        }

        static long Key(int x, int z) => ((long)x << 32) | (uint)z;

        // ---------------------------------------------------------------- drawing on the map

        public void Render(GuiElementMap map, float dt)
        {
            if (failed || !mod.Config.FantasyMap() && mod.Config.IconStyle() < 0 || mod.Heights == null || mod.Masker == null) return;
            Cuboidd view = map.CurrentBlockViewBounds;
            if (view == null || view.X2 <= view.X1) return;
            try
            {
                EnsureTextures();
                Draw(map, view);
            }
            catch (Exception e)
            {
                failed = true;
                capi.Logger.Error("[enhancedmap] The map icons failed and are switched off until the next start: {0}", e);
            }
        }

        void Draw(GuiElementMap map, Cuboidd view)
        {
            double now = capi.World.ElapsedMilliseconds / 1000.0;
            float ppb = MultiChunkRenderPatch.PixelsPerBlock(map);
            float sizeSetting = GameMath.Clamp(mod.Config.SymbolSize, 0.25f, 4f);
            // Below this many pixels a block, symbols stop shrinking with the land and thin out instead
            float steady = (float)GuiElement.scaled(3) * sizeSetting;
            float q = Math.Max(1, steady / Math.Max(ppb, 0.01f));
            float passRank = 1 / (q * q);
            // Icons go on any map style; shorelines belong to the drawn map (the others show the water's edge themselves)
            bool icons = mod.Config.IconStyle() >= 0, shores = mod.Config.FantasyMap();
            // Ink icons are filled with parchment, so they hide what stands behind them. On the other map styles the
            // fill takes the color of the land instead, so they look drawn straight onto it.
            bool onLand = !shores && mod.Config.IconStyle() == 1;
            float restAt = mod.Config.FadesToSketch() ? Math.Clamp(mod.Config.NoFadeStopsAt, 0.01f, 0.95f) : 0;

            float rx = (float)map.Bounds.renderX, ry = (float)map.Bounds.renderY;
            float w = (float)map.Bounds.InnerWidth, h = (float)map.Bounds.InnerHeight;
            float marginBlocks = 24 * q * sizeSetting;
            int cx1 = (int)Math.Floor((view.X1 - marginBlocks) / ChunkSize), cx2 = (int)Math.Floor((view.X2 + marginBlocks) / ChunkSize);
            int cz1 = (int)Math.Floor((view.Z1 - marginBlocks) / ChunkSize), cz2 = (int)Math.Floor((view.Z2 + marginBlocks) / ChunkSize);
            // Far zoomed out, don't walk thousands of chunks a frame
            if ((long)(cx2 - cx1 + 1) * (cz2 - cz1 + 1) > 40000) return;

            while (results.TryDequeue(out BuiltChunk b))
            {
                long k = Key(b.Cx, b.Cz);
                pending.Remove(k);
                if (b.Same || !chunks.TryGetValue(k, out ChunkSymbols done)) continue; // nothing new, or dropped meanwhile
                done.List = b.List;
                done.Coast = b.Coast;
                done.Cliffs = b.Cliffs;
                done.Brinks = BrinkCells(b.Cliffs, b.Cx, b.Cz);
                done.Hachures = b.Hachures;
                done.Key = b.Key;
            }
            visible.Clear();
            coastMesh ??= new DynamicMesh(40000, true);
            coastMesh.Begin();
            // Cliffs shrink with the map: each shows while it's big enough on screen to read (so small steps go
            // first and only big cliffs stay far out), the short strokes only while there's room between the
            // long ones, and the long ones thin out evenly
            cliffPpb = ppb;
            smallAlpha = SmoothStep(SmallFrom, SmallTo, ppb);
            tickScale = (float)GuiElement.scaled(1) / ppb;
            tickZoom = 0.65f + 0.35f * SmoothStep(1, 3, ppb);
            shortStrokeAlpha = SmoothStep(1.5f, 2.1f, ppb);
            longStrokeShare = GameMath.Clamp(StrokeSpacing * ppb / 7f, 0.125f, 1f);
            // Shorelines show once a block is about a pixel across (zoomed farther out, the water's own edge
            // is sharp enough), the faint echo lines only when zoomed in
            float coastAlpha = SmoothStep(0.5f, 0.9f, ppb), echoAlpha = SmoothStep(1.4f, 2.2f, ppb);
            float lineWidth = (float)GuiElement.scaled(1) * GameMath.Clamp(0.45f * ppb, 1f, 2.4f);
            coastHalf = lineWidth / 2 + 0.9f;
            bool warp = StormEffect.WarpLevel > 0 && mod.Storm != null;

            // A symbol's fading reads the land under its footprint, which hardly changes as zooming resizes it, so it
            // is redone only when the size has changed by a step of about a fifth, not on every frame of a zoom
            float sizeQ = q * sizeSetting;
            float fadeQ = MathF.Pow(1.2f, MathF.Round(MathF.Log(sizeQ) / MathF.Log(1.2f)));
            // Chunks are handed over to be checked for new data, some hundreds a frame (a zoom out shows many at once)
            int checksLeft = 256;
            ChunkSymbols[] onMap = ShownChunks(map, cx1, cz1, cx2, cz2);
            int at = 0;
            // Reading how remembered the land is takes a moment for the thousands of chunks of a newly opened, zoomed-out map:
            // a few milliseconds' worth a frame, the rest in the next ones. New chunks and those shown before each have
            // their own share, so neither keeps the other waiting.
            long tick = System.Diagnostics.Stopwatch.Frequency / 1000, newLeft = 3 * tick, oldLeft = tick;
            // (less often the more there are, or the first rows would use up the time again before the last had their turn)
            double coversEvery = Math.Max(1, (cx2 - cx1 + 1.0) * (cz2 - cz1 + 1.0) / 3000);

            for (int cz = cz1; cz <= cz2; cz++)
            {
                for (int cx = cx1; cx <= cx2; cx++)
                {
                    long key = Key(cx, cz);
                    // (chunks with nothing recorded are remembered too, as empty, so they aren't looked up every frame)
                    ChunkSymbols cs = onMap[at];
                    if (cs == null)
                    {
                        if (!chunks.TryGetValue(key, out cs))
                        {
                            cs = new ChunkSymbols { List = Array.Empty<Symbol>(), Key = long.MinValue, CheckedAt = double.MinValue };
                            chunks[key] = cs;
                        }
                        onMap[at] = cs;
                    }
                    at++;
                    if (now - cs.CheckedAt > 2 && checksLeft > 0)
                    {
                        checksLeft--;
                        if (pending.Add(key)) requests.Push((cx, cz, cs.Key));
                        // (staggered, so the many chunks on screen aren't all checked in the same frame)
                        cs.CheckedAt = now + 0.6 * (Hash(cx, cz, 9) - 0.5);
                    }
                    cs.UsedAt = now;
                    bool symbols = icons && cs.List.Length > 0 && cs.List[0].Rank <= passRank;
                    bool coast = shores && cs.Coast != null && coastAlpha > 0;
                    bool cliffs = shores && cs.Cliffs != null && ppb >= 0.15f;
                    if (!symbols && !coast && !cliffs) continue;

                    bool firstCovers = cs.Covers == null;
                    if (now - cs.CoversAt > coversEvery && (firstCovers ? newLeft : oldLeft) > 0)
                    {
                        long begun = System.Diagnostics.Stopwatch.GetTimestamp();
                        cs.Covers ??= new float[TerrainMasker.CoverCells * TerrainMasker.CoverCells];
                        mod.Masker.CoversFor(cx, cz, cs.Covers, out cs.CoversClear);
                        // (staggered, so chunks first shown together don't all refresh in the same frame later)
                        cs.CoversAt = now + 0.3 * (Hash(cx, cz, 10) - 0.5);
                        long took = System.Diagnostics.Stopwatch.GetTimestamp() - begun;
                        if (firstCovers) newLeft -= took; else oldLeft -= took;
                    }
                    if (cs.Covers == null) continue; // (in one of the next frames)

                    float originX = (cx * 4 - TerrainMasker.CoverOffset) * MemoryStore.CellSize + MemoryStore.CellSize / 2f;
                    float originZ = (cz * 4 - TerrainMasker.CoverOffset) * MemoryStore.CellSize + MemoryStore.CellSize / 2f;
                    if (coast) AddCoast(map, view, cs, originX, originZ, ppb, coastAlpha, echoAlpha, restAt, warp, rx, ry, w, h);
                    if (cliffs) AddCliffs(map, view, cs, originX, originZ, ppb, restAt, warp, rx, ry, w, h);
                    if (!symbols) continue;
                    if (cs.FadedAt != cs.CoversAt || cs.FadedQ != fadeQ || cs.FadedRest != restAt || !ReferenceEquals(cs.FadedList, cs.List))
                    {
                        cs.FadedCount = 0;
                        cs.LandMissing = false;
                    }
                    // Only the symbols this zoom lets through (the list is sorted by rank); zooming in adds the rest
                    int need = cs.FadedCount;
                    while (need < cs.List.Length && cs.List[need].Rank <= passRank) need++;
                    if (need > cs.FadedCount)
                    {
                        int n = cs.List.Length;
                        if (cs.Shade == null || cs.Shade.Length < n) { cs.Shade = new byte[n]; cs.Alpha = new byte[n]; }
                        if (onLand && (cs.Land == null || cs.Land.Length < n)) cs.Land = new int[n];
                        for (int i = cs.FadedCount; i < need; i++)
                        {
                            Symbol f = cs.List[i];
                            float worldSize = f.Size * fadeQ;
                            float cover = cs.CoversClear ? 0 : FootprintCover(cs.Covers, originX, originZ, f.X, f.Z, worldSize, worldSize * f.Stretch);
                            float shade = 1, alpha = 0;
                            if (cover < 0.9f) DetailFade(cover, restAt, out shade, out alpha);
                            cs.Shade[i] = (byte)Math.Clamp((int)(shade * 255 + 0.5f), 0, 255);
                            cs.Alpha[i] = (byte)Math.Clamp((int)(alpha * 255 + 0.5f), 0, 255);
                            if (!onLand || cs.Alpha[i] < 5) continue;
                            cs.Land[i] = LandAt(f);
                            if (cs.Land[i] < 0) cs.LandMissing = true;
                        }
                        cs.FadedAt = cs.CoversAt;
                        cs.FadedQ = fadeQ;
                        cs.FadedRest = restAt;
                        cs.FadedList = cs.List;
                        cs.FadedCount = need;
                    }
                    // Icons whose land isn't on the map yet (it's still loading) wait for its color, rather than showing white
                    if (onLand && cs.LandMissing && now >= cs.LandAgainAt)
                    {
                        cs.LandMissing = false;
                        cs.LandAgainAt = now + 0.1;
                        for (int i = 0; i < cs.FadedCount; i++)
                            if (cs.Alpha[i] >= 5 && cs.Land[i] < 0 && (cs.Land[i] = LandAt(cs.List[i])) < 0) cs.LandMissing = true;
                    }
                    for (int si = 0; si < cs.List.Length; si++)
                    {
                        Symbol s = cs.List[si];
                        if (s.Rank > passRank) break;
                        if (cs.Alpha[si] < 5) continue; // (under about 0.02)
                        if (onLand && cs.Land[si] < 0) continue;
                        float worldSize = s.Size * sizeQ;

                        float size = worldSize * ppb;
                        float sx = rx + (float)(s.X - view.X1) * ppb, sy = ry + (float)(s.Z - view.Z1) * ppb;
                        if (sx + 1.5f * size < rx || sx - 1.5f * size > rx + w || sy + size < ry || sy - size > ry + h) continue;
                        if (warp)
                        {
                            mod.Storm.WarpOffset(map, sx, sy, out float dx, out float dy);
                            sx += dx; sy += dy;
                        }
                        byte tr = (byte)(s.R * cs.Shade[si] / 255), tg = (byte)(s.G * cs.Shade[si] / 255), tb = (byte)(s.B * cs.Shade[si] / 255);
                        if (onLand) { int land = cs.Land[si]; tr = (byte)land; tg = (byte)(land >> 8); tb = (byte)(land >> 16); }
                        visible.Add(new Visible
                        {
                            X = sx, Y = sy, Size = size, Width = size * s.Stretch, Sprite = s.Sprite,
                            R = tr, G = tg, B = tb,
                            Alpha = cs.Alpha[si],
                            SortZ = s.Z, SortX = s.X,
                        });
                    }
                }
            }

            if (!requests.IsEmpty && Volatile.Read(ref working) < BuildersAtOnce)
            {
                Interlocked.Increment(ref working);
                Task.Run(BuildWaiting);
            }

            if (now - lastCleanup > 20)
            {
                lastCleanup = now;
                if (chunks.Count > 20000)
                {
                    var stale = new List<long>();
                    foreach (var pair in chunks) if (now - pair.Value.UsedAt > 30) stale.Add(pair.Key);
                    foreach (long k in stale) chunks.Remove(k);
                    foreach (ShownArea area in shownAreas) area.Map = null; // (they may hold some of those)
                }
            }
            if (visible.Count == 0 && coastMesh.Count == 0) return;

            // Farther north first, so nearer symbols overlap the ones behind them
            // (sorted through whole-number keys, to an eighth of a block: zoomed out there are thousands, and comparing and
            // moving the icons themselves took a fifth of the drawing time)
            int count = visible.Count;
            if (sortKeys.Length < count) { sortKeys = new long[count * 2]; sortOrder = new int[count * 2]; }
            for (int i = 0; i < count; i++)
            {
                sortKeys[i] = ((long)(visible[i].SortZ * 8) << 32) + (long)(visible[i].SortX * 8);
                sortOrder[i] = i;
            }
            Array.Sort(sortKeys, sortOrder, 0, count);

            symbolMesh ??= new DynamicMesh(28000, true);
            symbolMesh.Begin();
            for (int i = 0; i < count; i++)
            {
                Visible v = visible[sortOrder[i]];
                // From the size drawn nearest the size it's shown at
                float shown = Math.Max(v.Size, v.Width);
                int cell = shown <= SmallCell * 1.15f ? SmallCell : shown <= MediumCell * 1.15f ? MediumCell : LargeCell;
                int top = cell == SmallCell ? SmallTop : cell == MediumCell ? MediumTop : LargeTop;
                int col = v.Sprite % AtlasColumns, row = v.Sprite / AtlasColumns;
                float u0 = (float)(col * cell) / AtlasWidth, v0 = (float)(top + row * cell) / AtlasHeight;
                float u1 = (float)((col + 1) * cell) / AtlasWidth, v1 = (float)(top + (row + 1) * cell) / AtlasHeight;
                float x0 = v.X - AnchorX * v.Width, y0 = v.Y - AnchorY * v.Size;
                symbolMesh.AddRect(x0, y0, x0 + v.Width, y0 + v.Size, 50.6f, u0, v0, u1, v1, v.R, v.G, v.B, v.Alpha);
            }

            IShaderProgram prog = capi.Render.GetEngineShader(EnumShaderProgram.Gui);
            bool started = capi.Render.CurrentActiveShader != prog;
            if (started) prog.Use();
            prog.Uniform("rgbaIn", white);
            prog.Uniform("extraGlow", 0);
            prog.Uniform("applyColor", 1);
            prog.Uniform("noTexture", 0f);
            prog.UniformMatrix("projectionMatrix", capi.Render.CurrentProjectionMatrix);
            mv.Set(capi.Render.CurrentModelviewMatrix);
            prog.UniformMatrix("modelViewMatrix", mv.Values);
            if (coastMesh.Count > 0)
            {
                prog.BindTexture2D("tex2d", lineTexture.TextureId, 0);
                coastMesh.UploadAndRender(capi);
            }
            if (symbolMesh.Count > 0)
            {
                prog.BindTexture2D("tex2d", atlas.TextureId, 0);
                symbolMesh.UploadAndRender(capi);
            }
            prog.Uniform("applyColor", 0);
            if (started) prog.Stop();
        }

        // The tint for an ink icon standing here, from the land's color on the map; -1 while the map hasn't its picture
        int LandAt(in Symbol s) => mod.Masker.ShownColor(s.X, s.Z, out float r, out float g, out float b) ? LandTint(r, g, b) : -1;

        // The tint that turns the ink icons' parchment fill into this color
        internal static int LandTint(float r, float g, float b) => Packed(
            (int)Math.Min(255, r * 255 / InkPaperR), (int)Math.Min(255, g * 255 / InkPaperG), (int)Math.Min(255, b * 255 / InkPaperB));
        const float InkPaperR = 234, InkPaperG = 218, InkPaperB = 178;
        static int Packed(int r, int g, int b) => r | (g << 8) | (b << 16);

        // The memory cover at a world point, read from the chunk's softened cover grid
        static float CoverAt(float[] covers, float originX, float originZ, float x, float z)
        {
            const int cells = TerrainMasker.CoverCells;
            float gx = GameMath.Clamp((x - originX) / MemoryStore.CellSize, 0, cells - 1.001f);
            float gz = GameMath.Clamp((z - originZ) / MemoryStore.CellSize, 0, cells - 1.001f);
            int ix = (int)gx, iz = (int)gz;
            float fx = gx - ix, fz = gz - iz;
            int i0 = iz * cells + ix;
            float top = covers[i0] + (covers[i0 + 1] - covers[i0]) * fx;
            float bottom = covers[i0 + cells] + (covers[i0 + cells + 1] - covers[i0 + cells]) * fx;
            return top + (bottom - top) * fz;
        }

        // How forgotten the land under a whole symbol is: a big mountain drawn from a few faintly seen cells at its
        // summit stands mostly over land never seen, so it counts half of that
        static float FootprintCover(float[] covers, float originX, float originZ, float x, float z, float size, float width)
        {
            float at = CoverAt(covers, originX, originZ, x, z);
            if (size < 6) return at;
            float sum = at
                + CoverAt(covers, originX, originZ, x, z - 0.4f * size)
                + CoverAt(covers, originX, originZ, x, z - 0.7f * size)
                + CoverAt(covers, originX, originZ, x - 0.3f * width, z - 0.2f * size)
                + CoverAt(covers, originX, originZ, x + 0.3f * width, z - 0.2f * size);
            return at + 0.5f * Math.Max(0, sum / 5 - at);
        }

        // Symbols and cliff marks are detail, so they fade sooner than the land they stand on: half-forgotten and
        // far-off land shows them faintly, not as crisp drawings (No Fade's resting sketch keeps them whole)
        const float DetailFadeFrom = 0.5f, DetailFadeTo = 0.95f;
        static void DetailFade(float cover, float restAt, out float shade, out float alpha)
        {
            GhostPainter.Darkening(cover, restAt, out shade, out alpha);
            float f = restAt > 0 ? (cover <= restAt ? 0 : 0.3f + 0.7f * (cover - restAt) / (1 - restAt)) : cover;
            alpha *= (1 - SmoothStep(DetailFadeFrom, DetailFadeTo, f)) * (1 - SmoothStep(0.82f, 0.9f, cover));
        }

        // How forgotten the land is at a line's brink, which may be in a neighboring chunk; fully, if that chunk
        // doesn't draw a brink there (nothing seen of it, or its own working out of the land put the edge elsewhere)
        float BrinkCover(ChunkSymbols cs, float originX, float originZ, float x, float z)
        {
            int bcx = (int)Math.Floor(x / ChunkSize), bcz = (int)Math.Floor(z / ChunkSize);
            ChunkSymbols at = cs;
            if (chunks.TryGetValue(Key(bcx, bcz), out ChunkSymbols other)) at = other;
            if (at.Brinks == null || at.Covers == null) return 1;
            int lx = (int)Math.Floor(x) - bcx * ChunkSize >> 1, lz = (int)Math.Floor(z) - bcz * ChunkSize >> 1;
            bool drawn = false;
            for (int dz = -1; dz <= 1 && !drawn; dz++)
                for (int dx = -1; dx <= 1 && !drawn; dx++)
                {
                    int px = lx + dx, pz = lz + dz;
                    if (px < 0 || pz < 0 || px >= 16 || pz >= 16) continue;
                    drawn = (at.Brinks[pz >> 2] >> ((pz & 3) * 16 + px) & 1) != 0;
                }
            if (!drawn) return 1;
            if (at.CoversClear) return 0;
            float ox = (bcx * 4 - TerrainMasker.CoverOffset) * MemoryStore.CellSize + MemoryStore.CellSize / 2f;
            float oz = (bcz * 4 - TerrainMasker.CoverOffset) * MemoryStore.CellSize + MemoryStore.CellSize / 2f;
            return CoverAt(at.Covers, ox, oz, x, z);
        }

        // The 2 by 2 block cells a chunk's brink lines run through, 16 by 16 bits
        static ulong[] BrinkCells(float[] cliffs, int cx, int cz)
        {
            if (cliffs == null) return null;
            var bits = new ulong[4];
            for (int n = 0; n + CliffStride - 1 < cliffs.Length; n += CliffStride)
            {
                if ((int)cliffs[n + 4] != LineTop) continue;
                int lx = (int)Math.Floor((cliffs[n] + cliffs[n + 2]) / 2) - cx * ChunkSize >> 1;
                int lz = (int)Math.Floor((cliffs[n + 1] + cliffs[n + 3]) / 2) - cz * ChunkSize >> 1;
                if (lx < 0 || lz < 0 || lx >= 16 || lz >= 16) continue;
                bits[lz >> 2] |= 1UL << ((lz & 3) * 16 + lx);
            }
            return bits;
        }

        // A chunk's shorelines into the line mesh: soft-edged ink lines, faded with the land's memory
        void AddCoast(GuiElementMap map, Cuboidd view, ChunkSymbols cs, float originX, float originZ, float ppb,
            float coastAlpha, float echoAlpha, float restAt, bool warp, float rx, float ry, float w, float h)
        {
            float[] c = cs.Coast;
            for (int n = 0; n + 4 < c.Length; n += 5)
            {
                int line = (int)c[n + 4];
                float levelAlpha = line == 0 ? coastAlpha : line == 1 ? 0.45f * echoAlpha : 0.25f * echoAlpha;
                if (levelAlpha <= 0.01f) continue;
                float ax = rx + (float)(c[n] - view.X1) * ppb, ay = ry + (float)(c[n + 1] - view.Z1) * ppb;
                float bx = rx + (float)(c[n + 2] - view.X1) * ppb, by = ry + (float)(c[n + 3] - view.Z1) * ppb;
                if (Math.Max(ax, bx) < rx - 4 || Math.Min(ax, bx) > rx + w + 4 || Math.Max(ay, by) < ry - 4 || Math.Min(ay, by) > ry + h + 4) continue;
                float cover = cs.CoversClear ? 0 : CoverAt(cs.Covers, originX, originZ, (c[n] + c[n + 2]) / 2, (c[n + 1] + c[n + 3]) / 2);
                if (cover >= 0.9f) continue;
                GhostPainter.Darkening(cover, restAt, out float shade, out float alpha);
                alpha *= (1 - SmoothStep(0.82f, 0.9f, cover)) * levelAlpha;
                if (warp)
                {
                    mod.Storm.WarpOffset(map, ax, ay, out float dx, out float dy); ax += dx; ay += dy;
                    mod.Storm.WarpOffset(map, bx, by, out dx, out dy); bx += dx; by += dy;
                }
                float ux = bx - ax, uy = by - ay, len = (float)Math.Sqrt(ux * ux + uy * uy);
                if (len < 1e-3f) continue;
                ux /= len; uy /= len;
                float half = line == 0 ? coastHalf : 0.6f * coastHalf + 0.3f;
                float nx = -uy * half, ny = ux * half;
                float ex = ux * half * 0.35f, ey = uy * half * 0.35f; // a little past each end, so joints don't gap
                byte gray = (byte)(255 * shade);
                coastMesh.AddQuadUv(ax - ex + nx, ay - ey + ny, 0.5f, 0, bx + ex + nx, by + ey + ny, 0.5f, 0,
                    bx + ex - nx, by + ey - ny, 0.5f, 1, ax - ex - nx, ay - ey - ny, 0.5f, 1, 50.55f,
                    (byte)(CoastR * gray / 255), (byte)(CoastG * gray / 255), (byte)(CoastB * gray / 255), (byte)(255 * alpha));
            }
        }

        // A chunk's cliff edges: an ink line along the top of each, and strokes running down from it along
        // the fall of the land (hachures, as old maps drew escarpments), long and short in turn
        void AddCliffs(GuiElementMap map, Cuboidd view, ChunkSymbols cs, float originX, float originZ, float ppb,
            float restAt, bool warp, float rx, float ry, float w, float h)
        {
            float[] c = cs.Cliffs;
            for (int n = 0; n + CliffStride - 1 < c.Length; n += CliffStride)
            {
                float wax = c[n], waz = c[n + 1], wbx = c[n + 2], wbz = c[n + 3];
                int line = (int)c[n + 4];
                // the brink bold, the ledges lighter and only while there's room between them
                float weight = line == LineTop ? 0.9f : 0.55f;
                float strength = (line == LineTop ? 0.9f : 0.6f * LedgeShows(LedgeLevels[line - LineLedge], c[n + 5], c[n + 7], c[n + 8])) * CliffShows(c[n + 5], c[n + 6]);
                if (strength <= 0) continue;
                float ax = rx + (float)(wax - view.X1) * ppb, ay = ry + (float)(waz - view.Z1) * ppb;
                float bx = rx + (float)(wbx - view.X1) * ppb, by = ry + (float)(wbz - view.Z1) * ppb;
                if (Math.Max(ax, bx) < rx - 4 || Math.Min(ax, bx) > rx + w + 4 || Math.Max(ay, by) < ry - 4 || Math.Min(ay, by) > ry + h + 4) continue;
                float cover = cs.CoversClear ? 0 : CoverAt(cs.Covers, originX, originZ, (wax + wbx) / 2, (waz + wbz) / 2);
                if (line != LineTop) cover = Math.Max(cover, BrinkCover(cs, originX, originZ, c[n + 7], c[n + 8]));
                if (cover >= 0.9f) continue;
                DetailFade(cover, restAt, out float shade, out float alpha);
                if (warp)
                {
                    mod.Storm.WarpOffset(map, ax, ay, out float dx, out float dy); ax += dx; ay += dy;
                    mod.Storm.WarpOffset(map, bx, by, out dx, out dy); bx += dx; by += dy;
                }
                float ux = bx - ax, uy = by - ay, len = (float)Math.Sqrt(ux * ux + uy * uy);
                if (len < 1e-3f) continue;
                ux /= len; uy /= len;
                float half = coastHalf * weight;
                float nx = -uy * half, ny = ux * half;
                float ex = ux * half * 0.35f, ey = uy * half * 0.35f;
                int gray = (int)(255 * shade);
                if (line == LineTop)
                {
                    // the face below the brink washed brown, fading out toward where the ticks end
                    float depth = FaceDepth * Math.Min(TickLength(c[n + 5]) * (float)GuiElement.scaled(1), GameMath.Clamp(StrokePerDrop * c[n + 5], 3, MaxStroke) * ppb);
                    float fx = c[n + 7] * depth, fy = c[n + 8] * depth;
                    coastMesh.AddQuadUv(ax, ay, 0.5f, 0.5f, bx, by, 0.5f, 0.5f, bx + fx, by + fy, 0.5f, 1, ax + fx, ay + fy, 0.5f, 1, 50.55f,
                        (byte)(FaceR * gray / 255), (byte)(FaceG * gray / 255), (byte)(FaceB * gray / 255), (byte)(255 * FaceAlpha * alpha * strength));
                }
                coastMesh.AddQuadUv(ax - ex + nx, ay - ey + ny, 0.5f, 0, bx + ex + nx, by + ey + ny, 0.5f, 0,
                    bx + ex - nx, by + ey - ny, 0.5f, 1, ax - ex - nx, ay - ey - ny, 0.5f, 1, 50.55f,
                    (byte)(InkR * gray / 255), (byte)(InkG * gray / 255), (byte)(InkB * gray / 255), (byte)(255 * alpha * strength));
            }

            float[] t = cs.Hachures;
            if (t == null) return;
            for (int n = 0; n + HachureStride - 1 < t.Length; n += HachureStride)
            {
                float strength = t[n + 2 * HachurePoints], tall = t[n + 2 * HachurePoints + 1], big = t[n + 2 * HachurePoints + 2], rank = t[n + 2 * HachurePoints + 3];
                bool isShort = strength < 0;
                if (isShort) strength = -strength;
                float zoomAlpha = CliffShows(tall, big) * (isShort ? shortStrokeAlpha : 1 - SmoothStep(longStrokeShare - 0.06f, longStrokeShare, rank));
                if (zoomAlpha <= 0) continue;
                float sx = rx + (float)(t[n] - view.X1) * ppb, sy = ry + (float)(t[n + 1] - view.Z1) * ppb;
                float ex = rx + (float)(t[n + 2 * HachurePoints - 2] - view.X1) * ppb, ey = ry + (float)(t[n + 2 * HachurePoints - 1] - view.Z1) * ppb;
                if (Math.Max(sx, ex) < rx - 4 || Math.Min(sx, ex) > rx + w + 4 || Math.Max(sy, ey) < ry - 4 || Math.Min(sy, ey) > ry + h + 4) continue;
                float cover = cs.CoversClear ? 0 : CoverAt(cs.Covers, originX, originZ, t[n], t[n + 1]);
                if (cover >= 0.9f) continue;
                DetailFade(cover, restAt, out float shade, out float alpha);
                alpha *= zoomAlpha * strength;
                if (alpha < 0.02f) continue;
                // Strokes are drawn as short ticks off the brink, about the same length on screen at any zoom
                // (longer on taller cliffs): only the top part of a longer path is used
                float pathLength = 0;
                for (int k = 0; k + 1 < HachurePoints; k++)
                {
                    float ddx = t[n + 2 * k + 2] - t[n + 2 * k], ddz = t[n + 2 * k + 3] - t[n + 2 * k + 1];
                    pathLength += (float)Math.Sqrt(ddx * ddx + ddz * ddz);
                }
                float tick = TickLength(tall) * tickScale;
                float drawn = Math.Min(1, tick / Math.Max(pathLength, 1e-3f));
                for (int k = 0; k < HachurePoints; k++)
                {
                    float u = k * drawn;
                    int j = Math.Min((int)u, HachurePoints - 2);
                    float f = u - j;
                    float wx = t[n + 2 * j] + (t[n + 2 * j + 2] - t[n + 2 * j]) * f, wz = t[n + 2 * j + 1] + (t[n + 2 * j + 3] - t[n + 2 * j + 1]) * f;
                    float px = rx + (float)(wx - view.X1) * ppb, py = ry + (float)(wz - view.Z1) * ppb;
                    if (warp) { mod.Storm.WarpOffset(map, px, py, out float dx, out float dy); px += dx; py += dy; }
                    strokeX[k] = px; strokeY[k] = py;
                }
                int gray = (int)(255 * shade);
                byte r = (byte)(InkR * gray / 255), g = (byte)(InkG * gray / 255), b = (byte)(InkB * gray / 255), a = (byte)(255 * alpha * (isShort ? 0.65f : 0.85f));
                // solid, narrowing only a little toward the foot (a strong taper reads as eyelashes)
                float w0 = coastHalf * (isShort ? 0.42f : 0.55f);
                const int last = HachurePoints - 1;
                for (int k = 0; k < last; k++)
                {
                    float x0 = strokeX[k], y0 = strokeY[k], x1 = strokeX[k + 1], y1 = strokeY[k + 1];
                    float dx = x1 - x0, dy = y1 - y0, l = (float)Math.Sqrt(dx * dx + dy * dy);
                    if (l < 1e-3f) continue;
                    float qx = -dy / l, qy = dx / l;
                    float h0 = w0 * (1 - k / (float)last * 0.35f), h1 = w0 * (1 - (k + 1) / (float)last * 0.35f);
                    coastMesh.AddQuadUv(x0 + qx * h0, y0 + qy * h0, 0.5f, 0, x1 + qx * h1, y1 + qy * h1, 0.5f, 0,
                        x1 - qx * h1, y1 - qy * h1, 0.5f, 1, x0 - qx * h0, y0 - qy * h0, 0.5f, 1, 50.55f, r, g, b, a);
                }
            }
        }

        const int InkR = 70, InkG = 54, InkB = 38;
        float cliffPpb, smallAlpha, shortStrokeAlpha, longStrokeShare, tickScale, tickZoom;
        const float TickPixels = 10, TickPixelsPerDrop = 0.12f, TickPixelsMost = 24; // tick length on screen
        // a cliff shows once its drop is about 35 pixels on screen
        float CliffShows(float tall, float big) => SmoothStep(33, 38, tall * cliffPpb) * Math.Max(big, smallAlpha);
        // The lines along a cliff run across its face, crossing the ticks so the face reads as layers of rock
        // blocks, as old maps drew them: one, two on taller cliffs, three on the tallest, spread evenly down the
        // ticks (fewer when the ticks are too short on screen to hold them apart). Lines are traced at set
        // distances from the brink; at any zoom the ones nearest those places show, switching from one distance
        // to the next as you zoom
        float LedgeShows(float distance, float tall, float brinkX, float brinkZ)
        {
            // like the joints between blocks of rock, each line runs only part of the way, at staggered heights
            int bx = (int)Math.Floor(brinkX / StrokeSpacing), bz = (int)Math.Floor(brinkZ / StrokeSpacing);
            float tick = Math.Min(TickLength(tall) * tickScale, GameMath.Clamp(StrokePerDrop * tall, 3, MaxStroke)); // blocks
            int room = (int)(tick / tickScale / LedgeGapPixels) - 1;
            int lines = Math.Min(tall >= 80 ? 3 : tall >= 40 ? 2 : 1, room);
            float show = 0;
            int sure = (int)(Hash(bx, bz, 310) * lines);
            for (int j = 0; j < lines; j++)
            {
                bool always = lines > 1 && j == sure;
                if (!always && Hash(bx, bz, 311 + j) > (lines == 1 ? 0.65f : JointShare)) continue;
                float at = tick * (j + 1) / (lines + 1);
                show += 1 - SmoothStep(0.35f, 0.65f, Math.Abs((float)Math.Log(distance / at)) / LedgeLogStep);
            }
            return Math.Min(show, 1);
        }
        const float LedgeGapPixels = 5; // on screen, at least, between lines along the face
        const float JointShare = 0.35f;  // how often each line runs past a stroke, besides the one that always does
        const float FaceDepth = 0.85f, FaceAlpha = 0.32f; // the face's wash: share of a tick deep, and how strong
        const int FaceR = 128, FaceG = 84, FaceB = 52;
        static readonly float[] LedgeLevels = { 1.25f, 1.6f, 2, 2.5f, 3.2f, 4, 5, 6.3f, 8, 10, 12.6f, 15.9f, 20, 25.2f }; // blocks
        static readonly float LedgeLogStep = (float)Math.Log(1.26);
        // a tick's length on screen (unscaled pixels): longer on taller cliffs, a little shorter zoomed out
        float TickLength(float tall) => GameMath.Clamp(TickPixels + TickPixelsPerDrop * tall, TickPixels, TickPixelsMost) * tickZoom;
        readonly float[] strokeX = new float[HachurePoints], strokeY = new float[HachurePoints];

        const int CoastR = 62, CoastG = 58, CoastB = 54;
        float coastHalf;
        DynamicMesh coastMesh;
        LoadedTexture lineTexture;

        // Changes whenever the recorded data this chunk's symbols are worked out from changes; 0 when this
        // chunk has none
        long DataKey(int cx, int cz)
        {
            HeightStore store = mod.Heights;
            int own = store.Version(cx, cz);
            if (own == 0) return 0;
            long k = 17;
            for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                    k = k * 1000003 + store.Version(cx + dx, cz + dz);
            k = k * 31 + (long)(mod.Config.SymbolDensity * 1000);
            // and the wider area's low ground (land recorded farther off can change what stands high): its
            // lowest, and each nearby chunk's own (a massif is judged against those)
            float low = float.NaN;
            for (int dz = -LowlandReach; dz <= LowlandReach; dz++)
                for (int dx = -LowlandReach; dx <= LowlandReach; dx++)
                {
                    float v = store.Low(cx + dx, cz + dz);
                    if (!float.IsNaN(v) && !(v >= low)) low = v;
                    if (Math.Abs(dx) <= 3 && Math.Abs(dz) <= 3) k = k * 7 + (float.IsNaN(v) ? -1 : (long)Math.Floor(v / 4));
                }
            k = k * 131 + (float.IsNaN(low) ? -1 : (long)Math.Floor(low / 4));
            return k == 0 ? 1 : k;
        }

        // ---------------------------------------------------------------- where the symbols go

        Symbol[] Build(int cx, int cz)
        {
            HeightStore store = mod.Heights;
            lastCoast = null;
            lastCliffs = null;
            lastHachures = null;
            if (!store.ReadKinds(cx, cz, kinds, Per * Across + Per, Across) || !store.Read(cx, cz, heights, Per * Across + Per, Across))
                return Array.Empty<Symbol>();
            present[4] = true;
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dz == 0) continue;
                    int offset = (dz + 1) * Per * Across + (dx + 1) * Per;
                    present[(dz + 1) * 3 + dx + 1] = store.ReadKinds(cx + dx, cz + dz, kinds, offset, Across)
                        && store.Read(cx + dx, cz + dz, heights, offset, Across);
                }
            }
            for (int z = 0; z < Across; z++)
            {
                for (int x = 0; x < Across; x++)
                {
                    if (present[(z / Per) * 3 + x / Per]) continue;
                    int from = Math.Clamp(z, Per, 2 * Per - 1) * Across + Math.Clamp(x, Per, 2 * Per - 1);
                    kinds[z * Across + x] = kinds[from];
                    heights[z * Across + x] = heights[from];
                }
            }
            // The low ground around each of the 3 by 3 chunks, from the chunks' own low ground over a wider area
            const int span = 2 * LowlandReach + 3;
            for (int dz = 0; dz < span; dz++)
                for (int dx = 0; dx < span; dx++)
                    lows[dz * span + dx] = store.Low(cx + dx - LowlandReach - 1, cz + dz - LowlandReach - 1);
            for (int j = 0; j < 9; j++)
            {
                int jx = j % 3, jz = j / 3;
                float low = float.NaN;
                for (int dz = 0; dz <= 2 * LowlandReach; dz++)
                    for (int dx = 0; dx <= 2 * LowlandReach; dx++)
                    {
                        float v = lows[(jz + dz) * span + jx + dx];
                        if (!float.IsNaN(v) && !(v >= low)) low = v;
                    }
                lowland9[j] = low;
            }
            haveChunkLows = true;
            return Place(cx, cz, GameMath.Clamp(mod.Config.SymbolDensity, 0, 4));
        }

        // For drawing a map on paper (PaperMaps): a chunk's symbols and shorelines, worked out on this instance's
        // scratch (one caller at a time per instance)
        internal Symbol[] BuildForPaper(int cx, int cz, out float[] coast)
        {
            Symbol[] list = mod.Heights == null ? Array.Empty<Symbol>() : Build(cx, cz);
            coast = lastCoast;
            return list;
        }

        // The chunks each map (the minimap and the big one) shows, kept until it moves to others: zoomed out there are
        // thousands, and looking each up in the table every frame took a quarter of the drawing time
        sealed class ShownArea { public object Map; public int X1, Z1, X2, Z2; public ChunkSymbols[] Chunks = Array.Empty<ChunkSymbols>(); }
        readonly ShownArea[] shownAreas = { new ShownArea(), new ShownArea() };
        int lastArea;

        ChunkSymbols[] ShownChunks(object map, int x1, int z1, int x2, int z2)
        {
            int count = Math.Max(0, x2 - x1 + 1) * Math.Max(0, z2 - z1 + 1);
            int use = -1;
            for (int i = 0; i < shownAreas.Length; i++) if (ReferenceEquals(shownAreas[i].Map, map)) use = i;
            if (use < 0) use = lastArea = 1 - lastArea;
            ShownArea area = shownAreas[use];
            if (!ReferenceEquals(area.Map, map) || area.X1 != x1 || area.Z1 != z1 || area.X2 != x2 || area.Z2 != z2)
            {
                area.Map = map; area.X1 = x1; area.Z1 = z1; area.X2 = x2; area.Z2 = z2;
                if (area.Chunks.Length < count) area.Chunks = new ChunkSymbols[count + count / 4];
                else Array.Clear(area.Chunks);
            }
            return area.Chunks;
        }

        // (fewer than paint: this takes less time a chunk, and too many at once slow the game itself down)
        static int BuildersAtOnce => Math.Max(1, TerrainMasker.Workers / 2);

        void BuildWaiting()
        {
            MapSymbols builder = null; // (each task its own, for scratch)
            try
            {
                if (!builders.TryTake(out builder)) builder = new MapSymbols(capi, mod);
                while (!disposed && !failed && requests.TryPop(out var r))
                {
                    long key = builder.DataKey(r.Cx, r.Cz);
                    if (key == r.Key || key == 0)
                    {
                        results.Enqueue(new BuiltChunk { Cx = r.Cx, Cz = r.Cz, Key = key, Same = key == r.Key, List = Array.Empty<Symbol>() });
                        continue;
                    }
                    Symbol[] list = builder.Build(r.Cx, r.Cz);
                    results.Enqueue(new BuiltChunk
                    {
                        Cx = r.Cx, Cz = r.Cz, Key = key, List = list,
                        Coast = builder.lastCoast, Cliffs = builder.lastCliffs, Hachures = builder.lastHachures,
                    });
                }
            }
            catch (Exception e)
            {
                failed = true;
                capi.Logger.Error("[enhancedmap] The map icons failed and are switched off until the next start: {0}", e);
            }
            finally
            {
                if (builder != null) builders.Add(builder);
                Interlocked.Decrement(ref working);
            }
        }

        // How far around (in chunks) the land's low ground is looked for, to tell how high land stands above it
        const int LowlandReach = 4;
        readonly float[] lows = new float[(2 * LowlandReach + 3) * (2 * LowlandReach + 3)];
        readonly float[] lowland9 = new float[9];

        // For testing outside the game: the symbols for a chunk from its 3 by 3 kinds and heights (48 across)
        // and the low ground around each of those chunks (9, NaN if unknown), plus optionally each chunk's own
        // low ground over the 11 by 11 chunks around it
        public static Symbol[] Compute(byte[] kinds3, float[] heights3, float[] lowland3, int cx, int cz, float density, out float[] coast, float[] chunkLows = null)
            => Compute(kinds3, heights3, lowland3, cx, cz, density, out coast, out _, out _, chunkLows);

        public static Symbol[] Compute(byte[] kinds3, float[] heights3, float[] lowland3, int cx, int cz, float density, out float[] coast, out float[] cliffs, out float[] hachures, float[] chunkLows)
        {
            var m = new MapSymbols(null, null);
            if (chunkLows != null) { Array.Copy(chunkLows, m.lows, m.lows.Length); m.haveChunkLows = true; }
            Array.Copy(kinds3, m.kinds, m.kinds.Length);
            Array.Copy(heights3, m.heights, m.heights.Length);
            Array.Copy(lowland3, m.lowland9, 9);
            Symbol[] list = m.Place(cx, cz, density);
            coast = m.lastCoast;
            cliffs = m.lastCliffs;
            hachures = m.lastHachures;
            return list;
        }

        Symbol[] Place(int cx, int cz, float density)
        {
            // Clean the ground: fill narrow pits (a well, a hole) and take off narrow bumps (a lone tree or
            // house the ground search missed), so neither reads as a mountain
            MinMax(heights, tmp, 1, true);
            MinMax(tmp, heights, 1, false);       // a closing: narrow pits gone
            MinMax(heights, tmp, 1, false);
            MinMax(tmp, heights, 1, true);        // an opening: narrow bumps gone

            // The broad shape of the land: anything narrower than about 18 blocks taken off (rock pillars and
            // spires, which get their own symbol), so only land with some breadth can make a mountain or hill
            MinMax(heights, tmp, 4, false);
            MinMax(tmp, broad, 4, true);

            // Relief: how far the land rises above the lowest ground within 24 blocks
            MinMax(broad, relief, 12, false);
            for (int i = 0; i < relief.Length; i++) relief[i] = broad[i] - relief[i];
            // Steepness: the rise and fall within 6 blocks
            MinMax(broad, tmp, 3, true);
            MinMax(broad, steep, 3, false);
            for (int i = 0; i < steep.Length; i++) steep[i] = tmp[i] - steep[i];
            // How high the land stands above the low ground of the wider area (about 150 blocks around), so a
            // big plateau or massif counts as mountains even where its top is level
            for (int z = 0; z < Across; z++)
            {
                for (int x = 0; x < Across; x++)
                {
                    float low = LowlandAt(x, z);
                    rise[z * Across + x] = float.IsNaN(low) ? 0 : broad[z * Across + x] - low;
                    above[z * Across + x] = float.IsNaN(low) ? 0 : heights[z * Across + x] - low;
                }
            }
            // Rugged land: how far narrow spines and crags stand above the broad shape nearby. A flat-topped
            // plateau or mesa has none, so it gets cliffs at its edges instead of being filled with mountains
            for (int i = 0; i < tmp.Length; i++) tmp[i] = heights[i] - broad[i];
            MinMax(tmp, spiky, 6, true);
            // A massif: a broad mass of rugged land whose top falls away by 30 blocks or more on both sides
            // within about 64 blocks (judged by the chunks' low ground there), at least about 50 blocks across.
            // Its spines are too narrow to survive the broad shape and too far apart for the ridge test, so
            // without this it read as hills. A plateau's level top doesn't fall within that reach, and its
            // edge or a terraced slope falls one way only.
            int w1 = Across + 1;
            // (land not that far above even the lowest ground around can't be one, which settles it for most)
            float lowest = float.NaN;
            if (haveChunkLows) foreach (float v in lows) if (!float.IsNaN(v) && !(v >= lowest)) lowest = v;
            for (int z = 0; z < Across; z++)
            {
                for (int x = 0; x < Across; x++)
                {
                    int i = z * Across + x;
                    massif[i] = broad[i] - lowest >= MassifDrop0 - 0.01f ? MassifDrop(x, z) : 0;
                    massifSum[(z + 1) * w1 + x + 1] = (massif[i] >= MassifDrop0 ? 1 : 0) + massifSum[(z + 1) * w1 + x] + massifSum[z * w1 + x + 1] - massifSum[z * w1 + x];
                    bool hilly = rise[i] >= HillRangeRise && relief[i] >= HillRangeRelief;
                    hillySum[(z + 1) * w1 + x + 1] = (hilly ? 1 : 0) + hillySum[(z + 1) * w1 + x] + hillySum[z * w1 + x + 1] - hillySum[z * w1 + x];
                }
            }
            // Mountains: how strongly each spot reads as mountain country. Ridges fall away on BOTH sides,
            // along the best of four directions, within 20 blocks (the edge of a plateau or a terraced slope
            // only one way, so those are hills); land standing high above the wider area counts too, and so
            // does a massif's top
            Array.Clear(range);
            Ridges();
            for (int z = RidgeFrom; z < RidgeTo; z++)
            {
                for (int x = RidgeFrom; x < RidgeTo; x++)
                {
                    int i = z * Across + x;
                    bool rugged = spiky[i] >= RuggedSpines;
                    float high = rugged && rise[i] >= HighlandRise ? MountainRidge + (rise[i] - HighlandRise) * 0.4f : 0;
                    float mass = rugged && massif[i] >= MassifDrop0 && Share(massifSum, i, 12) >= 0.4f ? MountainRidge + (massif[i] - MassifDrop0) * 0.5f : 0;
                    // Broad high land (a plateau, a mesa, an upland): a mountain range, however level its top
                    // So is hill country standing well above it (a big wooded dome, terraced uplands), where the
                    // land nearby still rises and falls; a level upland or plain above a deep valley stays as it is
                    // (judged over about 32 blocks around, so a lone knoll or a valley's side doesn't make a patch)
                    bool hillCountry = rise[i] >= HillRangeRise && Share(hillySum, i, 10) >= HillRangeShare;
                    range[i] = (rise[i] >= RangeRise || hillCountry) && kinds[i] != LandKind.Water ? MountainRidge + Math.Max(0, rise[i] - RangeRise) * 0.3f : 0;
                    mount[i] = Math.Max(Math.Max(ridge[i], range[i]), Math.Max(high, mass));
                }
            }
            for (int z = 0; z < Across; z++)
                for (int x = 0; x < Across; x++)
                    rangeSum[(z + 1) * w1 + x + 1] = (range[z * Across + x] > 0 ? 1 : 0) + rangeSum[(z + 1) * w1 + x] + rangeSum[z * w1 + x + 1] - rangeSum[z * w1 + x];

            FindCliffs();

            // Running sums of desert, water and forest cells, for "mostly desert", "open water" and "near a forest"
            for (int z = 0; z < Across; z++)
            {
                for (int x = 0; x < Across; x++)
                {
                    int i = (z + 1) * (Across + 1) + x + 1;
                    byte k = kinds[z * Across + x];
                    desertSum[i] = (LandKind.IsDesert(k) ? 1 : 0) + desertSum[i - 1] + desertSum[i - Across - 1] - desertSum[i - Across - 2];
                    waterSum[i] = (k == LandKind.Water ? 1 : 0) + waterSum[i - 1] + waterSum[i - Across - 1] - waterSum[i - Across - 2];
                    forestSum[i] = (LandKind.IsTrees(k) ? 1 : 0) + forestSum[i - 1] + forestSum[i - Across - 1] - forestSum[i - Across - 2];
                    springSum[i] = (k == LandKind.HotSpring ? 1 : 0) + springSum[i - 1] + springSum[i - Across - 1] - springSum[i - Across - 2];
                }
            }

            building.Clear();
            int x0 = cx * ChunkSize, z0 = cz * ChunkSize;

            // Mountains: one big peak on every summit (the biggest first, so a smaller summit close to a
            // bigger one gives way), then smaller ones along the ridges between them, each keeping a little
            // room so they overlap like scales instead of piling up
            peaks.Clear();
            mountains.Clear();
            for (int z = RidgeFrom; z < RidgeTo; z++)
            {
                for (int x = RidgeFrom; x < RidgeTo; x++)
                {
                    int i = z * Across + x;
                    if (mount[i] < MountainRidge || kinds[i] == LandKind.Water || !HighestAround(broad, x, z, 5)) continue;
                    int wx = x0 + (x - Per) * 2 + 1, wz = z0 + (z - Per) * 2 + 1;
                    float size = GameMath.Clamp(11 + mount[i] * 0.28f, 13, 30) * (0.85f + 0.3f * Hash(wx, wz, 46));
                    peaks.Add((wx, wz, size, i));
                }
            }
            peaks.Sort((a, b) => b.Size.CompareTo(a.Size));
            foreach (var p in peaks)
            {
                float stretch = 0.85f + 0.4f * Hash(p.X, p.Z, 47);
                float baseZ = p.Z + 0.4f * p.Size; // drawn so its tip sits about on the summit
                if (Crowded(p.X, baseZ, p.Size * stretch, p.Size, 0.95f)) continue;
                float cliffRank = CliffRank(p.X, baseZ, p.Size * stretch, p.Size, x0, z0);
                if (cliffRank >= 1) continue;
                float peakRank = Math.Max(cliffRank, ZoomRank(p.X, baseZ, p.Size * stretch, p.Size, 0.95f));
                mountains.Add((p.X, baseZ, p.Size * stretch, p.Size));
                int x = p.Cell % Across, z = p.Cell / Across;
                if (x < Per || x >= 2 * Per || z < Per || z >= 2 * Per) continue; // a neighbor's; kept to stay clear of it
                bool snowy = kinds[p.Cell] == LandKind.Snow;
                int sprite = snowy ? SnowMountain + Pick(p.X, p.Z, 44, SnowMountainCount) : Mountain + Pick(p.X, p.Z, 44, MountainCount);
                Add(p.X, baseZ, p.Size, sprite, peakRank, stretch, MountainTint(p.X, p.Z));
            }
            Place(x0, z0, 12, 41, (ax, az, cell) =>
            {
                if (mount[cell] < MountainRidge || range[cell] > 0 || kinds[cell] == LandKind.Water) return; // a range fills its own
                float size = GameMath.Clamp(9 + mount[cell] * 0.22f, 9, 18) * (0.85f + 0.3f * Hash(ax, az, 43));
                float stretch = 0.85f + 0.4f * Hash(ax, az, 47);
                float baseZ = az + 0.3f * size;
                if (Crowded(ax, baseZ, size * stretch, size, 1.25f)) return;
                float cliffRank = CliffRank(ax, baseZ, size * stretch, size, x0, z0);
                if (cliffRank >= 1) return;
                float rank = Math.Max(cliffRank, ZoomRank(ax, baseZ, size * stretch, size, 1.25f));
                mountains.Add((ax, baseZ, size * stretch, size));
                bool snowy = kinds[cell] == LandKind.Snow;
                int sprite = snowy ? SnowMountain + Pick(ax, az, 44, SnowMountainCount) : Mountain + Pick(ax, az, 44, MountainCount);
                Add(ax, baseZ, size, sprite, rank, stretch, MountainTint(ax, az));
            });
            // A range: broad high land packed with overlapping peaks, back rows showing over the front ones.
            // Candidates come from a jittered grid a little past this chunk and are placed biggest first, so
            // zooming out keeps the big ones (shown as they are) and drops the small ones between them rather
            // than thinning to an even lattice. Sizes swell and dip in broad patches, so big peaks gather in
            // groups and chains with lesser ones around them, the biggest deep inside the range.
            rangePeaks.Clear();
            int rgx1 = FloorDiv(x0 - RangeMargin, RangeSpacing), rgx2 = FloorDiv(x0 + ChunkSize + RangeMargin - 1, RangeSpacing);
            int rgz1 = FloorDiv(z0 - RangeMargin, RangeSpacing), rgz2 = FloorDiv(z0 + ChunkSize + RangeMargin - 1, RangeSpacing);
            for (int gz = rgz1; gz <= rgz2; gz++)
            {
                for (int gx = rgx1; gx <= rgx2; gx++)
                {
                    int ax = gx * RangeSpacing + (int)(Hash(gx, gz, 71) * RangeSpacing);
                    int az = gz * RangeSpacing + (int)(Hash(gx, gz, 72) * RangeSpacing);
                    int lx = FloorDiv(ax - x0, 2) + Per, lz = FloorDiv(az - z0, 2) + Per;
                    if (lx < RidgeFrom || lx >= RidgeTo || lz < RidgeFrom || lz >= RidgeTo) continue;
                    int cell = lz * Across + lx;
                    if (range[cell] <= 0) continue;
                    float deep = Share(rangeSum, cell, 10); // about 20 blocks around
                    if (deep < RangeMinShare) continue;     // a stray speck of range: left to the hills around it
                    float tall = GameMath.Clamp((rise[cell] - RangeRise) / (RangeFull - RangeRise), 0, 1);
                    float swell = 0.55f * Noise(ax, az, 56, 75) + 0.25f * Noise(ax, az, 23, 76) + 0.2f * Hash(ax, az, 77);
                    float size = (8 + 16 * tall * (0.3f + 0.7f * deep)) * (0.55f + 0.95f * swell);
                    rangePeaks.Add((ax, az, size, cell));
                }
            }
            rangePeaks.Sort((a, b) => b.Size.CompareTo(a.Size));
            foreach (var p in rangePeaks)
            {
                float stretch = 0.8f + 0.5f * Hash(p.X, p.Z, 73);
                float baseZ = p.Z + 0.3f * p.Size;
                if (Crowded(p.X, baseZ, p.Size * stretch, p.Size, 0.8f, 0.5f)) continue;
                float rank = ZoomRank(p.X, baseZ, p.Size * stretch, p.Size, 0.8f);
                mountains.Add((p.X, baseZ, p.Size * stretch, p.Size));
                if (p.X < x0 || p.X >= x0 + ChunkSize || p.Z < z0 || p.Z >= z0 + ChunkSize) continue; // a neighbor's
                bool snowy = kinds[p.Cell] == LandKind.Snow;
                int sprite = snowy ? SnowMountain + Pick(p.X, p.Z, 74, SnowMountainCount) : Mountain + Pick(p.X, p.Z, 74, MountainCount);
                Add(p.X, baseZ, p.Size, sprite, rank, stretch, MountainTint(p.X, p.Z));
            }

            // Rock pillars and spires: narrow towers of rock, one symbol each, standing clear of mountains
            // (worked out a little past this chunk too, so a neighbor's pillar near the edge keeps its room)
            for (int z = RidgeFrom + 4; z < RidgeTo - 4; z++)
            {
                for (int x = RidgeFrom + 4; x < RidgeTo - 4; x++)
                {
                    int i = z * Across + x;
                    if (heights[i] - broad[i] < SpireRise || above[i] >= HighlandRise * 0.8f || kinds[i] == LandKind.Water) continue;
                    if (NearMountain(x, z, 4) || !HighestAround(heights, x, z, 3)) continue;
                    int wx = x0 + (x - Per) * 2 + 1, wz = z0 + (z - Per) * 2 + 1;
                    float size = GameMath.Clamp(9 + (heights[i] - broad[i]) * 0.12f, 10, 15) * (0.9f + 0.2f * Hash(wx, wz, 121));
                    float baseZ = wz + 0.3f * size;
                    if (Crowded(wx, baseZ, size * 0.5f, size, 1.3f)) continue;
                    // A minor landmark: gone once zoomed out about twice as far, sooner if crowded
                    float cliffRank = CliffRank(wx, baseZ, size * 0.6f, size, x0, z0);
                    if (cliffRank >= 1) continue;
                    float rank = Math.Max(Math.Max(0.25f, cliffRank), ZoomRank(wx, baseZ, size * 0.5f, size, 1.3f));
                    mountains.Add((wx, baseZ, size * 0.5f, size));
                    if (x < Per || x >= 2 * Per || z < Per || z >= 2 * Per) continue; // a neighbor's
                    Add(wx, baseZ, size, CragSprite(Pick(wx, wz, 122, CragVariants)), rank, 0.85f + 0.3f * Hash(wx, wz, 124), MountainTint(wx, wz));
                }
            }

            // Hills: rises that aren't mountains, plateau edges and terraced slopes among them
            Place(x0, z0, 10, 51, (ax, az, cell) =>
            {
                byte k = kinds[cell];
                if (mount[cell] >= MountainRidge || k == LandKind.Water || LandKind.IsTrees(k) || k == LandKind.HotSpring) return;
                bool rise = (relief[cell] > 10 && steep[cell] > 8) || ridge[cell] > 6;
                if (!rise || Hash(ax, az, 52) > 0.7f * density) return;
                float size = (9.5f + 3 * Math.Min(1, relief[cell] / 30)) * (0.85f + 0.35f * Hash(ax, az, 53));
                float stretch = 0.95f + 0.5f * Hash(ax, az, 56);
                float cliffRank = CliffRank(ax, az, size * stretch, size * 0.6f, x0, z0);
                if (cliffRank >= 1) return;
                Add(ax, az, size, Hill + Pick(ax, az, 54, HillCount), Math.Max(cliffRank, Hash(ax, az, 55)), stretch, Tint(ax, az, 57, 0.9f, 0.08f));
            });

            // Rolling hills: land that rises and falls at least 8 blocks within about 50 blocks, gently or not,
            // gets a scattering of small hills on its higher ground (like a range, but hills), bigger where it
            // rises and falls more; the bigger ones stay longest as you zoom out. The broad shape has level tops
            // (that's how narrow bumps come off), so it is rounded first to tell the higher ground
            Array.Copy(broad, rounded, rounded.Length);
            BoxBlur(rounded, roundTmp, 3);
            MinMax(rounded, rollMax, RollingReach, true);
            MinMax(rounded, rollMin, RollingReach, false);
            Place(x0, z0, RollingSpacing, 81, (ax, az, cell) =>
            {
                byte k = kinds[cell];
                float amp = rollMax[cell] - rollMin[cell];
                if (amp < RollingRelief || mount[cell] >= MountainRidge || k == LandKind.Water || LandKind.IsTrees(k) || k == LandKind.HotSpring) return;
                if (rounded[cell] < rollMin[cell] + 0.45f * amp) return; // on the higher ground, not in the dips
                int x = cell % Across, z = cell / Across;
                if (NearMountain(x, z, 4)) return;
                float big = Math.Min(1, (amp - RollingRelief) / 20);
                if (Hash(ax, az, 82) > (0.7f + 0.25f * big) * density) return;
                float size = (7.5f + 4 * big) * (0.85f + 0.3f * Hash(ax, az, 83));
                float stretch = 1 + 0.5f * Hash(ax, az, 84);
                float rank = (0.08f + 0.92f * Hash(ax, az, 85)) * (1.15f - 0.75f * big);
                Add(ax, az + 0.25f * size, size, Hill + Pick(ax, az, 86, HillCount), rank, stretch, Tint(ax, az, 57, 0.9f, 0.08f));
            });

            // Trees, in bunches: thicker in some stands than others, a few of the other kind mixed in, and the
            // stands' greens varying
            Place(x0, z0, 5, 61, (ax, az, cell) =>
            {
                byte k = kinds[cell];
                if ((k != LandKind.Forest && k != LandKind.Conifer && k != LandKind.Birch) || mount[cell] >= MountainRidge || heights[cell] - broad[cell] > 8) return;
                float thick = 0.2f + 0.85f * Noise(ax, az, 22, 66);
                if (Hash(ax, az, 62) > density * thick) return;
                bool conifer = k == LandKind.Conifer;
                if (Hash(ax, az, 67) < 0.1f) conifer = !conifer;
                float size = (Hash(ax, az, 68) < 0.12f ? 8.6f : 6.4f) + 2f * Hash(ax, az, 63);
                int sprite = conifer ? Conifer + Pick(ax, az, 64, ConiferCount) : k == LandKind.Birch ? BirchSprite(ax, az, 64) : DeciduousSprite(ax, az, 64);
                if (Hash(ax, az, 60) < 0.02f) sprite = Snag;           // now and then a dead tree
                else if (sprite >= Oak && sprite < Oak + OakCount) size *= 1.12f;
                Add(ax, az, size, sprite, 0.55f * Hash(ax, az, 65) * (1.25f - 0.5f * thick), 0.9f + 0.25f * Hash(ax, az, 69), TreeTint(ax, az));
            });

            // Jungle: broad canopies hung with vines, tree ferns, and bamboo in its own patches
            Place(x0, z0, 5, 131, (ax, az, cell) =>
            {
                if (kinds[cell] != LandKind.Jungle || mount[cell] >= MountainRidge || heights[cell] - broad[cell] > 8) return;
                float thick = 0.25f + 0.8f * Noise(ax, az, 22, 132);
                if (Hash(ax, az, 133) > density * thick) return;
                int sprite; float size;
                if (Noise(ax, az, 18, 134) > 0.72f) { sprite = Bamboo; size = 7 + 1.5f * Hash(ax, az, 135); }
                else if (Hash(ax, az, 136) < 0.22f) { sprite = FernTree + Pick(ax, az, 137, FernTreeCount); size = 6.5f + 2 * Hash(ax, az, 135); }
                else { sprite = JungleTree + Pick(ax, az, 137, JungleTreeCount); size = 7.5f + 2.5f * Hash(ax, az, 135); }
                Add(ax, az, size, sprite, 0.55f * Hash(ax, az, 138) * (1.25f - 0.5f * thick), 0.9f + 0.25f * Hash(ax, az, 139), TreeTint(ax, az));
            });

            // Savanna: flat-topped acacias, well apart
            Place(x0, z0, 6, 141, (ax, az, cell) =>
            {
                if (kinds[cell] != LandKind.Savanna || mount[cell] >= MountainRidge || heights[cell] - broad[cell] > 8) return;
                if (Hash(ax, az, 142) > 0.8f * density) return;
                Add(ax, az, 7 + 2 * Hash(ax, az, 143), Acacia + Pick(ax, az, 144, AcaciaCount), 0.6f * Hash(ax, az, 145), 1 + 0.3f * Hash(ax, az, 146), TreeTint(ax, az));
            });

            // Cacti where cacti were seen, one symbol for each (a few blocks apart)
            cacti.Clear();
            for (int z = Per; z < 2 * Per; z++)
            {
                for (int x = Per; x < 2 * Per; x++)
                {
                    if (kinds[z * Across + x] != LandKind.Cactus) continue;
                    int wx = x0 + (x - Per) * 2 + (int)(Hash(x0 + x, z0 + z, 151) * 2), wz = z0 + (z - Per) * 2 + (int)(Hash(x0 + x, z0 + z, 152) * 2);
                    bool near = false;
                    foreach (var c in cacti) if ((c.X - wx) * (c.X - wx) + (c.Z - wz) * (c.Z - wz) < 16) { near = true; break; }
                    if (near || Hash(wx, wz, 153) > density) continue;
                    cacti.Add((wx, wz));
                    bool barrel = Hash(wx, wz, 154) < 0.25f;
                    float size = barrel ? 3.6f + Hash(wx, wz, 155) : 5.5f + 2 * Hash(wx, wz, 155);
                    int sprite = barrel ? BarrelCactus : Saguaro + Pick(wx, wz, 156, SaguaroCount);
                    Add(wx, wz, size, sprite, 0.7f * Hash(wx, wz, 157), 0.9f + 0.2f * Hash(wx, wz, 158), Tint(wx, wz, 159, 0.9f, 0.1f));
                }
            }

            // Now and then a bleached skull, only deep in a large desert
            Place(x0, z0, 64, 161, (ax, az, cell) =>
            {
                if (!LandKind.IsDesert(kinds[cell]) || relief[cell] > 10 || Hash(ax, az, 162) > 0.3f) return;
                if (Share(desertSum, cell, 16) < 0.9f) return;
                Add(ax, az, 4.2f + Hash(ax, az, 163), Skull + Pick(ax, az, 164, SkullCount), 0.3f * Hash(ax, az, 165), 1, Tint(ax, az, 166, 0.95f, 0.05f));
            });

            // Hot springs: one steaming pool on each, at the middle of its colored ground
            for (int z = RidgeFrom; z < RidgeTo; z++)
                for (int x = RidgeFrom; x < RidgeTo; x++)
                    springShare[z * Across + x] = Share(springSum, z * Across + x, 4);
            for (int z = Per; z < 2 * Per; z++)
            {
                for (int x = Per; x < 2 * Per; x++)
                {
                    int i = z * Across + x;
                    if (springShare[i] < 0.15f || !HighestAround(springShare, x, z, 6)) continue;
                    int wx = x0 + (x - Per) * 2 + 1, wz = z0 + (z - Per) * 2 + 1;
                    float size = 8 + 8 * Math.Min(1, springShare[i] / 0.6f);
                    Add(wx, wz + 0.15f * size, size, HotSpringSprite(wx, wz, 171), 0.1f * Hash(wx, wz, 172), 1.1f + 0.2f * Hash(wx, wz, 173), Tint(wx, wz, 174, 0.95f, 0.05f));
                }
            }

            // Bushes along the edges of forests, and the odd lone tree or bush out on the plains
            Place(x0, z0, 5, 101, (ax, az, cell) =>
            {
                if (kinds[cell] != LandKind.Plains || relief[cell] > 22) return;
                float edge = Share(forestSum, cell, 4);
                float chance = edge > 0.1f ? 0.55f : 0.04f;
                if (Hash(ax, az, 102) > chance * density) return;
                bool tree = edge <= 0.1f && Hash(ax, az, 103) < 0.4f;
                int sprite = tree ? DeciduousSprite(ax, az, 104) : Bush + Pick(ax, az, 104, BushCount);
                Add(ax, az, (tree ? 6.4f : 4.6f) + 1.6f * Hash(ax, az, 105), sprite, Hash(ax, az, 106), 0.9f + 0.3f * Hash(ax, az, 107), TreeTint(ax, az));
            });

            // Grass on plains, in patches
            Place(x0, z0, 8, 71, (ax, az, cell) =>
            {
                if (kinds[cell] != LandKind.Plains || relief[cell] > 10) return;
                float patch = 0.15f + 0.85f * Noise(ax, az, 30, 76);
                if (Hash(ax, az, 72) > 0.6f * density * patch) return;
                Add(ax, az, 7f + 2.2f * Hash(ax, az, 73), Tuft + Pick(ax, az, 74, TuftCount), Hash(ax, az, 75), 0.85f + 0.4f * Hash(ax, az, 77), Tint(ax, az, 78, 0.86f, 0.14f));
            });

            // Dunes, only in real deserts (not every beach)
            Place(x0, z0, 8, 81, (ax, az, cell) =>
            {
                if (kinds[cell] != LandKind.Desert || relief[cell] > 22) return;
                if (Share(desertSum, cell, 6) < 0.6f || Hash(ax, az, 82) > 0.7f * density) return;
                Add(ax, az, 6 + 3 * Hash(ax, az, 83), Dune + Pick(ax, az, 84, DuneCount), Hash(ax, az, 85), 1 + 0.6f * Hash(ax, az, 86), Tint(ax, az, 87, 0.9f, 0.1f));
            });

            // Stones on bare rock and gravel
            Place(x0, z0, 8, 111, (ax, az, cell) =>
            {
                if (kinds[cell] != LandKind.Rock || mount[cell] >= MountainRidge || heights[cell] - broad[cell] > 8) return;
                if (Hash(ax, az, 112) > 0.25f * density) return;
                Add(ax, az, 5.2f + 1.8f * Hash(ax, az, 113), RockSprite(ax, az, 114), Hash(ax, az, 115), 0.9f + 0.4f * Hash(ax, az, 116), Tint(ax, az, 117, 0.88f, 0.12f));
            });

            // Little waves on open water
            Place(x0, z0, 14, 91, (ax, az, cell) =>
            {
                if (kinds[cell] != LandKind.Water || Share(waterSum, cell, 3) < 0.999f) return;
                if (Hash(ax, az, 92) > 0.35f * density) return;
                Add(ax, az, 5 + Hash(ax, az, 93), Wave + Pick(ax, az, 94, WaveCount), Hash(ax, az, 95), 0.9f + 0.4f * Hash(ax, az, 96), Tint(ax, az, 97, 0.9f, 0.1f));
            });

            building.Sort((a, b) => a.Rank.CompareTo(b.Rank));
            lastCoast = Shore(x0, z0);
            lastCliffs = TraceCliffs(x0, z0);
            return building.ToArray();
        }

        // ---------------------------------------------------------------- cliffs

        const float RuggedSpines = 5;     // blocks spines must stand above the broad shape for high land to read as mountains
        const float CliffDrop = 12;       // blocks the land must fall within about 8 blocks to make a cliff
        const float SheerDrop = 30, SheerSlope = 1.6f; // a cliff even in mountain country
        const float CliffSlope = 1.1f;    // and how steep (blocks down per block across) at its edge
        readonly float[] spiky = new float[Across * Across];
        readonly float[] cliffField = new float[Across * Across], cliffRange = new float[Across * Across];
        readonly float[] cliffGx = new float[Across * Across], cliffGz = new float[Across * Across];
        readonly float[] cliffOk = new float[Across * Across], cliffSoft = new float[Across * Across];
        // How far up its drop each point stands (0 at the foot, 1 at the top), how tall the drop is (smoothed),
        // and the land near an edge, where the lines along a cliff may run
        readonly float[] cliffT = new float[Across * Across], cliffTall = new float[Across * Across], cliffNear = new float[Across * Across];
        readonly float[] cliffNearTop = new float[Across * Across]; // wider, as a face's top can sit back from its steepest part
        readonly bool[] cliffCover = new bool[Across * Across], cliffSeen = new bool[Across * Across];
        readonly List<int> cliffQueue = new List<int>();
        readonly int[] cliffLength = new int[Across * Across]; // cells in the cliff each edge cell belongs to
        const int MinCliffCells = 40;     // cells (2 by 2 blocks) a cliff must cover, so about 35 blocks or more of edge
        const float WallSteep = 1.5f;     // blocks down per block across, top to foot, for a face to count as a wall
        const float WallShare = 0.5f;     // share of an edge that must be wall
        const float MinCliffHeight = 26;  // and somewhere along it the land must drop this far
        float[] lastCliffs;

        // Where the broad shape of the land (rock pillars and spines taken off) drops steeply: the field is the
        // height less the middle of the local high and low ground, so its zero line runs along the middle of
        // each drop, whatever its height. Mountain country is left to the mountain symbols.
        void FindCliffs()
        {
            if (!CliffsOn)
            {
                Array.Clear(cliffOk);
                Array.Clear(cliffCover);
                Array.Clear(cliffNearTop);
                return;
            }
            MinMax(broad, tmp, 4, true);
            MinMax(broad, cliffRange, 4, false);
            for (int i = 0; i < tmp.Length; i++)
            {
                cliffField[i] = (tmp[i] + cliffRange[i]) / 2; // the local middle, for now
                cliffRange[i] = tmp[i] - cliffRange[i];
            }

            BoxBlur(cliffField, wetTmp, 2);
            for (int i = 0; i < tmp.Length; i++) { cliffField[i] = broad[i] - cliffField[i]; tmp[i] = broad[i]; }
            BoxBlur(cliffField, wetTmp, 2);
            BoxBlur(tmp, wetTmp, 1);
            for (int z = 0; z < Across; z++)
            {
                for (int x = 0; x < Across; x++)
                {
                    int i = z * Across + x;
                    int xa = Math.Max(0, x - 1), xb = Math.Min(Across - 1, x + 1), za = Math.Max(0, z - 1), zb = Math.Min(Across - 1, z + 1);
                    // per block (cells are 2 blocks)
                    cliffGx[i] = (tmp[z * Across + xb] - tmp[z * Across + xa]) / (2f * (xb - xa));
                    cliffGz[i] = (tmp[zb * Across + x] - tmp[za * Across + x]) / (2f * (zb - za));
                    float slope = (float)Math.Sqrt(cliffGx[i] * cliffGx[i] + cliffGz[i] * cliffGz[i]);
                    // mountain country is left to the mountain symbols, except a face steep and tall enough to be a
                    // real cliff (a high mesa counts as part of its massif)
                    bool mountain = x >= RidgeFrom && x < RidgeTo && z >= RidgeFrom && z < RidgeTo && mount[i] >= MountainRidge
                        && !(cliffRange[i] >= SheerDrop && slope >= SheerSlope);
                    cliffOk[i] = cliffRange[i] >= CliffDrop && slope >= CliffSlope && !mountain && kinds[i] != LandKind.Water ? 1 : 0;
                }
            }
            // Bridge short breaks along an edge (a gully, a dip in the rim), without lengthening its ends
            MinMax(cliffOk, tmp, 3, true);
            MinMax(tmp, tmp, 3, false);
            for (int i = 0; i < tmp.Length; i++) cliffOk[i] = tmp[i] > 0 && kinds[i] != LandKind.Water ? 1 : 0;
            // Only cliffs of some length: small steep patches (the sides of little hills) are left alone
            Array.Clear(cliffSeen);
            Array.Clear(cliffLength);
            for (int start = 0; start < cliffOk.Length; start++)
            {
                if (cliffOk[start] <= 0 || cliffSeen[start]) continue;
                cliffQueue.Clear(); cliffQueue.Add(start); cliffSeen[start] = true;
                for (int q = 0; q < cliffQueue.Count; q++)
                {
                    int c = cliffQueue[q], cx = c % Across, cz = c / Across;
                    for (int dz = -1; dz <= 1; dz++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int xx = cx + dx, zz = cz + dz;
                            if (xx < 0 || xx >= Across || zz < 0 || zz >= Across) continue;
                            int j = zz * Across + xx;
                            if (cliffOk[j] > 0 && !cliffSeen[j]) { cliffSeen[j] = true; cliffQueue.Add(j); }
                        }
                }
                float tallest = 0;
                foreach (int c in cliffQueue) tallest = Math.Max(tallest, cliffRange[c]);
                // and only real walls: most of the edge must drop steeply all the way from where the land levels out
                // on top to where it levels out below (a long slope in rolling country is left to the hill symbols)
                bool wall = false;
                if (cliffQueue.Count >= MinCliffCells && tallest >= MinCliffHeight)
                {
                    int walls = 0;
                    foreach (int c in cliffQueue)
                    {
                        Wall(c, out float steep, out float tall);
                        if (steep >= WallSteep && tall >= MinCliffHeight) walls++;
                    }
                    wall = walls >= WallShare * cliffQueue.Count;
                }
                if (!wall) foreach (int c in cliffQueue) cliffOk[c] = 0;
                else foreach (int c in cliffQueue) cliffLength[c] = cliffQueue.Count;
            }
            // How much of the land around is cliff edge: faces shrink toward an edge's ends and on short pieces
            Array.Copy(cliffOk, cliffSoft, cliffOk.Length);
            BoxBlur(cliffSoft, wetTmp, 2);
            MinMax(cliffOk, cliffNear, 2, true);
            MinMax(cliffOk, cliffNearTop, 4, true);
            MeasureFaces();
            // Which cliffs are big (tall and long enough to stay when zoomed out): small steps and knolls ringed
            // by a little cliff are only drawn up close, where they read as what they are
            for (int i = 0; i < cliffBig.Length; i++) cliffBig[i] = cliffLength[i];
            MinMax(cliffBig, wetTmp, 3, true);
            for (int i = 0; i < cliffBig.Length; i++) cliffBig[i] = SmoothStep(BigTall0, BigTall1, cliffTall[i]) * SmoothStep(BigCells0, BigCells1, wetTmp[i]);
            // Keep symbols off the cliffs themselves and off the land behind each face hanging below an edge
            for (int i = 0; i < cliffCover.Length; i++)
            {
                int x = i % Across, z = i / Across;
                bool covered = false;
                for (int dz = -1; dz <= 1 && !covered; dz++)
                    for (int dx = -1; dx <= 1 && !covered; dx++)
                    {
                        int xx = x + dx, zz = z + dz;
                        covered = xx >= 0 && xx < Across && zz >= 0 && zz < Across && cliffOk[zz * Across + xx] > 0;
                    }
                cliffCover[i] = covered;
            }
            // and off the strokes running down from each edge: walk down the fall of the land from every edge cell
            for (int i = 0; i < cliffOk.Length; i++)
            {
                if (cliffOk[i] <= 0) continue;
                float px = i % Across + 0.5f, pz = i / Across + 0.5f; // in cells
                for (float d = 0; d < 16; d += 0.7f)
                {
                    int x = (int)px, z = (int)pz;
                    if (x < 0 || x >= Across || z < 0 || z >= Across) break;
                    int j = z * Across + x;
                    cliffCover[j] = true;
                    float gx = cliffGx[j], gz = cliffGz[j], len = (float)Math.Sqrt(gx * gx + gz * gz);
                    if (len < 0.15f || cliffT[j] < FootAt) break;
                    px -= gx / len * 0.7f; pz -= gz / len * 0.7f;
                }
            }
        }

        // Where each face really starts and ends: from every edge cell follow the slope up until the land levels
        // out (the brink) and down until it levels out (the foot), spread those heights over the land around the
        // face, and give every point near it its share of the way up, so the lines along it are one each per face
        void MeasureFaces()
        {
            Array.Clear(faceTop); Array.Clear(faceFoot); Array.Clear(faceWeight);
            for (int i = 0; i < cliffOk.Length; i++)
            {
                if (cliffOk[i] <= 0) continue;
                faceTop[i] = FollowSlope(i, +1);
                faceFoot[i] = FollowSlope(i, -1);
                faceWeight[i] = 1;
            }
            for (int i = 0; i < faceTop.Length; i++) { faceTop[i] *= faceWeight[i]; faceFoot[i] *= faceWeight[i]; }
            BoxBlur(faceTop, wetTmp, 4); BoxBlur(faceFoot, wetTmp, 4); BoxBlur(faceWeight, wetTmp, 4);
            for (int i = 0; i < cliffT.Length; i++)
            {
                float w = faceWeight[i];
                if (w < 0.01f) { cliffT[i] = 1; cliffTall[i] = 0; continue; }
                float top = faceTop[i] / w, foot = faceFoot[i] / w, tall = Math.Max(top - foot, 1);
                cliffTall[i] = tall;
                cliffT[i] = GameMath.Clamp((broad[i] - foot) / tall, -0.3f, 1.3f);
            }
            // the land's broad shape comes in square steps (blocky terrain, square windows); soften them so the
            // lines round their corners as a pen would
            BoxBlur(cliffT, wetTmp, 2);
        }

        // How much an edge cell looks like a wall: how far the land drops from where it levels out on top to where it
        // levels out below, and how steeply (that drop over the ground it spans)
        void Wall(int i, out float steep, out float tall)
        {
            float top = FollowSlope(i, +1, out float tx, out float tz), foot = FollowSlope(i, -1, out float fx, out float fz);
            tall = Math.Max(top - foot, 1);
            float run = (float)Math.Sqrt((tx - fx) * (tx - fx) + (tz - fz) * (tz - fz)) * 2; // cells are 2 blocks
            steep = tall / Math.Max(run, 1);
        }

        float FollowSlope(int i, int dir) => FollowSlope(i, dir, out _, out _);

        // The broad height where the land levels out, following its fall up (+1) or down (-1) from a cell
        float FollowSlope(int i, int dir, out float px, out float pz)
        {
            px = i % Across + 0.5f; pz = i / Across + 0.5f;
            float h = broad[i];
            for (int step = 0; step < 40; step++)
            {
                int x = (int)px, z = (int)pz;
                if (x < 0 || x >= Across || z < 0 || z >= Across) break;
                int j = z * Across + x;
                h = broad[j];
                float gx = cliffGx[j], gz = cliffGz[j], len = (float)Math.Sqrt(gx * gx + gz * gz);
                if (len < 0.35f) break;
                px += dir * gx / len * 0.7f; pz += dir * gz / len * 0.7f;
            }
            return h;
        }

        readonly float[] cliffBig = new float[Across * Across];
        const float BigTall0 = 24, BigTall1 = 32;   // blocks of drop for a cliff to count as big
        const float BigCells0 = 70, BigCells1 = 110; // and cells of edge (about 70 to 110 blocks of it)
        const float SmallFrom = 0.5f, SmallTo = 0.8f;  // pixels a block where small cliffs fade in
        readonly float[] faceTop = new float[Across * Across], faceFoot = new float[Across * Across], faceWeight = new float[Across * Across];

        // How long the strokes down a cliff are, in blocks, from how far the land drops there
        static float HachureLength(float drop) => GameMath.Clamp(drop * 0.4f, 3.5f, 16f);

        // The cliff edges as line pieces (ends only), and the strokes down from them: every 2.5 blocks along an
        // edge, alternately long and short, each following the fall of the land in three steps (so they bend
        // and fan out with the slope), shorter toward an edge's ends
        public const int HachureStride = 2 * HachurePoints + 4, CliffStride = 9;
        float[] lastHachures;

        float[] TraceCliffs(int x0, int z0)
        {
            lastHachures = null;
            bool any = false;
            for (int z = Per - 1; z <= 2 * Per && !any; z++)
                for (int x = Per - 1; x <= 2 * Per && !any; x++)
                    any = cliffOk[z * Across + x] > 0;
            if (!any) return null;
            segments.Clear();
            // The brink and the ledges partway down (more of them the taller the drop), each a line of
            // the same height share, so they follow the cliff as it bends
            tallFrom = MinDrawnDrop; tallTo = float.MaxValue;
            Contour(cliffT, TopAt, LineTop, x0, z0, TraceFrom, TraceTo);
            KeepLongLines(0, MinBrinkLength, x0, z0, false);
            // the lines alongside are measured from the brink as drawn, so they only ever run beside one
            Array.Fill(ledgeSource, -1);
            for (int n = 0; n < segments.Count; n += 5)
            {
                int bx = (int)Math.Floor((segments[n] + segments[n + 2]) / 2) - x0, bz = (int)Math.Floor((segments[n + 1] + segments[n + 3]) / 2) - z0;
                int m = ((bz + 32) >> 1) * Across + ((bx + 32) >> 1);
                ledgeSource[m] = m;
            }
            CropToChunk(0, x0, z0);
            int topEnd = segments.Count;
            // Lines alongside the brink like the coast's extra lines: lines at set distances from the top, across
            // the land below it, so they keep to its shape (each wanders a little); the drawing picks which show
            DistanceFromTop();
            for (int i = 0; i < ledgeField.Length; i++)
            {
                int wx = x0 + 2 * (i % Across) - 31, wz = z0 + 2 * (i / Across) - 31;
                ledgeField[i] = ledgeDistance[i] * (1 + 0.2f * (Noise(wx, wz, 14, 180) - 0.5f));
            }
            for (int k = 0; k < LedgeLevels.Length; k++)
            {
                int start = segments.Count;
                Contour(ledgeField, LedgeLevels[k], LineLedge + k, x0, z0, TraceFrom, TraceTo);
                KeepLongLines(start, MinLedgeLength, x0, z0, true);
            }
            tallFrom = 0; tallTo = float.MaxValue;
            if (segments.Count == 0) return null;
            var result = new List<float>(segments.Count);
            for (int n = 0; n < segments.Count; n += 5)
            {
                float ax = segments[n], az = segments[n + 1], bx = segments[n + 2], bz = segments[n + 3];
                int line = (int)segments[n + 4];
                float mx2 = (ax + bx) / 2 - x0, mz2 = (az + bz) / 2 - z0;
                result.Add(ax); result.Add(az); result.Add(bx); result.Add(bz); result.Add(line);
                bool ledge = line != LineTop;
                result.Add(FieldAt(ledge ? ledgeTall : cliffTall, mx2, mz2)); result.Add(FieldAt(ledge ? ledgeBig : cliffBig, mx2, mz2));
                if (ledge)
                {
                    // where its brink is (a line across the face shows only while its brink does)
                    int src = ledgeSource[(((int)Math.Floor(mz2) + 32) >> 1) * Across + (((int)Math.Floor(mx2) + 32) >> 1)];
                    result.Add(src >= 0 ? x0 + 2 * (src % Across) - 30 : (ax + bx) / 2);
                    result.Add(src >= 0 ? z0 + 2 * (src / Across) - 30 : (az + bz) / 2);
                }
                else
                {
                    // the brink's downhill side, for the shading of the face below it
                    float dx = bx - ax, dz = bz - az, dl = Math.Max((float)Math.Sqrt(dx * dx + dz * dz), 1e-4f);
                    float nx = -dz / dl, nz = dx / dl;
                    bool flip = FieldAt(cliffT, mx2 + 1.5f * nx, mz2 + 1.5f * nz) > FieldAt(cliffT, mx2 - 1.5f * nx, mz2 - 1.5f * nz);
                    result.Add(flip ? -nx : nx); result.Add(flip ? -nz : nz);
                }
            }

            // Strokes down the face: solid ones well apart, from the brink to the foot, and shorter ones of random
            // length between them, some from the brink and a few from a ledge
            var strokes = new List<float>();
            Array.Clear(strokeAt);
            strokeStarts.Clear();
            // pass 0: the solid strokes; 1 to 3: short ones between them (halfway, and now and then at the
            // quarters); 4: a few from the ledges
            for (int pass = 0; pass < 4; pass++)
            {
                for (int n = 0; n < topEnd; n += 5)
                {
                    float ax = segments[n], az = segments[n + 1], bx = segments[n + 2], bz = segments[n + 3];
                    bool alongX = Math.Abs(bx - ax) >= Math.Abs(bz - az);
                    float pa = alongX ? ax : az, pb = alongX ? bx : bz, oa = alongX ? az : ax, ob = alongX ? bz : bx;
                    float shift = pass == 1 ? 0.5f : pass == 2 ? 0.25f : pass == 3 ? 0.75f : 0;
                    // the spacing lines wave a little, so the strokes aren't evenly spaced
                    double qa = pa / StrokeSpacing + 0.35f * Noise((int)oa, 0, 9, 139) + shift;
                    double qb = pb / StrokeSpacing + 0.35f * Noise((int)ob, 0, 9, 139) + shift;
                    double la = Math.Floor(qa), lb = Math.Floor(qb);
                    if (la == lb) continue;
                    float f = GameMath.Clamp((float)((Math.Max(la, lb) - qa) / (qb - qa)), 0, 1);
                    float sx = ax + (bx - ax) * f, sz = az + (bz - az) * f;
                    int hx = (int)Math.Floor(sx), hz = (int)Math.Floor(sz);
                    bool isShort = pass > 0;
                    if (pass == 1 && Hash(hx, hz, 132) > 0.75f) continue;
                    if ((pass == 2 || pass == 3) && Hash(hx, hz, 133) > 0.35f) continue;
                    SampleCliff(sx - x0, sz - z0, out float gx, out float gz, out float t0);
                    if (gx * gx + gz * gz < 0.04f) continue;
                    // how far down the face the stroke reaches, as a height share
                    float share = pass == 0 ? 0.82f + 0.18f * Hash(hx, hz, 137) : pass < 4 ? 0.15f + 0.45f * Hash(hx, hz, 134) : 0.15f + 0.2f * Hash(hx, hz, 135);
                    float stopAt = t0 - share * (t0 - FootAt);
                    // and never longer than the drop calls for, so a small step gets short ticks
                    float reach = GameMath.Clamp(StrokePerDrop * FieldAt(cliffTall, sx - x0, sz - z0), 3, MaxStroke) * (pass == 0 ? 1 : share + 0.15f);
                    if (Walk(sx, sz, x0, z0, stopAt, reach, pass == 0 ? 2.6f : 1.6f, out float walked) && walked >= 1.5f)
                    {
                        // a pen's slight waver: the inner points move a little to the side
                        float sideX = path[path.Count - 1] - path[1], sideZ = path[0] - path[path.Count - 2];
                        float sideLen = Math.Max((float)Math.Sqrt(sideX * sideX + sideZ * sideZ), 1e-3f);
                        sideX /= sideLen; sideZ /= sideLen;
                        for (int k = 0; k < HachurePoints; k++)
                        {
                            float q = walked * k / (HachurePoints - 1f) / StepLength;
                            int a = Math.Min((int)q, path.Count / 2 - 2);
                            float u = GameMath.Clamp(q - a, 0, 1);
                            float waver = k == 0 ? 0 : Math.Min(0.45f, walked * 0.03f) * (Hash(hx + k, hz, 140) * 2 - 1);
                            strokes.Add(path[2 * a] + (path[2 * a + 2] - path[2 * a]) * u + sideX * waver);
                            strokes.Add(path[2 * a + 1] + (path[2 * a + 3] - path[2 * a + 1]) * u + sideZ * waver);
                        }
                        strokes.Add((isShort ? -1 : 1) * (0.8f + 0.2f * Hash(hx, hz, 138)));
                        strokes.Add(FieldAt(cliffTall, sx - x0, sz - z0));
                        strokes.Add(FieldAt(cliffBig, sx - x0, sz - z0));
                        // which long strokes stay as the map zooms out: every eighth first, then the fourths
                        // between, and so on, so the ones left stay evenly spaced
                        strokes.Add(isShort ? 0 : BitReverse3((int)(((long)Math.Max(la, lb)) & 7)) / 8f + 0.01f);
                    }
                }
            }
            lastHachures = strokes.Count > 0 ? strokes.ToArray() : null;
            return result.Count > 0 ? result.ToArray() : null;
        }

        // Follow the fall of the land from a point down to a height share, stopping short of another stroke that
        // didn't start right beside this one, the top of another cliff below, or water. (Not at mountain country:
        // a tall mesa's face counts as part of its massif, and strokes run downhill, away from the peaks.) The path is
        // left in path; false if it couldn't start.
        bool Walk(float sx, float sz, int x0, int z0, float stopAt, float reach, float keepApart, out float walked)
        {
            walked = 0;
            path.Clear(); path.Add(sx); path.Add(sz);
            float px = sx, pz = sz;
            int id = strokeStarts.Count / 2 + 1;
            strokeStarts.Add(sx); strokeStarts.Add(sz);
            bool wasOnEdge = false, leftEdge = false;
            while (walked < reach)
            {
                SampleCliff(px - x0, pz - z0, out float gx, out float gz, out float t);
                float glen = (float)Math.Sqrt(gx * gx + gz * gz);
                if (glen < 0.3f || t <= stopAt) break; // the foot of the slope
                float nx = px - gx / glen * StepLength, nz = pz - gz / glen * StepLength;
                int ox = (int)Math.Floor(nx - x0) + Per * 2, oz = (int)Math.Floor(nz - z0) + Per * 2;
                if (ox < 0 || ox >= OccAcross || oz < 0 || oz >= OccAcross) break;
                int other = strokeAt[oz * OccAcross + ox];
                if (other != 0 && other != id)
                {
                    float ddx = strokeStarts[2 * other - 2] - sx, ddz = strokeStarts[2 * other - 1] - sz;
                    if (ddx * ddx + ddz * ddz > keepApart * keepApart) break;
                }
                int cell = (oz / 2) * Across + ox / 2;
                bool onEdge = cliffOk[cell] > 0;
                if (onEdge) wasOnEdge = true;
                else if (wasOnEdge && walked > 1.5f) leftEdge = true;
                if (leftEdge && onEdge) break;
                if (kinds[cell] == LandKind.Water) break;
                strokeAt[oz * OccAcross + ox] = id;
                px = nx; pz = nz; walked += StepLength;
                path.Add(px); path.Add(pz);
            }
            return path.Count >= 4;
        }

        const float TopAt = 0.86f, FootAt = 0.12f; // height shares of the brink line and of where strokes end
        const int LineTop = 4, LineLedge = 5; // lines alongside are 5 and up, one per distance in LedgeLevels
        const float LedgeBelowTop = 1.5f; // blocks a line alongside must lie below its brink (not on the top)
        const float MinDrawnDrop = 24;       // lower steps aren't drawn: they don't read as cliffs
        readonly float[] ledgeField = new float[Across * Across], ledgeDistance = new float[Across * Across];
        readonly float[] ledgeTall = new float[Across * Across], ledgeBig = new float[Across * Across];
        readonly int[] ledgeSource = new int[Across * Across]; // the nearest cell on top of a drawn brink

        // How far each point near a cliff is from the top of its face (blocks, across the land), by two
        // sweeps over the grid
        void Nearer(int i, int from, float step)
        {
            if (ledgeDistance[from] + step < ledgeDistance[i]) { ledgeDistance[i] = ledgeDistance[from] + step; ledgeSource[i] = ledgeSource[from]; }
        }

        void DistanceFromTop()
        {
            const float Far = 1e6f, Diagonal = 1.4142f;
            for (int i = 0; i < ledgeDistance.Length; i++) ledgeDistance[i] = ledgeSource[i] >= 0 ? 0 : Far;
            for (int z = 0; z < Across; z++)
                for (int x = 0; x < Across; x++)
                {
                    int i = z * Across + x;
                    if (x > 0) Nearer(i, i - 1, 1);
                    if (z > 0) Nearer(i, i - Across, 1);
                    if (x > 0 && z > 0) Nearer(i, i - Across - 1, Diagonal);
                    if (x < Across - 1 && z > 0) Nearer(i, i - Across + 1, Diagonal);
                }
            for (int z = Across - 1; z >= 0; z--)
                for (int x = Across - 1; x >= 0; x--)
                {
                    int i = z * Across + x;
                    if (x < Across - 1) Nearer(i, i + 1, 1);
                    if (z < Across - 1) Nearer(i, i + Across, 1);
                    if (x < Across - 1 && z < Across - 1) Nearer(i, i + Across + 1, Diagonal);
                    if (x > 0 && z < Across - 1) Nearer(i, i + Across - 1, Diagonal);
                }
            for (int i = 0; i < ledgeDistance.Length; i++)
            {
                ledgeDistance[i] = Math.Min(ledgeDistance[i], 60) * 2; // cells are 2 blocks
                int src = ledgeSource[i];
                ledgeTall[i] = src >= 0 ? cliffTall[src] : 0;
                ledgeBig[i] = src >= 0 ? cliffBig[src] : 0;
            }
            BoxBlur(ledgeDistance, wetTmp, 1);
        }
        const float StrokeSpacing = 6.5f; // blocks between the solid strokes along a brink
        const float StepLength = 0.75f, MaxStroke = 24;
        const float StrokePerDrop = 0.45f; // longest stroke, as a share of the cliff's drop
        public const int HachurePoints = 6;

        readonly List<float> path = new List<float>();
        // Which stroke passes through each block of the 3 by 3 chunks, so strokes stop short of one another
        const int OccAcross = 3 * ChunkSize;
        readonly int[] strokeAt = new int[OccAcross * OccAcross];
        readonly List<float> strokeStarts = new List<float>();

        // The fall of the land, the drop and how much of the land around is cliff edge, at a point of the chunk
        // (blocks from its corner), between cells
        static float BitReverse3(int i) => ((i & 1) << 2) | (i & 2) | ((i & 4) >> 2);

        // A cliff field (how tall, how big) at a point of the chunk (blocks from its corner)
        float FieldAt(float[] field, float bx, float bz)
        {
            float kx = GameMath.Clamp(bx / 2f + 15.5f, 0, Across - 1.001f), kz = GameMath.Clamp(bz / 2f + 15.5f, 0, Across - 1.001f);
            int ix = (int)kx, iz = (int)kz;
            return Lerp2(field, ix, iz, kx - ix, kz - iz);
        }

        void SampleCliff(float bx, float bz, out float gx, out float gz, out float t)
        {
            float kx = GameMath.Clamp(bx / 2f + 15.5f, 0, Across - 1.001f), kz = GameMath.Clamp(bz / 2f + 15.5f, 0, Across - 1.001f);
            int ix = (int)kx, iz = (int)kz; float fx = kx - ix, fz = kz - iz;
            gx = Lerp2(cliffGx, ix, iz, fx, fz); gz = Lerp2(cliffGz, ix, iz, fx, fz);
            t = Lerp2(cliffT, ix, iz, fx, fz);
        }

        static float Lerp2(float[] f, int ix, int iz, float fx, float fz)
        {
            int i = iz * Across + ix;
            float top = f[i] + (f[i + 1] - f[i]) * fx, bottom = f[i + Across] + (f[i + Across + 1] - f[i + Across]) * fx;
            return top + (bottom - top) * fz;
        }

        // ---------------------------------------------------------------- shorelines

        float[] lastCoast;
        readonly float[] wet = new float[Across * Across], wetTmp = new float[Across * Across];
        readonly float[] depth = new float[Across * Across], deepest = new float[Across * Across], echo = new float[Across * Across];
        // Echo lines (in cells of 2 blocks from the shore): full spacing where the water is at least EchoFullDepth
        // from shore somewhere nearby, squeezed down to EchoMinScale of it in narrower water; none in ponds
        // under about EchoPondDepth; the inner line only where the water is about EchoSecondDepth from shore
        const float EchoFullDepth = 4.2f, EchoMinScale = 0.45f, EchoPondDepth = 1.2f, EchoSecondDepth = 2.6f;
        readonly float[] corner = new float[(TraceTo - TraceFrom + 1) * (TraceTo - TraceFrom + 1)];
        readonly List<float> segments = new List<float>();

        // The shoreline as line pieces at one block's detail, following exactly the edge the painter gives the
        // water (the 0.5 level of the same softened water share), plus two faint echo lines out in the water
        float[] Shore(int x0, int z0)
        {
            bool any = false, allWater = true;
            for (int i = 0; i < wet.Length; i++)
            {
                bool water = kinds[i] == LandKind.Water;
                wet[i] = water ? 1 : 0;
                int x = i % Across, z = i / Across;
                if (x >= Per - 4 && x < 2 * Per + 4 && z >= Per - 4 && z < 2 * Per + 4) { any |= water; allWater &= water; }
            }
            if (!any) return null;
            segments.Clear();
            BoxBlur(wet, wetTmp, 1);
            if (!allWater) Contour(wet, 0.5f, 0, x0, z0);

            // Echo lines: how far into the water (in cells), softened the same way
            const int reach = 6;
            for (int z = 0; z < Across; z++)
            {
                for (int x = 0; x < Across; x++)
                {
                    bool water = kinds[z * Across + x] == LandKind.Water;
                    float best = reach * reach;
                    for (int dz = -reach; dz <= reach; dz++)
                    {
                        int zz = z + dz;
                        if (zz < 0 || zz >= Across) continue;
                        for (int dx = -reach; dx <= reach; dx++)
                        {
                            int xx = x + dx;
                            if (xx < 0 || xx >= Across) continue;
                            if ((kinds[zz * Across + xx] == LandKind.Water) != water) best = Math.Min(best, dx * dx + dz * dz);
                        }
                    }
                    float d = (float)Math.Sqrt(best);
                    depth[z * Across + x] = water ? d - 0.5f : 0.5f - d;
                }
            }
            BoxBlur(depth, wetTmp, 1);
            // The echo lines follow the water's own width: in open water they keep their set distances from the
            // shore; where it narrows (rivers, inlets) they draw in toward the shore, and where it's too narrow for
            // them they close off in a rounded end rather than stopping short. Small ponds get none. (A smooth
            // field, so every line is a whole loop: they can't break off or fail to meet.)
            MinMax(depth, deepest, 4, true);
            BoxBlur(deepest, wetTmp, 2);
            // (the inner line needs wider water, so a narrow stretch keeps one line instead of a pinched pair)
            for (int line = 1; line <= 2; line++)
            {
                float pond = line == 1 ? EchoPondDepth : EchoSecondDepth;
                for (int i = 0; i < echo.Length; i++)
                {
                    float d = depth[i];
                    if (d <= 0) { echo[i] = d; continue; }
                    float m = deepest[i];
                    float scale = Math.Clamp(m / EchoFullDepth, EchoMinScale, 1);
                    echo[i] = d / scale * SmoothStep(pond, pond + 0.8f, m);
                }
                Contour(echo, line == 1 ? 1.7f : 2.9f, line, x0, z0);
            }
            return segments.Count == 0 ? null : segments.ToArray();
        }

        // Marching squares over the chunk at one block's detail, the field read between the half-resolution
        // cells (cell k's middle is block 2k - 31 of the chunk, as in the painter)
        // (from and to: the blocks covered, relative to the chunk's corner; the cliffs trace past the chunk to
        // see how long each line runs)
        void Contour(float[] field, float level, int line, int x0, int z0, int from = 0, int to = ChunkSize)
        {
            int n = to - from + 1;
            for (int j = 0; j < n; j++)
            {
                float kz = (j + from) / 2f + 15.5f;
                int iz = (int)Math.Floor(kz); float fz = kz - iz;
                for (int i = 0; i < n; i++)
                {
                    float kx = (i + from) / 2f + 15.5f;
                    int ix = (int)Math.Floor(kx); float fx = kx - ix;
                    float a = field[iz * Across + ix], b = field[iz * Across + ix + 1];
                    float c = field[(iz + 1) * Across + ix], d = field[(iz + 1) * Across + ix + 1];
                    float top = a + (b - a) * fx, bottom = c + (d - c) * fx;
                    corner[j * n + i] = top + (bottom - top) * fz - level;
                }
            }
            for (int z = from; z < to; z++)
            {
                for (int x = from; x < to; x++)
                {
                    int j = z - from, i = x - from;
                    float v0 = corner[j * n + i], v1 = corner[j * n + i + 1], v2 = corner[(j + 1) * n + i + 1], v3 = corner[(j + 1) * n + i];
                    int code = (v0 > 0 ? 1 : 0) | (v1 > 0 ? 2 : 0) | (v2 > 0 ? 4 : 0) | (v3 > 0 ? 8 : 0);
                    if (code == 0 || code == 15) continue;
                    if (line >= 3)
                    {
                        int m = ((z + 32) >> 1) * Across + ((x + 32) >> 1);
                        if (line == LineTop)
                        {
                            if (cliffNearTop[m] <= 0 || faceWeight[m] < 0.12f || cliffTall[m] < tallFrom || cliffTall[m] >= tallTo) continue;
                        }
                        else
                        {
                            // beside a drawn brink, and below it (not back across the top)
                            int src = ledgeSource[m];
                            if (src < 0 || broad[m] > broad[src] - LedgeBelowTop) continue;
                        }
                    }
                    // Edge crossings: top (0-1), right (1-2), bottom (3-2), left (0-3)
                    float tX = x + v0 / (v0 - v1), rZ = z + v1 / (v1 - v2), bX = x + v3 / (v3 - v2), lZ = z + v0 / (v0 - v3);
                    float wx = x0, wz = z0;
                    switch (code)
                    {
                        case 1: case 14: Seg(wx + tX, wz + z, wx + x, wz + lZ, line); break;
                        case 2: case 13: Seg(wx + tX, wz + z, wx + x + 1, wz + rZ, line); break;
                        case 3: case 12: Seg(wx + x, wz + lZ, wx + x + 1, wz + rZ, line); break;
                        case 4: case 11: Seg(wx + x + 1, wz + rZ, wx + bX, wz + z + 1, line); break;
                        case 6: case 9: Seg(wx + tX, wz + z, wx + bX, wz + z + 1, line); break;
                        case 7: case 8: Seg(wx + x, wz + lZ, wx + bX, wz + z + 1, line); break;
                        case 5: case 10:
                            // A saddle: the middle decides which corners join
                            bool middle = (v0 + v1 + v2 + v3) > 0;
                            if ((code == 5) == middle)
                            {
                                Seg(wx + tX, wz + z, wx + x + 1, wz + rZ, line);
                                Seg(wx + x, wz + lZ, wx + bX, wz + z + 1, line);
                            }
                            else
                            {
                                Seg(wx + tX, wz + z, wx + x, wz + lZ, line);
                                Seg(wx + x + 1, wz + rZ, wx + bX, wz + z + 1, line);
                            }
                            break;
                    }
                }
            }
        }

        float tallFrom, tallTo = float.MaxValue; // which drops the cliff line being traced belongs to

        // Cliff lines are traced a little past the chunk (where mountains are still known) to see how far each runs
        const int TraceFrom = 2 * RidgeFrom - 31, TraceTo = 2 * RidgeTo - 31 - 2;
        const float MinBrinkLength = 22, MinLedgeLength = 8; // blocks: shorter pieces read as stray marks
        readonly Dictionary<long, int> lineEnds = new Dictionary<long, int>(PairKeys.Even);
        int[] linePiece = new int[256];
        float[] lineLength = new float[256];
        bool[] lineOpen = new bool[256];

        // Drops the pieces of line traced from segment start on that run less than minLength in all (unless they
        // reach the edge of what was traced, so may go on), then keeps only those in the chunk itself
        void KeepLongLines(int start, float minLength, int x0, int z0, bool crop)
        {
            int count = (segments.Count - start) / 5;
            if (count == 0) return;
            if (linePiece.Length < count) { linePiece = new int[count * 2]; lineLength = new float[count * 2]; lineOpen = new bool[count * 2]; }
            lineEnds.Clear();
            for (int k = 0; k < count; k++) { linePiece[k] = k; lineLength[k] = 0; lineOpen[k] = false; }
            for (int k = 0; k < count; k++)
            {
                int n = start + 5 * k;
                for (int e = 0; e < 2; e++)
                {
                    float px = segments[n + 2 * e], pz = segments[n + 2 * e + 1];
                    long key = ((long)Math.Round(px * 64) << 32) ^ (uint)(int)Math.Round(pz * 64);
                    if (lineEnds.TryGetValue(key, out int other)) Join(k, other); else lineEnds[key] = k;
                }
            }
            const float near = 2;
            for (int k = 0; k < count; k++)
            {
                int n = start + 5 * k, root = Root(k);
                float ax = segments[n] - x0, az = segments[n + 1] - z0, bx = segments[n + 2] - x0, bz = segments[n + 3] - z0;
                lineLength[root] += (float)Math.Sqrt((bx - ax) * (bx - ax) + (bz - az) * (bz - az));
                if (Math.Min(ax, bx) < TraceFrom + near || Math.Min(az, bz) < TraceFrom + near
                    || Math.Max(ax, bx) > TraceTo - near || Math.Max(az, bz) > TraceTo - near) lineOpen[root] = true;
            }
            int write = start;
            for (int k = 0; k < count; k++)
            {
                int n = start + 5 * k, root = Root(k);
                if (!lineOpen[root] && lineLength[root] < minLength) continue;
                for (int f = 0; f < 5; f++) segments[write + f] = segments[n + f];
                write += 5;
            }
            segments.RemoveRange(write, segments.Count - write);
            if (crop) CropToChunk(start, x0, z0);
        }

        // Keeps only the pieces of line from segment start on that lie in the chunk itself
        void CropToChunk(int start, int x0, int z0)
        {
            int write = start;
            for (int n = start; n < segments.Count; n += 5)
            {
                float mx = (segments[n] + segments[n + 2]) / 2 - x0, mz = (segments[n + 1] + segments[n + 3]) / 2 - z0;
                if (mx < 0 || mz < 0 || mx >= ChunkSize || mz >= ChunkSize) continue;
                for (int f = 0; f < 5; f++) segments[write + f] = segments[n + f];
                write += 5;
            }
            segments.RemoveRange(write, segments.Count - write);
        }

        int Root(int k)
        {
            while (linePiece[k] != k) { linePiece[k] = linePiece[linePiece[k]]; k = linePiece[k]; }
            return k;
        }

        void Join(int a, int b)
        {
            a = Root(a); b = Root(b);
            if (a != b) linePiece[a] = b;
        }

        void Seg(float ax, float az, float bx, float bz, int line)
        {
            segments.Add(ax); segments.Add(az); segments.Add(bx); segments.Add(bz); segments.Add(line);
        }

        // Four box passes (twice each way) with edges held, as the painter softens its water share
        void BoxBlur(float[] field, float[] scratch, int radius)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                BoxLine(field, scratch, radius, true);
                BoxLine(scratch, field, radius, false);
            }
        }

        static void BoxLine(float[] src, float[] dst, int radius, bool horizontal)
        {
            float norm = 1f / (2 * radius + 1);
            for (int a = 0; a < Across; a++)
            {
                for (int p = 0; p < Across; p++)
                {
                    float sum = 0;
                    for (int k = -radius; k <= radius; k++)
                    {
                        int q = Math.Clamp(p + k, 0, Across - 1);
                        sum += horizontal ? src[a * Across + q] : src[q * Across + a];
                    }
                    if (horizontal) dst[a * Across + p] = sum * norm; else dst[p * Across + a] = sum * norm;
                }
            }
        }

        const float MountainRidge = 14;              // blocks the land must fall away on both sides
        const float RangeRise = 50;                  // or blocks broad high land must stand above the wider area's low ground
        const float RangeMinShare = 0.2f;            // a range peak needs this share of range land about 20 blocks around
        const float RangeFull = 110;                 // where such a range is at its tallest
        const float HillRangeRise = 30;              // or blocks hill country must stand above it, rising and falling
        const float HillRangeRelief = 15;            // by at least this much within about 24 blocks (gentler
                                                     // rolling land gets hills on its knolls instead)
        const float RollingRelief = 8;               // rolling hills: blocks the land rises and falls within
        const int RollingReach = 12;                 // this many cells (about 24 blocks each way)
        const int RollingSpacing = 12;               // blocks between candidate hills
        const float HillRangeShare = 0.25f;          // over at least this share of the land about 40 blocks around
        // Cliffs along plateau and mesa edges: off; big high land is drawn as a mountain range instead
        static readonly bool CliffsOn = false;
        readonly float[] range = new float[Across * Across];
        readonly int[] rangeSum = new int[(Across + 1) * (Across + 1)];
        const float HighlandRise = 90;               // or blocks it must stand above the wider area's low ground
        const float MassifDrop0 = 30;                // or blocks a massif's top must fall on both sides within about 64 blocks
        const float MassifReach = 32;                // that reach, in cells (2 blocks each)
        readonly float[] massif = new float[Across * Across];
        readonly int[] massifSum = new int[(Across + 1) * (Across + 1)];
        readonly int[] hillySum = new int[(Across + 1) * (Across + 1)];
        bool haveChunkLows;

        // How far the broad shape at a cell stands above the chunks' low ground MassifReach cells away on both
        // sides, along the best of four directions (0 if the low ground there isn't known)
        float MassifDrop(int x, int z)
        {
            if (!haveChunkLows) return 0;
            float best = 0, h = broad[z * Across + x];
            const float D = MassifReach * 0.7071f;
            for (int d = 0; d < 4; d++)
            {
                float dx = d == 0 ? MassifReach : d == 1 ? 0 : D, dz = d == 0 ? 0 : d == 1 ? MassifReach : d == 2 ? D : -D;
                float a = ChunkLowAt(x + dx, z + dz), b = ChunkLowAt(x - dx, z - dz);
                if (float.IsNaN(a) || float.IsNaN(b)) continue;
                best = Math.Max(best, Math.Min(h - a, h - b));
            }
            return best;
        }

        // The chunks' own low ground at a cell position (may lie outside the 3 by 3 chunks), between chunk
        // middles; NaN where none of the four chunks around it is known
        float ChunkLowAt(float x, float z)
        {
            const int span = 2 * LowlandReach + 3;
            float gx = GameMath.Clamp((x - (Per - 1) / 2f) / Per + LowlandReach, 0, span - 1.001f);
            float gz = GameMath.Clamp((z - (Per - 1) / 2f) / Per + LowlandReach, 0, span - 1.001f);
            int ix = (int)gx, iz = (int)gz;
            float fx = gx - ix, fz = gz - iz;
            float sum = 0, weight = 0;
            for (int k = 0; k < 4; k++)
            {
                int ox = k & 1, oz = k >> 1;
                float v = lows[(iz + oz) * span + ix + ox];
                if (float.IsNaN(v)) continue;
                float wgt = (ox == 1 ? fx : 1 - fx) * (oz == 1 ? fz : 1 - fz) + 1e-4f;
                sum += v * wgt; weight += wgt;
            }
            return weight > 0 ? sum / weight : float.NaN;
        }

        const float SpireRise = 16;                  // blocks a pillar must stand above the broad shape of the land
        const int RidgeFrom = Per - 6, RidgeTo = 2 * Per + 6; // ridges worked out a little past this chunk, for peaks near its edge
        readonly float[] steep = new float[Across * Across];
        readonly float[] ridge = new float[Across * Across];
        readonly float[] mount = new float[Across * Across];
        readonly float[] broad = new float[Across * Across];
        readonly float[] rounded = new float[Across * Across], roundTmp = new float[Across * Across], rollMax = new float[Across * Across], rollMin = new float[Across * Across];
        readonly float[] rise = new float[Across * Across];
        readonly float[] above = new float[Across * Across];

        // The wider area's low ground at a cell: between the 3 by 3 chunks' values, from their middles
        float LowlandAt(int x, int z)
        {
            float gx = GameMath.Clamp((x - (Per - 1) / 2f) / Per, 0, 2), gz = GameMath.Clamp((z - (Per - 1) / 2f) / Per, 0, 2);
            int ix = Math.Min(1, (int)gx), iz = Math.Min(1, (int)gz);
            float fx = gx - ix, fz = gz - iz;
            float a = Fill(iz * 3 + ix), b = Fill(iz * 3 + ix + 1), c = Fill((iz + 1) * 3 + ix), d = Fill((iz + 1) * 3 + ix + 1);
            float top = a + (b - a) * fx, bottom = c + (d - c) * fx;
            return top + (bottom - top) * fz;
        }

        // A chunk's low ground, or its center's if unknown
        float Fill(int j) => float.IsNaN(lowland9[j]) ? lowland9[4] : lowland9[j];

        bool NearMountain(int x, int z, int radius)
        {
            for (int dz = -radius; dz <= radius; dz++)
                for (int dx = -radius; dx <= radius; dx++)
                {
                    int xx = x + dx, zz = z + dz;
                    if (xx >= RidgeFrom && xx < RidgeTo && zz >= RidgeFrom && zz < RidgeTo && mount[zz * Across + xx] >= MountainRidge) return true;
                }
            return false;
        }
        readonly int[] forestSum = new int[(Across + 1) * (Across + 1)];
        readonly int[] springSum = new int[(Across + 1) * (Across + 1)];
        readonly float[] springShare = new float[Across * Across];
        readonly List<(float X, float Z)> cacti = new List<(float, float)>();
        readonly List<(int X, int Z, float Size, int Cell)> peaks = new List<(int, int, float, int)>();
        readonly List<(int X, int Z, float Size, int Cell)> rangePeaks = new List<(int, int, float, int)>();
        const int RangeSpacing = 5, RangeMargin = 12; // range candidates, and how far past the chunk they're worked out
        readonly List<(float X, float Z, float W, float H)> mountains = new List<(float, float, float, float)>();

        // Whether a mountain standing at (x, z), w wide and h tall, would sit too much on top of one already
        // placed: some overlap is fine (rows of peaks), but not one hiding most of another
        bool Crowded(float x, float z, float w, float h, float room) => Crowded(x, z, w, h, room, room);

        bool Crowded(float x, float z, float w, float h, float room, float roomZ)
        {
            foreach (var m in mountains)
            {
                float dx = (x - m.X) / (0.5f * (w + m.W) * 0.55f * room), dz = (z - m.Z) / (0.5f * (h + m.H) * 0.32f * roomZ);
                if (dx * dx + dz * dz < 1) return true;
            }
            return false;
        }
        // The rank (see Draw) that keeps a mountain, hill or crag off the cliffs: 1 if its drawing (a peak shape
        // standing on (x, baseZ), w wide and h tall, in blocks) already reaches a cliff, its brink or the strokes
        // down its face; otherwise hidden from the zoom where, keeping its size on screen as the land shrinks, it
        // would. A cliff already draws that drop; a mountain over it doubles it up.
        static readonly float[] CliffScales = { 1, 1.3f, 1.7f, 2.2f, 3 };
        float CliffRank(float x, float baseZ, float w, float h, int x0, int z0)
        {
            foreach (float sc in CliffScales)
            {
                float top = baseZ - 0.62f * h * sc, bottom = baseZ - 0.04f * h * sc;
                for (int r = 0; r < 5; r++)
                {
                    float t = r / 4f, z = top + (bottom - top) * t, half = 0.45f * w * sc * (0.15f + 0.85f * t);
                    for (int c = -2; c <= 2; c++)
                    {
                        int cxl = (int)Math.Floor((x + half * c / 2f - x0) / 2f) + Per, czl = (int)Math.Floor((z - z0) / 2f) + Per;
                        if (cxl < 0 || czl < 0 || cxl >= Across || czl >= Across) continue;
                        int ci = czl * Across + cxl;
                        if (cliffCover[ci] || cliffNearTop[ci] > 0) return sc <= 1 ? 1 : Math.Min(1, 1.02f / (sc * sc));
                    }
                }
            }
            return 0;
        }

        // The rank (see Draw) that keeps a mountain shown only while zooming out hasn't pushed it into
        // one already placed: symbols keep their size on screen as the land shrinks, so at zoom factor q
        // they crowd as if q times bigger. The first, biggest peaks stay at every zoom.
        float ZoomRank(float x, float z, float w, float h, float room)
        {
            float closest = float.MaxValue;
            foreach (var m in mountains)
            {
                float dx = (x - m.X) / (0.5f * (w + m.W) * 0.55f), dz = (z - m.Z) / (0.5f * (h + m.H) * 0.32f);
                closest = Math.Min(closest, dx * dx + dz * dz);
            }
            return closest == float.MaxValue ? 0 : Math.Min(1, room * room / closest);
        }

        static readonly int[] RidgeDx = { 1, 0, 1, 1 }, RidgeDz = { 0, 1, 1, -1 };

        // How far the land falls away on both sides within 20 blocks, along the best of four directions, for every cell from
        // RidgeFrom to RidgeTo (a row of them at a time)
        const int RidgeReach = 10;
        readonly float[] fallA = new float[RidgeTo - RidgeFrom], fallB = new float[RidgeTo - RidgeFrom], bestFall = new float[RidgeTo - RidgeFrom];
        void Ridges()
        {
            const int Width = RidgeTo - RidgeFrom;
            for (int z = RidgeFrom; z < RidgeTo; z++)
            {
                int at = z * Across + RidgeFrom;
                Array.Clear(bestFall);
                for (int d = 0; d < 4; d++)
                {
                    int step = RidgeDz[d] * Across + RidgeDx[d];
                    Array.Copy(broad, at, fallA, 0, Width);
                    Array.Copy(broad, at, fallB, 0, Width);
                    for (int k = 1; k <= RidgeReach; k++) { Lower(fallA, broad, at + step * k); Lower(fallB, broad, at - step * k); }
                    for (int x = 0; x < Width; x++) bestFall[x] = Math.Max(bestFall[x], Math.Min(broad[at + x] - fallA[x], broad[at + x] - fallB[x]));
                }
                Array.Copy(bestFall, 0, ridge, at, Width);
            }
        }

        static void Lower(float[] to, float[] from, int start)
        {
            int i = 0, n = Vector<float>.Count;
            for (; i <= to.Length - n; i += n) Vector.Min(new Vector<float>(to, i), new Vector<float>(from, start + i)).CopyTo(to, i);
            for (; i < to.Length; i++) to[i] = Math.Min(to[i], from[start + i]);
        }

        // Whether a cell is the highest within radius (ties go to the first in reading order)
        bool HighestAround(float[] field, int x, int z, int radius)
        {
            float h = field[z * Across + x];
            for (int dz = -radius; dz <= radius; dz++)
            {
                int zz = z + dz;
                if (zz < 0 || zz >= Across) continue;
                for (int dx = -radius; dx <= radius; dx++)
                {
                    int xx = x + dx;
                    if (xx < 0 || xx >= Across || (dx == 0 && dz == 0) || dx * dx + dz * dz > radius * radius) continue;
                    float o = field[zz * Across + xx];
                    if (o > h || (o == h && (dz < 0 || (dz == 0 && dx < 0)))) return false;
                }
            }
            return true;
        }

        // Tints, as 0 to 255 per channel. Trees follow their stand (a smooth noise), a little each their own
        static (byte, byte, byte) TreeTint(int x, int z)
        {
            float n = Noise(x, z, 40, 7), j = Hash(x, z, 8) - 0.5f;
            float r = 0.8f + 0.2f * n + 0.06f * j, g = 0.86f + 0.14f * n + 0.05f * j, b = 0.84f + 0.08f * n;
            return (ToByte(r), ToByte(g), ToByte(b));
        }

        static (byte, byte, byte) MountainTint(int x, int z)
        {
            float n = Noise(x, z, 60, 11), j = 0.06f * (Hash(x, z, 12) - 0.5f);
            return (ToByte(0.9f + 0.1f * n + j), ToByte(0.89f + 0.09f * n + j), ToByte(0.88f + 0.06f * n + j));
        }

        static (byte, byte, byte) Tint(int x, int z, int seed, float low, float range)
        {
            float t = low + range * (0.6f * Noise(x, z, 32, seed) + 0.4f * Hash(x, z, seed + 1));
            return (ToByte(t), ToByte(t), ToByte(t));
        }

        static byte ToByte(float v) => (byte)GameMath.Clamp((int)(v * 255), 0, 255);

        // Smooth value noise, 0 to 1, with features about scale blocks across
        static float Noise(int x, int z, int scale, int seed)
        {
            float fx = (float)x / scale, fz = (float)z / scale;
            int ix = (int)Math.Floor(fx), iz = (int)Math.Floor(fz);
            float tx = fx - ix, tz = fz - iz;
            tx = tx * tx * (3 - 2 * tx); tz = tz * tz * (3 - 2 * tz);
            float a = Hash(ix, iz, seed), b = Hash(ix + 1, iz, seed), c = Hash(ix, iz + 1, seed), d = Hash(ix + 1, iz + 1, seed);
            return a + (b - a) * tx + (c - a) * tz + (a - b - c + d) * tx * tz;
        }

        delegate void PlaceTest(int ax, int az, int cell);

        // Spots on a jittered grid fixed to the world: one per spacing by spacing square, at a random spot
        // in it; only those inside this chunk are tested (neighbors test their own)
        void Place(int x0, int z0, int spacing, int salt, PlaceTest test)
        {
            int gx1 = FloorDiv(x0, spacing), gx2 = FloorDiv(x0 + ChunkSize - 1, spacing);
            int gz1 = FloorDiv(z0, spacing), gz2 = FloorDiv(z0 + ChunkSize - 1, spacing);
            for (int gz = gz1; gz <= gz2; gz++)
            {
                for (int gx = gx1; gx <= gx2; gx++)
                {
                    int ax = gx * spacing + (int)(Hash(gx, gz, salt) * spacing);
                    int az = gz * spacing + (int)(Hash(gx, gz, salt + 1) * spacing);
                    if (ax < x0 || ax >= x0 + ChunkSize || az < z0 || az >= z0 + ChunkSize) continue;
                    int cell = ((az - z0) / 2 + Per) * Across + (ax - x0) / 2 + Per;
                    if (cliffCover[cell]) continue; // on a cliff, or behind the face hanging below one
                    test(ax, az, cell);
                }
            }
        }

        void Add(int ax, int az, float size, int sprite, float rank, float stretch, (byte R, byte G, byte B) tint)
            => Add(ax, az + 0f, size, sprite, rank, stretch, tint);

        void Add(int ax, float az, float size, int sprite, float rank, float stretch, (byte R, byte G, byte B) tint)
        {
            building.Add(new Symbol
            {
                X = ax + 0.5f, Z = az + 0.5f, Size = size, Stretch = stretch, Sprite = (byte)sprite, Rank = rank,
                R = tint.R, G = tint.G, B = tint.B,
            });
        }

        // The share of cells within radius of a cell that are counted in the running sum
        static float Share(int[] sum, int cell, int radius)
        {
            int z = cell / Across, x = cell % Across;
            int xa = Math.Max(0, x - radius), xb = Math.Min(Across - 1, x + radius);
            int za = Math.Max(0, z - radius), zb = Math.Min(Across - 1, z + radius);
            int w = Across + 1;
            int count = sum[(zb + 1) * w + xb + 1] - sum[za * w + xb + 1] - sum[(zb + 1) * w + xa] + sum[za * w + xa];
            return count / (float)((xb - xa + 1) * (zb - za + 1));
        }

        // The lowest (or highest) value within radius, horizontally then vertically. Each pass looks at windows of 1, 2, 4... values
        // made from two of the size before, so a wide window costs hardly more than a narrow one.
        const int MostReach = 12;
        readonly float[] mid = new float[(Across + 2 * MostReach) * Across], line = new float[Across + 2 * MostReach];
        void MinMax(float[] src, float[] dst, int radius, bool max)
        {
            int window = 2 * radius + 1, wide = Across + 2 * radius;
            for (int z = 0; z < Across; z++)
            {
                var row = new ReadOnlySpan<float>(src, z * Across, Across);
                row.CopyTo(line.AsSpan(radius));
                line.AsSpan(0, radius).Fill(row[0]);
                line.AsSpan(radius + Across, radius).Fill(row[Across - 1]);
                int w = 1;
                for (; w * 2 <= window; w *= 2) Either(line, 0, w, line, 0, wide - 2 * w + 1, max);
                Either(line, 0, window - w, mid, (z + radius) * Across, Across, max);
            }
            for (int r = 0; r < radius; r++)
            {
                Array.Copy(mid, radius * Across, mid, r * Across, Across);
                Array.Copy(mid, (radius + Across - 1) * Across, mid, (radius + Across + r) * Across, Across);
            }
            int h = 1;
            for (; h * 2 <= window; h *= 2) Either(mid, 0, h * Across, mid, 0, (wide - 2 * h + 1) * Across, max);
            Either(mid, 0, (window - h) * Across, dst, 0, Across * Across, max);
        }

        // to[i] = the lower (or higher) of from[i] and from[i + apart], in order (so it may write over what it has read)
        static void Either(float[] from, int start, int apart, float[] to, int at, int count, bool max)
        {
            int i = 0, n = Vector<float>.Count;
            for (; i <= count - n; i += n)
            {
                var a = new Vector<float>(from, start + i); var b = new Vector<float>(from, start + i + apart);
                (max ? Vector.Max(a, b) : Vector.Min(a, b)).CopyTo(to, at + i);
            }
            for (; i < count; i++)
            {
                float a = from[start + i], b = from[start + i + apart];
                to[at + i] = max ? Math.Max(a, b) : Math.Min(a, b);
            }
        }

        static int Pick(int x, int z, int seed, int count) => Math.Min(count - 1, (int)(Hash(x, z, seed) * count));
        static int FloorDiv(int a, int b) => a >= 0 ? a / b : (a - b + 1) / b;
        static float Hash(int x, int z, int seed) => TerrainMasker.Hash(x, z, seed);

        static float SmoothStep(float edge0, float edge1, float x)
        {
            float t = GameMath.Clamp((x - edge0) / (edge1 - edge0), 0, 1);
            return t * t * (3 - 2 * t);
        }

        // ---------------------------------------------------------------- the sprites

        int atlasStyle = -1;

        void EnsureTextures()
        {
            int style = Math.Max(0, mod.Config.IconStyle());
            if (atlas != null && style != atlasStyle)
            {
                atlas.Dispose(); lineTexture?.Dispose();
                atlas = lineTexture = null;
            }
            if (atlas != null) return;
            atlasStyle = style;
            atlas = new LoadedTexture(capi);
            using (var combined = new ImageSurface(Format.Argb32, AtlasWidth, AtlasHeight))
            {
                using (var ctx = new Context(combined))
                {
                    foreach (var (cell, top) in new[] { (LargeCell, LargeTop), (MediumCell, MediumTop), (SmallCell, SmallTop) })
                    {
                        using var part = AtlasSurface(cell, atlasStyle);
                        ctx.SetSourceSurface(part, 0, top);
                        ctx.Paint();
                    }
                }
                combined.Flush();
                capi.Gui.LoadOrUpdateCairoTexture(combined, true, ref atlas);
            }
            // The shoreline's ink: a soft-edged line across the texture's height
            var line = new int[32];
            for (int y = 0; y < line.Length; y++)
            {
                float t = Math.Abs((y + 0.5f) / line.Length * 2 - 1);
                int a = (int)(255 * GameMath.Clamp((1 - t) / 0.45f, 0, 1));
                line[y] = (a << 24) | 0xFFFFFF;
            }
            lineTexture = new LoadedTexture(capi, 0, 1, line.Length);
            capi.Render.LoadOrUpdateTextureFromRgba(line, true, 1, ref lineTexture);
        }

        public const int Columns = AtlasColumns, Rows = AtlasRows;
        public const float StandX = AnchorX, StandY = AnchorY;

        // style: 0 colorized, 1 ink and hatching, 2 watercolor, 3 storybook
        public static ImageSurface AtlasSurface(int cell, int style = 0)
        {
            var surface = new ImageSurface(Format.Argb32, cell * AtlasColumns, cell * AtlasRows);
            using (var ctx = new Context(surface))
            {
                ctx.Antialias = Antialias.Best;
                ctx.LineJoin = LineJoin.Round;
                ctx.LineCap = LineCap.Round;
                for (int i = 0; i < SpriteCount; i++)
                {
                    ctx.Save();
                    ctx.Translate((i % AtlasColumns) * cell, (i / AtlasColumns) * cell);
                    ctx.Scale(cell, cell);
                    // Lines a little heavier, relative to the sprite, in the small atlas (shown small)
                    double heavy = cell <= SmallCell ? 1.25 : cell <= MediumCell ? 1.1 : 1;
                    if (style >= 1) new InkArtist(ctx, i, cell, heavy, style - 1).Draw();
                    else DrawSprite(ctx, i, heavy);
                    ctx.Restore();
                }
            }
            surface.Flush();
            return surface;
        }

        static void Rgb(Context ctx, int r, int g, int b, double a = 1) => ctx.SetSourceRGBA(r / 255.0, g / 255.0, b / 255.0, a);
        static void Ink(Context ctx, double width) { Rgb(ctx, 70, 54, 38); ctx.LineWidth = width; }

        static void DrawSprite(Context ctx, int i, double heavy)
        {
            double ink = 0.045 * heavy;
            if (i < Conifer) RoundTree(ctx, i - TreeRound, ink);
            else if (i < Mountain) ConiferTree(ctx, i - Conifer, ink);
            else if (i < SnowMountain) MountainRange(ctx, i - Mountain, false, 0.03 * heavy);
            else if (i < Hill) MountainRange(ctx, (i - SnowMountain) * 2 + 1, true, 0.03 * heavy);
            else if (i < Tuft) HillShape(ctx, i - Hill, 0.032 * heavy);
            else if (i < Dune) TuftShape(ctx, i - Tuft, 0.05 * heavy);
            else if (i < Wave) DuneShape(ctx, i - Dune, 0.035 * heavy);
            else if (i < Bush) WaveShape(ctx, i - Wave, 0.04 * heavy);
            else if (i < Rocks) BushShape(ctx, i - Bush, 0.04 * heavy);
            else if (i < Spire) RocksShape(ctx, i - Rocks, 0.04 * heavy);
            else if (i < JungleTree) CragShape(ctx, i - Spire, 0.03 * heavy);
            else if (i < FernTree) JungleTreeShape(ctx, i - JungleTree, ink);
            else if (i < Bamboo) FernTreeShape(ctx, i - FernTree, ink);
            else if (i < Acacia) BambooShape(ctx, ink);
            else if (i < Saguaro) AcaciaShape(ctx, i - Acacia, ink);
            else if (i < BarrelCactus) SaguaroShape(ctx, i - Saguaro, ink);
            else if (i < Skull) BarrelCactusShape(ctx, ink);
            else if (i < HotSpringPool) SkullShape(ctx, i - Skull, 0.04 * heavy);
            else if (i < SpireMore) HotSpringShape(ctx, i - HotSpringPool, 0.035 * heavy);
            else if (i < Oak) CragShape(ctx, SpireCount + i - SpireMore, 0.03 * heavy);
            else if (i < Poplar) OakShape(ctx, i - Oak, ink);
            else if (i < Birch) PoplarShape(ctx, ink);
            else if (i < Snag) BirchShape(ctx, i - Birch, ink);
            else if (i < RocksMore) SnagShape(ctx, ink);
            else if (i < HotSpringMore) RocksShape(ctx, RocksCount + i - RocksMore, 0.04 * heavy);
            else HotSpringShape(ctx, HotSpringPoolCount + i - HotSpringMore, 0.035 * heavy);
        }

        // Draws something whose foot fades into the paper: fully drawn down to solidTo, gone at goneAt
        static void FadeFoot(Context ctx, Action draw, double solidTo, double goneAt)
        {
            ctx.PushGroup();
            draw();
            ctx.PopGroupToSource();
            using var mask = new LinearGradient(0, solidTo, 0, goneAt);
            mask.AddColorStop(0, new Color(0, 0, 0, 1));
            mask.AddColorStop(1, new Color(0, 0, 0, 0));
            ctx.Mask(mask);
        }

        // A bunch of overlapping puffs, outlined as one, lit from the upper left
        static void Puffs(Context ctx, double[][] puffs, double ink, int r, int g, int b)
        {
            foreach (var p in puffs) { ctx.Arc(p[0], p[1], p[2], 0, 2 * Math.PI); ctx.NewSubPath(); }
            Ink(ctx, ink * 2); ctx.Stroke();
            foreach (var p in puffs) { ctx.Arc(p[0], p[1], p[2], 0, 2 * Math.PI); ctx.NewSubPath(); }
            Rgb(ctx, r, g, b); ctx.Fill();
            ctx.Save();
            foreach (var p in puffs) { ctx.Arc(p[0], p[1], p[2], 0, 2 * Math.PI); ctx.NewSubPath(); }
            ctx.Clip();
            foreach (var p in puffs) { ctx.Arc(p[0] - p[2] * 0.3, p[1] - p[2] * 0.3, p[2] * 0.95, 0, 2 * Math.PI); ctx.NewSubPath(); }
            Rgb(ctx, Math.Min(255, r + 32), Math.Min(255, g + 32), Math.Min(255, b + 20)); ctx.Fill();
            ctx.Restore();
        }

        // A round, leafy tree: a bunch of puffs on a short trunk
        static void RoundTree(Context ctx, int v, double ink)
        {
            double[][] puffs = v switch
            {
                0 => new[] { new[] { 0.5, 0.46, 0.2 } },
                1 => new[] { new[] { 0.42, 0.5, 0.15 }, new[] { 0.58, 0.5, 0.15 }, new[] { 0.5, 0.38, 0.16 } },
                2 => new[] { new[] { 0.44, 0.47, 0.17 }, new[] { 0.57, 0.42, 0.16 } },
                3 => new[] { new[] { 0.5, 0.36, 0.15 }, new[] { 0.5, 0.52, 0.13 } },                    // tall, narrow
                4 => new[] { new[] { 0.38, 0.52, 0.13 }, new[] { 0.62, 0.53, 0.12 }, new[] { 0.5, 0.43, 0.15 }, new[] { 0.5, 0.33, 0.11 } },
                _ => new[] { new[] { 0.45, 0.55, 0.15 }, new[] { 0.58, 0.5, 0.14 } },                   // small and low
            };
            double low = 0;
            foreach (var p in puffs) low = Math.Max(low, p[1] + p[2]);
            Ink(ctx, ink);
            ctx.MoveTo(0.5, 0.79); ctx.LineTo(0.5, low - 0.04); ctx.Stroke();
            Puffs(ctx, puffs, ink, 98, 108, 54);
        }

        // A pointed conifer: jagged tiers on a short trunk, shaded on the right
        static void ConiferTree(Context ctx, int v, double ink)
        {
            double top = new[] { 0.14, 0.2, 0.1, 0.18, 0.06 }[v], bottom = 0.66;
            double half = new[] { 0.17, 0.19, 0.15, 0.21, 0.13 }[v];
            int tiers = new[] { 3, 2, 3, 4, 4 }[v];
            void Path()
            {
                ctx.MoveTo(0.5, top);
                for (int t = 1; t <= tiers; t++)
                {
                    double y = top + (bottom - top) * t / tiers, w = half * (0.55 + 0.45 * t / tiers);
                    ctx.LineTo(0.5 + w, y);
                    if (t < tiers) ctx.LineTo(0.5 + w * 0.45, y);
                }
                for (int t = tiers; t >= 1; t--)
                {
                    double y = top + (bottom - top) * t / tiers, w = half * (0.55 + 0.45 * t / tiers);
                    if (t < tiers) ctx.LineTo(0.5 - w * 0.45, y);
                    ctx.LineTo(0.5 - w, y);
                }
                ctx.ClosePath();
            }
            Ink(ctx, ink);
            ctx.MoveTo(0.5, 0.79); ctx.LineTo(0.5, bottom); ctx.Stroke();
            Path();
            ctx.Save();
            Rgb(ctx, 118, 132, 68); ctx.FillPreserve();
            ctx.Clip();
            ctx.Rectangle(0.5, 0, 0.5, 1);
            Rgb(ctx, 90, 102, 52); ctx.Fill();
            ctx.Restore();
            Path();
            Ink(ctx, ink); ctx.Stroke();
        }

        // A mountain, or a little range of them: smaller peaks behind first, the main peak in front
        static void MountainRange(Context ctx, int v, bool snowy, double ink)
        {
            switch (v)
            {
                case 0: Peak(ctx, 0.5, 0.16, 0.44, 0, snowy, ink, 1); break;
                case 1: Peak(ctx, 0.46, 0.24, 0.42, 1, snowy, ink, 2); break;
                case 2: Peak(ctx, 0.54, 0.1, 0.36, 2, snowy, ink, 3); break;                   // tall and sharp
                case 3: Peak(ctx, 0.5, 0.3, 0.46, 3, snowy, ink, 4); break;                    // low and broad
                case 4:                                                                          // twin, the second to the right
                    Peak(ctx, 0.66, 0.3, 0.28, 1, snowy, ink, 5);
                    Peak(ctx, 0.4, 0.14, 0.36, 0, snowy, ink, 6); break;
                case 5:                                                                          // twin, the second to the left
                    Peak(ctx, 0.32, 0.34, 0.26, 2, snowy, ink, 7);
                    Peak(ctx, 0.58, 0.16, 0.36, 3, snowy, ink, 8); break;
                case 6:                                                                          // three in a row
                    Peak(ctx, 0.26, 0.42, 0.22, 0, snowy, ink, 9);
                    Peak(ctx, 0.72, 0.36, 0.24, 1, snowy, ink, 10);
                    Peak(ctx, 0.5, 0.18, 0.32, 2, snowy, ink, 11); break;
                default:                                                                         // craggy, with a shoulder
                    Peak(ctx, 0.62, 0.38, 0.26, 3, snowy, ink, 12);
                    Peak(ctx, 0.44, 0.12, 0.34, 1, snowy, ink, 13, true); break;
            }
        }

        // One peak: its tip at (px, peakY), its base along y 0.8 reaching half each side; a kinked ridge,
        // the right side shaded and hatched, optionally snow-capped. The foot has no line: the shading,
        // hatching and outline fade out toward it, and the fill blends into the paper at the very bottom,
        // so peaks in front sit in the slopes of those behind them
        static void Peak(Context ctx, double px, double peakY, double half, int kink, bool snowy, double ink, int seed, bool craggy = false, double round = 0)
        {
            var rnd = new Random(seed * 7919);
            // A rounded top (round: its half width) crests a little below peakY
            double topY = peakY + 0.225 * round;
            double baseY = 0.8, left = Math.Max(0.03, px - half), right = Math.Min(0.97, px + half);
            double kf = new[] { 0.45, 0.35, 0.55, 0.5 }[kink % 4];
            double kx = px - (px - left) * (0.4 + 0.1 * rnd.NextDouble()), ky = peakY + (baseY - peakY) * kf;
            double rxp = px + (right - px) * (0.42 + 0.1 * rnd.NextDouble()), ryp = peakY + (baseY - peakY) * (0.38 + 0.12 * rnd.NextDouble());
            double footX = px + (right - px) * 0.18;
            double hatchLen = 0.06 + 0.06 * rnd.NextDouble();
            void Outline()
            {
                ctx.MoveTo(left, baseY);
                ctx.CurveTo(left + (kx - left) * 0.4, baseY - 0.06, kx - 0.03, ky + 0.05, kx, ky);
                if (craggy)
                {
                    ctx.LineTo(kx + 0.03, ky - 0.08); ctx.LineTo(kx + 0.06, ky - 0.05);
                }
                ctx.LineTo(kx + (px - kx) * 0.35, ky - (ky - peakY) * 0.45);
                if (round > 0)
                {
                    ctx.LineTo(px - round, peakY + round * 0.9);
                    ctx.CurveTo(px - round * 0.55, peakY, px + round * 0.55, peakY, px + round, peakY + round * 0.9);
                }
                else ctx.LineTo(px, peakY);
                if (craggy && round <= 0) { ctx.LineTo(px + (rxp - px) * 0.4, peakY + (ryp - peakY) * 0.5); ctx.LineTo(px + (rxp - px) * 0.55, peakY + (ryp - peakY) * 0.35); }
                ctx.LineTo(rxp, ryp);
                ctx.CurveTo(rxp + 0.04, ryp + 0.07, right - (right - rxp) * 0.3, baseY - 0.05, right, baseY);
            }
            // Where things fade, relative to this peak's height
            double height = baseY - peakY;
            double linesSolid = peakY + height * 0.72, bodySolid = baseY - height * 0.12;

            // Body, opaque over whatever is behind it, blending into the paper at the very bottom
            FadeFoot(ctx, () =>
            {
                Outline(); ctx.ClosePath();
                Rgb(ctx, 220, 200, 152); ctx.Fill();
            }, bodySolid, baseY);

            FadeFoot(ctx, () =>
            {
                // Shaded right face
                if (round > 0)
                {
                    // the shade starts down the right of the rounded top, under the outline
                    ctx.MoveTo(px, topY);
                    ctx.CurveTo(px + round * 0.3, topY, px + round * 0.7, peakY + round * 0.4, px + round, peakY + round * 0.9);
                }
                else ctx.MoveTo(px, peakY);
                ctx.LineTo(rxp, ryp);
                ctx.CurveTo(rxp + 0.04, ryp + 0.07, right - (right - rxp) * 0.3, baseY - 0.05, right, baseY);
                ctx.LineTo(footX, baseY);
                ctx.CurveTo(footX - 0.03, baseY - 0.2, px + 0.03, topY + height * 0.4, px, topY);
                ctx.ClosePath();
                Rgb(ctx, 166, 140, 98); ctx.Fill();
                // Hatching down the shaded face
                Ink(ctx, ink * 0.6);
                int lines = 3 + (int)(height * 6);
                for (int k = 1; k <= lines; k++)
                {
                    double f = k / (lines + 1.0);
                    double ax = px + (rxp - px) * f * 1.7, ay = peakY + (ryp - peakY) * f * 1.7;
                    if (ay > baseY - 0.06) break;
                    ctx.MoveTo(ax, ay); ctx.LineTo(ax - hatchLen * 0.8, ay + hatchLen); ctx.Stroke();
                }
                // Ridge line and a crease from the peak
                Outline();
                Ink(ctx, ink); ctx.Stroke();
                ctx.MoveTo(px, topY); ctx.CurveTo(px + 0.025, topY + height * 0.35, footX - 0.03, baseY - 0.22, footX, baseY - 0.07);
                Ink(ctx, ink * 0.6); ctx.Stroke();
            }, linesSolid, baseY);

            if (snowy)
            {
                double sy = peakY + height * 0.32;
                ctx.MoveTo(px, peakY);
                ctx.LineTo(px + (rxp - px) * 0.75, peakY + (ryp - peakY) * 0.75);
                ctx.LineTo(px + 0.04, sy + 0.03);
                ctx.LineTo(px - 0.02, sy - 0.02);
                ctx.LineTo(px - 0.07, sy + 0.04);
                ctx.LineTo(px - (px - kx) * 0.65, peakY + (ky - peakY) * 0.6);
                ctx.ClosePath();
                Rgb(ctx, 246, 244, 238); ctx.Fill();
                // The ridge line again over the snow, near the top
                ctx.Save();
                ctx.Rectangle(0, 0, 1, sy + 0.05); ctx.Clip();
                Outline(); Ink(ctx, ink); ctx.Stroke();
                ctx.Restore();
            }
        }

        // A rounded hill with a shaded right flank
        static void HillShape(Context ctx, int v, double ink)
        {
            if (v == 3)
            {
                OneHill(ctx, 0.64, 0.58, 0.26, ink);
                OneHill(ctx, 0.4, 0.52, 0.3, ink);
                return;
            }
            OneHill(ctx, new[] { 0.5, 0.48, 0.54 }[v], new[] { 0.5, 0.58, 0.44 }[v], new[] { 0.42, 0.4, 0.34 }[v], ink);
        }

        static void OneHill(Context ctx, double cx, double top, double half, double ink)
            => FadeFoot(ctx, () => DrawHill(ctx, cx, top, half, ink), top + (0.8 - top) * 0.45, 0.8);

        static void DrawHill(Context ctx, double cx, double top, double half, double ink)
        {
            double l = cx - half, r = cx + half;
            void Arc()
            {
                ctx.MoveTo(l, 0.8);
                ctx.CurveTo(l + half * 0.3, 0.8 - (0.8 - top) * 0.75, cx - half * 0.4, top, cx, top);
                ctx.CurveTo(cx + half * 0.45, top, r - half * 0.25, 0.8 - (0.8 - top) * 0.6, r, 0.8);
            }
            Arc(); ctx.ClosePath();
            Rgb(ctx, 212, 190, 140); ctx.Fill();
            ctx.MoveTo(cx, top);
            ctx.CurveTo(cx + half * 0.45, top, r - half * 0.25, 0.8 - (0.8 - top) * 0.6, r, 0.8);
            ctx.LineTo(cx + half * 0.25, 0.8);
            ctx.CurveTo(cx + half * 0.25, 0.8 - (0.8 - top) * 0.5, cx + half * 0.12, top + (0.8 - top) * 0.2, cx, top);
            ctx.ClosePath();
            Rgb(ctx, 178, 152, 106); ctx.Fill();
            Arc();
            Ink(ctx, ink); ctx.Stroke();
        }

        // Grass: one to three clumps of blades fanning up from a point, the way grass is drawn on old maps
        static void TuftShape(Context ctx, int v, double ink)
        {
            switch (v)
            {
                case 0: Clump(ctx, 0.5, 0.79, 0.5, 5, 0, ink); break;
                case 1: Clump(ctx, 0.36, 0.79, 0.44, 4, 1, ink); Clump(ctx, 0.66, 0.8, 0.34, 3, 2, ink); break;
                case 2: Clump(ctx, 0.26, 0.8, 0.32, 3, 3, ink); Clump(ctx, 0.5, 0.78, 0.48, 5, 4, ink); Clump(ctx, 0.75, 0.8, 0.3, 3, 5, ink); break;
                case 3: Clump(ctx, 0.5, 0.79, 0.58, 4, 6, ink); break;                                   // tall
                default: Clump(ctx, 0.38, 0.79, 0.38, 4, 7, ink); Clump(ctx, 0.63, 0.79, 0.44, 4, 8, ink); break;
            }
        }

        static void Clump(Context ctx, double x, double y, double height, int blades, int seed, double ink)
        {
            var rnd = new Random(seed * 104729 + 17);
            Rgb(ctx, 88, 98, 50);
            ctx.LineCap = LineCap.Round;
            for (int b = 0; b < blades; b++)
            {
                double t = blades == 1 ? 0 : b / (blades - 1.0) * 2 - 1;      // -1 left to 1 right
                double angle = t * 0.75 + (rnd.NextDouble() - 0.5) * 0.2;      // radians from upright
                double len = height * (1 - 0.35 * Math.Abs(t)) * (0.85 + 0.3 * rnd.NextDouble());
                double tipX = x + Math.Sin(angle) * len, tipY = y - Math.Cos(angle) * len;
                double bend = 0.25 * len * Math.Sign(t);
                // A blade tapering from the base to its tip: drawn as a thin filled sliver
                double w = ink * 1.1;
                ctx.MoveTo(x - w, y);
                ctx.CurveTo(x - w * 0.5, y - len * 0.4, tipX - bend * 0.3, tipY + len * 0.3, tipX, tipY);
                ctx.CurveTo(tipX - bend * 0.2, tipY + len * 0.35, x + w * 0.5, y - len * 0.35, x + w, y);
                ctx.ClosePath();
                ctx.Fill();
            }
        }

        // A dune: a crest line with a shaded lee side and a few dots of sand
        static void DuneShape(Context ctx, int v, double ink)
        {
            if (v == 3)
            {
                OneDune(ctx, 0.04, 0.62, 0.56, 0.55, ink);
                OneDune(ctx, 0.42, 0.96, 0.62, 0.5, ink);
                return;
            }
            OneDune(ctx, 0.1, 0.9, new[] { 0.56, 0.62, 0.6 }[v], new[] { 0.6, 0.62, 0.4 }[v], ink);
        }

        static void OneDune(Context ctx, double l, double r, double crest, double crestAt, double ink)
            => FadeFoot(ctx, () => DrawDune(ctx, l, r, crest, crestAt, ink), crest + (0.78 - crest) * 0.5, 0.8);

        static void DrawDune(Context ctx, double l, double r, double crest, double crestAt, double ink)
        {
            double w = r - l, cx = l + w * crestAt;
            void Line()
            {
                ctx.MoveTo(l, 0.78);
                ctx.CurveTo(l + w * 0.25, crest - 0.02, cx - w * 0.15, crest - 0.04, cx, crest);
                ctx.CurveTo(cx + w * 0.12, crest + 0.05, r - w * 0.12, 0.72, r, 0.78);
            }
            Line(); ctx.LineTo(cx, 0.78); ctx.ClosePath();
            Rgb(ctx, 200, 170, 112, 0.7); ctx.Fill();
            Line();
            Ink(ctx, ink); ctx.Stroke();
            Rgb(ctx, 120, 96, 62);
            foreach (var d in new[] { 0.25, 0.4, 0.5 })
            {
                ctx.Arc(l + w * d, 0.74 - 0.04 * Math.Sin(d * 9), ink * 0.6, 0, 2 * Math.PI); ctx.Fill();
            }
        }

        // Two or three little wave crests
        static void WaveShape(Context ctx, int v, double ink)
        {
            Rgb(ctx, 104, 120, 114);
            ctx.LineWidth = ink;
            double y = 0.74;
            for (int k = 0; k < (v == 0 ? 2 : 3); k++)
            {
                double x = 0.22 + k * 0.22;
                ctx.MoveTo(x, y);
                ctx.CurveTo(x + 0.05, y - 0.08, x + 0.15, y - 0.08, x + 0.2, y);
                ctx.Stroke();
            }
        }

        // A low bush: small puffs close to the ground
        static void BushShape(Context ctx, int v, double ink)
        {
            double[][] puffs = v == 0
                ? new[] { new[] { 0.42, 0.7, 0.1 }, new[] { 0.57, 0.69, 0.11 }, new[] { 0.5, 0.62, 0.1 } }
                : new[] { new[] { 0.44, 0.69, 0.12 }, new[] { 0.6, 0.71, 0.09 } };
            Puffs(ctx, puffs, ink, 108, 114, 60);
        }

        // A few stones
        static void RocksShape(Context ctx, int v, double ink)
        {
            double[][] stones = v switch
            {
                0 => new[] { new[] { 0.38, 0.78, 0.2, 0.2 }, new[] { 0.66, 0.79, 0.14, 0.13 } },
                1 => new[] { new[] { 0.28, 0.79, 0.13, 0.12 }, new[] { 0.5, 0.77, 0.18, 0.2 }, new[] { 0.73, 0.79, 0.1, 0.09 } },
                2 => new[] { new[] { 0.5, 0.79, 0.27, 0.3 } },                                                          // a boulder
                3 => new[] { new[] { 0.42, 0.79, 0.3, 0.13 }, new[] { 0.7, 0.8, 0.12, 0.08 } },                         // a low outcrop
                _ => new[] { new[] { 0.46, 0.79, 0.1, 0.42 }, new[] { 0.62, 0.8, 0.08, 0.26 } },                        // standing stones
            };
            foreach (var st in stones)
            {
                double x = st[0], y = st[1], w = st[2], h = st[3];
                ctx.MoveTo(x - w, y);
                ctx.LineTo(x - w * 0.7, y - h * 0.8);
                ctx.LineTo(x - w * 0.1, y - h);
                ctx.LineTo(x + w * 0.6, y - h * 0.7);
                ctx.LineTo(x + w, y);
                ctx.ClosePath();
                Rgb(ctx, 196, 184, 160); ctx.FillPreserve();
                Ink(ctx, ink); ctx.Stroke();
                ctx.MoveTo(x + w * 0.1, y - h * 0.9); ctx.LineTo(x + w * 0.35, y - h * 0.1);
                Ink(ctx, ink * 0.6); ctx.Stroke();
            }
        }

        // A broadleaf tree: mostly the round ones, now and then a broad oak or a tall poplar
        static int DeciduousSprite(int x, int z, int salt)
        {
            float h = Hash(x, z, salt + 200);
            if (h < 0.12f) return Oak + Pick(x, z, salt, OakCount);
            if (h < 0.19f) return Poplar;
            return TreeRound + Pick(x, z, salt, TreeRoundCount);
        }

        static int BirchSprite(int x, int z, int salt)
            => Hash(x, z, salt + 200) < 0.85f ? Birch + Pick(x, z, salt, BirchCount) : DeciduousSprite(x, z, salt);

        static int RockSprite(int x, int z, int salt)
        {
            int v = Pick(x, z, salt, RocksCount + RocksMoreCount);
            return v < RocksCount ? Rocks + v : RocksMore + v - RocksCount;
        }

        static int HotSpringSprite(int x, int z, int salt)
        {
            int v = Pick(x, z, salt, HotSpringPoolCount + HotSpringMoreCount);
            return v < HotSpringPoolCount ? HotSpringPool + v : HotSpringMore + v - HotSpringPoolCount;
        }

        static int CragSprite(int v) => v < SpireCount ? Spire + v : SpireMore + v - SpireCount;

        // A crag (a rock pillar or spire in the world): one small, steep peak in the mountains' own style, as old
        // maps show them, some pointed and some with a rounded top. Five variations.
        static void CragShape(Context ctx, int v, double ink)
        {
            switch (v)
            {
                case 0: Peak(ctx, 0.5, 0.1, 0.2, 2, false, ink, 21, true); break;          // pointed and jagged
                case 1: RoundCrag(ctx, 0.5, 0.18, 0.26, 0.1, ink, 22); break;              // slender, rounded top
                case 2: RoundCrag(ctx, 0.5, 0.28, 0.32, 0.14, ink, 23); break;             // stout dome
                case 3: Peak(ctx, 0.47, 0.12, 0.22, 1, false, ink, 24); break;             // pointed and plain
                default: RoundCrag(ctx, 0.5, 0.2, 0.28, 0.1, ink, 25, 0.05); break;        // rounded, leaning a little
            }
        }

        // A crag with a rounded top: sides rising steeply from a flared foot into a dome, the right side shaded
        // and hatched, fading into the land at the foot like the mountains. lean shifts the top to the right.
        static void RoundCrag(Context ctx, double px, double topY, double half, double round, double ink, int seed, double lean = 0)
        {
            var rnd = new Random(seed * 7919);
            double baseY = 0.8, left = px - half, right = px + half, tx = px + lean;
            double height = baseY - topY, shoulderY = topY + round * 0.9;
            double footX = tx + (right - tx) * 0.12;
            void Outline()
            {
                ctx.MoveTo(left, baseY);
                ctx.CurveTo(left + half * 0.4, baseY - height * 0.1, tx - round * 1.7, shoulderY + height * 0.22, tx - round, shoulderY);
                ctx.CurveTo(tx - round * 0.6, topY - round * 0.02, tx + round * 0.6, topY - round * 0.02, tx + round, shoulderY);
                ctx.CurveTo(tx + round * 1.7, shoulderY + height * 0.22, right - half * 0.4, baseY - height * 0.1, right, baseY);
            }
            double linesSolid = topY + height * 0.72, bodySolid = baseY - height * 0.12;
            FadeFoot(ctx, () =>
            {
                Outline(); ctx.ClosePath();
                Rgb(ctx, 220, 200, 152); ctx.Fill();
            }, bodySolid, baseY);
            FadeFoot(ctx, () =>
            {
                // Shaded right side: from a crease down the middle of the dome to the right edge
                double cTop = topY + round * 0.12;
                ctx.MoveTo(tx + round * 0.15, cTop);
                ctx.CurveTo(tx + round * 0.6, topY - round * 0.02, tx + round * 0.9, shoulderY - round * 0.4, tx + round, shoulderY);
                ctx.CurveTo(tx + round * 1.7, shoulderY + height * 0.22, right - half * 0.4, baseY - height * 0.1, right, baseY);
                ctx.LineTo(footX, baseY);
                ctx.CurveTo(footX - 0.01, baseY - height * 0.3, tx + round * 0.2, shoulderY + height * 0.2, tx + round * 0.15, cTop);
                ctx.ClosePath();
                Rgb(ctx, 166, 140, 98); ctx.Fill();
                // Hatching across the shaded side
                Ink(ctx, ink * 0.6);
                int lines = 3 + (int)(height * 6);
                double hatch = 0.05 + 0.03 * rnd.NextDouble();
                for (int k = 1; k <= lines; k++)
                {
                    double f = k / (lines + 1.0), y = shoulderY + (baseY - 0.08 - shoulderY) * f;
                    double edge = tx + round + (right - tx - round) * (0.25 * f + 0.65 * f * f); // about the right outline at that height
                    ctx.MoveTo(edge - 0.01, y); ctx.LineTo(edge - 0.01 - hatch * 0.8, y + hatch); ctx.Stroke();
                }
                Outline();
                Ink(ctx, ink); ctx.Stroke();
                ctx.MoveTo(tx + round * 0.15, cTop);
                ctx.CurveTo(tx + round * 0.2, shoulderY + height * 0.2, footX - 0.01, baseY - height * 0.3, footX, baseY - 0.07);
                Ink(ctx, ink * 0.6); ctx.Stroke();
            }, linesSolid, baseY);
        }

        // A jungle giant: a broad, flat-bottomed canopy on a tall trunk, vines hanging from it
        static void JungleTreeShape(Context ctx, int v, double ink)
        {
            double[][] puffs = v switch
            {
                0 => new[] { new[] { 0.32, 0.4, 0.13 }, new[] { 0.5, 0.33, 0.16 }, new[] { 0.68, 0.4, 0.13 }, new[] { 0.42, 0.45, 0.12 }, new[] { 0.6, 0.46, 0.12 } },
                1 => new[] { new[] { 0.36, 0.36, 0.14 }, new[] { 0.56, 0.3, 0.15 }, new[] { 0.7, 0.42, 0.11 }, new[] { 0.48, 0.44, 0.13 } },
                _ => new[] { new[] { 0.3, 0.44, 0.11 }, new[] { 0.45, 0.36, 0.14 }, new[] { 0.62, 0.38, 0.14 }, new[] { 0.72, 0.47, 0.1 }, new[] { 0.52, 0.47, 0.11 } },
            };
            Ink(ctx, ink * 1.1);
            ctx.MoveTo(0.5, 0.8); ctx.LineTo(0.5, 0.5); ctx.Stroke();
            ctx.MoveTo(0.5, 0.62); ctx.LineTo(0.42, 0.52); ctx.Stroke();
            Puffs(ctx, puffs, ink, 72, 104, 48);
            // Hanging vines
            Rgb(ctx, 60, 84, 40); ctx.LineWidth = ink * 0.7;
            double[] vines = v == 1 ? new[] { 0.3, 0.44, 0.63 } : new[] { 0.27, 0.4, 0.58, 0.7 };
            for (int k = 0; k < vines.Length; k++)
            {
                double x = vines[k], y = 0.5 + 0.01 * (k % 3), len = 0.1 + 0.05 * ((k * 7 + v) % 3);
                ctx.MoveTo(x, y); ctx.CurveTo(x + 0.015, y + len * 0.4, x - 0.015, y + len * 0.7, x + 0.005, y + len); ctx.Stroke();
            }
        }

        // A tree fern (or palm): a thin, leaning trunk under a crown of arching fronds
        static void FernTreeShape(Context ctx, int v, double ink)
        {
            double lean = v == 0 ? 0.06 : -0.05, topX = 0.5 + lean, topY = v == 0 ? 0.3 : 0.36;
            Ink(ctx, ink * 1.2);
            ctx.MoveTo(0.5, 0.8); ctx.CurveTo(0.5, 0.6, topX - lean * 0.2, topY + 0.15, topX, topY); ctx.Stroke();
            Rgb(ctx, 128, 100, 70); ctx.LineWidth = ink * 0.6;
            ctx.MoveTo(0.5, 0.8); ctx.CurveTo(0.5, 0.6, topX - lean * 0.2, topY + 0.15, topX, topY); ctx.Stroke();
            int fronds = v == 0 ? 7 : 6;
            for (int f = 0; f < fronds; f++)
            {
                double a = Math.PI * (1.05 + 0.9 * f / (fronds - 1)) + (v == 0 ? 0.05 : -0.05); // spread from left to right, over the top
                double len = 0.22 + 0.04 * ((f * 5 + v) % 3);
                double ex = topX + Math.Cos(a) * len, ey = topY + Math.Sin(a) * len * 0.55 + 0.1 * Math.Abs(Math.Cos(a));
                double mx = topX + Math.Cos(a) * len * 0.5, my = topY + Math.Sin(a) * len * 0.5 - 0.04;
                double nx = -(ey - topY), ny = ex - topX, nl = Math.Sqrt(nx * nx + ny * ny) + 1e-6, w = 0.065;
                nx = nx / nl * w; ny = ny / nl * w;
                ctx.MoveTo(topX, topY);
                ctx.CurveTo(mx + nx, my + ny, ex + nx * 0.4, ey + ny * 0.4, ex, ey);
                ctx.CurveTo(ex - nx * 0.4, ey - ny * 0.4, mx - nx, my - ny, topX, topY);
                ctx.ClosePath();
                Rgb(ctx, 104, 136, 60); ctx.FillPreserve();
                Ink(ctx, ink * 0.55); ctx.Stroke();
                ctx.MoveTo(topX, topY); ctx.CurveTo(mx, my, ex, ey, ex, ey);
                Ink(ctx, ink * 0.3); ctx.Stroke();
            }
        }

        // A clump of bamboo: upright jointed stalks with a few leaves
        // A clump of bamboo: three tall stalks fanning slightly apart with clear gaps between them, each
        // a light cane with a dark edge and a few nodes, slim leaves hanging off the upper nodes. Drawn
        // open (no cap on top, no filled block) so it still reads as separate canes when small.
        static void BambooShape(Context ctx, double ink)
        {
            double[][] stalks = { new[] { 0.31, 0.24, -0.05 }, new[] { 0.5, 0.12, 0 }, new[] { 0.69, 0.2, 0.05 } };
            foreach (var st in stalks)
            {
                double x = st[0], top = st[1], lean = st[2];
                double X(double y) => x + lean * (0.8 - y) / (0.8 - top);
                // the cane: a dark line with a lighter core
                ctx.LineCap = LineCap.Round;
                ctx.MoveTo(x, 0.8); ctx.LineTo(X(top), top);
                Rgb(ctx, 70, 54, 38); ctx.LineWidth = Math.Max(ink * 1.6, 0.062); ctx.Stroke();
                ctx.MoveTo(x, 0.8); ctx.LineTo(X(top), top);
                Rgb(ctx, 150, 170, 78); ctx.LineWidth = Math.Max(ink * 0.7, 0.028); ctx.Stroke();
                // nodes
                for (double y = top + 0.14; y < 0.74; y += 0.15)
                {
                    ctx.MoveTo(X(y) - 0.03, y); ctx.LineTo(X(y) + 0.03, y);
                    Ink(ctx, ink * 0.6); ctx.Stroke();
                }
                // leaves: a drooping spray of slim blades from the upper part of each cane, both sides
                double[][] blades = { new[] { 0.0, 1, 0.2 }, new[] { 0.02, -1, 0.18 }, new[] { 0.1, 1, 0.17 },
                                      new[] { 0.13, -1, 0.19 }, new[] { 0.22, 1, 0.14 }, new[] { 0.25, -1, 0.13 } };
                foreach (var bl in blades)
                {
                    double y = top + 0.02 + bl[0], d = bl[1] * (lean < 0 ? -1 : 1), len = bl[2], bx = X(y);
                    double tx = bx + d * len, ty = y + len * 0.55;
                    ctx.MoveTo(bx, y);
                    ctx.CurveTo(bx + d * len * 0.35, y - 0.04, tx - d * len * 0.25, ty - 0.04, tx, ty);
                    ctx.CurveTo(tx - d * len * 0.35, ty - 0.01, bx + d * len * 0.3, y + 0.03, bx, y);
                    ctx.ClosePath();
                    Rgb(ctx, 96, 136, 56); ctx.FillPreserve(); Ink(ctx, ink * 0.45); ctx.Stroke();
                }
            }
            ctx.LineCap = LineCap.Butt;
        }

        // An acacia: a wide, flat umbrella of a crown on a forked trunk
        static void AcaciaShape(Context ctx, int v, double ink)
        {
            double top = v == 0 ? 0.3 : 0.38, half = v == 0 ? 0.36 : 0.3;
            Ink(ctx, ink * 1.1);
            ctx.MoveTo(0.5, 0.8); ctx.LineTo(0.5, 0.6); ctx.LineTo(0.38, top + 0.08); ctx.Stroke();
            ctx.MoveTo(0.5, 0.6); ctx.LineTo(0.62, top + 0.07); ctx.Stroke();
            // the crown: a flat-bottomed, lumpy-topped band
            ctx.MoveTo(0.5 - half, top + 0.08);
            ctx.CurveTo(0.5 - half, top - 0.02, 0.5 - half * 0.5, top - 0.06, 0.5 - half * 0.2, top - 0.03);
            ctx.CurveTo(0.5, top - 0.08, 0.5 + half * 0.4, top - 0.06, 0.5 + half * 0.6, top - 0.03);
            ctx.CurveTo(0.5 + half, top - 0.04, 0.5 + half + 0.02, top + 0.05, 0.5 + half, top + 0.08);
            ctx.CurveTo(0.5 + half * 0.3, top + 0.12, 0.5 - half * 0.3, top + 0.12, 0.5 - half, top + 0.08);
            ctx.ClosePath();
            Rgb(ctx, 132, 132, 64); ctx.FillPreserve();
            ctx.Save(); ctx.Clip();
            ctx.Rectangle(0, top + 0.05, 1, 1); Rgb(ctx, 104, 106, 50); ctx.Fill();
            ctx.Restore();
            ctx.MoveTo(0.5 - half, top + 0.08);
            ctx.CurveTo(0.5 - half, top - 0.02, 0.5 - half * 0.5, top - 0.06, 0.5 - half * 0.2, top - 0.03);
            ctx.CurveTo(0.5, top - 0.08, 0.5 + half * 0.4, top - 0.06, 0.5 + half * 0.6, top - 0.03);
            ctx.CurveTo(0.5 + half, top - 0.04, 0.5 + half + 0.02, top + 0.05, 0.5 + half, top + 0.08);
            ctx.CurveTo(0.5 + half * 0.3, top + 0.12, 0.5 - half * 0.3, top + 0.12, 0.5 - half, top + 0.08);
            ctx.ClosePath();
            Ink(ctx, ink); ctx.Stroke();
        }

        // A saguaro: a ribbed column with one or two upturned arms
        static void SaguaroShape(Context ctx, int v, double ink)
        {
            void Column(double x0, double y0, double x1, double y1, double w)
            {
                ctx.MoveTo(x0 - w, y0); ctx.LineTo(x1 - w, y1 + w); ctx.Arc(x1, y1 + w, w, Math.PI, 2 * Math.PI); ctx.LineTo(x0 + w, y0); ctx.ClosePath();
            }
            void Arm(double side, double fromY, double upTo, double reach)
            {
                double x = 0.5 + side * 0.07, ax = 0.5 + side * reach, w = 0.045;
                ctx.MoveTo(x, fromY - w); ctx.LineTo(ax - side * w, fromY - w); ctx.LineTo(ax - side * w, upTo + w);
                ctx.Arc(ax, upTo + w, w, Math.PI, 2 * Math.PI);
                ctx.LineTo(ax + side * w, fromY + w); ctx.LineTo(x, fromY + w); ctx.ClosePath();
            }
            void Shape()
            {
                Column(0.5, 0.8, 0.5, 0.14, 0.075);
                ctx.NewSubPath();
                Arm(-1, v == 0 ? 0.52 : 0.46, v == 0 ? 0.3 : 0.26, 0.2);
                if (v == 0) { ctx.NewSubPath(); Arm(1, 0.42, 0.24, 0.19); }
            }
            Shape(); Rgb(ctx, 112, 138, 70); ctx.Fill();
            ctx.Save(); Shape(); ctx.Clip();
            ctx.Rectangle(0.52, 0, 0.5, 1); Rgb(ctx, 88, 112, 56); ctx.Fill();
            ctx.Restore();
            ctx.MoveTo(0.5, 0.2); ctx.LineTo(0.5, 0.78); Ink(ctx, ink * 0.45); ctx.Stroke();
            Shape(); Ink(ctx, ink); ctx.Stroke();
        }

        // A barrel cactus: a squat ribbed ball with a flower on top
        static void BarrelCactusShape(Context ctx, double ink)
        {
            ctx.Save(); ctx.Translate(0.5, 0.66); ctx.Scale(0.17, 0.15); ctx.Arc(0, 0, 1, 0, 2 * Math.PI); ctx.Restore();
            Rgb(ctx, 112, 138, 70); ctx.FillPreserve(); Ink(ctx, ink); ctx.Stroke();
            Ink(ctx, ink * 0.45);
            for (int k = -1; k <= 1; k++) { ctx.MoveTo(0.5 + k * 0.07, 0.53); ctx.CurveTo(0.5 + k * 0.11, 0.62, 0.5 + k * 0.11, 0.72, 0.5 + k * 0.07, 0.8); ctx.Stroke(); }
            ctx.Arc(0.5, 0.51, 0.035, 0, 2 * Math.PI); Rgb(ctx, 214, 96, 80); ctx.FillPreserve(); Ink(ctx, ink * 0.6); ctx.Stroke();
        }

        // A bleached skull: a horned cow skull seen from the front, or one lying with a few bones
        static void SkullShape(Context ctx, int v, double ink)
        {
            if (v == 0)
            {
                // horns
                ctx.MoveTo(0.4, 0.52); ctx.CurveTo(0.28, 0.5, 0.2, 0.44, 0.18, 0.34); ctx.CurveTo(0.24, 0.42, 0.32, 0.46, 0.42, 0.47);
                ctx.ClosePath();
                ctx.MoveTo(0.6, 0.52); ctx.CurveTo(0.72, 0.5, 0.8, 0.44, 0.82, 0.34); ctx.CurveTo(0.76, 0.42, 0.68, 0.46, 0.58, 0.47);
                ctx.ClosePath();
                Rgb(ctx, 226, 214, 186); ctx.FillPreserve(); Ink(ctx, ink * 0.8); ctx.Stroke();
                // head, narrowing to the snout
                ctx.MoveTo(0.4, 0.46); ctx.CurveTo(0.44, 0.43, 0.56, 0.43, 0.6, 0.46);
                ctx.CurveTo(0.62, 0.56, 0.56, 0.7, 0.53, 0.78); ctx.LineTo(0.47, 0.78); ctx.CurveTo(0.44, 0.7, 0.38, 0.56, 0.4, 0.46);
                ctx.ClosePath();
                Rgb(ctx, 240, 232, 212); ctx.FillPreserve(); Ink(ctx, ink); ctx.Stroke();
                // eyes and nostrils
                Rgb(ctx, 70, 54, 38);
                ctx.Arc(0.45, 0.53, 0.022, 0, 2 * Math.PI); ctx.Fill();
                ctx.Arc(0.55, 0.53, 0.022, 0, 2 * Math.PI); ctx.Fill();
                ctx.Arc(0.485, 0.73, 0.01, 0, 2 * Math.PI); ctx.Fill();
                ctx.Arc(0.515, 0.73, 0.01, 0, 2 * Math.PI); ctx.Fill();
            }
            else
            {
                // a skull on its side, and two bones
                ctx.MoveTo(0.3, 0.72); ctx.CurveTo(0.28, 0.6, 0.38, 0.56, 0.48, 0.6); ctx.CurveTo(0.56, 0.64, 0.62, 0.7, 0.6, 0.78);
                ctx.LineTo(0.32, 0.79); ctx.ClosePath();
                Rgb(ctx, 240, 232, 212); ctx.FillPreserve(); Ink(ctx, ink); ctx.Stroke();
                Rgb(ctx, 70, 54, 38); ctx.Arc(0.42, 0.67, 0.022, 0, 2 * Math.PI); ctx.Fill();
                ctx.MoveTo(0.46, 0.6); ctx.CurveTo(0.5, 0.5, 0.6, 0.46, 0.7, 0.48); Ink(ctx, ink * 1.4); ctx.Stroke();
                ctx.MoveTo(0.46, 0.6); ctx.CurveTo(0.5, 0.5, 0.6, 0.46, 0.7, 0.48); Rgb(ctx, 226, 214, 186); ctx.LineWidth = ink * 0.7; ctx.Stroke();
                foreach (var b in new[] { new[] { 0.64, 0.8, 0.8, 0.74 }, new[] { 0.7, 0.66, 0.84, 0.7 } })
                {
                    ctx.MoveTo(b[0], b[1]); ctx.LineTo(b[2], b[3]); Ink(ctx, ink * 2.2); ctx.Stroke();
                    ctx.MoveTo(b[0], b[1]); ctx.LineTo(b[2], b[3]); Rgb(ctx, 240, 232, 212); ctx.LineWidth = ink * 1.2; ctx.Stroke();
                }
            }
        }

        // A hot spring: a clear blue pool in rings of orange and yellow, steam rising from it
        static void HotSpringShape(Context ctx, int v, double ink)
        {
            void Pool(double cx, double cy, double rx, double ry)
            {
                void Ellipse(double sx, double sy)
                {
                    ctx.Save(); ctx.Translate(cx, cy); ctx.Scale(rx * sx, ry * sy); ctx.Arc(0, 0, 1, 0, 2 * Math.PI); ctx.Restore();
                }
                Ellipse(1, 1); Rgb(ctx, 150, 92, 60); ctx.Fill();
                Ellipse(0.86, 0.84); Rgb(ctx, 222, 132, 54); ctx.Fill();
                Ellipse(0.68, 0.64); Rgb(ctx, 238, 198, 84); ctx.Fill();
                Ellipse(0.48, 0.44); Rgb(ctx, 96, 184, 176); ctx.FillPreserve(); Ink(ctx, ink * 0.7); ctx.Stroke();
                Ellipse(1, 1); Ink(ctx, ink * 0.6); ctx.Stroke();
            }
            if (v == 2)
            {
                // a geyser: a small pool under a tall plume
                Pool(0.5, 0.74, 0.22, 0.08);
                double[][] plume = { new[] { 0.5, 0.58, 0.07 }, new[] { 0.47, 0.45, 0.09 }, new[] { 0.53, 0.33, 0.1 }, new[] { 0.46, 0.22, 0.09 }, new[] { 0.56, 0.17, 0.07 } };
                foreach (var p in plume) { ctx.Arc(p[0], p[1], p[2], 0, 2 * Math.PI); ctx.NewSubPath(); }
                Rgb(ctx, 244, 240, 232, 0.9); ctx.FillPreserve(); Rgb(ctx, 150, 140, 130, 0.8); ctx.LineWidth = ink * 0.6; ctx.Stroke();
                return;
            }
            if (v == 3)
            {
                // terraces: pools stepping down a slope
                Pool(0.6, 0.52, 0.18, 0.07); Pool(0.46, 0.63, 0.22, 0.08); Pool(0.56, 0.75, 0.26, 0.08);
            }
            else if (v == 0) Pool(0.5, 0.68, 0.3, 0.13);
            else { Pool(0.36, 0.64, 0.2, 0.09); Pool(0.64, 0.73, 0.22, 0.1); }
            // steam
            ctx.LineWidth = ink * 0.9;
            double[] wisps = v == 0 ? new[] { 0.4, 0.52, 0.62 } : v == 3 ? new[] { 0.5, 0.64 } : new[] { 0.32, 0.42, 0.62 };
            for (int k = 0; k < wisps.Length; k++)
            {
                double x = wisps[k], y = (v == 0 ? 0.6 : v == 3 ? 0.48 : 0.58) - 0.02 * (k % 2);
                ctx.MoveTo(x, y);
                ctx.CurveTo(x - 0.05, y - 0.08, x + 0.05, y - 0.13, x, y - 0.2);
                ctx.CurveTo(x - 0.04, y - 0.25, x + 0.03, y - 0.3, x + 0.01, y - 0.36);
                Rgb(ctx, 150, 140, 130, 0.75); ctx.Stroke();
            }
        }

        // A broad oak: a wide, spreading crown on a stout trunk
        static void OakShape(Context ctx, int v, double ink)
        {
            double[][] puffs = v == 0
                ? new[] { new[] { 0.28, 0.5, 0.12 }, new[] { 0.42, 0.4, 0.15 }, new[] { 0.6, 0.39, 0.15 }, new[] { 0.73, 0.49, 0.12 }, new[] { 0.5, 0.5, 0.13 } }
                : new[] { new[] { 0.3, 0.46, 0.13 }, new[] { 0.5, 0.37, 0.16 }, new[] { 0.7, 0.47, 0.13 }, new[] { 0.5, 0.52, 0.12 } };
            Ink(ctx, ink * 1.5);
            ctx.MoveTo(0.5, 0.79); ctx.LineTo(0.5, 0.55); ctx.Stroke();
            Ink(ctx, ink);
            ctx.MoveTo(0.5, 0.62); ctx.LineTo(0.38, 0.52); ctx.Stroke();
            ctx.MoveTo(0.5, 0.6); ctx.LineTo(0.63, 0.5); ctx.Stroke();
            Puffs(ctx, puffs, ink, 92, 106, 50);
        }

        // A poplar: tall and narrow
        static void PoplarShape(Context ctx, double ink)
        {
            Ink(ctx, ink);
            ctx.MoveTo(0.5, 0.79); ctx.LineTo(0.5, 0.6); ctx.Stroke();
            Puffs(ctx, new[] { new[] { 0.5, 0.24, 0.08 }, new[] { 0.5, 0.36, 0.11 }, new[] { 0.5, 0.5, 0.12 } }, ink, 104, 116, 56);
        }

        // A birch: a slim white trunk marked with black, under a small, light crown; or a clump of two, the way birch
        // often grows: trunks rising side by side from one base and parting higher up, the second leaning out more
        static void BirchShape(Context ctx, int v, double ink)
        {
            // each trunk: foot x, bend x, bend y, top x, top y, width share (see BirchAt)
            double[][] trunks = v == 0
                ? new[] { new[] { 0.5, 0.5, 0.6, 0.5, 0.42, 1.0 } }
                : new[] { new[] { 0.478, 0.47, 0.6, 0.45, 0.4, 1.0 }, new[] { 0.522, 0.54, 0.64, 0.6, 0.45, 0.9 } };
            void Trace(double[] t) { ctx.MoveTo(t[0], 0.79); for (int k = 1; k <= 12; k++) { var p = BirchAt(t, k / 12.0); ctx.LineTo(p.X, p.Y); } }
            // outlines first, then the pale bark, so trunks touching at the foot read as one base with a dark seam
            foreach (double[] t in trunks) { Trace(t); Ink(ctx, Math.Max(ink * 1.8 * t[5], 0.05)); ctx.Stroke(); }
            foreach (double[] t in trunks) { Trace(t); Rgb(ctx, 236, 230, 214); ctx.LineWidth = Math.Max(ink * 0.9 * t[5], 0.028); ctx.Stroke(); }
            Ink(ctx, ink * 0.6);
            foreach (double[] t in trunks)
            {
                for (double u = 0.22; u < 0.85; u += 0.2)
                {
                    var p = BirchAt(t, u);
                    ctx.MoveTo(p.X - 0.012, p.Y); ctx.LineTo(p.X + 0.012, p.Y); ctx.Stroke();
                }
            }
            double[][] puffs = v == 0
                ? new[] { new[] { 0.5, 0.3, 0.12 }, new[] { 0.42, 0.42, 0.1 }, new[] { 0.58, 0.41, 0.1 } }
                : new[] { new[] { 0.44, 0.33, 0.11 }, new[] { 0.6, 0.37, 0.1 }, new[] { 0.52, 0.25, 0.1 } };
            Puffs(ctx, puffs, ink, 132, 140, 70);
        }

        // A point along a birch trunk, u from its foot (0, at 0.79) to its top (1): a curve from the foot through a bend
        // toward the top (t is foot x, bend x, bend y, top x, top y)
        internal static (double X, double Y) BirchAt(double[] t, double u)
        {
            double a = 1 - u;
            return (a * a * t[0] + 2 * a * u * t[1] + u * u * t[3], a * a * 0.79 + 2 * a * u * t[2] + u * u * t[4]);
        }

        // A dead tree: a bare, broken trunk and a few branches
        static void SnagShape(Context ctx, double ink)
        {
            Ink(ctx, ink * 1.6);
            ctx.MoveTo(0.5, 0.79); ctx.LineTo(0.51, 0.45); ctx.LineTo(0.49, 0.24); ctx.Stroke();
            Ink(ctx, ink);
            ctx.MoveTo(0.51, 0.5); ctx.LineTo(0.64, 0.38); ctx.LineTo(0.67, 0.31); ctx.Stroke();
            ctx.MoveTo(0.5, 0.4); ctx.LineTo(0.37, 0.32); ctx.Stroke();
            ctx.MoveTo(0.62, 0.41); ctx.LineTo(0.57, 0.31); ctx.Stroke();
        }

        public void Dispose()
        {
            atlas?.Dispose(); atlas = null;
            lineTexture?.Dispose(); lineTexture = null;
            coastMesh?.Dispose(); coastMesh = null;
            symbolMesh?.Dispose(); symbolMesh = null;
            disposed = true;
            requests.Clear();
            chunks.Clear();
        }
    }
}
