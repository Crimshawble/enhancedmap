using System;

namespace EnhancedMap
{
    // The sketch that fading and far-off land turns into, from the map's own picture of it: calm patches of the
    // land's own colors, blending softly where they meet, and water with an inked shoreline. Nothing else: no trees,
    // no marks on hills, no lines between kinds of land.
    // Works on GhostPainter's area (a chunk picture with a margin from its neighbors), reaching no farther than the
    // margin, so there are no seams between chunks.
    public static class PlainSketch
    {
        const int Wide = GhostPainter.Wide, N = Wide * Wide, Margin = GhostPainter.Margin, Size = GhostPainter.Size;
        const int Half = Wide / 2, NH = Half * Half; // (the full color map is worked out per 2 by 2 blocks)

        // How far colors go toward paper on the brown and the full color map, and the paper
        const float PaleBrown = 0.22f, PaleColor = 0.15f, PaperR = 226, PaperG = 207, PaperB = 166;
        // The brown map's woods and water
        const float WoodsR = 150, WoodsG = 140, WoodsB = 84, WaterR = 196, WaterG = 200, WaterB = 160;

        // The result, per pixel of the area (filled for the chunk itself): the color, and the ink of the shoreline
        [ThreadStatic] public static float[] R, G, B, Shore;
        [ThreadStatic] static float[] land, light, water, near, forest, away, scratch, sum, wetR, wetG, wetB;
        [ThreadStatic] static float[] cR, cG, cB, dR, dG, dB, share;

        static void Ensure()
        {
            if (R != null) return;
            G = new float[N]; B = new float[N]; Shore = new float[N];
            land = new float[N]; light = new float[N]; water = new float[N]; near = new float[N]; forest = new float[N];
            away = new float[N]; scratch = new float[N]; sum = new float[Wide];
            wetR = new float[N]; wetG = new float[N]; wetB = new float[N];
            cR = new float[NH]; cG = new float[NH]; cB = new float[NH]; dR = new float[NH]; dG = new float[NH]; dB = new float[NH];
            share = new float[NH];
            R = new float[N];
        }

        // r, g, b: the area's colors; inked: whether it's the brown, medieval-style map
        public static void Draw(float[] r, float[] g, float[] b, bool inked)
        {
            Ensure();
            bool anyWater = false;
            for (int i = 0; i < N; i++)
            {
                bool isWater;
                if (inked)
                {
                    int kind = InkedMap.KindOf(r[i], g[i], b[i]);
                    isWater = kind == InkedMap.Water;
                    // The land's color without the hill shading painted over it, and that shading
                    bool woods = kind == InkedMap.Forest, open = kind >= 0 && !isWater && !woods; // (the dark line around water is neither)
                    float kr = 0, kg = 0, kb = 0;
                    if (woods || open) InkedMap.Color(kind, out kr, out kg, out kb);
                    light[i] = woods || open ? Math.Clamp((r[i] + g[i] + b[i]) / (kr + kg + kb), 0.4f, 1.7f) : 1;
                    forest[i] = woods ? 1 : 0;
                    land[i] = open ? 1 : 0;
                    R[i] = open ? kr : 0; G[i] = open ? kg : 0; B[i] = open ? kb : 0;
                }
                else
                {
                    isWater = b[i] > r[i] * 1.25f + 8 && g[i] > r[i] * 1.2f + 6;
                    land[i] = isWater ? 0 : 1;
                    R[i] = isWater ? 0 : r[i]; G[i] = isWater ? 0 : g[i]; B[i] = isWater ? 0 : b[i];
                    wetR[i] = isWater ? r[i] : 0; wetG[i] = isWater ? g[i] : 0; wetB[i] = isWater ? b[i] : 0;
                }
                water[i] = isWater ? 1 : 0;
                anyWater |= isWater;
            }

            if (inked) Brown(); else Color();
            if (anyWater) Water(inked);
            for (int z = Margin; z < Margin + Size; z++)
            {
                for (int x = Margin; x < Margin + Size; x++)
                {
                    int i = z * Wide + x;
                    float pale = inked ? PaleBrown : PaleColor;
                    R[i] = Mix(R[i], PaperR, pale); G[i] = Mix(G[i], PaperG, pale); B[i] = Mix(B[i], PaperB, pale);
                    Shore[i] = 0;
                    // (a pool of a block or two would only be a dot of ink)
                    float pool = anyWater ? SmoothStep(0.08f, 0.2f, near[i]) : 0;
                    if (pool <= 0) continue;
                    float inWater = SmoothStep(-0.8f, 0.8f, away[i]) * pool;
                    R[i] = Mix(R[i], wetR[i], inWater); G[i] = Mix(G[i], wetG[i], inWater); B[i] = Mix(B[i], wetB[i], inWater);
                    Shore[i] = Math.Clamp(1.15f - Math.Abs(away[i]), 0, 1) * 0.85f * pool;
                }
            }
        }

        // The brown map: woods and open land, each its own even color, with only a hint of the hills
        static void Brown()
        {
            Blur(R, R, 6); Blur(G, G, 6); Blur(B, B, 6); Blur(land, land, 6); Blur(forest, forest, 6); Blur(light, light, 6);
            InkedMap.Color(InkedMap.Forest, out float fr, out float fg, out float fb);
            InkedMap.Color(0, out float lr, out float lg, out float lb);
            for (int z = Margin; z < Margin + Size; z++)
            {
                for (int x = Margin; x < Margin + Size; x++)
                {
                    int i = z * Wide + x;
                    float open = land[i], woods = forest[i], all = open + woods;
                    float or = open > 0.01f ? R[i] / open : lr, og = open > 0.01f ? G[i] / open : lg, ob = open > 0.01f ? B[i] / open : lb;
                    float part = all > 0.01f ? woods / all : 0, edge = SmoothStep(0.44f, 0.56f, part);
                    float shade = 1 + Math.Clamp((light[i] - 1) * 0.35f, -0.12f, 0.12f);
                    R[i] = (Mix(or * 1.08f, WoodsR, edge) * 0.55f + Mix(or, fr, part) * 0.45f) * shade;
                    G[i] = (Mix(og * 1.08f, WoodsG, edge) * 0.55f + Mix(og, fg, part) * 0.45f) * shade;
                    B[i] = (Mix(ob * 1.08f, WoodsB, edge) * 0.55f + Mix(ob, fb, part) * 0.45f) * shade;
                }
            }
        }

        // The full color map: specks (flowers, single stones, trees) taken out, then each spot averaged with the
        // land around it that is of a similar color, so patches of stone, sand or snow keep their shape
        static void Color()
        {
            // Per 2 by 2 blocks, without the water (land right under a shore stands in for it)
            Blur(R, near, 4); Blur(G, forest, 4); Blur(B, light, 4); Blur(land, away, 4);
            for (int z = 0; z < Half; z++)
            {
                for (int x = 0; x < Half; x++)
                {
                    int j = z * Half + x, i = z * 2 * Wide + x * 2;
                    float n = land[i] + land[i + 1] + land[i + Wide] + land[i + Wide + 1];
                    share[j] = n > 0 ? 1 : away[i] > 0.01f ? 0.3f : 0.001f;
                    if (n > 0)
                    {
                        cR[j] = (R[i] + R[i + 1] + R[i + Wide] + R[i + Wide + 1]) / n;
                        cG[j] = (G[i] + G[i + 1] + G[i + Wide] + G[i + Wide + 1]) / n;
                        cB[j] = (B[i] + B[i + 1] + B[i + Wide] + B[i + Wide + 1]) / n;
                    }
                    else
                    {
                        float part = Math.Max(away[i], 0.001f);
                        cR[j] = near[i] / part; cG[j] = forest[i] / part; cB[j] = light[i] / part;
                    }
                }
            }
            Middle(cR, dR); Middle(cG, dG); Middle(cB, dB);
            Even(cR, dR); Even(cG, dG); Even(cB, dB);
            Gather(cR, cG, cB, dR, dG, dB, 3, 3);
            Gather(dR, dG, dB, cR, cG, cB, 6, 3);
            Even(dR, cR); Even(dG, cG); Even(dB, cB);
            for (int z = Margin; z < Margin + Size; z++)
            {
                float hz = (z + 0.5f) * 0.5f - 0.5f; int z0 = (int)hz; float fz = hz - z0;
                for (int x = Margin; x < Margin + Size; x++)
                {
                    float hx = (x + 0.5f) * 0.5f - 0.5f; int x0 = (int)hx; float fx = hx - x0;
                    int i = z * Wide + x, j = z0 * Half + x0;
                    R[i] = Between(dR, j, fx, fz) * 1.08f; G[i] = Between(dG, j, fx, fz) * 1.08f; B[i] = Between(dB, j, fx, fz) * 1.08f;
                }
            }
        }

        // The water's color, how much water is close by, and the distance from the shoreline in blocks (positive in the water)
        static void Water(bool inked)
        {
            Blur(water, near, 2);
            if (inked)
            {
                Array.Fill(wetR, WaterR); Array.Fill(wetG, WaterG); Array.Fill(wetB, WaterB);
            }
            else
            {
                Blur(water, away, 5); Blur(wetR, wetR, 5); Blur(wetG, wetG, 5); Blur(wetB, wetB, 5);
                for (int i = 0; i < N; i++)
                {
                    float part = Math.Max(away[i], 0.0001f);
                    wetR[i] = Mix(wetR[i] / part * 1.15f, PaperR, 0.18f);
                    wetG[i] = Mix(wetG[i] / part * 1.15f, PaperG, 0.18f);
                    wetB[i] = Mix(wetB[i] / part * 1.15f, PaperB, 0.18f);
                }
            }
            Blur(water, water, 1);
            for (int z = Margin; z < Margin + Size; z++)
            {
                for (int x = Margin; x < Margin + Size; x++)
                {
                    int i = z * Wide + x;
                    float gx = (water[i + 1] - water[i - 1]) * 0.5f, gz = (water[i + Wide] - water[i - Wide]) * 0.5f;
                    away[i] = (water[i] - 0.5f) / Math.Max((float)Math.Sqrt(gx * gx + gz * gz), 0.02f);
                }
            }
        }

        // The middle value of five across, then of five down: takes out anything smaller than about 5 blocks
        static void Middle(float[] src, float[] dst)
        {
            for (int z = 0; z < Half; z++)
            {
                int row = z * Half;
                for (int x = 0; x < Half; x++)
                    scratch[row + x] = Median(src[row + Math.Max(x - 2, 0)], src[row + Math.Max(x - 1, 0)], src[row + x],
                        src[row + Math.Min(x + 1, Half - 1)], src[row + Math.Min(x + 2, Half - 1)]);
            }
            for (int z = 0; z < Half; z++)
            {
                int a = Math.Max(z - 2, 0) * Half, b = Math.Max(z - 1, 0) * Half, c = z * Half, d = Math.Min(z + 1, Half - 1) * Half, e = Math.Min(z + 2, Half - 1) * Half;
                for (int x = 0; x < Half; x++) dst[c + x] = Median(scratch[a + x], scratch[b + x], scratch[c + x], scratch[d + x], scratch[e + x]);
            }
        }

        static float Median(float a, float b, float c, float d, float e)
        {
            float low = Math.Max(Math.Min(a, b), Math.Min(c, d)), high = Math.Min(Math.Max(a, b), Math.Max(c, d));
            // the middle of e and the two middle ones of the other four
            float lo = Math.Min(low, high), hi = Math.Max(low, high);
            return Math.Max(lo, Math.Min(hi, e));
        }

        // A light smoothing with the cells next to it (into the first array, from the second)
        static void Even(float[] to, float[] from)
        {
            for (int z = 0; z < Half; z++)
            {
                int up = Math.Max(z - 1, 0) * Half, at = z * Half, down = Math.Min(z + 1, Half - 1) * Half;
                for (int x = 0; x < Half; x++)
                {
                    int l = Math.Max(x - 1, 0), n = Math.Min(x + 1, Half - 1);
                    to[at + x] = (from[at + x] * 4 + (from[at + l] + from[at + n] + from[up + x] + from[down + x]) * 2
                        + from[up + l] + from[up + n] + from[down + l] + from[down + n]) / 16;
                }
            }
        }

        // Averages each cell with those around it, counting them less the more their color differs (lightness less than
        // hue, so hillsides even out). Where little around a cell is like it, a small patch, it melts into its surroundings
        static void Gather(float[] r, float[] g, float[] b, float[] toR, float[] toG, float[] toB, int from, int reach)
        {
            for (int z = from; z < Half - from; z++)
            {
                for (int x = from; x < Half - from; x++)
                {
                    int j = z * Half + x;
                    float mr = r[j], mg = g[j], mb = b[j], sr = 0, sg = 0, sb = 0, total = 0, ar = 0, ag = 0, ab = 0, all = 0;
                    for (int dz = -reach; dz <= reach; dz++)
                    {
                        for (int dx = -reach; dx <= reach; dx++)
                        {
                            int k = j + dz * Half + dx;
                            float er = r[k] - mr, eg = g[k] - mg, eb = b[k] - mb, el = (er + eg + eb) / 3;
                            er -= el * 0.5f; eg -= el * 0.5f; eb -= el * 0.5f;
                            float near = 1 + (er * er + eg * eg + eb * eb) * (1 / 420f);
                            float v = share[k] / (1 + (dx * dx + dz * dz) * 0.06f), w = v / (near * near);
                            ar += r[k] * v; ag += g[k] * v; ab += b[k] * v; all += v;
                            sr += r[k] * w; sg += g[k] * w; sb += b[k] * w; total += w;
                        }
                    }
                    float own = SmoothStep(0.25f, 0.5f, total / all);
                    toR[j] = Mix(ar / all, sr / total, own); toG[j] = Mix(ag / all, sg / total, own); toB[j] = Mix(ab / all, sb / total, own);
                }
            }
        }

        static float Between(float[] a, int j, float fx, float fz) => Mix(Mix(a[j], a[j + 1], fx), Mix(a[j + Half], a[j + Half + 1], fx), fz);

        static float Mix(float a, float b, float t) => a + (b - a) * t;

        static float SmoothStep(float edge0, float edge1, float x)
        {
            float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0, 1);
            return t * t * (3 - 2 * t);
        }

        // Two box passes each way: close to a gaussian blur (src and dst may be the same)
        static void Blur(float[] src, float[] dst, int radius)
        {
            Across(src, scratch, radius); Down(scratch, dst, radius);
            Across(dst, scratch, radius); Down(scratch, dst, radius);
        }

        static void Across(float[] src, float[] dst, int radius)
        {
            float norm = 1f / (2 * radius + 1);
            for (int row = 0; row < N; row += Wide)
            {
                float s = src[row] * radius;
                for (int k = 0; k <= radius; k++) s += src[row + k];
                for (int x = 0; x < Wide; x++)
                {
                    dst[row + x] = s * norm;
                    s += src[row + Math.Min(x + radius + 1, Wide - 1)] - src[row + Math.Max(x - radius, 0)];
                }
            }
        }

        static void Down(float[] src, float[] dst, int radius)
        {
            float norm = 1f / (2 * radius + 1);
            for (int x = 0; x < Wide; x++) sum[x] = src[x] * radius;
            for (int k = 0; k <= radius; k++) for (int x = 0; x < Wide; x++) sum[x] += src[k * Wide + x];
            for (int z = 0; z < Wide; z++)
            {
                int row = z * Wide, add = Math.Min(z + radius + 1, Wide - 1) * Wide, drop = Math.Max(z - radius, 0) * Wide;
                for (int x = 0; x < Wide; x++)
                {
                    dst[row + x] = sum[x] * norm;
                    sum[x] += src[add + x] - src[drop + x];
                }
            }
        }
    }
}
