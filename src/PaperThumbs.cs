using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SkiaSharp;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace EnhancedMap
{
    // The small picture of its land each map shows on its paper. Every map is the same item; its look is swapped
    // in just before it's drawn (the game's own way for per-stack looks, as for shields and tapestries). The
    // picture is the game's own blank map texture with the map's ink drawn on it, put into the item texture
    // atlas while it's needed and freed again: nothing is added to the item list and nothing is saved.
    public class PaperThumbs : IDisposable
    {
        const int MaxKept = 64;
        const string FaceCode = "map-treasures";   // the drawn face of the game's folded map shape

        readonly ICoreClientAPI capi;
        readonly EnhancedMapModSystem mod;

        sealed class Entry
        {
            public int Version;
            public int SubId;
            public MultiTextureMeshRef Mesh;
            public long LastUsed;
        }

        readonly Dictionary<int, Entry> entries = new Dictionary<int, Entry>();
        // Maps asked for, with the version asked for (so a newer drawing asks again)
        readonly Dictionary<int, int> asked = new Dictionary<int, int>();
        Item mapItem;
        int[] blankTexture;   // the game's blank map texture, ThumbSize by ThumbSize, RGBA in an int each
        bool disposed;

        public PaperThumbs(ICoreClientAPI capi, EnhancedMapModSystem mod)
        {
            this.capi = capi;
            this.mod = mod;
        }

        // Main thread, while drawing an item: this map's own look, or null for the item's usual look
        public MultiTextureMeshRef MeshFor(Item item, ItemStack stack)
        {
            if (disposed || stack?.Attributes == null) return null;
            int mapId = stack.Attributes.GetInt("mapId");
            if (mapId <= 0) return null;
            int version = stack.Attributes.GetInt("version", 1);
            mapItem ??= item;
            entries.TryGetValue(mapId, out Entry entry);
            if ((entry == null || entry.Version < version) && (!asked.TryGetValue(mapId, out int v) || v < version))
            {
                asked[mapId] = version;
                mod.RequestPaper(mapId, thumb: true);
            }
            if (entry == null || entry.Mesh == null || entry.Mesh.Disposed) return null;
            entry.LastUsed = capi.ElapsedMilliseconds;
            return entry.Mesh;   // an older drawing's picture shows until the newer one arrives
        }

        // Main thread: a small picture from the server
        public void OnThumb(int mapId, byte[] ink)
        {
            if (disposed || mapItem == null) return;
            int version = asked.TryGetValue(mapId, out int v) ? v : 1;
            if (ink == null || ink.Length != 2 * PaperMaps.ThumbSize * PaperMaps.ThumbSize) return;
            try
            {
                byte[] png = Texture(ink);
                if (!capi.ItemTextureAtlas.InsertTexture(png, out int subId, out TextureAtlasPosition face)) return;
                ITexPositionSource baseSource = capi.Tesselator.GetTextureSource(mapItem);
                capi.Tesselator.TesselateItem(mapItem, out MeshData mesh, new FaceSource(baseSource, face, capi.ItemTextureAtlas.Size));
                MultiTextureMeshRef meshRef = capi.Render.UploadMultiTextureMesh(mesh);
                if (entries.TryGetValue(mapId, out Entry old)) Free(old);
                entries[mapId] = new Entry { Version = version, SubId = subId, Mesh = meshRef, LastUsed = capi.ElapsedMilliseconds };
                Trim();
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[enhancedmap] Could not show map {0}'s small picture: {1}", mapId, e.Message);
            }
        }

        // The game's blank map texture with the ink on it, as a PNG for the atlas. The paper's own pattern is
        // toned down (its fold lines would drown the drawing at this size), drawn land gets a light wash so each
        // map's drawn area shows its shape, and the ink is darkened so thin lines still show.
        byte[] Texture(byte[] thumb)
        {
            const int T = PaperMaps.ThumbSize;
            blankTexture ??= LoadBlank();
            double mr = 0, mg = 0, mb = 0;
            foreach (int c in blankTexture) { mr += c & 255; mg += (c >> 8) & 255; mb += (c >> 16) & 255; }
            mr /= T * T; mg /= T * T; mb /= T * T;
            var bgra = new byte[T * T * 4];
            for (int i = 0; i < T * T; i++)
            {
                int c = blankTexture[i];
                double r = mr + ((c & 255) - mr) * (1 - PaperFlatten), g = mg + (((c >> 8) & 255) - mg) * (1 - PaperFlatten), b = mb + (((c >> 16) & 255) - mb) * (1 - PaperFlatten);
                double wash = LandWash * thumb[T * T + i] / 255.0;
                r += (150 - r) * wash; g += (120 - g) * wash; b += (80 - b) * wash;
                double a = Math.Min(1, thumb[i] / 255.0 * InkBoost) * InkStrength;
                bgra[i * 4] = (byte)GameMath.Clamp((int)(b + (22 - b) * a), 0, 255);
                bgra[i * 4 + 1] = (byte)GameMath.Clamp((int)(g + (24 - g) * a), 0, 255);
                bgra[i * 4 + 2] = (byte)GameMath.Clamp((int)(r + (28 - r) * a), 0, 255);
                bgra[i * 4 + 3] = 255;
            }
            var info = new SKImageInfo(T, T, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var bitmap = new SKBitmap(info);
            Marshal.Copy(bgra, 0, bitmap.GetPixels(), bgra.Length);
            using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }

        const double PaperFlatten = 0.65, LandWash = 0.25, InkBoost = 3.5, InkStrength = 0.85;

        int[] LoadBlank()
        {
            const int T = PaperMaps.ThumbSize;
            var pixels = new int[T * T];
            Array.Fill(pixels, 178 << 16 | 214 << 8 | 232 | 255 << 24);   // parchment, if the game's texture is missing
            try
            {
                IAsset asset = capi.Assets.TryGet(new AssetLocation("game", "textures/item/lore/map-blank.png"));
                if (asset == null) return pixels;
                using SKBitmap src = SKBitmap.Decode(asset.Data);
                if (src == null) return pixels;
                for (int y = 0; y < T; y++)
                    for (int x = 0; x < T; x++)
                    {
                        SKColor c = src.GetPixel(x * src.Width / T, y * src.Height / T);
                        pixels[y * T + x] = c.Red | c.Green << 8 | c.Blue << 16 | 255 << 24;
                    }
            }
            catch { }
            return pixels;
        }

        // Keeps the most recently drawn MaxKept pictures
        void Trim()
        {
            while (entries.Count > MaxKept)
            {
                int oldest = 0; long when = long.MaxValue;
                foreach (var pair in entries) if (pair.Value.LastUsed < when) { when = pair.Value.LastUsed; oldest = pair.Key; }
                Free(entries[oldest]);
                entries.Remove(oldest);
                asked.Remove(oldest);
            }
        }

        void Free(Entry entry)
        {
            entry.Mesh?.Dispose();
            try { capi.ItemTextureAtlas.FreeTextureSpace(entry.SubId); } catch { }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            foreach (Entry entry in entries.Values) Free(entry);
            entries.Clear();
            asked.Clear();
        }

        // The item's own textures, with the map's picture on its drawn face
        sealed class FaceSource : ITexPositionSource
        {
            readonly ITexPositionSource inner;
            readonly TextureAtlasPosition face;
            public FaceSource(ITexPositionSource inner, TextureAtlasPosition face, Size2i size) { this.inner = inner; this.face = face; AtlasSize = size; }
            public TextureAtlasPosition this[string textureCode] => textureCode == FaceCode ? face : inner[textureCode];
            public Size2i AtlasSize { get; }
        }
    }
}
