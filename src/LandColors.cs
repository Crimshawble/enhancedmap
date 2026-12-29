using System;

namespace EnhancedMap
{
    // Enhanced Map's own map colors: each kind of land in its own color, changing with how high it stands, with the
    // hills' light and shade, inked shorelines and water that deepens away from the shore. Worked out from the ground's
    // recorded heights and kinds of land (HeightStore) with the texture of the game's own picture on top.
    //   Atlas: green meadows that turn gold as they climb, dark green woods, sand, rosy rock, blue water
    //   Heights: green lowlands up to red peaks, whatever the ground is made of (woods a little darker)
    //   Color-blind friendly: told apart by lightness as much as by color: pale gold land, near-black woods, gray
    //     rock, deep blue water
    // Each comes in two looks: the detailed one (R, G, B) and the calm sketch it fades into (SketchR, SketchG, SketchB),
    // in the same colors.
    public static class LandColors
    {
        const int Per = HeightStore.PerChunk;
        public const int Across = 3 * Per;                 // the recorded land under a chunk and its neighbors, a value per 2 by 2 blocks
        const int Cells = Across * Across;
        const int Wide = GhostPainter.Wide, Margin = GhostPainter.Margin, Size = GhostPainter.Size;
        const float Leafy = 1.3f;                         // how strongly the picture's light and dark show in the treetops
        const int Steps = 64, Deep = 13;                   // colors per ramp; cells from the shore to the deepest color

        sealed class Scheme
        {
            public float[][] Kinds = new float[LandKind.Count][]; // color ramps from low to high ground, Steps * 3 values
            public float[] Water;                                  // from the shore to deep water
            public float[] Line;                                   // the shoreline's ink
            public float Grain, Ink, Foam;
            public float LighterWoods; // in the sketch, toward open land, where dark woods would look like forgotten land
        }

        static readonly Scheme[] schemes =
        {
            Make("7fe3ea 35a8dc 1a72b8", "134a63", 0.55f, 0.8f, 0.55f,
                "8ccf5a c9dc63 f0cf63 e79a4c",      // plains
                "2f9a48 4fae4a", "157a5e 2b9170",   // forest, conifers
                "ffdf86 ffd06a", "ffffff",          // desert, snow
                "c9a58c b98a78 e6d6cf", null,       // rock, buildings (they take the land around them)
                "ff5a1f", "8a6a8c 9a7a90",          // lava, devastation
                "1aa85f 4abf5f", "dcc45c e6b04a",   // jungle, savanna
                "ff9a4a", "a6d84f c4dc58"),         // hot springs, birches
            Make("6fd6ee 2d8fd8 1c4fae", "14304f", 0.35f, 0.75f, 0.4f,
                "3fae5a b8d44a ffd23f ff8c34 d8433a",
                "1f7a45 6f9a35 c79a2e c0602a 9c2f2f", "176844 5d8a38 b58a2c ab5428 8c2a2e",
                null, null,
                null, "ffffff",
                "ff3a1f", null,
                "1f7a45 6f9a35 c79a2e c0602a 9c2f2f", "35984f 9cba42 e8bb38 e27a30 c03a34",
                null, "2f9650 98b742 e6b636 e07830 bc3a34"),
            Make("9fd0f5 2f86cf 0b3f86", "0a2347", 0.4f, 0.9f, 0.45f,
                "ecca55 f6de86 fdf0bd fffbe8",
                "2f6e6a 43857c", "1d4f56 2c6468",
                "fff6d8 fffbea", "ffffff",
                "8d9099 a3a6ae c9ccd3", null,
                "d55e00", "6f727c 8a8d96",
                "2a6660 3a7a6e", "d9a93c e8c46c",
                "c77d1e", "6f9a86 86ab94"),
        };

        static LandColors() { schemes[2].LighterWoods = 0.15f; }

        public static int Count => schemes.Length;

        // (null: the same as plains)
        static Scheme Make(string water, string line, float grain, float ink, float foam, string plains, string forest, string conifer, string desert,
            string snow, string rock, string settlement, string lava, string devastation, string jungle, string savanna, string hotSpring, string birch)
        {
            var s = new Scheme { Water = Ramp(water), Line = Ramp(line), Grain = grain, Ink = ink, Foam = foam };
            string[] land = { plains, plains, forest, conifer, desert, plains, snow, rock, settlement, lava, devastation, jungle, savanna, desert, hotSpring, birch };
            for (int k = 0; k < land.Length; k++) s.Kinds[k] = Ramp(land[k] ?? plains);
            return s;
        }

        static float[] Ramp(string colors)
        {
            string[] c = colors.Split(' ');
            var ramp = new float[Steps * 3];
            for (int i = 0; i < Steps; i++)
            {
                float at = (c.Length - 1) * i / (float)(Steps - 1);
                int a = Math.Min((int)at, c.Length - 1), b = Math.Min(a + 1, c.Length - 1);
                int ca = Convert.ToInt32(c[a], 16), cb = Convert.ToInt32(c[b], 16);
                for (int p = 0; p < 3; p++) ramp[i * 3 + p] = Mix((ca >> (16 - 8 * p)) & 0xFF, (cb >> (16 - 8 * p)) & 0xFF, at - a);
            }
            return ramp;
        }

        // The results, per pixel of the chunk
        [ThreadStatic] public static float[] R, G, B, SketchR, SketchG, SketchB;
        // Per cell
        [ThreadStatic] static float[] high, climb, shade, land, colR, colG, colB, wet, depth, foam, temp, sketchR, sketchG, sketchB, sketchShade, sketchClimb, sketchWet, total, part;
        [ThreadStatic] static float[] treeR, treeG, treeB, tree, open;
        // Per pixel of the painter's area
        [ThreadStatic] static float[] bright, around, passes;
        [ThreadStatic] static byte[] natural;

        static void Ensure()
        {
            if (R != null) return;
            G = new float[Size * Size]; B = new float[Size * Size];
            SketchR = new float[Size * Size]; SketchG = new float[Size * Size]; SketchB = new float[Size * Size];
            high = new float[Cells]; climb = new float[Cells]; shade = new float[Cells]; land = new float[Cells];
            colR = new float[Cells]; colG = new float[Cells]; colB = new float[Cells]; wet = new float[Cells]; depth = new float[Cells]; foam = new float[Cells];
            temp = new float[Cells]; sketchR = new float[Cells]; sketchG = new float[Cells]; sketchB = new float[Cells];
            sketchShade = new float[Cells]; sketchClimb = new float[Cells]; sketchWet = new float[Cells]; total = new float[Cells]; part = new float[Cells];
            bright = new float[Wide * Wide]; around = new float[Wide * Wide]; passes = new float[Wide * Wide];
            R = new float[Size * Size];
            treeR = new float[Cells]; treeG = new float[Cells]; treeB = new float[Cells]; tree = new float[Cells]; open = new float[Cells];
        }

        // r, g, b: the game's own picture (GhostPainter's area, a chunk with its margin). kinds, heights: the recorded land
        // (Across by Across; heights in blocks above sea level). reach: how many blocks above the sea the highest color is.
        public static void Paint(float[] r, float[] g, float[] b, byte[] kinds, float[] heights, float reach, int scheme, bool sketch)
        {
            Ensure();
            Scheme s = schemes[scheme];
            kinds = WithoutBuildings(kinds);
            bool anyWater = false;
            for (int i = 0; i < Cells; i++)
            {
                bool water = kinds[i] == LandKind.Water;
                wet[i] = water ? 1 : 0;
                land[i] = water ? 0 : 1;
                anyWater |= water;
            }

            Array.Copy(heights, high, Cells);
            Blur(high, 1);
            Slopes(high, climb, shade, reach, 0.08f, 0.72f, 1.28f);
            for (int i = 0; i < Cells; i++)
            {
                if (land[i] == 0) { colR[i] = colG[i] = colB[i] = 0; continue; }
                byte k = kinds[i];
                float[] ramp = s.Kinds[k < LandKind.Count ? k : LandKind.Plains];
                int c = (int)(climb[i] * (Steps - 1) + 0.5f) * 3;
                colR[i] = ramp[c]; colG[i] = ramp[c + 1]; colB[i] = ramp[c + 2];
            }
            // Trees and open ground are smoothed apart from each other, so neither's color runs into the other's
            for (int i = 0; i < Cells; i++)
            {
                bool wood = land[i] > 0 && LandKind.IsTrees(kinds[i]);
                tree[i] = wood ? 1 : 0;
                treeR[i] = wood ? colR[i] : 0; treeG[i] = wood ? colG[i] : 0; treeB[i] = wood ? colB[i] : 0;
                if (wood) colR[i] = colG[i] = colB[i] = 0;
                open[i] = land[i] - tree[i];
            }
            Even(treeR); Even(treeG); Even(treeB); Even(tree); Even(colR); Even(colG); Even(colB); Even(open); Even(land);
            if (anyWater) { Array.Copy(land, foam, Cells); Blur(foam, 1); Depths(); Even(wet); }
            if (sketch) Sketch(kinds, reach, s, anyWater);

            // The game's own picture has the fine texture: how much lighter or darker each block is than its surroundings
            for (int i = 0; i < bright.Length; i++) bright[i] = r[i] * 0.3f + g[i] * 0.59f + b[i] * 0.11f;
            Surroundings();

            for (int z = 0; z < Size; z++)
            {
                float cz = Per + (z + 0.5f) * 0.5f - 0.5f; int z0 = (int)cz; float fz = cz - z0;
                for (int x = 0; x < Size; x++)
                {
                    float cx = Per + (x + 0.5f) * 0.5f - 0.5f; int x0 = (int)cx; float fx = cx - x0;
                    int j = z0 * Across + x0, o = z * Size + x, i = (z + Margin) * Wide + x + Margin;

                    float texture = Math.Clamp(bright[i] / Math.Max(around[i], 1), 0.62f, 1.4f);
                    // How much of this block is treetops. The picture's light and dark decides it where trees and open ground
                    // meet, so woods end raggedly, block by block, neither blurred nor with an outline
                    float wood = At(tree, j, fx, fz), bare = At(open, j, fx, fz);
                    float w = bare < 0.004f ? 1 : wood < 0.004f ? 0 : SmoothStep(0.25f, 0.75f, wood / (wood + bare) + (1 - texture) * 1.1f);
                    float lit = At(shade, j, fx, fz) * (1 + (texture - 1) * Mix(s.Grain, Leafy, w));
                    float wt = w <= 0 ? 0 : w / Math.Max(wood, 0.001f), wo = w >= 1 ? 0 : (1 - w) / Math.Max(bare, 0.001f);
                    float cr = (At(treeR, j, fx, fz) * wt + At(colR, j, fx, fz) * wo) * lit;
                    float cg = (At(treeG, j, fx, fz) * wt + At(colG, j, fx, fz) * wo) * lit;
                    float cb = (At(treeB, j, fx, fz) * wt + At(colB, j, fx, fz) * wo) * lit;
                    if (anyWater) Shore(wet, j, fx, fz, s, s.Foam, 1.0f, 1.2f, ref cr, ref cg, ref cb);
                    R[o] = cr; G[o] = cg; B[o] = cb;

                    if (!sketch) continue;
                    lit = At(sketchShade, j, fx, fz);
                    cr = At(sketchR, j, fx, fz) * lit; cg = At(sketchG, j, fx, fz) * lit; cb = At(sketchB, j, fx, fz) * lit;
                    if (anyWater) Shore(sketchWet, j, fx, fz, s, 0, 1.4f, 1.5f, ref cr, ref cg, ref cb);
                    SketchR[o] = cr; SketchG[o] = cg; SketchB[o] = cb;
                }
            }
        }

        // The drawn map in one of the schemes: its colors softened into the parchment, per cell. No light and shade: the
        // drawn hills and mountains show the relief there.
        public static float[] PaperR => colR; public static float[] PaperG => colG; public static float[] PaperB => colB; public static float[] Depth => depth;
        const float PaperShare = 0.42f, PaperRed = 226, PaperGreen = 206, PaperBlue = 160;

        public static void OnParchment(byte[] kinds, float[] heights, float reach, int scheme)
        {
            Ensure();
            Scheme s = schemes[scheme];
            kinds = WithoutBuildings(kinds);
            Array.Copy(heights, high, Cells);
            Blur(high, 3);
            Slopes(high, climb, shade, reach, 0.07f, 0.84f, 1.14f);
            // (a lone tree or house isn't a patch of land: only its icon shows it)
            for (int i = 0; i < Cells; i++) part[i] = LandKind.IsTrees(kinds[i]) || kinds[i] == LandKind.Settlement ? 1 : 0;
            Blur(part, 3);
            for (int i = 0; i < Cells; i++)
            {
                byte k = kinds[i];
                if (part[i] < 0.3f && (LandKind.IsTrees(k) || k == LandKind.Settlement)) k = LandKind.Plains;
                wet[i] = k == LandKind.Water ? 1 : 0;
                float[] ramp = s.Kinds[k < LandKind.Count && k != LandKind.Water ? k : LandKind.Plains];
                int c = (int)(climb[i] * (Steps - 1) + 0.5f) * 3;
                colR[i] = Mix(ramp[c], PaperRed, PaperShare); colG[i] = Mix(ramp[c + 1], PaperGreen, PaperShare); colB[i] = Mix(ramp[c + 2], PaperBlue, PaperShare);
            }
            Depths();
        }

        // Buildings, ruins and camps get no color of their own, which would point them out from afar.
        // The land with each building as the most common kind of land around it. (It looks no farther than is recorded
        // around the chunk and its rim, so neighboring chunks agree.)
        static byte[] WithoutBuildings(byte[] kinds)
        {
            if (Array.IndexOf(kinds, LandKind.Settlement, 0, Cells) < 0) return kinds;
            natural ??= new byte[Cells];
            Array.Copy(kinds, natural, Cells);
            Span<int> count = stackalloc int[LandKind.Count];
            for (int z = 0; z < Across; z++)
            {
                for (int x = 0; x < Across; x++)
                {
                    int i = z * Across + x;
                    if (kinds[i] != LandKind.Settlement) continue;
                    byte most = LandKind.None;
                    for (int near = 3; near <= 7 && most == LandKind.None; near += 2)
                    {
                        count.Clear();
                        for (int nz = Math.Max(z - near, 0); nz <= Math.Min(z + near, Across - 1); nz++)
                            for (int nx = Math.Max(x - near, 0); nx <= Math.Min(x + near, Across - 1); nx++)
                            {
                                byte k = kinds[nz * Across + nx];
                                if (k < LandKind.Count && k != LandKind.Settlement && k != LandKind.Water) count[k]++;
                            }
                        for (byte k = 1; k < LandKind.Count; k++) if (count[k] > (most == LandKind.None ? 0 : count[most])) most = k;
                    }
                    natural[i] = most == LandKind.None ? LandKind.Plains : most;
                }
            }
            return natural;
        }

        public static void PaperWater(int scheme, float deep, ref float r, ref float g, ref float b)
        {
            float[] ramp = schemes[scheme].Water;
            int c = (int)(Math.Clamp(deep, 0, 1) * (Steps - 1) + 0.5f) * 3;
            r = Mix(ramp[c], r, PaperShare); g = Mix(ramp[c + 1], g, PaperShare); b = Mix(ramp[c + 2], b, PaperShare);
        }

        // The sketch: calm patches of the same colors (specks and single trees melt into what's around them), and only a hint
        // of the hills
        static void Sketch(byte[] kinds, float reach, Scheme s, bool anyWater)
        {
            Array.Copy(high, sketchClimb, Cells);
            Blur(sketchClimb, 2);
            Slopes(sketchClimb, sketchClimb, sketchShade, reach, 0.07f, 0.84f, 1.14f);
            Array.Clear(sketchR); Array.Clear(sketchG); Array.Clear(sketchB); Array.Clear(total);

            int present = 0;
            for (int i = 0; i < Cells; i++) present |= 1 << (kinds[i] < LandKind.Count ? kinds[i] : 0);
            for (int k = 0; k < LandKind.Count; k++)
            {
                if (k == LandKind.Water || (present & (1 << k)) == 0) continue;
                for (int i = 0; i < Cells; i++) part[i] = kinds[i] == k ? 1 : 0;
                Blur(part, 3);
                float[] ramp = s.Kinds[k], open = s.Kinds[LandKind.Plains];
                float lift = LandKind.IsTrees((byte)k) ? s.LighterWoods : 0;
                // (only the chunk's own cells and a rim to read between)
                for (int z = Per - 1; z <= 2 * Per; z++)
                {
                    for (int x = Per - 1; x <= 2 * Per; x++)
                    {
                        int i = z * Across + x;
                        float w = part[i] * part[i];
                        w = w * w + 1e-9f; // what there's most of wins, with a soft edge
                        int c = (int)(sketchClimb[i] * (Steps - 1) + 0.5f) * 3;
                        sketchR[i] += Mix(ramp[c], open[c], lift) * w; sketchG[i] += Mix(ramp[c + 1], open[c + 1], lift) * w; sketchB[i] += Mix(ramp[c + 2], open[c + 2], lift) * w;
                        total[i] += w;
                    }
                }
            }
            for (int z = Per - 1; z <= 2 * Per; z++)
            {
                for (int x = Per - 1; x <= 2 * Per; x++)
                {
                    int i = z * Across + x;
                    if (total[i] <= 0) continue;
                    sketchR[i] /= total[i]; sketchG[i] /= total[i]; sketchB[i] /= total[i];
                }
            }
            if (!anyWater) return;
            Array.Copy(wet, sketchWet, Cells); // (already softened a little)
            Even(sketchWet);
        }

        // Water where there's more water than land, by the distance from that line: crisp at any size of lake
        static void Shore(float[] field, int j, float fx, float fz, Scheme s, float foamy, float soft, float width, ref float cr, ref float cg, ref float cb)
        {
            float w = At(field, j, fx, fz);
            if (w <= 0.02f) return;
            float gx = (Mix(field[j + 1], field[j + Across + 1], fz) - Mix(field[j], field[j + Across], fz)) * 0.5f;
            float gz = (Mix(field[j + Across], field[j + Across + 1], fx) - Mix(field[j], field[j + 1], fx)) * 0.5f;
            float slope = (float)Math.Sqrt(gx * gx + gz * gz);
            float away = (w - 0.5f) / Math.Max(slope, 0.05f); // blocks from the shoreline, positive in the water
            float inWater = SmoothStep(-soft, soft, away);
            if (inWater > 0)
            {
                int c = (int)(At(depth, j, fx, fz) * (Steps - 1) + 0.5f) * 3;
                float pale = foamy * At(foam, j, fx, fz);
                cr = Mix(cr, Mix(s.Water[c], 255, pale), inWater);
                cg = Mix(cg, Mix(s.Water[c + 1], 255, pale), inWater);
                cb = Mix(cb, Mix(s.Water[c + 2], 255, pale), inWater);
            }
            // (a puddle of a block or two would only be a dot of ink)
            float ink = Math.Clamp(width - Math.Abs(away), 0, 1) * s.Ink * SmoothStep(0.1f, 0.3f, 1 - At(foam, j, fx, fz));
            if (ink <= 0) return;
            cr = Mix(cr, s.Line[0], ink); cg = Mix(cg, s.Line[1], ink); cb = Mix(cb, s.Line[2], ink);
        }

        // How far up the colors go (0 at the sea to 1 at the highest), and the light on the slopes (from the upper left)
        static void Slopes(float[] height, float[] up, float[] light, float reach, float strength, float darkest, float brightest)
        {
            for (int z = 0; z < Across; z++)
            {
                int above = Math.Max(z - 1, 0) * Across, at = z * Across, below = Math.Min(z + 1, Across - 1) * Across;
                for (int x = 0; x < Across; x++)
                {
                    float gx = (height[at + Math.Min(x + 1, Across - 1)] - height[at + Math.Max(x - 1, 0)]) * 0.5f;
                    float gz = (height[below + x] - height[above + x]) * 0.5f;
                    light[at + x] = Math.Clamp(1 - (gx + gz) * strength, darkest, brightest);
                }
            }
            for (int i = 0; i < Cells; i++)
            {
                float t = Math.Clamp((height[i] + 2) / reach, 0, 1);
                up[i] = (float)Math.Sqrt(t * Math.Sqrt(t)); // (t to the power 0.75)
            }
        }

        // Each water cell's distance from land, 0 to 1 at Deep cells and beyond
        static void Depths()
        {
            for (int i = 0; i < Cells; i++) depth[i] = wet[i] > 0 ? Deep : 0;
            for (int z = 0; z < Across; z++)
                for (int x = 0; x < Across; x++)
                {
                    int i = z * Across + x;
                    if (depth[i] == 0) continue;
                    if (x > 0) Nearer(i, i - 1, 1);
                    if (z == 0) continue;
                    Nearer(i, i - Across, 1);
                    if (x > 0) Nearer(i, i - Across - 1, 1.41f);
                    if (x < Across - 1) Nearer(i, i - Across + 1, 1.41f);
                }
            for (int z = Across - 1; z >= 0; z--)
                for (int x = Across - 1; x >= 0; x--)
                {
                    int i = z * Across + x;
                    if (depth[i] == 0) continue;
                    if (x < Across - 1) Nearer(i, i + 1, 1);
                    if (z == Across - 1) continue;
                    Nearer(i, i + Across, 1);
                    if (x < Across - 1) Nearer(i, i + Across + 1, 1.41f);
                    if (x > 0) Nearer(i, i + Across - 1, 1.41f);
                }
            Blur(depth, 1);
            for (int i = 0; i < Cells; i++) depth[i] = depth[i] <= 0 ? 0 : (float)Math.Pow(depth[i] / Deep, 0.7);
        }

        static void Nearer(int i, int from, float step) { if (depth[from] + step < depth[i]) depth[i] = depth[from] + step; }

        // A cell field between the cells around a pixel
        static float At(float[] a, int j, float fx, float fz)
        {
            float top = a[j] + (a[j + 1] - a[j]) * fx, bottom = a[j + Across] + (a[j + Across + 1] - a[j + Across]) * fx;
            return top + (bottom - top) * fz;
        }

        // A light smoothing with the cells next to each
        static void Even(float[] a)
        {
            for (int z = 0; z < Across; z++)
            {
                int up = Math.Max(z - 1, 0) * Across, at = z * Across, down = Math.Min(z + 1, Across - 1) * Across;
                for (int x = 0; x < Across; x++) temp[at + x] = (a[up + x] + 2 * a[at + x] + a[down + x]) * 0.25f;
            }
            for (int z = 0; z < Across; z++)
            {
                int at = z * Across;
                for (int x = 0; x < Across; x++) a[at + x] = (temp[at + Math.Max(x - 1, 0)] + 2 * temp[at + x] + temp[at + Math.Min(x + 1, Across - 1)]) * 0.25f;
            }
        }

        // Two box passes each way: close to a gaussian blur
        static void Blur(float[] a, int radius)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                Box(a, temp, radius, Across, 1, Across, Across);
                Box(temp, a, radius, 1, Across, Across, Across);
            }
        }

        // The average brightness within about 7 blocks of each pixel
        static void Surroundings()
        {
            Array.Copy(bright, around, bright.Length);
            for (int pass = 0; pass < 2; pass++)
            {
                Box(around, passes, 7, Wide, 1, Wide, Wide);
                Box(passes, around, 7, 1, Wide, Wide, Wide);
            }
        }

        // One box pass over every line of a square field (lineStep between lines, step along them)
        static void Box(float[] src, float[] dst, int radius, int lineStep, int step, int lines, int length)
        {
            float norm = 1f / (2 * radius + 1);
            for (int line = 0; line < lines; line++)
            {
                int o = line * lineStep;
                float sum = src[o] * radius;
                for (int k = 0; k <= radius; k++) sum += src[o + k * step];
                for (int p = 0; p < length; p++)
                {
                    dst[o + p * step] = sum * norm;
                    sum += src[o + Math.Min(p + radius + 1, length - 1) * step] - src[o + Math.Max(p - radius, 0) * step];
                }
            }
        }

        // Kinds of land told from the game's own medieval-style pictures, for land whose ground isn't recorded (yet)
        public static bool FromPicture(int[][] neighbors, byte[] kinds)
        {
            if (neighbors[4] == null || !InkedMap.Is(neighbors[4])) return false;
            for (int z = 0; z < Across; z++)
            {
                for (int x = 0; x < Across; x++)
                {
                    int[] from = neighbors[z / Per * 3 + x / Per];
                    int px;
                    if (from != null) px = from[z % Per * 2 * Size + x % Per * 2];
                    else px = neighbors[4][(Math.Clamp(z, Per, 2 * Per - 1) - Per) * 2 * Size + (Math.Clamp(x, Per, 2 * Per - 1) - Per) * 2];
                    kinds[z * Across + x] = InkedMap.KindOf(px & 0xFF, (px >> 8) & 0xFF, (px >> 16) & 0xFF) switch
                    {
                        1 => LandKind.Desert,
                        InkedMap.Forest => LandKind.Forest,
                        InkedMap.Water => LandKind.Water,
                        5 => LandKind.Snow,
                        -1 => LandKind.Water, // (the dark line around water)
                        _ => LandKind.Plains
                    };
                }
            }
            return true;
        }

        static float Mix(float a, float b, float t) => a + (b - a) * t;

        static float SmoothStep(float edge0, float edge1, float x)
        {
            float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0, 1);
            return t * t * (3 - 2 * t);
        }
    }
}
