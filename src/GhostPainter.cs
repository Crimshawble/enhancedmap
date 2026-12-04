using System;
using Vintagestory.API.MathTools;

namespace EnhancedMap
{
    // Paints how a fading memory looks, by its cover (0 clear to 1 gone; land seen from far away
    // starts partway along). In order:
    //   clear: the map as it is;
    //   sketch: the detail fades into flat patches of each kind of land (sorted by the world's
    //     LandPalette, colored with the land's own average color there) and inked borders fade in;
    //   simpler, then simplest: small patches merge away until only the big shapes are left;
    //   all the while darkening steadily into the map's dark background, so how dark a place
    //   looks tells how far it is forgotten;
    //   gone.
    // Works on one chunk picture at a time, reading a margin from the neighboring chunks so the
    // blurs and the sorting have no seams at chunk borders.
    public static class GhostPainter
    {
        const int Size = 32;
        const int Margin = 24;
        const int Wide = Size + 2 * Margin;
        const int N = Wide * Wide;
        const int Kinds = LandPalette.Kinds;

        // How much each simplification step merges away (blur radius of the kinds, in blocks)
        static readonly int[] StepRadius = { 2, 4, 7 };
        // Radius over which each kind's own average color is taken
        const int AverageRadius = 8;

        const float InkR = 70, InkG = 55, InkB = 40;

        [ThreadStatic] static float[] r0, g0, b0, tmp2, inkBuf;
        [ThreadStatic] static int[] kindStep;
        [ThreadStatic] static float[][] stepR, stepG, stepB, stepInk;
        // The sketch is worked out on a grid half as wide (a quarter of the pixels): each kind's share
        // and average color are smooth fields, read back with bilinear filtering for the chunk's own
        // pixels only (plus a small rim for the inked borders)
        const int Half = Wide / 2;
        const int NH = Half * Half;
        const int Rim = 3;
        [ThreadStatic] static float[] hR, hG, hB, hTmp, hD, hNum, hLocalR, hLocalG, hLocalB;
        [ThreadStatic] static int[] kindH;
        [ThreadStatic] static float[][] hMask, hAvgR, hAvgG, hAvgB, hShare;
        [ThreadStatic] static int[] sA, sB, sC, sDd; // bilinear corners per pixel
        [ThreadStatic] static float[] sFx, sFz;

        static void Ensure()
        {
            if (r0 != null) return;
            r0 = new float[N]; g0 = new float[N]; b0 = new float[N];
            tmp2 = new float[N]; inkBuf = new float[N];
            hR = new float[NH]; hG = new float[NH]; hB = new float[NH]; hTmp = new float[NH]; hD = new float[NH];
            hNum = new float[NH]; hLocalR = new float[NH]; hLocalG = new float[NH]; hLocalB = new float[NH];
            kindH = new int[NH];
            hMask = new float[Kinds][]; hAvgR = new float[Kinds][]; hAvgG = new float[Kinds][]; hAvgB = new float[Kinds][];
            hShare = new float[Kinds][];
            for (int k = 0; k < Kinds; k++)
            {
                hMask[k] = new float[NH]; hAvgR[k] = new float[NH]; hAvgG[k] = new float[NH]; hAvgB[k] = new float[NH];
                hShare[k] = new float[NH];
            }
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
            kindStep = new int[N];
            stepR = new float[3][]; stepG = new float[3][]; stepB = new float[3][]; stepInk = new float[3][];
            for (int s = 0; s < 3; s++)
            {
                stepR[s] = new float[N]; stepG[s] = new float[N]; stepB[s] = new float[N]; stepInk[s] = new float[N];
            }
        }

        // neighbors: the 3 by 3 chunk pictures around this one (index (dz + 1) * 3 + dx + 1), center at 4;
        // missing ones may be null. cover: 0 clear to 1 gone, per pixel. palette: the world's kinds of
        // land (LandPalette.Colors), or null while not learned yet (the sketch then just blurs).
        // restAt: with No Fade, the cover memories stop fading at (0 otherwise). Nothing is ever lost
        // there, so land up to it isn't darkened; only land seen hazier than that darkens, from there.
        public static void Paint(int[][] neighbors, float[] cover, float[] palette, int[] output, float restAt = 0)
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

            // Only the steps some pixel of this chunk reaches are worked out
            int steps = maxCover > 0.6f ? 3 : maxCover > 0.48f ? 2 : maxCover > 0.08f ? 1 : 0;

            if (steps > 0) Sketch(palette, steps);

            for (int lz = 0; lz < Size; lz++)
            {
                for (int lx = 0; lx < Size; lx++)
                {
                    int o = lz * Size + lx;
                    int i = (lz + Margin) * Wide + lx + Margin;
                    float f = cover[o];
                    int original = center[o];
                    float sourceAlpha = ((original >> 24) & 0xFF) / 255f;

                    if (f <= 0)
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

                    if (f > 0.08f)
                    {
                        // The detail fades into the sketch's flat patches
                        float w2 = SmoothStep(0.48f, 0.64f, f), w3 = SmoothStep(0.6f, 0.74f, f);
                        float fr = stepR[0][i], fg = stepG[0][i], fb = stepB[0][i];
                        float ink = stepInk[0][i];
                        if (w2 > 0)
                        {
                            fr = Mix(fr, stepR[1][i], w2); fg = Mix(fg, stepG[1][i], w2); fb = Mix(fb, stepB[1][i], w2);
                            ink = Mix(ink, stepInk[1][i], w2);
                        }
                        if (w3 > 0)
                        {
                            fr = Mix(fr, stepR[2][i], w3); fg = Mix(fg, stepG[2][i], w3); fb = Mix(fb, stepB[2][i], w3);
                            ink = Mix(ink, stepInk[2][i], w3);
                        }
                        float towards = SmoothStep(0.08f, 0.62f, f);
                        cr = Mix(cr, fr, towards); cg = Mix(cg, fg, towards); cb = Mix(cb, fb, towards);

                        // Inked borders fade in
                        float inked = ink * 0.45f * SmoothStep(0.25f, 0.65f, f);
                        cr = Mix(cr, InkR, inked); cg = Mix(cg, InkG, inked); cb = Mix(cb, InkB, inked);

                        // And it darkens steadily into the map's dark background, so how dark a place
                        // looks tells how far it is forgotten
                        // (gently at first, deeper toward the end, so far-seen land stays dim but readable)
                        float df = restAt > 0 ? (f <= restAt ? 0.3f : 0.3f + 0.7f * (f - restAt) / (1 - restAt)) : f;
                        float dark = (float)Math.Pow(SmoothStep(0.3f, 1f, df), 1.6f);
                        float shade = 1 - 0.25f * dark;
                        cr *= shade; cg *= shade; cb *= shade;
                        alpha = 1 - 0.75f * dark;
                    }

                    // And gone
                    alpha *= 1 - SmoothStep(0.92f, 1, f);
                    output[o] = Pack(cr, cg, cb, alpha * sourceAlpha);
                }
            }
        }

        // The sketch's flat colors and inked borders for the first `steps` simplification steps
        static void Sketch(float[] palette, int steps)
        {
            if (palette == null)
            {
                // Kinds of land not learned yet: just smooth the colors more at each step, no borders
                for (int s = 0; s < steps; s++)
                {
                    int radius = StepRadius[s] + 2;
                    Blur(r0, stepR[s], radius); Blur(g0, stepG[s], radius); Blur(b0, stepB[s], radius);
                    Array.Clear(stepInk[s], 0, N);
                }
                return;
            }

            // Each half-grid pixel's kind of land
            Down(r0, hR); Down(g0, hG); Down(b0, hB);
            for (int j = 0; j < NH; j++)
            {
                LandPalette.Feature(hR[j], hG[j], hB[j], out float f0, out float f1, out float f2);
                LandPalette.Nearest(palette, f0, f1, f2, out int kind);
                kindH[j] = kind;
            }

            // The plain local average color (for kinds too thin nearby to average on their own)
            int avgRadius = AverageRadius / 2;
            BlurHalf(hR, hLocalR, avgRadius); BlurHalf(hG, hLocalG, avgRadius); BlurHalf(hB, hLocalB, avgRadius);

            // Each kind's own average color around each pixel, so the sketch keeps the map's real colors
            var present = new bool[Kinds];
            for (int k = 0; k < Kinds; k++)
            {
                float[] mask = hMask[k];
                bool any = false;
                for (int j = 0; j < NH; j++)
                {
                    bool here = kindH[j] == k;
                    mask[j] = here ? 1 : 0;
                    any |= here;
                }
                present[k] = any;
                if (!any) continue;
                BlurHalf(mask, hD, avgRadius);
                AverageOf(mask, hR, hD, hLocalR, hAvgR[k], avgRadius);
                AverageOf(mask, hG, hD, hLocalG, hAvgG[k], avgRadius);
                AverageOf(mask, hB, hD, hLocalB, hAvgB[k], avgRadius);
            }

            int lo = Margin - Rim, hi = Margin + Size + Rim;
            for (int s = 0; s < steps; s++)
            {
                // Smooth the kinds: each pixel takes the kind most common around it, so small patches
                // merge into their surroundings and borders become smooth curves
                int radius = (StepRadius[s] + 1) / 2;
                for (int k = 0; k < Kinds; k++) if (present[k]) BlurHalf(hMask[k], hShare[k], radius);

                float[] sr = stepR[s], sg = stepG[s], sb = stepB[s];
                for (int z = lo; z < hi; z++)
                {
                    for (int x = lo; x < hi; x++)
                    {
                        int i = z * Wide + x;
                        float bestShare = -1;
                        int bestKind = 0;
                        for (int k = 0; k < Kinds; k++)
                        {
                            if (!present[k]) continue;
                            float v = Sample(hShare[k], i);
                            if (v > bestShare) { bestShare = v; bestKind = k; }
                        }
                        kindStep[i] = bestKind;
                        // Flat color: the kind's own average color there
                        sr[i] = Sample(hAvgR[bestKind], i); sg[i] = Sample(hAvgG[bestKind], i); sb[i] = Sample(hAvgB[bestKind], i);
                    }
                }

                // Borders between kinds, softened into ink lines (a 5 by 5 tent, as two 3 by 3 boxes)
                for (int z = lo; z < hi; z++)
                {
                    for (int x = lo; x < hi; x++)
                    {
                        int i = z * Wide + x;
                        bool border = (x > lo && kindStep[i] != kindStep[i - 1]) || (z > lo && kindStep[i] != kindStep[i - Wide]);
                        inkBuf[i] = border ? 1 : 0;
                    }
                }
                float[] ink = stepInk[s];
                for (int z = Margin; z < Margin + Size; z++)
                {
                    for (int x = Margin; x < Margin + Size; x++)
                    {
                        float sum = 0;
                        for (int dz = -2; dz <= 2; dz++)
                        {
                            float wz = 3 - Math.Abs(dz);
                            int row = (z + dz) * Wide + x;
                            for (int dx = -2; dx <= 2; dx++) sum += inkBuf[row + dx] * wz * (3 - Math.Abs(dx));
                        }
                        ink[z * Wide + x] = Math.Min(1, sum / 81f * 1.6f);
                    }
                }
            }
        }

        // A kind's average of one color channel, blending toward the plain local average where the kind
        // is too thin nearby to average on its own
        static void AverageOf(float[] mask, float[] channel, float[] den, float[] local, float[] dst, int radius)
        {
            for (int j = 0; j < NH; j++) hNum[j] = mask[j] * channel[j];
            BlurHalf(hNum, dst, radius);
            for (int j = 0; j < NH; j++)
            {
                float d = den[j];
                float t = Math.Min(1, d / 0.02f);
                dst[j] = Mix(local[j], dst[j] / Math.Max(d, 1e-6f), t);
            }
        }

        // A half-grid field read at a full-grid pixel, bilinearly
        static float Sample(float[] field, int i)
        {
            float fx = sFx[i];
            float top = field[sA[i]] + (field[sB[i]] - field[sA[i]]) * fx;
            float bottom = field[sC[i]] + (field[sDd[i]] - field[sC[i]]) * fx;
            return top + (bottom - top) * sFz[i];
        }

        // Full grid to half grid (each half cell the average of 2 by 2)
        static void Down(float[] src, float[] dst)
        {
            for (int z = 0; z < Half; z++)
            {
                int a = 2 * z * Wide, b = a + Wide;
                for (int x = 0; x < Half; x++)
                {
                    int c = 2 * x;
                    dst[z * Half + x] = (src[a + c] + src[a + c + 1] + src[b + c] + src[b + c + 1]) * 0.25f;
                }
            }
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

        // Two box passes each way: close to a gaussian blur
        static void Blur(float[] src, float[] dst, int radius) => Blur(src, dst, radius, Wide, tmp2);
        static void BlurHalf(float[] src, float[] dst, int radius) => Blur(src, dst, radius, Half, hTmp2);

        [ThreadStatic] static float[] hTmp2Field;
        static float[] hTmp2 => hTmp2Field ??= new float[NH];

        static void Blur(float[] src, float[] dst, int radius, int width, float[] scratch)
        {
            BoxPass(src, scratch, radius, true, width);
            BoxPass(scratch, dst, radius, false, width);
            BoxPass(dst, scratch, radius, true, width);
            BoxPass(scratch, dst, radius, false, width);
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
