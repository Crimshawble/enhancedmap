using System;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;

namespace EnhancedMap
{
    // Sends a map section's picture (3 by 3 chunks) to the graphics card, together with its smaller copies for zooming
    // out. The game has the card make those copies and, for each new picture, asks the graphics driver questions, which
    // makes the game wait until the driver has caught up: opening a zoomed-out map froze for up to 0.6 seconds. Here they
    // are made in memory, so everything is only handed over. The first picture still goes the game's way, and
    // its settings (from the graphics options) are then used for the rest.
    static class SectionTexture
    {
        const TextureParameterName LodBias = (TextureParameterName)34049, Anisotropy = (TextureParameterName)34046;
        static bool known, failed;
        static int minFilter, magFilter, wrapS, wrapT, levels, maxLevel;
        static float lodBias, anisotropy;
        static readonly int[][] smaller = new int[16][]; // (main thread only)

        // A new world may come with changed graphics options
        public static void Forget() => known = failed = false;

        public static void Send(ICoreClientAPI capi, int[] pixels, int size, ref LoadedTexture texture)
        {
            if (!known || failed)
            {
                bool made = texture.TextureId == 0;
                capi.Render.LoadOrUpdateTextureFromRgba(pixels, false, 0, ref texture);
                capi.Render.BindTexture2d(texture.TextureId);
                capi.Render.GlGenerateTex2DMipmaps();
                if (made && !failed) Learn(size);
                return;
            }

            bool create = texture.TextureId == 0;
            if (create) texture.TextureId = GL.GenTexture();
            GL.BindTexture(TextureTarget.Texture2D, texture.TextureId);
            if (create)
            {
                Set(TextureParameterName.TextureMinFilter, minFilter);
                Set(TextureParameterName.TextureMagFilter, magFilter);
                Set(TextureParameterName.TextureWrapS, wrapS);
                Set(TextureParameterName.TextureWrapT, wrapT);
                Set(TextureParameterName.TextureMaxLevel, maxLevel);
                GL.TexParameter(TextureTarget.Texture2D, LodBias, lodBias);
                if (anisotropy > 1) GL.TexParameter(TextureTarget.Texture2D, Anisotropy, anisotropy);
            }
            int[] level = pixels;
            for (int l = 0; l < levels; l++)
            {
                if (l > 0)
                {
                    level = smaller[l] ??= new int[(size / 2) * (size / 2)];
                    Halve(l == 1 ? pixels : smaller[l - 1], size, level);
                    size /= 2;
                }
                if (create) GL.TexImage2D(TextureTarget.Texture2D, l, PixelInternalFormat.Rgba, size, size, 0, PixelFormat.Rgba, PixelType.UnsignedByte, level);
                else GL.TexSubImage2D(TextureTarget.Texture2D, l, 0, 0, size, size, PixelFormat.Rgba, PixelType.UnsignedByte, level);
            }
        }

        static void Set(TextureParameterName name, int value) => GL.TexParameter(TextureTarget.Texture2D, name, value);

        // The settings of the texture the game just made (bound now)
        static void Learn(int size)
        {
            try
            {
                GL.GetTexParameter(TextureTarget.Texture2D, GetTextureParameter.TextureMinFilter, out minFilter);
                GL.GetTexParameter(TextureTarget.Texture2D, GetTextureParameter.TextureMagFilter, out magFilter);
                GL.GetTexParameter(TextureTarget.Texture2D, GetTextureParameter.TextureWrapS, out wrapS);
                GL.GetTexParameter(TextureTarget.Texture2D, GetTextureParameter.TextureWrapT, out wrapT);
                GL.GetTexParameter(TextureTarget.Texture2D, GetTextureParameter.TextureMaxLevel, out maxLevel);
                GL.GetTexParameter(TextureTarget.Texture2D, (GetTextureParameter)(int)LodBias, out lodBias);
                GL.GetTexParameter(TextureTarget.Texture2D, (GetTextureParameter)(int)Anisotropy, out anisotropy);
                levels = LevelsFor(size, minFilter, maxLevel);
                known = minFilter != 0 && magFilter != 0 && wrapS != 0 && wrapT != 0;
                failed = !known;
            }
            catch (Exception)
            {
                failed = true; // (the game's own way, then)
            }
        }

        internal static int LevelsFor(int size, int minFilter, int maxLevel)
        {
            if (minFilter == (int)TextureMinFilter.Linear || minFilter == (int)TextureMinFilter.Nearest) return 1;
            int n = 1;
            while (n <= maxLevel && size > 1) { size /= 2; n++; }
            return n;
        }

        // Each pixel of the half-size copy is the average of four (as the graphics card makes them)
        internal static void Halve(int[] from, int size, int[] to)
        {
            int half = size / 2;
            for (int z = 0; z < half; z++)
            {
                int row = z * 2 * size;
                for (int x = 0; x < half; x++)
                {
                    int i = row + x * 2;
                    uint a = (uint)from[i], b = (uint)from[i + 1], c = (uint)from[i + size], d = (uint)from[i + size + 1];
                    // two channels at a time, each with room for the sum
                    uint low = (a & 0x00FF00FF) + (b & 0x00FF00FF) + (c & 0x00FF00FF) + (d & 0x00FF00FF) + 0x00020002;
                    uint high = ((a >> 8) & 0x00FF00FF) + ((b >> 8) & 0x00FF00FF) + ((c >> 8) & 0x00FF00FF) + ((d >> 8) & 0x00FF00FF) + 0x00020002;
                    to[z * half + x] = (int)(((low >> 2) & 0x00FF00FF) | (((high >> 2) & 0x00FF00FF) << 8));
                }
            }
        }
    }
}
