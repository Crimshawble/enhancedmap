using System;

namespace EnhancedMap
{
    // The game's own medieval-style map (the one without real block colors) uses a few fixed colors with hill
    // shading multiplied over them: sunlit slopes come out much brighter, shaded ones much darker. The proportions
    // between red, green and blue stay the same though, so the land under the shading can be told exactly.
    public static class InkedMap
    {
        // land (settlements and devastation are nearly the same color), desert, forest, plants, water, ice, road
        static readonly int[] Rgb = { 0xAC8858, 0xC4A468, 0x98844C, 0x808650, 0xCCC890, 0xE0E0C0, 0x805030 };
        const int Outline = 0x483018;      // the dark line around water: part of no land
        public const int Kinds = 7, Forest = 2, Water = 4;
        const int Ice = 5;
        const float Rounding = 1.6f;       // how far off a shaded color can be, in steps of 255

        static readonly float[] green = new float[Kinds + 1], blue = new float[Kinds + 1];

        static InkedMap()
        {
            for (int k = 0; k <= Kinds; k++)
            {
                int c = k < Kinds ? Rgb[k] : Outline;
                green[k] = ((c >> 8) & 0xFF) / (float)(c >> 16);
                blue[k] = (c & 0xFF) / (float)(c >> 16);
            }
        }

        public static void Color(int kind, out float r, out float g, out float b)
        {
            int c = Rgb[kind];
            r = c >> 16; g = (c >> 8) & 0xFF; b = c & 0xFF;
        }

        // The kind of land a color is, or -1 for the line around water
        public static int KindOf(float r, float g, float b)
        {
            int kind = Nearest(r, g, b);
            return kind == Kinds ? -1 : kind;
        }

        static int Nearest(float r, float g, float b)
        {
            float gr = g / Math.Max(r, 1), br = b / Math.Max(r, 1);
            float apart = float.MaxValue;
            int kind = 0;
            for (int k = 0; k <= Kinds; k++)
            {
                float d = (gr - green[k]) * (gr - green[k]) + (br - blue[k]) * (br - blue[k]);
                if (d < apart) { apart = d; kind = k; }
            }
            return kind;
        }

        // Whether a chunk picture (pixels as the game stores them: r, g, b, alpha bytes) is in this style. Every color on
        // such a map is one of the few above times one shade, to the rounding, unless a sunlit slope pushed it past
        // white, so those pixels don't count. The land's real colors only come that close by chance: pale rock and sand
        // do for up to half of a picture. (Checked on 126,871 pictures: brown ones 80% or more, the others under 50%.)
        public static bool Is(int[] pixels)
        {
            if (pixels == null) return false;
            int seen = 0, exact = 0, white = 0;
            for (int i = 3; i < pixels.Length; i += 7)
            {
                int px = pixels[i];
                if (((px >> 24) & 0xFF) < 128) continue;
                int r = px & 0xFF, g = (px >> 8) & 0xFF, b = (px >> 16) & 0xFF;
                if (r >= 254 || g >= 254)
                {
                    if (Math.Abs(b - r * blue[Ice]) <= 3) white++; // snow and ice at their brightest
                    continue;
                }
                seen++;
                for (int k = 0; k <= Kinds; k++)
                {
                    if (Math.Abs(g - r * green[k]) > Rounding || Math.Abs(b - r * blue[k]) > Rounding) continue;
                    exact++;
                    break;
                }
            }
            // (all but a few pixels past white: a snowfield in the sun)
            if (seen < 8) return white > 0 && white >= seen;
            return exact >= seen * 0.65f;
        }
    }
}
