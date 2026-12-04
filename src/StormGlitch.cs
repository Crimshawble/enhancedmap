using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace EnhancedMap
{
    // The map going haywire during temporal distortion, on top of the warp, haze and rifts: some
    // chunks show a neighbor's land instead of their own, forgotten land flickers back as faint
    // ghosts, and markers drift off their spots. (Land torn away is drawn by StormRifts.) All of it is display
    // only and ends with the distortion; memory itself is never changed here.
    public class StormGlitch
    {
        public struct Circle
        {
            public double X, Z;
            public float Radius;
        }

        // What the map thread reads: swapped whole, never changed after it is made
        public sealed class State
        {
            public readonly Dictionary<FastVec2i, FastVec2i> Displaced = new Dictionary<FastVec2i, FastVec2i>();
            public readonly List<Circle> Phantoms = new List<Circle>();
            public bool Any => Displaced.Count > 0 || Phantoms.Count > 0;
        }

        enum Kind { Displace, Phantom }

        class Item
        {
            public Kind Kind;
            public FastVec2i Chunk, Source;
            public Circle Circle;
            public float Expires;
        }

        const float StartsAt = 0.12f;     // distortion level below which nothing glitches
        const float PhantomCover = 0.55f; // how faintly forgotten land flickers back

        readonly EnhancedMapModSystem mod;
        readonly Random rand = new Random();
        readonly List<Item> items = new List<Item>();
        float clock, spawnTimer, phantomTimer, displaceBudget, phantomBudget;
        // Each glitch change rebuilds the map sections (3 by 3 chunks) it touches on the main thread,
        // so changes are paced by section rebuilds a second, misplaced chunks and flickers each with
        // their own budget (flickers reach several sections at once and would starve the chunks)
        const float DisplaceRebuildsPerSecond = 30;
        // Bursts: in a strong storm, now and then nearly every chunk on screen shows the wrong land
        // for a moment (a deliberate spike, outside the budgets, capped in size), and the map blanks
        // out as it starts (drawn by StormEffect, which watches BurstCount)
        const float BurstsFrom = 0.5f;
        const int MaxBurstChunks = 400;
        float burstTimer = 8, burstEnds;
        readonly Dictionary<FastVec2i, FastVec2i> burstDisplaced = new Dictionary<FastVec2i, FastVec2i>();
        public static int BurstCount;
        const float PhantomRebuildsPerSecond = 8;
        volatile State state = new State();

        public State Current => state;

        // Used by the marker drift, so markers wobble with the same intensity
        public static float Level;
        public static float Clock;

        public StormGlitch(EnhancedMapModSystem mod)
        {
            this.mod = mod;
        }

        // Main thread, every client tick
        public void Update(float dt, float level, float aftermath = 0)
        {
            clock += dt;
            Clock = clock;
            Level = level >= StartsAt ? level : 0;
            bool changed = false;
            var touched = new HashSet<FastVec2i>();
            var sections = new HashSet<FastVec2i>(); // already rebuilding this tick: no extra cost

            // New glitches must fit their budget; ending ones always happen, and count against it
            displaceBudget = Math.Min(DisplaceRebuildsPerSecond, displaceBudget + dt * DisplaceRebuildsPerSecond);
            phantomBudget = Math.Min(PhantomRebuildsPerSecond, phantomBudget + dt * PhantomRebuildsPerSecond);
            for (int i = items.Count - 1; i >= 0; i--)
            {
                if ((Level > 0 || aftermath > 0.02f) && items[i].Expires > clock) continue;
                Charge(items[i], Touch(items[i], touched, sections));
                items.RemoveAt(i);
                changed = true;
            }

            TerrainMasker masker = mod.Masker;
            if (Level <= 0 && aftermath > 0.02f && masker != null && masker.MapOpen && masker.TryGetView(out int ax1, out int az1, out int ax2, out int az2))
            {
                // After a storm: now and then a chunk still shows the wrong land, fewer as it fades
                spawnTimer -= dt;
                if (spawnTimer <= 0)
                {
                    spawnTimer = 0.6f + (float)rand.NextDouble() * 2.5f;
                    if (Count(Kind.Displace) < (int)Math.Round(aftermath * 5) && displaceBudget >= 1)
                    {
                        Item item = Make(Kind.Displace, ax1, az1, ax2, az2);
                        items.Add(item);
                        Charge(item, Touch(item, touched, sections));
                        changed = true;
                    }
                }
            }
            if (Level > 0 && masker != null && masker.MapOpen && masker.TryGetView(out int x1, out int z1, out int x2, out int z2))
            {
                // More often, and more at once, the stronger the distortion
                spawnTimer -= dt;
                if (spawnTimer <= 0)
                {
                    spawnTimer = (0.03f + (float)rand.NextDouble() * 0.45f) / (0.4f + 6 * Level * Level);
                    if (Count(Kind.Displace) < Cap(Kind.Displace) && displaceBudget >= 1)
                    {
                        Item item = Make(Kind.Displace, x1, z1, x2, z2);
                        items.Add(item);
                        Charge(item, Touch(item, touched, sections));
                        changed = true;
                    }
                }
                phantomTimer -= dt;
                if (phantomTimer <= 0)
                {
                    phantomTimer = (0.1f + (float)rand.NextDouble() * 0.8f) / (0.4f + 3 * Level * Level);
                    if (Count(Kind.Phantom) < Cap(Kind.Phantom) && phantomBudget >= 2)
                    {
                        Item item = Make(Kind.Phantom, x1, z1, x2, z2);
                        items.Add(item);
                        Charge(item, Touch(item, touched, sections));
                        changed = true;
                    }
                }
            }

            // Bursts
            bool bursting = burstDisplaced.Count > 0;
            if (bursting && (clock >= burstEnds || Level < BurstsFrom))
            {
                foreach (var c in burstDisplaced.Keys) touched.Add(c);
                burstDisplaced.Clear();
                changed = true;
            }
            else if (!bursting && Level >= BurstsFrom && masker != null && masker.MapOpen)
            {
                burstTimer -= dt;
                if (burstTimer <= 0 && masker.TryGetView(out int bx1, out int bz1, out int bx2, out int bz2))
                {
                    float strength = (Level - BurstsFrom) / (1 - BurstsFrom);
                    burstTimer = 4 + (float)rand.NextDouble() * (16 - 10 * strength);
                    burstEnds = clock + 0.4f + (float)rand.NextDouble() * 0.7f;
                    StartBurst(bx1 + 1, bz1 + 1, bx2 - 1, bz2 - 1, touched);
                    BurstCount++;
                    changed = true;
                }
            }

            if (!changed) return;
            var next = new State();
            foreach (var pair in burstDisplaced) next.Displaced[pair.Key] = pair.Value;
            foreach (Item item in items)
            {
                switch (item.Kind)
                {
                    case Kind.Displace: next.Displaced.TryAdd(item.Chunk, item.Source); break;
                    case Kind.Phantom: next.Phantoms.Add(item.Circle); break;
                }
            }
            state = next;
            masker?.Invalidate(touched);
        }

        // Every chunk on screen (or a random scattering of them, zoomed far out) shows land from
        // somewhere nearby
        void StartBurst(int x1, int z1, int x2, int z2, HashSet<FastVec2i> touched)
        {
            int across = Math.Max(1, x2 - x1 + 1), down = Math.Max(1, z2 - z1 + 1);
            double keep = Math.Min(1, (double)MaxBurstChunks / (across * down));
            for (int z = z1; z <= z2; z++)
            {
                for (int x = x1; x <= x2; x++)
                {
                    if (keep < 1 && rand.NextDouble() > keep) continue;
                    var chunk = new FastVec2i(x, z);
                    int dx, dz;
                    do { dx = rand.Next(-6, 7); dz = rand.Next(-6, 7); } while (dx == 0 && dz == 0);
                    burstDisplaced[chunk] = new FastVec2i(x + dx, z + dz);
                    touched.Add(chunk);
                }
            }
        }

        int Count(Kind kind)
        {
            int n = 0;
            foreach (Item item in items) if (item.Kind == kind) n++;
            return n;
        }

        int Cap(Kind kind) => kind switch
        {
            Kind.Displace => (int)Math.Round(Level * Level * 110),
            _ => (int)Math.Round(Level * Level * 16)
        };

        Item Make(Kind kind, int x1, int z1, int x2, int z2)
        {
            // Somewhere on screen (the view bounds include a chunk of margin each side)
            int cx = x1 + 1 + rand.Next(Math.Max(1, x2 - x1 - 1)), cz = z1 + 1 + rand.Next(Math.Max(1, z2 - z1 - 1));
            var item = new Item { Kind = kind };
            switch (kind)
            {
                case Kind.Displace:
                    item.Chunk = new FastVec2i(cx, cz);
                    int dx, dz;
                    int reach = 2 + (int)(Level * 6); // farther afield the stronger it is
                    do { dx = rand.Next(-reach, reach + 1); dz = rand.Next(-reach, reach + 1); } while (dx == 0 && dz == 0);
                    item.Source = new FastVec2i(cx + dx, cz + dz);
                    item.Expires = clock + 2 + (float)rand.NextDouble() * 4;
                    break;
                default:
                    item.Circle = new Circle { X = cx * 32 + rand.Next(32), Z = cz * 32 + rand.Next(32), Radius = 16 + (float)rand.NextDouble() * 32 };
                    item.Expires = clock + 1 + (float)rand.NextDouble() * 2;
                    break;
            }
            return item;
        }

        void Charge(Item item, int rebuilds)
        {
            if (item.Kind == Kind.Displace) displaceBudget -= rebuilds;
            else phantomBudget -= rebuilds;
        }

        // Adds the chunks this glitch changes; returns how many map sections that newly rebuilds this
        // tick (vanilla redraws a 3 by 3 chunk section once for all its changed chunks)
        static int Touch(Item item, HashSet<FastVec2i> touched, HashSet<FastVec2i> sections)
        {
            int added = 0;
            void Add(int x, int z)
            {
                touched.Add(new FastVec2i(x, z));
                if (sections.Add(new FastVec2i(Div3(x), Div3(z)))) added++;
            }
            if (item.Kind == Kind.Displace)
            {
                Add(item.Chunk.X, item.Chunk.Y);
                return added;
            }
            // Every chunk the circle reaches, plus one around for the edge softening
            Circle c = item.Circle;
            int x0 = (int)Math.Floor((c.X - c.Radius) / 32) - 1, x1 = (int)Math.Floor((c.X + c.Radius) / 32) + 1;
            int z0 = (int)Math.Floor((c.Z - c.Radius) / 32) - 1, z1 = (int)Math.Floor((c.Z + c.Radius) / 32) + 1;
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                    Add(x, z);
            return added;
        }

        static int Div3(int v) => v >= 0 ? v / 3 : (v - 2) / 3;

        // Map thread: phantoms bring forgotten land back faintly. raw holds the covers of a block of
        // cells starting at cellX0, cellZ0, `across` wide.
        public void AdjustCovers(State s, float[] raw, int cellX0, int cellZ0, int across)
        {
            float half = MemoryStore.CellSize / 2f;
            MemoryStore store = mod.Store;
            if (store == null) return;
            foreach (Circle c in s.Phantoms)
            {
                ForCells(c, raw, cellX0, cellZ0, across, half, (i, f, cx, cz) =>
                {
                    if (raw[i] < 0.95f) return;
                    store.GetCell(cx, cz, out _, out double lastSeen, out _, out _, out _);
                    if (lastSeen < 0) return; // only land you once knew
                    raw[i] = Math.Min(raw[i], 1 - f * (1 - PhantomCover));
                });
            }
        }

        static void ForCells(Circle c, float[] raw, int cellX0, int cellZ0, int across, float half, Action<int, float, int, int> apply)
        {
            int down = raw.Length / across;
            for (int j = 0; j < down; j++)
            {
                double z = ((cellZ0 + j) << MemoryStore.CellShift) + half - c.Z;
                if (Math.Abs(z) > c.Radius) continue;
                for (int i = 0; i < across; i++)
                {
                    double x = ((cellX0 + i) << MemoryStore.CellShift) + half - c.X;
                    double d = Math.Sqrt(x * x + z * z);
                    if (d >= c.Radius) continue;
                    float t = (float)((d - c.Radius * 0.55) / (c.Radius * 0.45));
                    float f = t <= 0 ? 1 : 1 - t * t * (3 - 2 * t);
                    apply(j * across + i, f, cellX0 + i, cellZ0 + j);
                }
            }
        }

        public void Clear()
        {
            items.Clear();
            burstDisplaced.Clear();
            state = new State();
            Level = 0;
        }
    }

    // Markers drift during distortion: waypoints (spotted markers among them), creature markers and
    // your own "you are here" marker wobble around their spots and now and then jump. Done where each
    // marker's screen position is worked out in vanilla's drawing, so hovering and clicking still use
    // the true spot and nothing is ever moved in the world.
    [HarmonyPatch]
    public static class MarkerDriftPatch
    {
        static object current;

        static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(WaypointMapComponent), nameof(WaypointMapComponent.Render));
            yield return AccessTools.Method(typeof(EntityMapComponent), nameof(EntityMapComponent.Render));
        }

        static void Prefix(object __instance) => current = __instance;
        static void Postfix() => current = null;
        static Exception Finalizer(Exception __exception)
        {
            current = null;
            return __exception;
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var translate = AccessTools.Method(typeof(GuiElementMap), nameof(GuiElementMap.TranslateWorldPosToViewPos));
            var drifted = AccessTools.Method(typeof(MarkerDriftPatch), nameof(Translate));
            foreach (var code in instructions)
            {
                if (code.Calls(translate)) yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, drifted).WithLabels(code.labels);
                else yield return code;
            }
        }

        public static void Translate(GuiElementMap map, Vec3d worldPos, ref Vec2f viewPos)
        {
            map.TranslateWorldPosToViewPos(worldPos, ref viewPos);
            float level = StormGlitch.Level;
            if (level <= 0 || current == null) return;

            // Each marker its own slow wander, plus a jump to one side now and then
            int seed = RuntimeHelpers.GetHashCode(current);
            double phase = (seed & 0xFFFF) / 65536.0 * Math.PI * 2;
            float t = StormGlitch.Clock;
            float amp = 3 + 16 * level + 70 * level * level * level;
            double ox = amp * (0.7 * Math.Sin(t * 0.8 + phase) + 0.3 * Math.Sin(t * 2.3 + phase * 2));
            double oz = amp * (0.7 * Math.Cos(t * 0.9 + phase * 1.3) + 0.3 * Math.Sin(t * 1.9 + phase * 3));
            int step = (int)Math.Floor(t / 2.5 + phase);
            int h = unchecked(step * 73856093 ^ seed * 19349663);
            if ((h & 7) == 0)
            {
                double a = ((h >> 4) & 0xFFFF) / 65536.0 * Math.PI * 2;
                ox += Math.Cos(a) * amp * 1.5;
                oz += Math.Sin(a) * amp * 1.5;
            }
            viewPos.X += (float)ox;
            viewPos.Y += (float)oz;
        }
    }
}
