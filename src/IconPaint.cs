using System;
using System.Collections.Generic;
using Cairo;

namespace EnhancedMap
{
    public partial class MapSymbols
    {
        // The icons in color: the pen and ink set's shapes (InkSprites.cs), painted instead of hatched.
        //   Watercolor: soft washes that run a little past thin, broken pen lines
        //   Storybook: bright flat colors with a highlight, and thick outlines
        sealed partial class InkArtist
        {
            const int Watercolor = 1, Storybook = 2;
            int fillR, fillG, fillB;

            void Fill(int r, int g, int b) { fillR = r; fillG = g; fillB = b; }
            void Fill((int R, int G, int B) water, (int R, int G, int B) story)
            {
                var f = look == Watercolor ? water : story;
                Fill(f.R, f.G, f.B);
            }

            // Each icon's main color
            void PickColor(int i)
            {
                if (i < Conifer || i >= Oak && i < Poplar)
                {
                    switch (i < Conifer ? i % 3 : i - Oak + 1)
                    {
                        case 0: Fill((152, 150, 82), (134, 148, 56)); break;    // olive
                        case 1: Fill((108, 138, 98), (78, 132, 66)); break;     // green
                        default: Fill((134, 150, 88), (108, 144, 58)); break;
                    }
                }
                else if (i < Mountain) Fill(i % 2 == 0 ? (92, 124, 118) : (100, 130, 106), i % 2 == 0 ? (50, 104, 80) : (62, 114, 74));
                else if (i < Hill || i >= Spire && i < JungleTree || i >= SpireMore && i < Oak) Fill((184, 164, 130), (178, 156, 128));
                else if (i < Tuft) Fill((176, 176, 116), (146, 164, 76));
                else if (i < Dune) Fill((122, 142, 72), (84, 128, 46));
                else if (i < Wave) Fill((228, 192, 130), (238, 192, 104));
                else if (i < Rocks) Fill((140, 152, 88), (112, 148, 60));
                else if (i < Spire || i >= RocksMore && i < HotSpringMore) Fill((168, 164, 158), (158, 154, 152));
                else if (i < FernTree) Fill((82, 142, 92), (48, 134, 72));
                else if (i < Bamboo) Fill((104, 150, 84), (82, 150, 62));
                else if (i < Acacia) Fill((158, 180, 92), (150, 188, 70));
                else if (i < Saguaro) Fill((164, 160, 84), (156, 158, 58));
                else if (i < Skull) Fill((116, 152, 104), (86, 146, 82));
                else if (i < HotSpringPool) Fill(240, 232, 212);                // bone
                else if (i == Poplar) Fill((128, 154, 92), (98, 146, 62));
                else Fill(244, 242, 236);                                       // steam
            }

            // The shaded side of the current color: darker and a little cooler
            void Shade(double a = 1)
            {
                double k = look == Watercolor ? 0.76 : 0.68;
                if (fillR > 236 && fillG > 236) Rgb(204, 214, 230, a);          // snow and steam
                else if (Math.Abs(fillR - fillB) < 60 && fillR > 150) Rgb((int)(fillR * (k - 0.02)), (int)(fillG * k), (int)(fillB * (k + (fillR - fillB < 20 ? 0.05 : 0.14))), a); // rock
                else Rgb((int)(fillR * k), (int)(fillG * (k + 0.03)), (int)(fillB * (k + 0.08)), a);
            }

            // A trunk or limb: brown, outlined in the storybook look
            void PaintedStem(IList<(double X, double Y)> pts, double w)
            {
                var line = Wobble(pts, 0.003);
                double width = Math.Max(1.2 * pix, w);
                if (look == Storybook) { Ink(); Pen(line, width + 2 * W(0.012), 0.05, 0.1); }
                Rgb(look == Storybook ? 126 : 104, look == Storybook ? 86 : 78, look == Storybook ? 54 : 56);
                Pen(line, width, 0.05, 0.1);
            }

            // A crown of leaves (or a bush)
            void PaintedCrown(double cx, double cy, double rx, double ry, int lumps, double depth, double flatBelow = 0.86)
            {
                var outline = Wobble(Crown(cx, cy, rx, ry, lumps, depth, flatBelow), 0.004, true);
                if (look == Watercolor)
                {
                    // a pale wash that runs past the lines, the crown, a darker pool of paint low on the right
                    PathOf(c, Crown(cx + 0.008, cy + 0.006, rx * 1.1, ry * 1.1, lumps + 2, depth * 0.7, flatBelow)); Rgb(fillR, fillG, fillB, 0.5); c.Fill();
                    PathOf(c, outline); Paper(); c.Fill();
                    c.Save(); PathOf(c, outline); c.Clip();
                    PathOf(c, Crown(cx + rx * 0.28, cy + ry * 0.34, rx * 0.68, ry * 0.62, 6, 0.24)); Shade(0.85); c.Fill();
                    PathOf(c, Crown(cx - rx * 0.36, cy - ry * 0.4, rx * 0.4, ry * 0.34, 5, 0.24)); Rgb(255, 250, 225, 0.2); c.Fill();
                    c.Restore();
                    // a broken line around it
                    int n = outline.Count, from = r.Next(n);
                    Ink(0.9);
                    foreach (var (start, length) in new[] { (0.0, 0.3), (0.38, 0.24), (0.7, 0.22) })
                    {
                        var part = new List<(double X, double Y)>();
                        for (int k = 0; k <= (int)(length * n); k++) part.Add(outline[(from + (int)(start * n) + k) % n]);
                        Pen(part, W(0.026), 0.3, 0.35);
                    }
                    return;
                }
                PathOf(c, outline); Paper(); c.Fill();
                c.Save(); PathOf(c, outline); c.Clip();
                // the shaded edge low on the right, and a highlight high on the left
                PathOf(c, outline);
                foreach (var p in Reversed(Crown(cx - rx * 0.16, cy - ry * 0.2, rx * 0.98, ry * 0.98, lumps, depth * 0.8, flatBelow))) c.LineTo(p.X, p.Y);
                c.ClosePath(); c.FillRule = FillRule.EvenOdd; Shade(); c.Fill(); c.FillRule = FillRule.Winding;
                PathOf(c, Crown(cx - rx * 0.26, cy - ry * 0.3, rx * 0.5, ry * 0.46, 6, 0.24));
                Rgb(Math.Min(255, fillR + 38), Math.Min(255, fillG + 34), Math.Min(255, fillB + 26)); c.Fill();
                c.Restore();
                Ink(); Pen(outline, W(0.03), 0.02, 0.3);
            }

            static List<(double X, double Y)> Reversed(List<(double X, double Y)> pts) { var q = new List<(double X, double Y)>(pts); q.Reverse(); q.Add(q[0]); return q; }

            // A hill's shaded flank, from its top down to the right
            void PaintedFlank(List<(double X, double Y)> outline, double topX, double h)
            {
                c.Save(); PathOf(c, outline); c.Clip();
                c.MoveTo(topX + 0.03, 0); c.LineTo(topX + 0.03, 0.8 - h); c.CurveTo(topX + 0.02, 0.8 - h * 0.6, topX + 0.09, 0.8 - h * 0.3, topX + 0.06, 0.9);
                c.LineTo(1.2, 0.9); c.LineTo(1.2, 0); c.ClosePath();
                Shade(0.7); c.Fill();
                c.Restore();
            }
        }
    }
}
