using System;
using System.Collections.Generic;
using System.Linq;
using Cairo;

namespace EnhancedMap
{
    public partial class MapSymbols
    {
        // The drawn map's icons in pen and ink: wobbly, tapered pen lines on a paper-colored fill, shaded with
        // hatching on the side away from the light (the upper left), like the maps in old books. Each sprite is
        // drawn in its cell (0 to 1, standing on y 0.8 like the basic ones). Its shape is decided by a random
        // seeded from its index only, so it looks the same in the small, medium and large atlas; only line
        // widths and hatching gaps follow the cell's pixel size.
        sealed partial class InkArtist
        {
            readonly Context c;
            readonly int index;
            readonly double pix, heavy;
            readonly Random r;
            readonly int look;                  // the pen and ink above, or the same shapes painted (IconPaint.cs)

            // Paper (fills), ink, and the softer ink of shading
            const int PaperR = 234, PaperG = 218, PaperB = 178;
            const int InkR = 60, InkG = 45, InkB = 31;

            public InkArtist(Context ctx, int index, int cell, double heavy, int look = 0)
            {
                c = ctx; this.look = look; if (look == Watercolor) heavy *= 0.62; else if (look == Storybook) heavy *= 1.35; this.index = index; pix = 1.0 / cell; this.heavy = heavy;
                r = new Random(index * 7919 + 13);
            }

            // Line widths in cell units, never thinner than a pixel or so
            double W(double k) => Math.Max(0.9 * pix, k * heavy);
            double Thin(double k) => Math.Max(0.65 * pix, k * heavy);
            double Gap(double k) => Math.Max(2.3 * pix, k);
            double Rn(double a, double b) => a + (b - a) * r.NextDouble();

            void Rgb(int red, int green, int blue, double a = 1) => c.SetSourceRGBA(red / 255.0, green / 255.0, blue / 255.0, a);
            void Ink(double a = 1) { if (look == 0) Rgb(InkR, InkG, InkB, a); else if (look == Watercolor) Rgb(74, 56, 42, a * 0.8); else Rgb(50, 36, 24, a); }
            void Paper(double shade = 1)
            {
                if (look == 0) Rgb((int)(PaperR * shade), (int)(PaperG * shade), (int)(PaperB * shade));
                else Rgb(Math.Min(255, (int)(fillR * shade)), Math.Min(255, (int)(fillG * shade)), Math.Min(255, (int)(fillB * shade)));
            }

            public void Draw()
            {
                int i = index;
                if (look != 0) PickColor(i);
                if (i < Conifer) Tree(i - TreeRound);
                else if (i < Mountain) ConiferTree(i - Conifer);
                else if (i < SnowMountain) Range(i - Mountain, false);
                else if (i < Hill) Range((i - SnowMountain) * 2 + 1, true);
                else if (i < Tuft) Hills(i - Hill);
                else if (i < Dune) Tufts(i - Tuft);
                else if (i < Wave) Dunes(i - Dune);
                else if (i < Bush) Waves(i - Wave);
                else if (i < Rocks) BushShape(i - Bush);
                else if (i < Spire) Stones(i - Rocks);
                else if (i < JungleTree) Crag(i - Spire);
                else if (i < FernTree) JungleGiant(i - JungleTree);
                else if (i < Bamboo) TreeFern(i - FernTree);
                else if (i < Acacia) BambooClump();
                else if (i < Saguaro) AcaciaTree(i - Acacia);
                else if (i < BarrelCactus) SaguaroCactus(i - Saguaro);
                else if (i < Skull) Barrel();
                else if (i < HotSpringPool) Skulls(i - Skull);
                else if (i < SpireMore) HotSpring(i - HotSpringPool);
                else if (i < Oak) Crag(SpireCount + i - SpireMore);
                else if (i < Poplar) OakTree(i - Oak);
                else if (i < Birch) PoplarTree();
                else if (i < Snag) BirchTree(i - Birch);
                else if (i < RocksMore) DeadTree();
                else if (i < HotSpringMore) Stones(RocksCount + i - RocksMore);
                else HotSpring(HotSpringPoolCount + i - HotSpringMore);
            }

            // ------------------------------------------------------------ pen tools

            // A line made hand-drawn: resampled and pushed sideways by smooth noise (by distance, so the same
            // at every atlas size)
            List<(double X, double Y)> Wobble(IList<(double X, double Y)> pts, double amp = 0.006, bool closed = false)
            {
                var src = new List<(double X, double Y)>(pts); if (closed) src.Add(pts[0]);
                var outp = new List<(double X, double Y)>();
                double p1 = Rn(0, 9), p2 = Rn(0, 9), k1 = Rn(24, 34), k2 = Rn(60, 80);
                double step = Math.Max(1.4 * pix, 0.015), along = 0;
                for (int i = 0; i + 1 < src.Count; i++)
                {
                    var a = src[i]; var b = src[i + 1];
                    double len = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
                    int n = Math.Max(1, (int)Math.Ceiling(len / step));
                    double nx = -(b.Y - a.Y) / (len + 1e-9), ny = (b.X - a.X) / (len + 1e-9);
                    for (int j = 0; j < n; j++)
                    {
                        double t = j / (double)n, d = along + t * len;
                        double o = amp * (0.7 * Math.Sin(p1 + d * k1) + 0.3 * Math.Sin(p2 + d * k2));
                        outp.Add((a.X + (b.X - a.X) * t + nx * o, a.Y + (b.Y - a.Y) * t + ny * o));
                    }
                    along += len;
                }
                if (closed) outp.Add(outp[0]); else outp.Add(src[^1]);
                return outp;
            }

            // A tapered pen stroke with a little pressure, filled with the current color
            void Pen(IList<(double X, double Y)> pts, double w, double taper = 0.3, double press = 0.25)
            {
                int n = pts.Count; if (n < 2) return;
                var L = new double[n];
                for (int i = 1; i < n; i++) L[i] = L[i - 1] + Math.Sqrt(Math.Pow(pts[i].X - pts[i - 1].X, 2) + Math.Pow(pts[i].Y - pts[i - 1].Y, 2));
                double total = L[n - 1] + 1e-9, ph = Rn(0, 6);
                var left = new (double X, double Y)[n]; var right = new (double X, double Y)[n];
                for (int i = 0; i < n; i++)
                {
                    var a = pts[Math.Max(0, i - 1)]; var b = pts[Math.Min(n - 1, i + 1)];
                    double tx = b.X - a.X, ty = b.Y - a.Y, tl = Math.Sqrt(tx * tx + ty * ty) + 1e-9;
                    double nx = -ty / tl, ny = tx / tl, t = L[i] / total;
                    double tp = taper <= 0 ? 1 : Math.Max(0.25, Math.Pow(Math.Min(1, Math.Min(t, 1 - t) / taper), 0.6));
                    double width = Math.Max(0.55 * pix, w * (1 + press * Math.Sin(ph + t * 7)) * tp);
                    left[i] = (pts[i].X + nx * width / 2, pts[i].Y + ny * width / 2);
                    right[i] = (pts[i].X - nx * width / 2, pts[i].Y - ny * width / 2);
                }
                c.MoveTo(left[0].X, left[0].Y);
                for (int i = 1; i < n; i++) c.LineTo(left[i].X, left[i].Y);
                for (int i = n - 1; i >= 0; i--) c.LineTo(right[i].X, right[i].Y);
                c.ClosePath(); c.Fill();
            }

            void Line(double x0, double y0, double x1, double y1, double w, double amp = 0.004, double taper = 0.3)
                => Pen(Wobble(new[] { (x0, y0), (x1, y1) }, amp), w, taper);

            static void PathOf(Context c, IList<(double X, double Y)> pts)
            {
                c.MoveTo(pts[0].X, pts[0].Y);
                for (int i = 1; i < pts.Count; i++) c.LineTo(pts[i].X, pts[i].Y);
                c.ClosePath();
            }

            // A lumpy, scalloped outline (a crown of leaves, a bush, a cloud of steam)
            List<(double X, double Y)> Crown(double cx, double cy, double rx, double ry, int lumps, double depth, double flatBelow = 0.86)
            {
                var pts = new List<(double X, double Y)>();
                double ph = Rn(0, 6);
                var amp = new double[lumps]; for (int i = 0; i < lumps; i++) amp[i] = Rn(0.75, 1.25);
                const int N = 120;
                for (int i = 0; i < N; i++)
                {
                    double th = i / (double)N * Math.PI * 2;
                    double u = (th + ph) / (Math.PI * 2) * lumps; int li = ((int)Math.Floor(u) % lumps + lumps) % lumps;
                    double f = u - Math.Floor(u);
                    double sc = 1 - depth + depth * amp[li] * Math.Sqrt(Math.Sin(f * Math.PI));
                    double yr = Math.Sin(th) > 0 ? ry * flatBelow : ry;
                    pts.Add((cx + Math.Cos(th) * rx * sc, cy + Math.Sin(th) * yr * sc));
                }
                return pts;
            }

            // Hatch lines across whatever is clipped (its own random, so the number of lines, which follows the
            // pixel size, doesn't change the rest of the drawing)
            void Hatch(double x0, double y0, double x1, double y1, double angle, double gap, double w)
            {
                var hr = new Random(r.Next());
                if (look != 0) { Shade(); c.Paint(); return; }
                double dx = Math.Cos(angle), dy = Math.Sin(angle), len = Math.Max(x1 - x0, y1 - y0) * 1.8;
                double cx = (x0 + x1) / 2, cy = (y0 + y1) / 2;
                for (double o = -len / 2; o < len / 2; o += gap * (0.85 + 0.3 * hr.NextDouble()))
                {
                    double px = cx - dy * o, py = cy + dx * o;
                    double wob = gap * 0.12;
                    double a = len / 2;
                    c.MoveTo(px - dx * a, py - dy * a);
                    c.LineTo(px + dx * a * 0.3 + dy * wob, py + dy * a * 0.3 - dx * wob);
                    c.LineTo(px + dx * a, py + dy * a);
                    c.LineWidth = w; c.Stroke();
                }
            }

            // Draws something whose foot fades into the paper: fully drawn down to solidTo, gone at goneAt
            void FadeFoot(Action draw, double solidTo, double goneAt)
            {
                c.PushGroup();
                draw();
                c.PopGroupToSource();
                using var mask = new LinearGradient(0, solidTo, 0, goneAt);
                mask.AddColorStop(0, new Color(0, 0, 0, 1));
                mask.AddColorStop(1, new Color(0, 0, 0, 0));
                c.Mask(mask);
            }

            // A short shadow cast to the right along the ground
            void GroundShadow(double x, double reach)
            {
                Ink(0.75);
                Line(x + 0.03, 0.795, x + reach, 0.79, Thin(0.016), 0.002, 0.4);
                if (reach > 0.12) Line(x + 0.06, 0.815, x + reach * 0.7, 0.81, Thin(0.012), 0.002, 0.4);
            }

            // Shade the lower right of a shape (clip set by the caller): hatching from a curved edge
            void ShadeLowerRight(double cx, double cy, double rx, double ry, double gapK = 0.055)
            {
                c.Save();
                c.NewPath();
                c.MoveTo(cx - rx * 1.2, cy + ry * 0.25);
                c.CurveTo(cx - rx * 0.2, cy + ry * 0.15, cx + rx * 0.15, cy - ry * 0.3, cx + rx * 0.45, cy - ry * 1.2);
                c.LineTo(cx + rx * 2, cy - ry * 2); c.LineTo(cx + rx * 2, cy + ry * 2); c.LineTo(cx - rx * 1.2, cy + ry * 2); c.ClosePath();
                c.Clip();
                Ink(0.8);
                Hatch(cx - rx, cy - ry, cx + rx, cy + ry, -0.85, Gap(gapK), Thin(0.012));
                c.Restore();
            }

            // A few small leaf scallops inside a crown
            void LeafMarks(double cx, double cy, double rx, double ry, int count, double size)
            {
                if (look != 0) return;
                Ink(0.85);
                for (int i = 0; i < count; i++)
                {
                    double lx = cx + Rn(-0.45, 0.5) * rx, ly = cy + Rn(-0.35, 0.5) * ry, lr = size * Rn(0.8, 1.2);
                    var arc = new List<(double X, double Y)>();
                    for (int j = 0; j <= 8; j++) { double th = Math.PI * (0.1 + 0.8 * j / 8.0); arc.Add((lx + Math.Cos(th) * lr, ly + Math.Sin(th) * lr * 0.7)); }
                    Pen(arc, Thin(0.014), 0.4);
                }
            }

            // ------------------------------------------------------------ trees

            // A crown of leaves: paper fill, hatched on its shaded side, a few leaf marks, a wobbly outline
            void LeafyCrown(double cx, double cy, double rx, double ry, int lumps, double depth = 0.22, int marks = 3)
            {
                if (look != 0) { PaintedCrown(cx, cy, rx, ry, lumps, depth); return; }
                var crown = Wobble(Crown(cx, cy, rx, ry, lumps, depth), 0.004, true);
                PathOf(c, crown); Paper(); c.Fill();
                c.Save(); PathOf(c, crown); c.Clip();
                ShadeLowerRight(cx, cy, rx, ry);
                LeafMarks(cx, cy, rx, ry, marks, Math.Max(rx, ry) * 0.28);
                c.Restore();
                Ink(); Pen(crown, W(0.03), 0.05, 0.35);
            }

            void Trunk(double x, double top, double w, bool fork = true)
            {
                if (look != 0) { PaintedStem(new[] { (x, 0.795), (x + Rn(-0.01, 0.01), top) }, look == Storybook ? 0.06 : 0.04); return; }
                Ink();
                Pen(Wobble(new[] { (x, 0.795), (x + Rn(-0.01, 0.01), (0.795 + top) / 2), (x + Rn(-0.015, 0.015), top) }, 0.003), w, 0.15, 0.15);
                if (fork) Line(x, (0.795 + top) / 2 + 0.03, x + Rn(0.05, 0.09) * (r.Next(2) * 2 - 1), top + 0.02, w * 0.6);
            }

            void Tree(int v)
            {
                // crown (cx, cy, rx, ry, lumps) for the six round trees, matching the basic ones' sizes
                (double cx, double cy, double rx, double ry, int lumps) p = v switch
                {
                    0 => (0.5, 0.46, 0.21, 0.19, 7),
                    1 => (0.5, 0.45, 0.25, 0.2, 8),
                    2 => (0.51, 0.44, 0.23, 0.18, 7),
                    3 => (0.5, 0.42, 0.16, 0.25, 7),   // tall and narrow
                    4 => (0.5, 0.43, 0.26, 0.24, 9),
                    _ => (0.5, 0.55, 0.19, 0.14, 6),   // small and low
                };
                GroundShadow(0.5, 0.2);
                Trunk(0.5, p.cy + p.ry * 0.4, W(0.034));
                LeafyCrown(p.cx, p.cy, p.rx, p.ry, p.lumps);
            }

            void OakTree(int v)
            {
                double cy = v == 0 ? 0.42 : 0.4, rx = v == 0 ? 0.36 : 0.32, ry = v == 0 ? 0.2 : 0.22;
                GroundShadow(0.5, 0.26);
                if (look != 0) { PaintedStem(new[] { (0.5, 0.64), (0.34, cy + ry * 0.55) }, 0.04); PaintedStem(new[] { (0.5, 0.62), (0.67, cy + ry * 0.5) }, 0.036); PaintedStem(new[] { (0.49, 0.795), (0.5, 0.62), (0.5, cy + ry * 0.4) }, 0.08); LeafyCrown(0.5, cy, rx, ry, 10, 0.2, 4); return; }
                Ink();
                // a stout trunk splitting into spreading limbs under the crown
                Pen(Wobble(new[] { (0.49, 0.795), (0.5, 0.62), (0.5, cy + ry * 0.4) }, 0.003), W(0.06), 0.1, 0.1);
                Line(0.5, 0.64, 0.34, cy + ry * 0.55, W(0.034));
                Line(0.5, 0.62, 0.67, cy + ry * 0.5, W(0.03));
                LeafyCrown(0.5, cy, rx, ry, 10, 0.2, 4);
            }

            void PoplarTree()
            {
                GroundShadow(0.5, 0.16);
                Trunk(0.5, 0.62, W(0.03), false);
                var crown = Wobble(Crown(0.5, 0.4, 0.12, 0.31, 8, 0.15, 0.95), 0.003, true);
                PathOf(c, crown); Paper(); c.Fill();
                c.Save(); PathOf(c, crown); c.Clip();
                c.Rectangle(0.5, 0, 1, 1); c.Clip();
                Ink(0.8); Hatch(0.38, 0.08, 0.62, 0.72, -1.25, Gap(0.05), Thin(0.012));
                c.Restore();
                Ink(); Pen(crown, W(0.03), 0.05, 0.35);
                Ink(0.7); Line(0.5, 0.64, 0.5, 0.2, Thin(0.012), 0.003, 0.4);
            }

            // A birch: a slim pale trunk banded with black, and a light, airy crown drawn with short leaf strokes
            void BirchTree(int v)
            {
                GroundShadow(0.5, 0.18);
                // one trunk, or a clump of two: rising side by side from one base and parting higher up
                // (foot x, bend x, bend y, top x, top y, width share; see BirchAt)
                double[][] trunks = v == 0
                    ? new[] { new[] { 0.5, 0.5, 0.58, 0.5, 0.36, 1.0 } }
                    : new[] { new[] { 0.478, 0.47, 0.58, 0.45, 0.34, 1.0 }, new[] { 0.522, 0.54, 0.62, 0.6, 0.41, 0.9 } };
                var paths = new List<List<(double X, double Y)>>();
                foreach (double[] t in trunks)
                {
                    var points = new (double, double)[9];
                    for (int k = 0; k < points.Length; k++) points[k] = MapSymbols.BirchAt(t, k / 8.0);
                    paths.Add(Wobble(points, 0.002));
                }
                // outlines first, then the pale bark, so trunks touching at the foot read as one base with a dark seam
                Ink();
                for (int k = 0; k < trunks.Length; k++) Pen(paths[k], W(0.05 * trunks[k][5]), 0.05, 0.1);
                if (look != 0) Fill(238, 234, 222);
                Paper(look == 0 ? 1.04 : 1);
                for (int k = 0; k < trunks.Length; k++) Pen(paths[k], Math.Max(0.4 * pix, W(0.05 * trunks[k][5]) - 2 * W(0.012)), 0.05, 0.05);
                Ink();
                foreach (double[] t in trunks)
                {
                    for (double u = 0.2; u < 0.75; u += Rn(0.14, 0.2))
                    {
                        var (tx, y) = MapSymbols.BirchAt(t, u);
                        Line(tx - 0.018 * t[5], y, tx + 0.012 * t[5], y + 0.006, Thin(0.014), 0.001, 0.2);
                    }
                }
                double cx = v == 0 ? 0.5 : 0.52, cy = v == 0 ? 0.33 : 0.3, rx = v == 0 ? 0.19 : 0.23, ry = 0.17;
                var crown = Wobble(Crown(cx, cy, rx, ry, 9, 0.3), 0.004, true);
                PathOf(c, crown); Paper(); c.Fill();
                if (look != 0)
                {
                    Fill(look == Watercolor ? 176 : 172, look == Watercolor ? 178 : 184, look == Watercolor ? 104 : 74);
                    PaintedCrown(cx, cy, rx, ry, 9, 0.3); return;
                }
                // short, drooping leaf strokes instead of hatching: light and airy
                c.Save(); PathOf(c, crown); c.Clip();
                Ink(0.85);
                var lr = new Random(r.Next());
                int strokes = (int)(rx * ry * 900);
                for (int i = 0; i < strokes; i++)
                {
                    double a = lr.NextDouble() * Math.PI * 2, d = Math.Sqrt(lr.NextDouble());
                    double lx = cx + Math.Cos(a) * rx * d, ly = cy + Math.Sin(a) * ry * d;
                    if (lx - cx + (ly - cy) * 0.6 < -0.06 && lr.NextDouble() < 0.6) continue;   // fewer on the lit side
                    double len = 0.035 + 0.02 * lr.NextDouble();
                    c.MoveTo(lx, ly); c.LineTo(lx + len * 0.35, ly + len);
                    c.LineWidth = Thin(0.011); c.Stroke();
                }
                c.Restore();
                Ink(); Pen(crown, W(0.025), 0.08, 0.4);
            }

            void DeadTree()
            {
                GroundShadow(0.5, 0.18);
                Ink();
                Pen(Wobble(new[] { (0.49, 0.795), (0.51, 0.5), (0.5, 0.3), (0.48, 0.22) }, 0.004), W(0.045), 0.2);
                Line(0.51, 0.52, 0.66, 0.38, W(0.026));
                Line(0.64, 0.4, 0.68, 0.3, W(0.016));
                Line(0.5, 0.42, 0.35, 0.33, W(0.024));
                Line(0.4, 0.36, 0.36, 0.27, W(0.014));
                Line(0.6, 0.44, 0.56, 0.36, W(0.014));
                // a broken top
                Line(0.48, 0.22, 0.46, 0.25, W(0.02), 0.001, 0.1);
            }

            void ConiferTree(int v)
            {
                double top = new[] { 0.14, 0.2, 0.1, 0.18, 0.06 }[v], bottom = 0.68;
                double half = new[] { 0.17, 0.19, 0.15, 0.21, 0.13 }[v];
                int tiers = new[] { 4, 3, 4, 5, 5 }[v];
                var right = new List<(double X, double Y)> { (0.5, top) };
                for (int t = 1; t <= tiers; t++)
                {
                    double f = t / (double)tiers, ty = top + (bottom - top) * f;
                    double w = half * (0.32 + 0.68 * f) * Rn(0.88, 1.1);
                    right.Add((0.5 + w, ty + 0.02));                                // drooping tip
                    if (t < tiers) right.Add((0.5 + w * 0.42, ty - 0.022));         // step back in
                }
                var outline = new List<(double X, double Y)>(right);
                for (int i = right.Count - 1; i >= 1; i--) outline.Add((1 - right[i].X + Rn(-0.006, 0.006), right[i].Y + Rn(-0.006, 0.006)));
                var shape = Wobble(outline, 0.004, true);
                GroundShadow(0.5, 0.17);
                if (look != 0) PaintedStem(new[] { (0.5, 0.795), (0.5, bottom - 0.02) }, look == Storybook ? 0.055 : 0.035);
                else { Ink(); Line(0.5, 0.795, 0.5, bottom - 0.02, W(0.03), 0.002, 0.1); }
                PathOf(c, shape); Paper(); c.Fill();
                c.Save(); PathOf(c, shape); c.Clip(); c.Rectangle(0.5, 0, 1, 1); c.Clip();
                Ink(0.85); Hatch(0.5, top, 0.5 + half, bottom + 0.03, 1.2, Gap(0.045), Thin(0.012));
                c.Restore();
                // bough lines on the lit side
                Ink(0.85);
                for (int t = 1; t < tiers; t++)
                {
                    double f = t / (double)tiers, ty = top + (bottom - top) * f;
                    Line(0.5, ty - 0.04, 0.5 - half * 0.45 * f, ty - 0.005, Thin(0.012), 0.002, 0.4);
                }
                Ink(); Pen(shape, W(0.028), 0.04, 0.35);
                Ink(0.8); Line(0.5, top + 0.06, 0.5, bottom, Thin(0.012), 0.002, 0.3);
            }

            // ------------------------------------------------------------ mountains and hills

            void Range(int v, bool snowy)
            {
                switch (v)
                {
                    case 0: Peak(0.5, 0.16, 0.44, snowy, false); break;
                    case 1: Peak(0.46, 0.24, 0.42, snowy, false); break;
                    case 2: Peak(0.54, 0.1, 0.36, snowy, true); break;
                    case 3: Peak(0.5, 0.3, 0.46, snowy, false); break;
                    case 4: Peak(0.66, 0.3, 0.28, snowy, false); Peak(0.4, 0.14, 0.36, snowy, false); break;
                    case 5: Peak(0.32, 0.34, 0.26, snowy, false); Peak(0.58, 0.16, 0.36, snowy, false); break;
                    case 6: Peak(0.26, 0.42, 0.22, snowy, false); Peak(0.72, 0.36, 0.24, snowy, false); Peak(0.5, 0.18, 0.32, snowy, false); break;
                    default: Peak(0.62, 0.38, 0.26, snowy, false); Peak(0.44, 0.12, 0.34, snowy, true); break;
                }
            }

            // One peak: tip at (px, py), base along y 0.8 reaching about half each side. Ragged slopes, a ridge
            // down the front, strokes down the shaded face following the fall line, a few rock ticks on the lit
            // face, a heavier line on the shaded side; the foot fades into the paper.
            void Peak(double px, double py, double half, bool snowy, bool craggy)
            {
                double h = 0.8 - py, halfL = half * Rn(0.92, 1.05), halfR = half * Rn(0.95, 1.08);
                int kinks = craggy ? 4 : 3;
                var left = new List<(double X, double Y)> { (px - halfL, 0.8) };
                for (int k = 1; k < kinks; k++)
                {
                    double f = k / (double)kinks;
                    left.Add((px - halfL + halfL * f + Rn(-0.03, 0.03) * half * 2, 0.8 - h * Math.Pow(f, 1.1) + Rn(-0.04, 0.02) * h * (craggy ? 2 : 1)));
                }
                left.Add((px, py));
                var right = new List<(double X, double Y)> { (px, py) };
                for (int k = 1; k < kinks; k++)
                {
                    double f = k / (double)kinks;
                    right.Add((px + halfR * f + Rn(-0.03, 0.03) * half * 2, py + h * Math.Pow(f, 0.85) + Rn(-0.02, 0.04) * h * (craggy ? 2 : 1)));
                }
                right.Add((px + halfR, 0.8));
                var lw = Wobble(left, 0.004); var rw = Wobble(right, 0.004);
                var body = new List<(double X, double Y)>(lw); body.AddRange(rw);
                var ridge = Wobble(new[] { (px, py), (px + half * 0.08, py + h * 0.3), (px - half * 0.04, py + h * 0.55), (px + half * 0.12, py + h * 0.82) }, 0.003);
                var face = new List<(double X, double Y)>(ridge); for (int i = rw.Count - 1; i >= 0; i--) face.Add(rw[i]);
                double w = W(0.022);
                FadeFoot(() =>
                {
                    PathOf(c, body); Paper(); c.Fill();
                    // the shaded face: strokes down from the ridge, following the slope
                    c.Save(); PathOf(c, face); c.Clip();
                    if (look != 0) { Shade(); c.Paint(); }
                    Ink(look == 0 ? 0.85 : 0.6);
                    var sr = new Random(r.Next());
                    double gap = (look == 0 ? Gap(0.034) : 0.2) / h;
                    for (double t = look == Watercolor ? 2 : gap * 0.6; t < 0.97; t += gap * (0.75 + 0.5 * sr.NextDouble()))
                    {
                        int i = (int)(t * (ridge.Count - 1));
                        var a = ridge[i];
                        double len = h * (0.25 + 0.45 * sr.NextDouble()) * (1 - t * 0.45);
                        c.MoveTo(a.X - 0.005, a.Y);
                        c.CurveTo(a.X + len * 0.2, a.Y + len * 0.4, a.X + len * 0.4, a.Y + len * 0.75, a.X + len * 0.5, a.Y + len);
                        c.LineWidth = Thin(0.012); c.Stroke();
                    }
                    c.Restore();
                    // rock ticks on the lit face
                    Ink(0.8);
                    int ticks = craggy ? 4 : 2 + r.Next(2);
                    for (int i = 0; i < ticks; i++)
                    {
                        double ty = py + h * Rn(0.25, 0.65), tx = px - (ty - py) / h * halfL * Rn(0.25, 0.6);
                        Line(tx, ty, tx - half * 0.12, ty + h * 0.1, Thin(0.012), 0.002, 0.4);
                    }
                    if (snowy)
                    {
                        double sl = 0.38;
                        var lp = lw[(int)((1 - sl) * (lw.Count - 1))]; var rp = rw[(int)(sl * (rw.Count - 1))];
                        var cap = new List<(double X, double Y)> { (px, py) };
                        cap.AddRange(lw.Skip((int)((1 - sl) * (lw.Count - 1))).Take(lw.Count));
                        int teeth = 5;
                        var edge = new List<(double X, double Y)>();
                        for (int k = 0; k <= teeth; k++)
                        {
                            double f = 1 - k / (double)teeth;
                            edge.Add((lp.X + (rp.X - lp.X) * (1 - f), lp.Y + (rp.Y - lp.Y) * (1 - f) + (k % 2 == 1 ? h * 0.1 : 0) + Rn(-0.01, 0.02) * h));
                        }
                        var capShape = new List<(double X, double Y)>(lw.Skip((int)((1 - sl) * (lw.Count - 1))));
                        capShape.AddRange(rw.Take((int)(sl * (rw.Count - 1)) + 1));
                        for (int k = edge.Count - 1; k >= 0; k--) capShape.Add(edge[k]);
                        PathOf(c, capShape); Fill(250, 247, 238); Rgb(250, 247, 238); c.Fill();
                        // the snow's shaded side: lighter hatching
                        c.Save(); PathOf(c, capShape); c.Clip(); PathOf(c, face); c.Clip();
                        Ink(0.45); Hatch(px - half, py, px + half, py + h * 0.5, 1.1, Gap(0.04), Thin(0.009));
                        c.Restore();
                        if (look != 0) PickColor(index);
                        Ink(0.75);
                        var edgeW = Wobble(edge.AsEnumerable().Reverse().ToList(), 0.003);
                        Pen(edgeW, Thin(0.012), 0.3);
                    }
                    Ink();
                    Pen(lw, w, 0.25, 0.3);
                    Pen(rw, w * 1.5, 0.25, 0.3);
                    Ink(0.9); Pen(ridge, w * 0.7, 0.3);
                }, py + h * 0.72, 0.8);
            }

            void Hills(int v)
            {
                if (v == 3) { OneHill(0.64, 0.58, 0.26); OneHill(0.4, 0.52, 0.3); return; }
                OneHill(new[] { 0.5, 0.48, 0.54 }[v], new[] { 0.5, 0.58, 0.44 }[v], new[] { 0.42, 0.4, 0.34 }[v]);
            }

            void OneHill(double cx, double top, double half)
            {
                double h = 0.8 - top, topX = cx + Rn(-0.04, 0.04);
                var arc = new List<(double X, double Y)>();
                for (int i = 0; i <= 24; i++)
                {
                    double f = i / 24.0, x = cx - half + 2 * half * f, u = (x - topX) / half;
                    arc.Add((x, 0.8 - h * Math.Max(0, 1 - u * u) * (1 + 0.06 * Math.Sin(f * 9 + index))));
                }
                var aw = Wobble(arc, 0.003);
                FadeFoot(() =>
                {
                    PathOf(c, aw); Paper(); c.Fill();
                    // short strokes down the right flank, following its curve
                    if (look != 0) PaintedFlank(aw, topX, h);
                    Ink(look == 0 ? 0.85 : 0.6);
                    var sr = new Random(r.Next());
                    int n = look == Watercolor ? 0 : look == Storybook ? 4 : Math.Max(3, (int)(half / Gap(0.032)));
                    for (int i = 0; i < n; i++)
                    {
                        double f = 0.55 + 0.4 * i / n; var p = aw[(int)(f * (aw.Count - 1))];
                        double len = h * (0.3 + 0.3 * sr.NextDouble());
                        c.MoveTo(p.X - 0.004, p.Y + 0.006); c.CurveTo(p.X, p.Y + len * 0.4, p.X + 0.01, p.Y + len * 0.7, p.X + 0.02, p.Y + len);
                        c.LineWidth = Thin(0.012); c.Stroke();
                    }
                    Ink(); Pen(aw, W(0.026), 0.35, 0.3);
                }, top + h * 0.45, 0.8);
            }

            void Crag(int v)
            {
                switch (v)
                {
                    case 0: Peak(0.5, 0.1, 0.2, false, true); break;
                    case 1: RoundCrag(0.5, 0.18, 0.24); break;
                    case 2: RoundCrag(0.5, 0.28, 0.3); break;
                    case 3: Peak(0.47, 0.12, 0.22, false, false); break;
                    default: RoundCrag(0.53, 0.2, 0.26); break;
                }
            }

            // A crag with a rounded top: a dome on steep, ribbed sides, hatched on the right
            void RoundCrag(double px, double topY, double half)
            {
                double h = 0.8 - topY, round = half * 0.42;
                var outline = new List<(double X, double Y)>();
                for (int i = 0; i <= 30; i++)
                {
                    double t = i / 30.0, th = Math.PI * (1 - t);
                    double x = px + Math.Cos(th) * round, y = topY + round * 0.8 - Math.Sin(th) * round * 0.8;
                    outline.Add((x, y));
                }
                var shape = new List<(double X, double Y)> { (px - half, 0.8), (px - round * 1.1, topY + h * 0.45) };
                shape.AddRange(outline);
                shape.Add((px + round * 1.15, topY + h * 0.45)); shape.Add((px + half, 0.8));
                var sw = Wobble(shape, 0.004);
                FadeFoot(() =>
                {
                    PathOf(c, sw); Paper(); c.Fill();
                    c.Save(); PathOf(c, sw); c.Clip(); c.Rectangle(px + round * 0.15, 0, 1, 1); c.Clip();
                    if (look != 0) { Shade(); c.Paint(); }
                    Ink(0.85);
                    var sr = new Random(r.Next());
                    for (double x = look != 0 ? 9 : px + round * 0.2; x < px + half; x += Gap(0.03) * (0.8 + 0.4 * sr.NextDouble()))
                    {
                        c.MoveTo(x, topY); c.CurveTo(x + 0.01, topY + h * 0.4, x + 0.02, topY + h * 0.7, x + 0.05, 0.8);
                        c.LineWidth = Thin(0.012); c.Stroke();
                    }
                    c.Restore();
                    Ink(0.8);
                    Line(px - round * 0.4, topY + h * 0.3, px - round * 0.55, topY + h * 0.6, Thin(0.012), 0.003, 0.4);
                    Ink(); Pen(sw, W(0.026), 0.2, 0.3);
                }, topY + h * 0.7, 0.8);
            }

            // ------------------------------------------------------------ small things

            void Tufts(int v)
            {
                switch (v)
                {
                    case 0: Clump(0.5, 0.79, 0.5, 5); break;
                    case 1: Clump(0.36, 0.79, 0.44, 4); Clump(0.66, 0.8, 0.34, 3); break;
                    case 2: Clump(0.26, 0.8, 0.32, 3); Clump(0.5, 0.78, 0.48, 5); Clump(0.75, 0.8, 0.3, 3); break;
                    case 3: Clump(0.5, 0.79, 0.58, 4); break;
                    default: Clump(0.38, 0.79, 0.38, 4); Clump(0.63, 0.79, 0.44, 4); break;
                }
            }

            // Blades of grass as quick, tapered pen strokes fanning from a point, one or two bent over
            void Clump(double x, double y, double height, int blades)
            {
                for (int b = 0; b < blades; b++)
                {
                    if (look == 0) Ink(0.95); else Paper(b % 2 == 0 ? 1 : 0.84);
                    double t = blades == 1 ? 0 : b / (blades - 1.0) * 2 - 1;
                    double ang = t * 0.7 + Rn(-0.12, 0.12);
                    double len = height * (1 - 0.35 * Math.Abs(t)) * Rn(0.85, 1.1);
                    double bend = (Math.Abs(t) > 0.5 && r.NextDouble() < 0.5 ? 0.6 : 0.2) * Math.Sign(t == 0 ? Rn(-1, 1) : t);
                    var pts = new List<(double X, double Y)>();
                    for (int j = 0; j <= 8; j++)
                    {
                        double s = j / 8.0, a = ang + bend * s * s;
                        pts.Add((x + Math.Sin(a) * len * s, y - Math.Cos(a) * len * s));
                    }
                    // thick at the root, sharp at the tip
                    Pen(pts, W(0.034), 0.0, 0.0);
                }
                Ink(0.6); Line(x - height * 0.35, y + 0.008, x + height * 0.4, y + 0.004, Thin(0.01), 0.002, 0.4);
            }

            void Dunes(int v)
            {
                if (v == 3) { OneDune(0.04, 0.62, 0.56, 0.55); OneDune(0.42, 0.96, 0.62, 0.5); return; }
                OneDune(0.1, 0.9, new[] { 0.56, 0.62, 0.6 }[v], new[] { 0.6, 0.62, 0.4 }[v]);
            }

            // A dune: a long windward slope up to a sharp crest, the steep lee side stippled
            void OneDune(double l, double rr, double crest, double crestAt)
            {
                double w = rr - l, cx = l + w * crestAt;
                var line = Wobble(new[] { (l, 0.79), (l + w * 0.3, crest + (0.79 - crest) * 0.45), (cx, crest), (cx + w * 0.1, crest + 0.05), (rr, 0.79) }, 0.003);
                var lee = new List<(double X, double Y)> { (cx, crest), (cx + w * 0.1, crest + 0.05), (rr, 0.79), (cx + 0.02, 0.79) };
                FadeFoot(() =>
                {
                    PathOf(c, line); Paper(); c.Fill();
                    c.Save(); PathOf(c, lee); c.Clip();
                    if (look != 0) { Shade(); c.Paint(); }
                    Ink(0.8);
                    var sr = new Random(r.Next());
                    double dot = Thin(0.009);
                    int dots = look != 0 ? 0 : (int)(w * (0.79 - crest) * 1400);
                    for (int i = 0; i < dots; i++)
                    {
                        double px = cx + sr.NextDouble() * (rr - cx), py = crest + sr.NextDouble() * (0.79 - crest);
                        c.Arc(px, py, dot, 0, Math.PI * 2); c.Fill();
                    }
                    c.Restore();
                    Ink(); Pen(line.Take((int)(line.Count * 0.8)).ToList(), W(0.024), 0.3, 0.3);
                    Ink(0.75);
                    Line(l + w * 0.2, 0.76 - (0.79 - crest) * 0.15, l + w * 0.4, 0.75 - (0.79 - crest) * 0.3, Thin(0.01), 0.003, 0.4);
                }, crest + (0.78 - crest) * 0.5, 0.8);
            }

            void Waves(int v)
            {
                if (look == 0) Rgb(70, 86, 90, 0.9); else if (look == Watercolor) Rgb(78, 122, 148, 0.8); else Rgb(38, 92, 140);
                int n = v == 0 ? 2 : 3;
                for (int k = 0; k < n; k++)
                {
                    double x = 0.2 + k * 0.21, y = 0.74 + (k % 2) * 0.03;
                    var pts = new List<(double X, double Y)>();
                    for (int j = 0; j <= 10; j++) { double t = j / 10.0; pts.Add((x + t * 0.2, y - Math.Sin(t * Math.PI) * 0.06)); }
                    Pen(Wobble(pts, 0.002), W(0.022), 0.4);
                }
            }

            void BushShape(int v)
            {
                double cx = v == 0 ? 0.5 : 0.52, cy = v == 0 ? 0.66 : 0.68, rx = v == 0 ? 0.2 : 0.17, ry = v == 0 ? 0.13 : 0.11;
                GroundShadow(cx, 0.17);
                if (look != 0) { PaintedCrown(cx, cy, rx, ry, 6 + v, 0.32, 0.7); return; }
                var shape = Wobble(Crown(cx, cy, rx, ry, 6 + v, 0.32, 0.7), 0.003, true);
                PathOf(c, shape); Paper(); c.Fill();
                c.Save(); PathOf(c, shape); c.Clip(); ShadeLowerRight(cx, cy, rx, ry, 0.05); c.Restore();
                Ink(); Pen(shape, W(0.028), 0.08, 0.35);
            }

            void Stones(int v)
            {
                double[][] stones = v switch
                {
                    0 => new[] { new[] { 0.38, 0.78, 0.2, 0.2 }, new[] { 0.66, 0.79, 0.14, 0.13 } },
                    1 => new[] { new[] { 0.28, 0.79, 0.13, 0.12 }, new[] { 0.5, 0.77, 0.18, 0.2 }, new[] { 0.73, 0.79, 0.1, 0.09 } },
                    2 => new[] { new[] { 0.5, 0.79, 0.27, 0.3 } },
                    3 => new[] { new[] { 0.42, 0.79, 0.3, 0.13 }, new[] { 0.7, 0.8, 0.12, 0.08 } },
                    _ => new[] { new[] { 0.46, 0.79, 0.1, 0.42 }, new[] { 0.62, 0.8, 0.08, 0.26 } },
                };
                GroundShadow(0.5, 0.3);
                foreach (var st in stones)
                {
                    double x = st[0], y = st[1], w = st[2], h = st[3];
                    var b = Wobble(new[] { (x - w, y), (x - w * Rn(0.7, 0.85), y - h * Rn(0.65, 0.85)), (x - w * Rn(0.0, 0.2), y - h),
                        (x + w * Rn(0.45, 0.7), y - h * Rn(0.7, 0.9)), (x + w, y) }, 0.003);
                    PathOf(c, b); Paper(0.98); c.Fill();
                    c.Save(); PathOf(c, b); c.Clip();
                    c.MoveTo(x + w * 0.1, y - h * 1.2); c.LineTo(x + w * 2, y - h * 1.2); c.LineTo(x + w * 2, y + 0.1); c.LineTo(x - w * 0.2, y + 0.1); c.ClosePath(); c.Clip();
                    Ink(0.8); Hatch(x - w, y - h, x + w, y, 1.0, Gap(0.04), Thin(0.011));
                    c.Restore();
                    Ink(); Pen(b, W(0.026), 0.15, 0.3);
                    if (v == 3)
                    {
                        // the outcrop's layers
                        Ink(0.8);
                        for (int k = 1; k <= 2; k++) Line(x - w * 0.8, y - h * k * 0.33, x + w * 0.7, y - h * k * 0.3, Thin(0.011), 0.002, 0.4);
                    }
                    else if (h > 0.18)
                    {
                        // a crack
                        Ink(0.85);
                        Pen(Wobble(new[] { (x - w * 0.1, y - h * 0.9), (x + w * 0.05, y - h * 0.55), (x - w * 0.05, y - h * 0.3) }, 0.002), Thin(0.012), 0.3);
                    }
                }
            }

            // ------------------------------------------------------------ warm lands

            void JungleGiant(int v)
            {
                GroundShadow(0.5, 0.24);
                if (look != 0) { PaintedStem(new[] { (0.5, 0.6), (0.41, 0.5) }, 0.035); PaintedStem(new[] { (0.5, 0.795), (0.51, 0.6), (0.5, 0.46) }, 0.06); }
                else
                {
                    Ink();
                    Pen(Wobble(new[] { (0.5, 0.795), (0.51, 0.6), (0.5, 0.46) }, 0.003), W(0.04), 0.1, 0.1);
                    Line(0.5, 0.6, 0.41, 0.5, W(0.022));
                }
                double cy = v == 1 ? 0.36 : 0.38, rx = v == 2 ? 0.3 : 0.27, ry = 0.13;
                var crown = Wobble(Crown(0.5, cy, rx, ry, 9, 0.3, 0.6), 0.004, true);
                PathOf(c, crown); Paper(); c.Fill();
                c.Save(); PathOf(c, crown); c.Clip();
                c.Rectangle(0, cy + ry * 0.1, 1, 1); c.Clip();
                Ink(0.8); Hatch(0.5 - rx, cy, 0.5 + rx, cy + ry, 0.15, Gap(0.035), Thin(0.012));
                c.Restore();
                c.Save(); PathOf(c, crown); c.Clip(); LeafMarks(0.5, cy - 0.02, rx, ry * 0.7, 4, 0.04); c.Restore();
                Ink(); Pen(crown, W(0.028), 0.05, 0.35);
                // vines hanging from the canopy, with a few leaves
                if (look == 0) Ink(0.9); else Paper(0.62);
                double[] vines = v == 1 ? new[] { 0.32, 0.45, 0.64 } : new[] { 0.28, 0.4, 0.6, 0.71 };
                foreach (double x in vines)
                {
                    double y = cy + ry * 0.7, len = Rn(0.1, 0.18);
                    var vine = new List<(double X, double Y)>();
                    for (int j = 0; j <= 8; j++) { double t = j / 8.0; vine.Add((x + Math.Sin(t * 6 + x * 20) * 0.012, y + len * t)); }
                    Pen(vine, Thin(0.012), 0.2);
                    for (int j = 1; j <= 2; j++) { var p = vine[j * 3]; c.Arc(p.X + 0.012 * (j % 2 == 0 ? 1 : -1), p.Y, Thin(0.012) * 1.2, 0, Math.PI * 2); c.Fill(); }
                }
            }

            void TreeFern(int v)
            {
                double lean = v == 0 ? 0.06 : -0.05, topX = 0.5 + lean, topY = v == 0 ? 0.3 : 0.36;
                GroundShadow(0.5, 0.18);
                var trunk = new List<(double X, double Y)>();
                for (int j = 0; j <= 10; j++) { double t = j / 10.0; trunk.Add((0.5 + lean * t * t, 0.795 - (0.795 - topY) * t)); }
                Ink(); Pen(trunk, W(0.04), 0.1, 0.1);
                if (look != 0) Fill(124, 92, 62);
                Paper(); Pen(trunk, Math.Max(0.3 * pix, W(0.04) - 2 * W(0.011)), 0.1, 0.05);
                Ink();
                for (int j = 2; j < 10; j += 2) { var p = trunk[j]; Line(p.X - 0.015, p.Y, p.X + 0.015, p.Y - 0.004, Thin(0.01), 0.001, 0.2); }
                if (look != 0) PickColor(index);
                int fronds = v == 0 ? 7 : 6;
                for (int f = 0; f < fronds; f++)
                {
                    double a = Math.PI * (1.05 + 0.9 * f / (fronds - 1)) + (v == 0 ? 0.05 : -0.05);
                    double len = 0.22 + 0.04 * ((f * 5 + v) % 3);
                    var frond = new List<(double X, double Y)>();
                    for (int j = 0; j <= 10; j++)
                    {
                        double t = j / 10.0;
                        frond.Add((topX + Math.Cos(a) * len * t, topY + Math.Sin(a) * len * t * 0.55 - 0.05 * Math.Sin(t * Math.PI) + 0.1 * Math.Abs(Math.Cos(a)) * t * t));
                    }
                    if (look == Storybook) { Ink(); Pen(frond, W(0.05), 0.2, 0.2); }
                    if (look == 0) Ink(); else Paper(f % 2 == 0 ? 1 : 0.82);
                    Pen(frond, look == 0 ? W(0.02) : W(0.032), 0.2, 0.2);
                    // leaflets along it
                    if (look == 0) Ink(0.85);
                    for (int j = 2; j < 10; j++)
                    {
                        var p = frond[j]; var q = frond[j + 1];
                        double dx = q.X - p.X, dy = q.Y - p.Y, dl = Math.Sqrt(dx * dx + dy * dy) + 1e-9, ll = 0.03 * (1 - j / 12.0);
                        double nx = -dy / dl, ny = dx / dl;
                        c.MoveTo(p.X, p.Y); c.LineTo(p.X + nx * ll + dx * 0.4, p.Y + ny * ll + 0.01);
                        c.MoveTo(p.X, p.Y); c.LineTo(p.X - nx * ll + dx * 0.4, p.Y - ny * ll + 0.01);
                        c.LineWidth = Thin(look == 0 ? 0.009 : 0.018); c.Stroke();
                    }
                }
            }

            void BambooClump()
            {
                GroundShadow(0.5, 0.2);
                double[][] stalks = { new[] { 0.32, 0.24, -0.05 }, new[] { 0.5, 0.12, 0 }, new[] { 0.68, 0.2, 0.05 } };
                foreach (var st in stalks)
                {
                    double x = st[0], top = st[1], lean = st[2];
                    double X(double y) => x + lean * (0.8 - y) / (0.8 - top);
                    var cane = Wobble(new[] { (x, 0.795), (X(top), top) }, 0.002);
                    Ink(); Pen(cane, W(0.04), 0.1, 0.1);
                    Paper(); Pen(cane, Math.Max(0.3 * pix, W(0.04) - 2 * W(0.011)), 0.1, 0.05);
                    Ink();
                    for (double y = top + 0.12; y < 0.75; y += 0.13) Line(X(y) - 0.022, y, X(y) + 0.022, y - 0.004, Thin(0.012), 0.001, 0.1);
                    // a spray of slim leaves off the upper nodes
                    if (look != 0) Paper(0.78);
                    double[][] blades = { new[] { 0.0, 1, 0.18 }, new[] { 0.02, -1, 0.16 }, new[] { 0.12, 1, 0.15 }, new[] { 0.15, -1, 0.16 } };
                    foreach (var bl in blades)
                    {
                        double y = top + 0.03 + bl[0], d = bl[1] * (lean < 0 ? -1 : 1), len = bl[2], bx = X(y);
                        var leaf = new List<(double X, double Y)>();
                        for (int j = 0; j <= 6; j++) { double t = j / 6.0; leaf.Add((bx + d * len * t, y - 0.03 * Math.Sin(t * Math.PI) + len * 0.5 * t * t)); }
                        Pen(leaf, W(0.026), 0.45, 0.1);
                    }
                }
            }

            void AcaciaTree(int v)
            {
                double top = v == 0 ? 0.3 : 0.38, half = v == 0 ? 0.36 : 0.3;
                GroundShadow(0.5, 0.26);
                if (look != 0) { PaintedStem(new[] { (0.5, 0.6), (0.62, top + 0.07) }, 0.035); PaintedStem(new[] { (0.5, 0.795), (0.5, 0.6), (0.39, top + 0.08) }, 0.045); }
                else
                {
                    Ink();
                    Pen(Wobble(new[] { (0.5, 0.795), (0.5, 0.6), (0.39, top + 0.08) }, 0.003), W(0.03), 0.1);
                    Line(0.5, 0.6, 0.62, top + 0.07, W(0.026));
                    Line(0.44, 0.5, 0.48, top + 0.08, W(0.016));
                }
                // a flat-bottomed, lumpy-topped crown
                var crown = new List<(double X, double Y)>();
                var lr = new Random(r.Next());
                for (int i = 0; i <= 30; i++)
                {
                    double t = i / 30.0, x = 0.5 - half + 2 * half * t;
                    crown.Add((x, top - 0.06 * Math.Sin(t * Math.PI) * (0.75 + 0.5 * lr.NextDouble()) + 0.015 * Math.Sin(t * 23)));
                }
                crown.Add((0.5 + half + 0.015, top + 0.07));
                for (int i = 30; i >= 0; i--) { double t = i / 30.0; crown.Add((0.5 - half + 2 * half * t, top + 0.08 + 0.012 * Math.Sin(t * 17))); }
                var cw = Wobble(crown, 0.003, true);
                PathOf(c, cw); Paper(); c.Fill();
                c.Save(); PathOf(c, cw); c.Clip();
                c.Rectangle(0, top + 0.03, 1, 1); c.Clip();
                Ink(0.85); Hatch(0.5 - half, top, 0.5 + half, top + 0.1, 0.1, Gap(0.03), Thin(0.012));
                c.Restore();
                Ink(); Pen(cw, W(0.026), 0.05, 0.35);
            }

            void SaguaroCactus(int v)
            {
                GroundShadow(0.5, 0.18);
                // the trunk and arms as thick rounded strokes: all ink first, then all paper, so they join as one outline
                double tw = 0.13, aw = 0.08;
                var parts = new List<(List<(double X, double Y)> Pts, double W)> { (Wobble(new[] { (0.5, 0.8), (0.5, 0.2) }, 0.002), tw) };
                void Arm(double side, double fromY, double upTo, double reach)
                {
                    double ax = 0.5 + side * reach;
                    var pts = new List<(double X, double Y)>();
                    for (int j = 0; j <= 6; j++) { double t = j / 6.0; pts.Add((0.5 + (ax - 0.5) * Math.Sin(t * Math.PI / 2), fromY - 0.05 * (1 - Math.Cos(t * Math.PI / 2)))); }
                    pts.Add((ax, fromY - 0.09)); pts.Add((ax, upTo));
                    parts.Add((Wobble(pts, 0.002), aw));
                }
                Arm(-1, v == 0 ? 0.56 : 0.5, v == 0 ? 0.32 : 0.28, 0.17);
                if (v == 0) Arm(1, 0.46, 0.26, 0.16);
                void Stroke(List<(double X, double Y)> pts, double w)
                {
                    c.MoveTo(pts[0].X, pts[0].Y); for (int i = 1; i < pts.Count; i++) c.LineTo(pts[i].X, pts[i].Y);
                    c.LineWidth = w; c.LineCap = LineCap.Round; c.LineJoin = LineJoin.Round; c.Stroke();
                }
                double ow = W(0.024);
                Ink(); foreach (var p in parts) Stroke(p.Pts, p.W + 2 * ow);
                Paper(); foreach (var p in parts) Stroke(p.Pts, p.W);
                // a rib down the middle of each part, and shading along its right side
                foreach (var p in parts)
                {
                    var pts = p.Pts;
                    var rib = new List<(double X, double Y)>(); var shade = new List<(double X, double Y)>();
                    for (int i = 0; i < pts.Count; i++)
                    {
                        var a = pts[Math.Max(0, i - 1)]; var b = pts[Math.Min(pts.Count - 1, i + 1)];
                        double dx = b.X - a.X, dy = b.Y - a.Y, l = Math.Sqrt(dx * dx + dy * dy) + 1e-9;
                        double nx = dy / l, ny = -dx / l;              // to the right of a stroke going up
                        if (nx < 0) { nx = -nx; ny = -ny; }
                        rib.Add((pts[i].X - nx * p.W * 0.08, pts[i].Y - ny * p.W * 0.08));
                        shade.Add((pts[i].X + nx * p.W * 0.27, pts[i].Y + ny * p.W * 0.27));
                    }
                    Ink(0.75); Pen(rib.Skip(1).ToList(), Thin(0.01), 0.3, 0.1);
                    if (look == 0) Ink(0.6); else Shade();
                    Pen(shade, p.W * 0.32, 0.2, 0.15);
                }
            }

            void Barrel()
            {
                GroundShadow(0.5, 0.18);
                void Body() { c.Save(); c.Translate(0.5, 0.66); c.Scale(0.17, 0.14); c.Arc(0, 0, 1, 0, 2 * Math.PI); c.Restore(); }
                Body(); Paper(); c.Fill();
                c.Save(); Body(); c.Clip();
                Ink(0.8);
                for (int k = -1; k <= 1; k++) { c.MoveTo(0.5 + k * 0.07, 0.52); c.CurveTo(0.5 + k * 0.11, 0.62, 0.5 + k * 0.11, 0.72, 0.5 + k * 0.07, 0.8); }
                c.LineWidth = Thin(0.011); c.Stroke();
                c.Rectangle(0.55, 0, 1, 1); c.Clip(); Hatch(0.5, 0.5, 0.7, 0.8, 1.2, Gap(0.03), Thin(0.011));
                c.Restore();
                Body(); Ink(); c.LineWidth = W(0.026); c.Stroke();
                if (look != 0) Fill(226, 104, 120);
                var flower = Wobble(Crown(0.5, 0.515, 0.04, 0.03, 5, 0.4), 0.002, true);
                PathOf(c, flower); Paper(1.05); c.FillPreserve(); Ink(); c.LineWidth = Thin(0.012); c.Stroke();
            }

            void Skulls(int v)
            {
                c.LineWidth = W(0.022);
                if (v == 0)
                {
                    c.MoveTo(0.4, 0.52); c.CurveTo(0.28, 0.5, 0.2, 0.44, 0.18, 0.34); c.CurveTo(0.24, 0.42, 0.32, 0.46, 0.42, 0.47); c.ClosePath();
                    c.MoveTo(0.6, 0.52); c.CurveTo(0.72, 0.5, 0.8, 0.44, 0.82, 0.34); c.CurveTo(0.76, 0.42, 0.68, 0.46, 0.58, 0.47); c.ClosePath();
                    Paper(1.02); c.FillPreserve(); Ink(); c.Stroke();
                    void Head() { c.MoveTo(0.4, 0.46); c.CurveTo(0.44, 0.43, 0.56, 0.43, 0.6, 0.46); c.CurveTo(0.62, 0.56, 0.56, 0.7, 0.53, 0.78); c.LineTo(0.47, 0.78); c.CurveTo(0.44, 0.7, 0.38, 0.56, 0.4, 0.46); c.ClosePath(); }
                    Head(); Paper(1.05); c.Fill();
                    c.Save(); Head(); c.Clip(); c.Rectangle(0.53, 0, 1, 1); c.Clip(); Ink(0.7); Hatch(0.45, 0.4, 0.65, 0.8, 1.2, Gap(0.028), Thin(0.01)); c.Restore();
                    Head(); Ink(); c.LineWidth = W(0.024); c.Stroke();
                    Ink();
                    c.Arc(0.45, 0.53, 0.022, 0, 2 * Math.PI); c.Fill();
                    c.Arc(0.55, 0.53, 0.022, 0, 2 * Math.PI); c.Fill();
                    c.Arc(0.485, 0.73, 0.01, 0, 2 * Math.PI); c.Fill();
                    c.Arc(0.515, 0.73, 0.01, 0, 2 * Math.PI); c.Fill();
                }
                else
                {
                    GroundShadow(0.5, 0.3);
                    void Skull() { c.MoveTo(0.3, 0.72); c.CurveTo(0.28, 0.6, 0.38, 0.56, 0.48, 0.6); c.CurveTo(0.56, 0.64, 0.62, 0.7, 0.6, 0.78); c.LineTo(0.32, 0.79); c.ClosePath(); }
                    Skull(); Paper(1.05); c.Fill();
                    c.Save(); Skull(); c.Clip(); c.Rectangle(0.46, 0.66, 1, 1); c.Clip(); Ink(0.7); Hatch(0.3, 0.6, 0.62, 0.8, 1.1, Gap(0.028), Thin(0.01)); c.Restore();
                    Skull(); Ink(); c.LineWidth = W(0.024); c.Stroke();
                    c.Arc(0.42, 0.67, 0.022, 0, 2 * Math.PI); c.Fill();
                    foreach (var b in new[] { new[] { 0.62, 0.79, 0.84, 0.73 }, new[] { 0.68, 0.66, 0.86, 0.7 }, new[] { 0.46, 0.6, 0.7, 0.48 } })
                    {
                        var bone = Wobble(new[] { (b[0], b[1]), (b[2], b[3]) }, 0.002);
                        Ink(); Pen(bone, W(0.05), 0.0, 0.1);
                        Paper(1.05); Pen(bone, Math.Max(0.3 * pix, W(0.05) - 2 * W(0.012)), 0.0, 0.05);
                        Ink(); foreach (var e in new[] { (b[0], b[1]), (b[2], b[3]) }) { c.Arc(e.Item1, e.Item2, W(0.03), 0, Math.PI * 2); c.LineWidth = Thin(0.012); c.Stroke(); }
                    }
                }
            }

            // ------------------------------------------------------------ hot springs

            // A pool: rings of mats around it drawn as dotted and dashed ink rings, the water pale with ripples
            void Pool(double cx, double cy, double rx, double ry)
            {
                void Ellipse(double sx, double sy) { c.Save(); c.Translate(cx, cy); c.Scale(rx * sx, ry * sy); c.Arc(0, 0, 1, 0, 2 * Math.PI); c.Restore(); }
                Ellipse(1, 1); Rgb(222, 178, 120); c.Fill();
                Ellipse(0.72, 0.68); Rgb(236, 206, 132); c.Fill();
                // the mats' rings, stippled
                var sr = new Random(r.Next());
                Ink(0.7);
                int dots = (int)(rx * 160);
                for (int i = 0; i < dots; i++)
                {
                    double a = sr.NextDouble() * Math.PI * 2, d = 0.78 + 0.2 * sr.NextDouble();
                    c.Arc(cx + Math.Cos(a) * rx * d, cy + Math.Sin(a) * ry * d, Thin(0.008), 0, Math.PI * 2); c.Fill();
                }
                Ellipse(0.48, 0.44); Rgb(176, 206, 200); c.Fill();
                c.Save(); Ellipse(0.48, 0.44); c.Clip();
                Rgb(70, 96, 100, 0.8);
                for (int k = -1; k <= 1; k++) { c.MoveTo(cx - rx * 0.3, cy + k * ry * 0.18); c.CurveTo(cx - rx * 0.1, cy + k * ry * 0.18 - ry * 0.1, cx + rx * 0.1, cy + k * ry * 0.18 + ry * 0.1, cx + rx * 0.3, cy + k * ry * 0.18); }
                c.LineWidth = Thin(0.009); c.Stroke();
                c.Restore();
                Ink(); Ellipse(0.48, 0.44); c.LineWidth = W(0.018); c.Stroke();
                Ink(0.85);
                var rim = new List<(double X, double Y)>();
                for (int i = 0; i <= 40; i++) { double a = i / 40.0 * Math.PI * 2; rim.Add((cx + Math.Cos(a) * rx, cy + Math.Sin(a) * ry)); }
                Pen(Wobble(rim, 0.003), W(0.02), 0.05, 0.4);
            }

            // Steam: wavy, tapered strokes rising and thinning
            void Steam(double x, double y, double height)
            {
                Ink(0.55);
                var pts = new List<(double X, double Y)>();
                double ph = Rn(0, 6);
                for (int j = 0; j <= 12; j++) { double t = j / 12.0; pts.Add((x + Math.Sin(ph + t * 7) * 0.025 * (0.5 + t), y - height * t)); }
                Pen(pts, W(0.02), 0.5, 0.2);
            }

            void HotSpring(int v)
            {
                switch (v)
                {
                    case 0:
                        Pool(0.5, 0.68, 0.3, 0.13);
                        Steam(0.42, 0.62, 0.32); Steam(0.53, 0.6, 0.4); Steam(0.62, 0.63, 0.28);
                        break;
                    case 1:
                        Pool(0.36, 0.64, 0.2, 0.09); Pool(0.64, 0.73, 0.22, 0.1);
                        Steam(0.34, 0.6, 0.3); Steam(0.62, 0.68, 0.34);
                        break;
                    case 2:
                        // a geyser: a low mound with a pool, and a tall billowing plume
                        Pool(0.5, 0.74, 0.22, 0.08);
                        var plume = new List<(double X, double Y)>();
                        double[][] puffs = { new[] { 0.5, 0.6, 0.06 }, new[] { 0.47, 0.48, 0.08 }, new[] { 0.53, 0.36, 0.09 }, new[] { 0.46, 0.24, 0.09 }, new[] { 0.56, 0.15, 0.07 } };
                        foreach (var p in puffs.Reverse())
                        {
                            var puff = Wobble(Crown(p[0], p[1], p[2], p[2] * 0.85, 5, 0.3), 0.003, true);
                            PathOf(c, puff); Paper(1.06); c.Fill();
                            Ink(0.7); Pen(puff, Thin(0.016), 0.1, 0.4);
                        }
                        Ink(0.6); Line(0.5, 0.7, 0.49, 0.62, Thin(0.014), 0.003, 0.3);
                        break;
                    default:
                        // terraces: pools stepping down a slope, each rimmed
                        Pool(0.62, 0.5, 0.17, 0.065); Pool(0.46, 0.62, 0.22, 0.075); Pool(0.56, 0.75, 0.26, 0.08);
                        Steam(0.6, 0.46, 0.24); Steam(0.45, 0.58, 0.22);
                        break;
                }
            }
        }
    }
}
