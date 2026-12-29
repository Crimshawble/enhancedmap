using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Cairo;
using SkiaSharp;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace EnhancedMap
{
    // A place marked on a map on paper: one of your waypoints or spotted markers.
    // Places are kept beside the drawing (not drawn into it), so the reading screen can letter them and a wall of
    // joined maps can show each place once.
    public class PaperPlace
    {
        public const string Waypoint = "waypoint", Spotted = "spotted";
        public string Kind, Key, Icon, Title;
        public double X, Z;      // block position
        public float Strength;   // how clearly it was remembered when drawn: 0 not at all to 1 clearly
    }

    public static class PaperPlaces
    {
        public const int MaxWaypoints = 80;
        const float Shown = 0.13f;   // places remembered less than this aren't drawn (about where the land's ink ends); the rest are, in full

        // ---------------------------------------------------------------- as text (kept by the server, one line each)

        public static string Write(IEnumerable<PaperPlace> places)
        {
            var sb = new StringBuilder();
            foreach (PaperPlace p in places)
            {
                sb.Append(Clean(p.Kind)).Append('\t').Append(Clean(p.Key)).Append('\t').Append(Clean(p.Icon)).Append('\t')
                  .Append(p.X.ToString("0.#", CultureInfo.InvariantCulture)).Append('\t')
                  .Append(p.Z.ToString("0.#", CultureInfo.InvariantCulture)).Append('\t')
                  .Append(p.Strength.ToString("0.###", CultureInfo.InvariantCulture)).Append('\t')
                  .Append(Clean(p.Title)).Append('\n');
            }
            return sb.ToString();
        }

        static string Clean(string s) => (s ?? "").Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');

        public static PaperPlace[] Read(string text)
        {
            var list = new List<PaperPlace>();
            if (string.IsNullOrEmpty(text)) return list.ToArray();
            foreach (string line in text.Split('\n'))
            {
                string[] f = line.Split('\t');
                if (f.Length < 7) continue;
                // (maps drawn before 1.13.47 also list ruins and traders you had only noticed: too much clutter)
                if (f[0] != PaperPlace.Waypoint && f[0] != PaperPlace.Spotted) continue;
                if (!double.TryParse(f[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double x)) continue;
                if (!double.TryParse(f[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double z)) continue;
                float.TryParse(f[5], NumberStyles.Float, CultureInfo.InvariantCulture, out float strength);
                list.Add(new PaperPlace { Kind = f[0], Key = f[1], Icon = f[2], X = x, Z = z, Strength = GameMath.Clamp(strength, 0, 1), Title = f[6] });
            }
            return list.ToArray();
        }

        // ---------------------------------------------------------------- what goes on a new drawing

        static float StrengthOf(float cover) => 1 - SmoothStep(0.45f, 0.8f, cover);

        // Main thread: the places on the area you remember now (bx0, bz0 the map's corner in blocks)
        public static List<PaperPlace> Collect(ICoreClientAPI capi, EnhancedMapModSystem mod, int bx0, int bz0, int blocks)
        {
            var places = new List<PaperPlace>();
            MemoryStore store = mod.Store;
            if (store == null) return places;
            double now = mod.DisplayNow;
            float hpd = mod.HoursPerDay;
            float CoverAt(double x, double z) => store.Cover((int)Math.Floor(x / MemoryStore.CellSize), (int)Math.Floor(z / MemoryStore.CellSize), now, hpd);
            bool Inside(double x, double z) => x >= bx0 && z >= bz0 && x < bx0 + blocks && z < bz0 + blocks;

            // Your waypoints (spotted markers among them)
            if (capi != null) try
            {
                var layer = capi.ModLoader.GetModSystem<WorldMapManager>()?.MapLayers.OfType<WaypointMapLayer>().FirstOrDefault();
                var own = layer != null ? AccessTools.Field(typeof(WaypointMapLayer), "ownWaypoints")?.GetValue(layer) as List<Waypoint> : null;
                if (own != null)
                {
                    double mx = bx0 + blocks / 2.0, mz = bz0 + blocks / 2.0;
                    foreach (Waypoint w in own.Where(w => w?.Position != null && Inside(w.Position.X, w.Position.Z))
                                              .OrderBy(w => Math.Abs(w.Position.X - mx) + Math.Abs(w.Position.Z - mz)).Take(MaxWaypoints))
                    {
                        float strength = StrengthOf(CoverAt(w.Position.X, w.Position.Z));
                        if (strength < Shown) continue;
                        bool spotted = mod.Spotted?.IsSpotted(w.Guid) == true;
                        places.Add(new PaperPlace
                        {
                            Kind = spotted ? PaperPlace.Spotted : PaperPlace.Waypoint, Key = w.Guid ?? "", Icon = w.Icon ?? "circle",
                            Title = spotted ? "" : w.Title ?? "", X = w.Position.X, Z = w.Position.Z, Strength = strength,
                        });
                    }
                }
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[enhancedmap] Couldn't read your waypoints for a map: {0}", e.Message);
            }

            return places;
        }

        // Drawing on a map again: what the paper already shows stays (as the drawing does), unless the new drawing
        // has the same place, which then wins (a renamed or moved waypoint)
        public static List<PaperPlace> Merge(List<PaperPlace> fresh, PaperPlace[] old)
        {
            if (old == null || old.Length == 0) return fresh;
            var result = new List<PaperPlace>(fresh);
            foreach (PaperPlace o in old)
            {
                PaperPlace same = fresh.FirstOrDefault(f => !string.IsNullOrEmpty(o.Key) ? f.Key == o.Key
                    : f.Kind == o.Kind && Math.Abs(f.X - o.X) < 48 && Math.Abs(f.Z - o.Z) < 48);
                if (same == null) result.Add(o);
                else same.Strength = Math.Max(same.Strength, o.Strength);
            }
            return result;
        }

        // ---------------------------------------------------------------- reading screen

        static readonly double[] Ink = { 28 / 255.0, 24 / 255.0, 22 / 255.0 };
        static readonly double[] Paper = { 232 / 255.0, 214 / 255.0, 172 / 255.0 };
        const int IconArgb = unchecked((int)0xFF1C1816);

        // The game's own hand-lettered font (Almendra), loaded from its files with SkiaSharp (which the game ships for
        // every platform); a plain serif if it can't be
        static SKTypeface lettering, letteringBold;
        static bool fontsTried;

        static SKTypeface Face(bool bold)
        {
            if (!fontsTried)
            {
                fontsTried = true;
                try
                {
                    string dir = System.IO.Path.Combine(GamePaths.AssetsPath, "game", "fonts");
                    string regular = System.IO.Path.Combine(dir, "Almendra-Regular.ttf"), boldFile = System.IO.Path.Combine(dir, "Almendra-Bold.ttf");
                    if (File.Exists(regular)) lettering = SKTypeface.FromFile(regular);
                    if (File.Exists(boldFile)) letteringBold = SKTypeface.FromFile(boldFile);
                }
                catch (Exception)
                {
                }
                lettering ??= SKTypeface.FromFamilyName("serif", SKFontStyle.Italic);
                letteringBold ??= SKTypeface.FromFamilyName("serif", SKFontStyle.BoldItalic);
            }
            return bold ? letteringBold : lettering;
        }

        static double Measure(string text, bool bold, double size)
        {
            using var font = new SKFont(Face(bold), (float)size);
            return font.MeasureText(text);
        }

        // Text in ink, its baseline starting at (x, y), with a paper-colored halo so it reads over the drawing
        static void Letter(Context ctx, string text, double x, double y, bool bold, double size, double alpha, double halo)
        {
            if (string.IsNullOrEmpty(text) || alpha <= 0.01) return;
            using var font = new SKFont(Face(bold), (float)size) { Subpixel = true, Edging = SKFontEdging.Antialias };
            float width = font.MeasureText(text);
            SKFontMetrics m = font.Metrics;
            int pad = (int)Math.Ceiling(halo) + 2;
            int w = (int)Math.Ceiling(width) + 2 * pad, h = (int)Math.Ceiling(m.Descent - m.Ascent) + 2 * pad;
            if (w <= 0 || h <= 0 || w > 4096 || h > 1024) return;
            float baseX = pad, baseY = pad - m.Ascent;
            using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(bitmap))
            {
                canvas.Clear(SKColors.Transparent);
                if (halo > 0)
                {
                    using var outline = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = (float)(2 * halo), StrokeJoin = SKStrokeJoin.Round,
                                                      Color = new SKColor(232, 214, 172, 215) };
                    canvas.DrawText(text, baseX, baseY, font, outline);
                }
                using var fill = new SKPaint { IsAntialias = true, Color = new SKColor(28, 24, 22) };
                canvas.DrawText(text, baseX, baseY, font, fill);
            }
            using var surface = new ImageSurface(Format.Argb32, w, h);
            surface.Flush();
            IntPtr src = bitmap.GetPixels();
            var row = new byte[w * 4];
            for (int r = 0; r < h; r++)
            {
                System.Runtime.InteropServices.Marshal.Copy(src + r * bitmap.RowBytes, row, 0, row.Length);
                System.Runtime.InteropServices.Marshal.Copy(row, 0, surface.DataPtr + r * surface.Stride, row.Length);
            }
            surface.MarkDirty();
            ctx.SetSourceSurface(surface, (int)Math.Round(x - baseX), (int)Math.Round(y - baseY));
            ctx.PaintWithAlpha(alpha);
        }

        // The game's waypoint icons, in ink, by icon name and pixel size
        static readonly Dictionary<string, IAsset> iconAssets = new Dictionary<string, IAsset>();
        static readonly Dictionary<(string, int), ImageSurface> iconSurfaces = new Dictionary<(string, int), ImageSurface>();

        static IAsset IconAsset(ICoreClientAPI capi, string icon)
        {
            if (iconAssets.TryGetValue(icon, out IAsset have)) return have;
            // The same icon may have another name in another game version (1.23 renamed the ruins)
            string[] names = icon == "ruins" ? new[] { "ruins", "ruin-surfacelarge" } : icon == "ruins-small" ? new[] { "ruin-surfacesmall", "ruins", "ruin-surfacelarge" } : new[] { icon };
            IAsset found = null;
            foreach (string name in names)
            {
                found = capi.Assets.TryGet(new AssetLocation("game", "textures/icons/worldmap/" + name + ".svg"));
                if (found != null) break;
                found = capi.Assets.GetMany("textures/icons/worldmap/").FirstOrDefault(a => a.Location.Path.EndsWith("/" + name + ".svg"));
                if (found != null) break;
            }
            found ??= capi.Assets.TryGet(new AssetLocation("game", "textures/icons/worldmap/0-circle.svg"));
            return iconAssets[icon] = found;
        }

        static ImageSurface IconSurface(ICoreClientAPI capi, string icon, int size)
        {
            if (iconSurfaces.TryGetValue((icon, size), out ImageSurface have)) return have;
            ImageSurface surface = null;
            IAsset asset = IconAsset(capi, icon);
            if (asset != null)
            {
                surface = new ImageSurface(Format.Argb32, size, size);
                capi.Gui.DrawSvg(asset, surface, 0, 0, size, size, IconArgb);
            }
            return iconSurfaces[(icon, size)] = surface;
        }

        public static void DisposeIcons()
        {
            foreach (ImageSurface s in iconSurfaces.Values) s?.Dispose();
            iconSurfaces.Clear();
            iconAssets.Clear();
        }

        // The places on a map, over its drawing. (ox, oy) the drawing's corner on screen, perBlock its screen pixels
        // per block, bx0, bz0 the map's corner in blocks.
        public static void Draw(ICoreClientAPI capi, Context ctx, PaperPlace[] places, double ox, double oy, double side, int bx0, int bz0, int blocks,
                                IList<(double, double, double, double)> reserved = null)
        {
            if (places == null || places.Length == 0) return;
            double perBlock = side / blocks;
            int iconSize = Math.Max(12, (int)(side * 0.026));
            double fontSize = side * 0.021;
            var taken = new List<(double, double, double, double)>();
            // Your own marks first (they're what you named), then traders, then the rest
            int Order(PaperPlace p) => p.Kind == PaperPlace.Waypoint ? 0 : 1;
            // Places under the paper's own marks (title, compass, scale) aren't drawn: they'd peek out from under them
            bool Hidden(PaperPlace p)
            {
                if (reserved == null) return false;
                double x = ox + (p.X - bx0) * perBlock, y = oy + (p.Z - bz0) * perBlock, r = iconSize * 0.62;
                foreach (var t in reserved)
                    if (x + r > t.Item1 && x - r < t.Item3 && y + r > t.Item2 && y - r < t.Item4) return true;
                return false;
            }
            PaperPlace[] sorted = places.Where(p => p.Strength >= Shown && !Hidden(p)).OrderBy(Order).ThenByDescending(p => p.Strength).ToArray();

            foreach (PaperPlace p in sorted)
            {
                double x = ox + (p.X - bx0) * perBlock, y = oy + (p.Z - bz0) * perBlock;
                if (x < ox || y < oy || x > ox + side || y > oy + side) continue;
                int size = iconSize;
                ImageSurface icon = IconSurface(capi, p.Icon, size);
                // a patch of paper under the icon, so it stands clear of the land drawn there
                ctx.NewPath();
                ctx.Arc(x, y, size * 0.62, 0, 2 * Math.PI);
                ctx.SetSourceRGBA(Paper[0], Paper[1], Paper[2], 0.7);
                ctx.Fill();
                if (icon != null)
                {
                    ctx.SetSourceSurface(icon, (int)(x - size / 2.0), (int)(y - size / 2.0));
                    ctx.Paint();
                }
                // names make way for your own marks (spotted places can sit under a name)
                if (p.Kind == PaperPlace.Waypoint) taken.Add((x - size / 2.0, y - size / 2.0, x + size / 2.0, y + size / 2.0));
            }

            // Names beside the icons, skipped where they'd run into another
            foreach (PaperPlace p in sorted)
            {
                if (string.IsNullOrWhiteSpace(p.Title)) continue;
                double x = ox + (p.X - bx0) * perBlock, y = oy + (p.Z - bz0) * perBlock;
                if (x < ox || y < oy || x > ox + side || y > oy + side) continue;
                double fs = p.Kind == PaperPlace.Waypoint ? fontSize : fontSize * 0.82;
                double width = Measure(p.Title, false, fs);
                double tx = x + iconSize * 0.62, ty = y + fs * 0.32;
                if (tx + width > ox + side) tx = x - iconSize * 0.62 - width;   // near the right edge: on the left
                var box = (tx - 2, ty - fs * 0.8, tx + width + 2, ty + fs * 0.25);
                bool clash = false;
                foreach (var t in taken.Concat(reserved ?? Enumerable.Empty<(double, double, double, double)>()))
                {
                    if (t.Item1 >= box.Item3 || t.Item3 <= box.Item1 || t.Item2 >= box.Item4 || t.Item4 <= box.Item2) continue;
                    clash = true;
                    break;
                }
                if (clash) continue;
                Letter(ctx, p.Title, tx, ty, false, fs, 1, fs * 0.16);
                taken.Add(box);
            }
        }

        // The paper's own marks, shown only when you read it (not on a wall): a compass, a scale and a title
        public static void Decorate(Context ctx, ItemStack stack, IWorldAccessor world, double ox, double oy, double side, int blocks)
        {
            ITreeAttribute a = stack.Attributes;

            // Compass rose, top right
            double r = side * 0.05, cx = ox + side - r * 1.6, cy = oy + r * 1.9;
            ctx.NewPath();
            ctx.Arc(cx, cy, r * 0.62, 0, 2 * Math.PI);
            ctx.SetSourceRGBA(Ink[0], Ink[1], Ink[2], 0.8);
            ctx.LineWidth = Math.Max(1, side * 0.0012);
            ctx.Stroke();
            foreach ((double angle, double length, double width) in new[] { (0.0, 1.0, 0.2), (90.0, 0.72, 0.14), (180.0, 0.72, 0.14), (270.0, 0.72, 0.14),
                                                                            (45.0, 0.42, 0.1), (135.0, 0.42, 0.1), (225.0, 0.42, 0.1), (315.0, 0.42, 0.1) })
            {
                double ta = (angle - 90) * Math.PI / 180, n = angle * Math.PI / 180;
                double tipX = cx + Math.Cos(ta) * r * length, tipY = cy + Math.Sin(ta) * r * length;
                double lx = cx + Math.Cos(n) * r * width, ly = cy + Math.Sin(n) * r * width;
                double rx = cx - Math.Cos(n) * r * width, ry = cy - Math.Sin(n) * r * width;
                ctx.NewPath(); ctx.MoveTo(tipX, tipY); ctx.LineTo(lx, ly); ctx.LineTo(cx, cy); ctx.ClosePath();
                ctx.SetSourceRGBA(Ink[0], Ink[1], Ink[2], 0.9); ctx.Fill();
                ctx.NewPath(); ctx.MoveTo(tipX, tipY); ctx.LineTo(rx, ry); ctx.LineTo(cx, cy); ctx.ClosePath();
                ctx.SetSourceRGBA(Paper[0], Paper[1], Paper[2], 0.9); ctx.FillPreserve();
                ctx.SetSourceRGBA(Ink[0], Ink[1], Ink[2], 0.9); ctx.LineWidth = Math.Max(1, side * 0.0009); ctx.Stroke();
            }
            double nSize = side * 0.026;
            Letter(ctx, "N", cx - Measure("N", true, nSize) / 2, cy - r * 1.08, true, nSize, 1, side * 0.004);

            // Scale bar, bottom right: 200 blocks (100 on the older, smaller maps), in four
            var (bx, by, barLength, barHeight, span) = ScaleBar(ox, oy, side, blocks);
            for (int i = 0; i < 4; i++)
            {
                ctx.NewPath();
                ctx.Rectangle(bx + i * barLength / 4, by, barLength / 4, barHeight);
                if (i % 2 == 0) ctx.SetSourceRGBA(Ink[0], Ink[1], Ink[2], 0.9);
                else ctx.SetSourceRGBA(Paper[0], Paper[1], Paper[2], 0.9);
                ctx.FillPreserve();
                ctx.SetSourceRGBA(Ink[0], Ink[1], Ink[2], 0.9);
                ctx.LineWidth = Math.Max(1, side * 0.0009);
                ctx.Stroke();
            }
            double small = side * 0.018;
            Letter(ctx, "0", bx - small * 0.2, by + barHeight + small * 1.15, false, small, 1, small * 0.18);
            string spanText = Lang.Get("enhancedmap:papermap-scale", span);
            Letter(ctx, spanText, bx + barLength - Measure(spanText, false, small) + small * 0.3, by + barHeight + small * 1.15, false, small, 1, small * 0.18);

            // Title, bottom left: whose map, when and where
            Title t = TitleOf(stack, world, ox, oy, side, blocks);
            ctx.NewPath();
            ctx.Rectangle(t.X, t.Y, t.W, t.H);
            ctx.SetSourceRGBA(Paper[0], Paper[1], Paper[2], 0.9);
            ctx.FillPreserve();
            ctx.SetSourceRGBA(Ink[0], Ink[1], Ink[2], 0.85);
            ctx.LineWidth = Math.Max(1.5, side * 0.0018);
            ctx.Stroke();
            double inset = side * 0.005;
            ctx.Rectangle(t.X + inset, t.Y + inset, t.W - 2 * inset, t.H - 2 * inset);
            ctx.LineWidth = Math.Max(1, side * 0.0008);
            ctx.Stroke();
            Letter(ctx, t.Main, t.X + t.Pad, t.Y + t.Pad + t.Big * 0.8, true, t.Big, 1, 0);
            Letter(ctx, t.Day, t.X + t.Pad, t.Y + t.Pad + t.Big + t.Small * 1.05, false, t.Small, 1, 0);
        }

        struct Title
        {
            public string Main, Day;
            public double X, Y, W, H, Big, Small, Pad;
        }

        static Title TitleOf(ItemStack stack, IWorldAccessor world, double ox, double oy, double side, int blocks)
        {
            ITreeAttribute a = stack.Attributes;
            var t = new Title();
            // Its name, if you gave it one, else whose map it is; then who drew it and when
            string by = a.GetString("drawnBy"), name = a.GetString("name");
            int day = (int)a.GetDouble("drawnDay") + 1;
            if (!string.IsNullOrEmpty(name))
            {
                t.Main = name;
                t.Day = string.IsNullOrEmpty(by) ? Lang.Get("enhancedmap:papermap-titleday", day) : Lang.Get("enhancedmap:papermap-titlebyday", by, day);
            }
            else
            {
                t.Main = string.IsNullOrEmpty(by) ? Lang.Get("enhancedmap:item-papermap") : Lang.Get("enhancedmap:papermap-title", by);
                t.Day = Lang.Get("enhancedmap:papermap-titleday", day);
            }
            t.Big = side * 0.034; t.Small = side * 0.018; t.Pad = side * 0.016;
            double width = Math.Max(Measure(t.Main, true, t.Big), Measure(t.Day, false, t.Small));
            t.W = width + 2 * t.Pad;
            t.H = t.Big + t.Small * 1.3 + 2 * t.Pad;
            t.X = ox + side * 0.03;
            t.Y = oy + side - side * 0.03 - t.H;
            return t;
        }

        static (double x, double y, double length, double height, int span) ScaleBar(double ox, double oy, double side, int blocks)
        {
            int span = blocks >= 1024 ? 200 : 100;
            double length = side * span / blocks, height = side * 0.007;
            return (ox + side - length - side * 0.04, oy + side - side * 0.055, length, height, span);
        }

        // Where the paper's own marks go, so names of places stay clear of them
        public static List<(double, double, double, double)> Reserved(ItemStack stack, IWorldAccessor world, double ox, double oy, double side, int blocks)
        {
            var list = new List<(double, double, double, double)>();
            double r = side * 0.05, cx = ox + side - r * 1.6, cy = oy + r * 1.9;
            list.Add((cx - r, cy - r * 1.6, cx + r, cy + r));
            var (bx, by, length, height, _) = ScaleBar(ox, oy, side, blocks);
            list.Add((bx - side * 0.01, by - side * 0.01, bx + length + side * 0.01, by + height + side * 0.03));
            Title t = TitleOf(stack, world, ox, oy, side, blocks);
            list.Add((t.X, t.Y, t.X + t.W, t.Y + t.H));
            return list;
        }

        static float SmoothStep(float edge0, float edge1, float x)
        {
            float t = GameMath.Clamp((x - edge0) / (edge1 - edge0), 0, 1);
            return t * t * (3 - 2 * t);
        }
    }
}
