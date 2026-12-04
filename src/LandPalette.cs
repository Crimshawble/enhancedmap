using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace EnhancedMap
{
    // The few main colors of this world's map (water, grassland, forest, bare ground, snow and so on),
    // learned from the chunk pictures as they arrive. The sketch a fading memory turns into sorts land
    // into these kinds, so every chunk is sorted the same way and the sketch has no seams. Learned once
    // per world and saved beside its memory files; learned again if the map's look changes (another map
    // style chosen in the game's settings). Map thread only, apart from reading Colors.
    public class LandPalette
    {
        public const int Kinds = 6;
        const int Capacity = 24000;       // colors kept for learning
        const int PerPicture = 48;        // colors taken from each chunk picture
        const int LearnAfter = 6000;      // colors needed before the first learning (about 125 chunks)
        const int RelearnCheckAfter = 6000;

        // Kinds * 3 floats (Feature values of each kind's typical color), or null while not learned
        // yet. Swapped whole.
        public volatile float[] Colors;
        // Changes whenever Colors does
        public volatile int Version;

        readonly float[] samples = new float[Capacity * 3];
        int count, next, sinceLearn, pick;
        float learnedError, recentError;
        string path;
        bool triedLoad;

        public event Action Changed;

        // Called with each new chunk picture (pixels as the game stores them: r, g, b, alpha bytes)
        public void Sample(int[] pixels, string folder)
        {
            if (!triedLoad && folder != null)
            {
                triedLoad = true;
                path = Path.Combine(folder, "palette.txt");
                Load();
            }

            float[] colors = Colors;
            int n = pixels.Length;
            for (int s = 0; s < PerPicture; s++)
            {
                pick = (pick + 997) % n;
                int px = pixels[pick];
                if (((px >> 24) & 0xFF) < 128) continue;
                Feature(px & 0xFF, (px >> 8) & 0xFF, (px >> 16) & 0xFF, out float r, out float g, out float b);
                samples[next * 3] = r; samples[next * 3 + 1] = g; samples[next * 3 + 2] = b;
                next = (next + 1) % Capacity;
                if (count < Capacity) count++;
                sinceLearn++;
                if (colors != null) recentError += (Nearest(colors, r, g, b, out _) - recentError) / 3000f;
            }

            if (colors == null)
            {
                if (count >= LearnAfter) Learn(count);
            }
            else if (sinceLearn >= RelearnCheckAfter && recentError > Math.Max(3 * learnedError, 150))
            {
                // The map looks different from what was learned (another map style): learn it again
                // from the colors seen since
                Learn(Math.Min(sinceLearn, count));
            }
        }

        // Learns from the latest `n` colors
        void Learn(int n)
        {
            var data = new float[n * 3];
            for (int i = 0; i < n; i++)
            {
                int from = ((next - n + i) % Capacity + Capacity) % Capacity;
                Array.Copy(samples, from * 3, data, i * 3, 3);
            }
            var rand = new Random(12345);
            var centers = new float[Kinds * 3];

            // Spread the starting colors out (k-means++), then refine
            int first = rand.Next(n);
            Array.Copy(data, first * 3, centers, 0, 3);
            var dist = new float[n];
            for (int k = 1; k < Kinds; k++)
            {
                double total = 0;
                for (int i = 0; i < n; i++)
                {
                    float best = float.MaxValue;
                    for (int c = 0; c < k; c++)
                    {
                        float d = Dist(data, i, centers, c);
                        if (d < best) best = d;
                    }
                    dist[i] = best;
                    total += best;
                }
                double target = rand.NextDouble() * total;
                int chosen = n - 1;
                for (int i = 0; i < n; i++)
                {
                    target -= dist[i];
                    if (target <= 0) { chosen = i; break; }
                }
                Array.Copy(data, chosen * 3, centers, k * 3, 3);
            }

            var sums = new double[Kinds * 3];
            var counts = new int[Kinds];
            double error = 0;
            for (int iter = 0; iter < 15; iter++)
            {
                Array.Clear(sums, 0, sums.Length);
                Array.Clear(counts, 0, counts.Length);
                error = 0;
                for (int i = 0; i < n; i++)
                {
                    int bestC = 0;
                    float best = float.MaxValue;
                    for (int c = 0; c < Kinds; c++)
                    {
                        float d = Dist(data, i, centers, c);
                        if (d < best) { best = d; bestC = c; }
                    }
                    error += best;
                    counts[bestC]++;
                    sums[bestC * 3] += data[i * 3];
                    sums[bestC * 3 + 1] += data[i * 3 + 1];
                    sums[bestC * 3 + 2] += data[i * 3 + 2];
                }
                for (int c = 0; c < Kinds; c++)
                {
                    if (counts[c] == 0) continue;
                    centers[c * 3] = (float)(sums[c * 3] / counts[c]);
                    centers[c * 3 + 1] = (float)(sums[c * 3 + 1] / counts[c]);
                    centers[c * 3 + 2] = (float)(sums[c * 3 + 2] / counts[c]);
                }
            }

            learnedError = (float)(error / Math.Max(1, n));
            recentError = learnedError;
            sinceLearn = 0;
            Colors = centers;
            Version++;
            Save();
            Changed?.Invoke();
        }

        static float Dist(float[] a, int i, float[] centers, int c)
        {
            float dr = a[i * 3] - centers[c * 3], dg = a[i * 3 + 1] - centers[c * 3 + 1], db = a[i * 3 + 2] - centers[c * 3 + 2];
            return dr * dr + dg * dg + db * db;
        }

        // Colors are compared by their hue far more than their lightness, so hill shading (light and
        // dark slopes of the same land) doesn't count as a different kind of land
        public static void Feature(float r, float g, float b, out float f0, out float f1, out float f2)
        {
            // Hue as differences relative to brightness, so a shaded slope matches its sunlit side
            float l = r * 0.3f + g * 0.59f + b * 0.11f;
            float scale = 100f / (l + 20);
            f0 = l * 0.2f;
            f1 = (r - g) * scale;
            f2 = (g - b) * scale;
        }

        // Squared distance to the nearest kind (colors given as Feature values), and which kind it is
        public static float Nearest(float[] colors, float r, float g, float b, out int kind)
        {
            float best = float.MaxValue;
            kind = 0;
            for (int c = 0; c < Kinds; c++)
            {
                float dr = r - colors[c * 3], dg = g - colors[c * 3 + 1], db = b - colors[c * 3 + 2];
                float d = dr * dr + dg * dg + db * db;
                if (d < best) { best = d; kind = c; }
            }
            return best;
        }

        void Save()
        {
            if (path == null) return;
            try
            {
                var sb = new StringBuilder();
                sb.Append("features error ").Append(learnedError.ToString(CultureInfo.InvariantCulture)).Append('\n');
                float[] colors = Colors;
                for (int c = 0; c < Kinds; c++)
                {
                    sb.Append(colors[c * 3].ToString("0.##", CultureInfo.InvariantCulture)).Append(' ')
                      .Append(colors[c * 3 + 1].ToString("0.##", CultureInfo.InvariantCulture)).Append(' ')
                      .Append(colors[c * 3 + 2].ToString("0.##", CultureInfo.InvariantCulture)).Append('\n');
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, sb.ToString());
            }
            catch (Exception)
            {
                // Not saving it only means learning it again next time
            }
        }

        void Load()
        {
            try
            {
                if (!File.Exists(path)) return;
                string[] lines = File.ReadAllLines(path);
                if (lines.Length < Kinds + 1 || !lines[0].StartsWith("features error ")) return;
                float error = float.Parse(lines[0].Substring(15), CultureInfo.InvariantCulture);
                var colors = new float[Kinds * 3];
                for (int c = 0; c < Kinds; c++)
                {
                    string[] parts = lines[c + 1].Split(' ');
                    for (int j = 0; j < 3; j++) colors[c * 3 + j] = float.Parse(parts[j], CultureInfo.InvariantCulture);
                }
                learnedError = error;
                recentError = error;
                Colors = colors;
                Version++;
            }
            catch (Exception)
            {
                // A damaged file is simply learned again
            }
        }
    }
}
