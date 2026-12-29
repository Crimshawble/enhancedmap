using System;
using Vintagestory.API.MathTools;

namespace EnhancedMap
{
    // Paints how a fading memory looks, by its cover (0 clear to 1 gone; land seen from far away
    // starts partway along). In order:
    //   clear: the map as it is;
    //   sketch: the detail gives way to calm patches of color with inked shorelines (PlainSketch);
    //   all the while darkening steadily into the map's dark background, so how dark a place
    //   looks tells how far it is forgotten;
    //   gone.
    // Works on one chunk picture at a time, reading a margin from the neighboring chunks so there are no
    // seams at chunk borders.
    public static class GhostPainter
    {
        internal const int Size = 32;
        internal const int Margin = 24;
        internal const int Wide = Size + 2 * Margin;
        const int N = Wide * Wide;
        const float InkR = 70, InkG = 55, InkB = 40;
        // The drawn map's parchment colors for each kind of land (LandKind), and its water
        static readonly float[] KindColors =
        {
            201, 176, 124, // none (as plains)
            201, 176, 124, // plains
            184, 176, 116, // forest
            176, 172, 116, // conifer forest
            220, 198, 140, // desert
            201, 176, 124, // water (its land color, unused)
            236, 233, 224, // snow
            190, 172, 134, // bare rock
            196, 172, 128, // settlement
            196, 96, 56,   // lava
            150, 128, 112, // devastation
            170, 178, 108, // jungle
            206, 184, 122, // savanna
            220, 198, 140, // desert with cacti
            214, 166, 104, // hot spring (its orange mats)
            190, 180, 122, // birch forest
        };
        const float WaterR = 166, WaterG = 184, WaterB = 172;

        [ThreadStatic] static float[] r0, g0, b0;
        // The drawn map's paper is worked out on a grid half as wide (a value per 2 by 2 blocks, as the kinds of
        // land are recorded) and read back with bilinear filtering
        const int Half = Wide / 2;
        const int NH = Half * Half;
        [ThreadStatic] static float[] paperR, paperG, paperB, hR, hG, hB, hWater, hDepth, hTmp;
        [ThreadStatic] static int[] sA, sB, sC, sDd; // bilinear corners per pixel
        [ThreadStatic] static float[] sFx, sFz;

        static void Ensure()
        {
            if (r0 != null) return;
            g0 = new float[N]; b0 = new float[N];
            paperR = new float[N]; paperG = new float[N]; paperB = new float[N];
            hR = new float[NH]; hG = new float[NH]; hB = new float[NH]; hWater = new float[NH]; hDepth = new float[NH]; hTmp = new float[NH];
            sA = new int[N]; sB = new int[N]; sC = new int[N]; sDd = new int[N]; sFx = new float[N]; sFz = new float[N];
            for (int z = 0; z < Wide; z++)
            {
                float hz = (z + 0.5f) * 0.5f - 0.5f;
                int z0 = (int)Math.Floor(hz);
                int za = GameMath.Clamp(z0, 0, Half - 1) * Half, zb = GameMath.Clamp(z0 + 1, 0, Half - 1) * Half;
                for (int x = 0; x < Wide; x++)
                {
                    float hx = (x + 0.5f) * 0.5f - 0.5f;
                    int x0 = (int)Math.Floor(hx);
                    int xa = GameMath.Clamp(x0, 0, Half - 1), xb = GameMath.Clamp(x0 + 1, 0, Half - 1);
                    int i = z * Wide + x;
                    sA[i] = za + xa; sB[i] = za + xb; sC[i] = zb + xa; sDd[i] = zb + xb;
                    sFx[i] = hx - x0; sFz[i] = hz - z0;
                }
            }
            r0 = new float[N];
        }

        // neighbors: the 3 by 3 chunk pictures around this one (index (dz + 1) * 3 + dx + 1), center at 4;
        // missing ones may be null. cover: 0 clear to 1 gone, per pixel.
        // worldX, worldZ: the chunk's first block (what's drawn is placed by it).
        // dark: how dark each pixel is on the same scale, smoother than its cover (the cover itself if null).
        // restAt: with No Fade, the cover memories stop fading at (0 otherwise). Nothing is ever lost
        // there, so land up to it isn't darkened; only land seen hazier than that darkens, from there.
        // sketch: false for the always-detailed map style: the detail stays and the land only darkens.
        // always: the drawn map style: drawn from the start, only darkening as it's forgotten.
        // kinds: for the drawn map, the recorded kinds of land under the 3 by 3 chunks (LandKind,
        // HeightStore.PerChunk values a chunk, 3 * PerChunk across): it's then painted as parchment (its
        // symbols and shorelines are drawn over it by MapSymbols). Null otherwise, or when none are recorded.
        // colors: which of Enhanced Map's own color schemes to use (LandColors), -1 for the picture's own. It needs the kinds
        // of land and heights (blocks above sea level, laid out as the kinds are; reach: see LandColors.Paint).
        public static void Paint(int[][] neighbors, float[] cover, int[] output, int worldX, int worldZ, float restAt = 0, bool sketch = true,
            bool always = false, byte[] kinds = null, float[] dark = null, int colors = -1, float[] heights = null, float reach = 1)
        {
            Ensure();
            int[] center = neighbors[4];

            float maxCover = 0;
            for (int i = 0; i < cover.Length; i++)
            {
                float f = cover[i];
                if (f < 1 && f > maxCover) maxCover = f;
            }

            // Gather the chunk plus a margin from its neighbors (or its own edge where none is loaded)
            for (int bz = 0; bz < Wide; bz++)
            {
                int lz = bz - Margin;
                int nz = lz < 0 ? 0 : lz >= Size ? 2 : 1;
                for (int bx = 0; bx < Wide; bx++)
                {
                    int lx = bx - Margin;
                    int nx = lx < 0 ? 0 : lx >= Size ? 2 : 1;
                    int[] src = neighbors[nz * 3 + nx];
                    int px;
                    if (src != null) px = src[(lz - (nz - 1) * Size) * Size + (lx - (nx - 1) * Size)];
                    else px = center[GameMath.Clamp(lz, 0, Size - 1) * Size + GameMath.Clamp(lx, 0, Size - 1)];

                    int i = bz * Wide + bx;
                    r0[i] = px & 0xFF; g0[i] = (px >> 8) & 0xFF; b0[i] = (px >> 16) & 0xFF;
                }
            }

            // The drawn look, only where some pixel of this chunk shows it
            bool scheme = colors >= 0 && kinds != null && heights != null && !always;
            bool parchment = sketch && kinds != null && !scheme;
            bool drawn = sketch && !parchment && (always || maxCover > 0.08f);
            if (scheme) LandColors.Paint(r0, g0, b0, kinds, heights, reach, colors, drawn);
            else if (parchment) Parchment(kinds, worldX, worldZ, heights != null ? colors : -1, heights, reach);
            else if (drawn) PlainSketch.Draw(r0, g0, b0, InkedMap.Is(center));

            for (int lz = 0; lz < Size; lz++)
            {
                for (int lx = 0; lx < Size; lx++)
                {
                    int o = lz * Size + lx;
                    int i = (lz + Margin) * Wide + lx + Margin;
                    float f = cover[o], d = dark == null ? f : dark[o];
                    int original = center[o];
                    float sourceAlpha = ((original >> 24) & 0xFF) / 255f;

                    if (f <= 0 && d <= 0 && !always && !scheme)
                    {
                        output[o] = Pack(r0[i], g0[i], b0[i], sourceAlpha);
                        continue;
                    }
                    if (f >= 1)
                    {
                        output[o] = original & 0x00FFFFFF;
                        continue;
                    }

                    float cr = r0[i], cg = g0[i], cb = b0[i];
                    float alpha = 1;

                    if (scheme)
                    {
                        cr = LandColors.R[o]; cg = LandColors.G[o]; cb = LandColors.B[o];
                        if (drawn)
                        {
                            float wash = SmoothStep(0.08f, 0.5f, f);
                            cr = Mix(cr, LandColors.SketchR[o], wash); cg = Mix(cg, LandColors.SketchG[o], wash); cb = Mix(cb, LandColors.SketchB[o], wash);
                        }
                    }
                    else if (parchment)
                    {
                        cr = paperR[i]; cg = paperG[i]; cb = paperB[i];
                    }
                    else if (drawn)
                    {
                        // The detail gives way to the sketch (always there on the drawn map, where its kinds of
                        // land aren't recorded)
                        float wash = always ? 1 : SmoothStep(0.08f, 0.5f, f), ink = PlainSketch.Shore[i] * wash;
                        cr = Mix(cr, PlainSketch.R[i], wash); cg = Mix(cg, PlainSketch.G[i], wash); cb = Mix(cb, PlainSketch.B[i], wash);
                        cr = Mix(cr, InkR, ink); cg = Mix(cg, InkG, ink); cb = Mix(cb, InkB, ink);
                    }

                    if (d > 0)
                    {
                        // And it darkens steadily into the map's dark background, so how dark a place
                        // looks tells how poorly it was seen, or how far it is forgotten
                        Darkening(d, restAt, out float shade, out alpha);
                        cr *= shade; cg *= shade; cb *= shade;
                    }

                    // And gone
                    alpha *= 1 - SmoothStep(0.92f, 1, f);
                    output[o] = Pack(cr, cg, cb, alpha * sourceAlpha);
                }
            }
        }

        // How forgotten land darkens into the map's dark background (also used for the drawn map's
        // symbols, so they fade with their land): a color multiplier and an opacity
        public static void Darkening(float f, float restAt, out float shade, out float alpha)
        {
            float d = restAt > 0 ? (f - restAt) / (1 - restAt) : f;
            if (d <= 0) { shade = 1; alpha = 1; return; }
            // From the very start, gently, and all the way to nothing: no point where it sets in or cuts off
            d = Math.Min(d, 1);
            float dark = d * (float)Math.Sqrt(d);
            shade = 1 - 0.25f * dark;
            alpha = 1 - dark * (0.72f + 0.28f * dark * dark);
        }

        // A half-grid field read at a full-grid pixel, bilinearly
        static float Sample(float[] field, int i)
        {
            float fx = sFx[i];
            float top = field[sA[i]] + (field[sB[i]] - field[sA[i]]) * fx;
            float bottom = field[sC[i]] + (field[sDd[i]] - field[sC[i]]) * fx;
            return top + (bottom - top) * sFz[i];
        }

        static int Pack(float r, float g, float b, float a)
        {
            int ri = GameMath.Clamp((int)(r + 0.5f), 0, 255);
            int gi = GameMath.Clamp((int)(g + 0.5f), 0, 255);
            int bi = GameMath.Clamp((int)(b + 0.5f), 0, 255);
            int ai = GameMath.Clamp((int)(a * 255 + 0.5f), 0, 255);
            return (ai << 24) | (bi << 16) | (gi << 8) | ri;
        }

        static float Mix(float a, float b, float t) => a + (b - a) * t;

        static float SmoothStep(float edge0, float edge1, float x)
        {
            float t = GameMath.Clamp((x - edge0) / (edge1 - edge0), 0, 1);
            return t * t * (3 - 2 * t);
        }

        // The drawn map's base from the recorded kinds of land: soft parchment colors that blend into
        // each other with no borders (forest a little greener, desert sandier, snow white), water a flat
        // grey blue, and a light paper grain. The trees, grass, dunes, mountains and shorelines are drawn over it
        // by MapSymbols.
        static void Parchment(byte[] kinds, int worldX, int worldZ, int colors, float[] heights, float reach)
        {
            if (colors >= 0) LandColors.OnParchment(kinds, heights, reach, colors);
            const int across = 3 * HeightStore.PerChunk, offset = HeightStore.PerChunk - Margin / 2;
            for (int z = 0; z < Half; z++)
            {
                for (int x = 0; x < Half; x++)
                {
                    int j = z * Half + x;
                    byte k = kinds[GameMath.Clamp(z + offset, 0, across - 1) * across + GameMath.Clamp(x + offset, 0, across - 1)];
                    if (k >= LandKind.Count) k = LandKind.Plains;
                    int c = (k == LandKind.Water ? LandKind.Plains : k) * 3;
                    if (colors >= 0)
                    {
                        int cell = GameMath.Clamp(z + offset, 0, across - 1) * across + GameMath.Clamp(x + offset, 0, across - 1);
                        hR[j] = LandColors.PaperR[cell]; hG[j] = LandColors.PaperG[cell]; hB[j] = LandColors.PaperB[cell];
                        hDepth[j] = LandColors.Depth[cell];
                    }
                    else { hR[j] = KindColors[c]; hG[j] = KindColors[c + 1]; hB[j] = KindColors[c + 2]; }
                    hWater[j] = k == LandKind.Water ? 1 : 0;
                }
            }
            // Land colors blend over a few blocks
            Blur(hR, 2); Blur(hG, 2); Blur(hB, 2);
            // Water: a softened share; its 0.5 contour is the shoreline
            Blur(hWater, 1);

            for (int z = Margin; z < Margin + Size; z++)
            {
                for (int x = Margin; x < Margin + Size; x++)
                {
                    int i = z * Wide + x;
                    float cr = Sample(hR, i), cg = Sample(hG, i), cb = Sample(hB, i);

                    // Signed distance to the coastline in pixels (positive in the water)
                    float ws = Sample(hWater, i);
                    float gx = (Sample(hWater, i + 1) - Sample(hWater, i - 1)) * 0.5f;
                    float gz = (Sample(hWater, i + Wide) - Sample(hWater, i - Wide)) * 0.5f;
                    float grad = (float)Math.Sqrt(gx * gx + gz * gz);
                    float d = grad > 1e-4f ? (ws - 0.5f) / grad : (ws > 0.5f ? 99 : -99);
                    // The water's edge is soft here; the drawn map's symbol layer draws the shoreline itself
                    // as a crisp line along the same contour (see MapSymbols.Shore)
                    float wet = SmoothStep(-1.2f, 1.2f, d);
                    if (wet > 0)
                    {
                        float wr = WaterR, wg = WaterG, wb = WaterB;
                        if (colors >= 0) LandColors.PaperWater(colors, Sample(hDepth, i), ref wr, ref wg, ref wb);
                        cr = Mix(cr, wr, wet); cg = Mix(cg, wg, wet); cb = Mix(cb, wb, wet);
                    }

                    // Paper grain, pinned to the world
                    int wx = worldX + x - Margin, wz = worldZ + z - Margin;
                    float grain = (TerrainMasker.ValueNoise(wx / 3f, wz / 3f, 77) - 0.5f) * 9 + (TerrainMasker.Hash(wx, wz, 78) - 0.5f) * 4;
                    paperR[i] = cr + grain; paperG[i] = cg + grain; paperB[i] = cb + grain * 0.8f;
                }
            }
        }

        // Two box passes each way over a half-grid field, in place: close to a gaussian blur
        static void Blur(float[] field, int radius)
        {
            BoxPass(field, hTmp, radius, true, Half);
            BoxPass(hTmp, field, radius, false, Half);
            BoxPass(field, hTmp, radius, true, Half);
            BoxPass(hTmp, field, radius, false, Half);
        }

        static void BoxPass(float[] src, float[] dst, int radius, bool horizontal, int width)
        {
            float norm = 1f / (2 * radius + 1);
            for (int line = 0; line < width; line++)
            {
                float sum = 0;
                for (int k = -radius; k <= radius; k++) sum += src[Index(line, GameMath.Clamp(k, 0, width - 1), horizontal, width)];
                for (int p = 0; p < width; p++)
                {
                    dst[Index(line, p, horizontal, width)] = sum * norm;
                    sum += src[Index(line, Math.Min(p + radius + 1, width - 1), horizontal, width)];
                    sum -= src[Index(line, Math.Max(p - radius, 0), horizontal, width)];
                }
            }
        }

        static int Index(int line, int p, bool horizontal, int width) => horizontal ? line * width + p : p * width + line;
    }
}
