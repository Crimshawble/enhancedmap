using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace EnhancedMap
{
    // One region of memory cells: 64 by 64 cells of 8 by 8 blocks, so 512 by 512 blocks.
    public class MemoryRegion
    {
        public const int Size = 64;
        public const int Cells = Size * Size;

        public readonly float[] Familiarity = new float[Cells]; // in-game hours spent within the seen radius
        public readonly double[] LastSeen = new double[Cells];  // in-game total hours, -1 if never seen
        public readonly byte[] Flags = new byte[Cells];         // FlagLandmark, FlagTrader
        public readonly byte[] Clarity = new byte[Cells];       // best look you had at it, 0 a far glimpse to 255 sharp
        public readonly float[] AgingAtSeen = new float[Cells]; // the region's Aging when the cell was last seen
        // Extra in-game hours of forgetting the region has built up while you were far from it
        // (distance fading). Saved in aging.txt, not the region file, since it changes constantly.
        public double Aging;
        public bool Dirty;

        public const byte FlagLandmark = 4;
        // Versions before 1.13.42 marked landmarks with this one, buried places nobody could see among them. It no
        // longer counts by itself: real ruins get FlagLandmark again as soon as the server sends them.
        public const byte FlagOldLandmark = 1;
        public const byte FlagTrader = 2;   // a landmark because a trader is there

        public MemoryRegion()
        {
            Array.Fill(LastSeen, -1.0);
        }
    }

    // The player's memory of the world, kept in its own files (never in the vanilla map database).
    // Only the main thread writes, holding the Sync lock. Reads (Cover, GetCell) need no lock, so the
    // map thread and the main thread's marker checks never wait on each other: the region table is a
    // concurrent dictionary, and each cell value is read and written whole. A read that catches a
    // cell mid-update is at most one frame out of date.
    public class MemoryStore
    {
        public const int CellSize = 8;
        public const int CellShift = 3;   // block to cell
        public const int RegionShift = 6; // cell to region
        const int FileVersion = 3; // 2 added clarity (version 1 loads as fully clear); 3 added AgingAtSeen

        public readonly object Sync = new object();
        readonly ConcurrentDictionary<long, MemoryRegion> regions = new ConcurrentDictionary<long, MemoryRegion>(PairKeys.Even);
        readonly EnhancedMapConfig config;
        readonly string folder;
        readonly ILogger logger;

        public string Folder => folder;

        public MemoryStore(EnhancedMapConfig config, string folder, ILogger logger)
        {
            this.config = config;
            this.folder = folder;
            this.logger = logger;
        }

        static long Key(int rx, int rz) => ((long)rx << 32) | (uint)rz;

        MemoryRegion GetRegion(int cx, int cz, bool create)
        {
            int rx = cx >> RegionShift, rz = cz >> RegionShift;
            long key = Key(rx, rz);
            if (regions.TryGetValue(key, out MemoryRegion region) || !create) return region;
            return regions.GetOrAdd(key, _ => new MemoryRegion());
        }

        static int Index(int cx, int cz) => ((cz & (MemoryRegion.Size - 1)) << RegionShift) | (cx & (MemoryRegion.Size - 1));

        // How covered a cell is at the given time: 0 clear, GhostStrength and up as a ghost, 1 gone.
        // Safe from any thread without the lock.
        public float Cover(int cx, int cz, double now, float hoursPerDay)
        {
            MemoryRegion region = GetRegion(cx, cz, false);
            if (region == null) return 1;
            int i = Index(cx, cz);
            return CoverOf(region.Familiarity[i], region.LastSeen[i], region.Clarity[i] / 255f, now, hoursPerDay, ExtraAge(region, i));
        }

        // The extra forgetting a cell has built up since you last saw it, from being far away
        static double ExtraAge(MemoryRegion region, int i) => Math.Max(0, region.Aging - region.AgingAtSeen[i]);

        // Land seen from far away is remembered less sharply from the start: it begins partway along
        // the same path a fading memory takes (blurred, then outlines), and stays clear for less time.
        // extraAge: hours of distance fading on top of the time since it was seen.
        public float CoverOf(float familiarity, double lastSeen, float clarity, double now, float hoursPerDay, double extraAge = 0)
        {
            if (lastSeen < 0) return 1;
            float haze = HazeOf(clarity);
            if (familiarity >= config.LockInHours || config.NeverForgets()) return haze;

            double memoryHours = (config.BaseMemoryDays + config.ExtraDaysPerHourOfFamiliarity * familiarity) * hoursPerDay;
            memoryHours *= config.FarClearTimeShare + (1 - config.FarClearTimeShare) * clarity;
            double age = now - lastSeen + extraAge;
            if (age <= memoryHours) return haze;

            // A hazy memory is already part of the way along the forgetting path, so once its clear
            // time is up it carries on from there at the usual pace, and is gone that much sooner
            double ghostHours = Math.Max(0.01, config.GhostDays * hoursPerDay);
            float t = PathPosition(haze) + (float)((age - memoryHours) / ghostHours);
            float cover = t >= 1 ? 1 : Math.Max(haze, PathCover(t));
            // No Fade: fading stops at a sketch (land first seen hazier than that keeps its own look)
            if (config.FadesToSketch()) cover = Math.Min(cover, Math.Max(haze, Math.Clamp(config.NoFadeStopsAt, 0f, 0.95f)));
            return cover;
        }

        // How far along the fading a look starts out, from how clearly it was seen (1 sharp). Curved so
        // that a moderately poor look (night, rain, middle distance) already shows as a sketch: the
        // fading look keeps its first half calm, so a straight line would barely show these
        public float HazeOf(float clarity)
        {
            float unclear = Math.Max(0, 1 - clarity);
            return config.FarthestHaze * (float)Math.Pow(unclear, 0.6);
        }

        // The forgetting path, t from 0 (clear) to 1 (gone): a short fade into the ghost, a ghost that
        // lingers, then a drop to gone
        float PathCover(float t)
        {
            float ghost = config.GhostStrength;
            if (t < 0.15f) return ghost * t / 0.15f;
            float rest = (t - 0.15f) / 0.85f;
            return ghost + (1 - ghost) * rest * rest;
        }

        // Where along the path a cover is reached (the inverse of PathCover)
        float PathPosition(float cover)
        {
            float ghost = config.GhostStrength;
            if (cover <= 0) return 0;
            if (cover <= ghost) return 0.15f * cover / ghost;
            return 0.15f + 0.85f * (float)Math.Sqrt(Math.Min(1, (cover - ghost) / (1 - ghost)));
        }

        // A temporal storm tears holes in what you remember: `patches` soft, ragged patches of
        // remembered land, picked at random within `range` blocks of you but not within `keepOut`
        // (land you can see right now). Places locked in for good and landmarks are never touched.
        // Returns how many patches were made. Call while holding Sync.
        public int Scar(Random rand, double x, double z, int patches, float range, float keepOut, float minRadius, float maxRadius)
        {
            int made = 0;
            int pcx = (int)Math.Floor(x) >> CellShift, pcz = (int)Math.Floor(z) >> CellShift;
            int cellRange = (int)(range / CellSize), keepCells = (int)Math.Ceiling(keepOut / CellSize);
            for (int p = 0; p < patches; p++)
            {
                // Find a remembered, unprotected cell to center the patch on
                for (int attempt = 0; attempt < 200; attempt++)
                {
                    int cx = pcx + rand.Next(-cellRange, cellRange + 1), cz = pcz + rand.Next(-cellRange, cellRange + 1);
                    if ((cx - pcx) * (cx - pcx) + (cz - pcz) * (cz - pcz) < keepCells * keepCells) continue;
                    MemoryRegion region = GetRegion(cx, cz, false);
                    if (region == null) continue;
                    int i = Index(cx, cz);
                    if (region.LastSeen[i] < 0 || Protected(region, i)) continue;

                    float radius = minRadius + (float)rand.NextDouble() * (maxRadius - minRadius);
                    int r = (int)Math.Ceiling(radius * 1.3f / CellSize);
                    double phase = rand.NextDouble() * Math.PI * 2, wobble = 2 + rand.Next(4);
                    for (int dz = -r; dz <= r; dz++)
                    {
                        for (int dx = -r; dx <= r; dx++)
                        {
                            // A ragged edge: the radius swells and shrinks around the patch
                            double angle = Math.Atan2(dz, dx);
                            double edge = radius * (0.8 + 0.25 * Math.Sin(angle * wobble + phase) + 0.1 * Math.Sin(angle * 7 + phase * 3));
                            if (Math.Sqrt(dx * dx + dz * dz) * CellSize > edge) continue;
                            MemoryRegion target = GetRegion(cx + dx, cz + dz, false);
                            if (target == null) continue;
                            int j = Index(cx + dx, cz + dz);
                            if (target.LastSeen[j] < 0 || Protected(target, j)) continue;
                            target.Familiarity[j] *= config.FamiliarityKeptWhenForgotten;
                            target.LastSeen[j] = -1;
                            target.Clarity[j] = 0;
                            target.AgingAtSeen[j] = 0;
                            target.Dirty = true;
                            VisibleChanges++;
                        }
                    }
                    made++;
                    break;
                }
            }
            return made;
        }

        bool Protected(MemoryRegion region, int i) =>
            region.Familiarity[i] >= config.LockInHours || (region.Flags[i] & MemoryRegion.FlagLandmark) != 0;

        // Counts writes that may have changed how the map looks (newly seen land, a sharper look,
        // a fading place renewed). Written on the main thread under Sync, read by the map thread to
        // skip its on-screen check when nothing changed; fading with time is caught by its full
        // check every few seconds.
        public volatile int VisibleChanges;

        // Records that a cell was seen now, as clearly as sight (0 a far glimpse to 1 sharp).
        // lookHours: in-game time spent standing and looking, which slowly sharpens what you see, by
        // up to MaxLookoutSharpening, but never past lookCap, the best the light and weather allow.
        // Call while holding Sync.
        public void See(int cx, int cz, double now, float hoursPerDay, float gainHours, bool landmarkSpeedUp, float sight = 1, float lookHours = 0, float lookCap = 1)
        {
            MemoryRegion region = GetRegion(cx, cz, true);
            int i = Index(cx, cz);
            float clarity = region.Clarity[i] / 255f;

            // Coming back to a completely forgotten place: only part of the old familiarity survives
            // (all of it for landmarks, so places like traders build up over many visits), and the
            // old look is gone.
            bool landmark = (region.Flags[i] & MemoryRegion.FlagLandmark) != 0;
            double lastSeen = region.LastSeen[i];
            if (lastSeen < 0 || CoverOf(region.Familiarity[i], lastSeen, clarity, now, hoursPerDay, ExtraAge(region, i)) >= 1)
            {
                if (lastSeen >= 0) region.Familiarity[i] *= landmark ? config.LandmarkFamiliarityKeptWhenForgotten : config.FamiliarityKeptWhenForgotten;
                clarity = 0;
            }

            // Your best look is kept: seeing it again from closer sharpens it, from farther never blurs it
            clarity = Math.Max(clarity, sight);
            float lookoutLimit = Math.Min(lookCap, sight + config.MaxLookoutSharpening * lookCap);
            if (lookHours > 0 && clarity < lookoutLimit) clarity = Math.Min(lookoutLimit, clarity + config.SharpeningPerHourLooking * lookHours);
            byte stored = (byte)GameMath.Clamp((int)(clarity * 255 + 0.5f), 0, 255);
            // Most looks only renew a place that is still clear, which changes nothing on the map;
            // the map is only checked again when one could have (see VisibleChanges)
            if (lastSeen < 0 || stored != region.Clarity[i] || now - lastSeen + ExtraAge(region, i) > 1) VisibleChanges++;
            if (stored != region.Clarity[i]) region.Clarity[i] = stored;

            if (landmark && landmarkSpeedUp) gainHours *= config.LandmarkFamiliaritySpeed;
            region.Familiarity[i] += gainHours;
            // Never earlier than before: keeps the first-install grace on land seen again early
            region.LastSeen[i] = Math.Max(region.LastSeen[i], now);
            region.AgingAtSeen[i] = (float)region.Aging;
            region.Dirty = true;
        }

        // Reading a map you drew: brings a cell back to mind as if just seen, at the given cover (a sketch or
        // fainter), when it is more forgotten than that now. It then fades from there as usual. Never makes a
        // memory worse. Returns whether the cell changed. Call while holding Sync.
        public bool Refresh(int cx, int cz, float cover, double now, float hoursPerDay)
        {
            // Only land you've seen at some point: the soft edge of a drawing never adds land you never saw
            // (or a storm tore out), so drawing and reading a map over and over can't creep outward
            MemoryRegion region = GetRegion(cx, cz, false);
            if (region == null) return false;
            int i = Index(cx, cz);
            double lastSeen = region.LastSeen[i];
            if (lastSeen < 0) return false;
            float current = CoverOf(region.Familiarity[i], lastSeen, region.Clarity[i] / 255f, now, hoursPerDay, ExtraAge(region, i));
            if (current <= cover + 0.01f) return false;
            // A completely forgotten place comes back with only part of its old familiarity, as when seen again
            if (current >= 1)
                region.Familiarity[i] *= (region.Flags[i] & MemoryRegion.FlagLandmark) != 0 ? config.LandmarkFamiliarityKeptWhenForgotten : config.FamiliarityKeptWhenForgotten;
            // The look that starts out at this cover (the inverse of HazeOf)
            float unclear = config.FarthestHaze > 0 ? (float)Math.Pow(Math.Clamp(cover / config.FarthestHaze, 0, 1), 1 / 0.6) : 0;
            region.Clarity[i] = (byte)GameMath.Clamp((int)((1 - unclear) * 255 + 0.5f), 0, 255);
            region.LastSeen[i] = now;
            region.AgingAtSeen[i] = (float)region.Aging;
            // Fainter than even the haziest look: as if seen some time ago
            if (cover > config.FarthestHaze + 0.005f)
            {
                double low = 0, high = 24 * 1000;
                for (int step = 0; step < 24; step++)
                {
                    double age = (low + high) / 2;
                    if (CoverOf(region.Familiarity[i], now - age, region.Clarity[i] / 255f, now, hoursPerDay, 0) < cover) low = age;
                    else high = age;
                }
                if (low < 24 * 900) region.LastSeen[i] = Math.Max(0, now - low); // (else it never fades: locked in, or memory off)
            }
            region.Dirty = true;
            VisibleChanges++;
            return true;
        }

        // First install in an existing world: a chunk of the existing map counts as seen at seenAt.
        // Call while holding Sync.
        public void SeedChunk(int chunkX, int chunkZ, double seenAt)
        {
            for (int dz = 0; dz < 4; dz++)
            {
                for (int dx = 0; dx < 4; dx++)
                {
                    int cx = chunkX * 4 + dx, cz = chunkZ * 4 + dz;
                    MemoryRegion region = GetRegion(cx, cz, true);
                    int i = Index(cx, cz);
                    if (region.LastSeen[i] >= 0) continue;
                    region.LastSeen[i] = seenAt;
                    region.Clarity[i] = 255;
                    region.AgingAtSeen[i] = (float)region.Aging;
                    region.Dirty = true;
                    VisibleChanges++;
                }
            }
        }

        // Extra familiarity for a cell (a trader visit's bonus). Call while holding Sync.
        public void AddFamiliarity(int cx, int cz, float hours)
        {
            MemoryRegion region = GetRegion(cx, cz, false);
            if (region == null) return;
            int i = Index(cx, cz);
            if (region.LastSeen[i] < 0) return;
            region.Familiarity[i] += hours;
            region.Dirty = true;
            VisibleChanges++;
        }

        // When you were last close to each trader (its entity id to in-game total hours), so each
        // visit after some days away counts once. Kept in traders.txt beside the memory files.
        public readonly Dictionary<long, double> TraderVisits = new Dictionary<long, double>();
        bool traderVisitsDirty;
        string TraderVisitsPath => Path.Combine(folder, "traders.txt");

        // Returns true when this is a new visit. Call while holding Sync.
        public bool VisitTrader(long entityId, double now, double newVisitAfterHours)
        {
            bool isNew = !TraderVisits.TryGetValue(entityId, out double last) || now - last >= newVisitAfterHours;
            TraderVisits[entityId] = now;
            traderVisitsDirty = true;
            return isNew;
        }

        // trader: the landmark is a trader's spot. Call while holding Sync.
        public void MarkLandmark(int cx, int cz, bool trader = false)
        {
            MemoryRegion region = GetRegion(cx, cz, true);
            int i = Index(cx, cz);
            byte flags = (byte)(MemoryRegion.FlagLandmark | MemoryRegion.FlagOldLandmark | (trader ? MemoryRegion.FlagTrader : 0));
            if ((region.Flags[i] & flags) == flags) return;
            region.Flags[i] |= flags;
            region.Dirty = true;
            VisibleChanges++;
        }

        // A cell's landmark flags (MemoryRegion.FlagLandmark, FlagTrader). Safe from any thread without the lock.
        public byte FlagsOf(int cx, int cz)
        {
            MemoryRegion region = GetRegion(cx, cz, false);
            return region == null ? (byte)0 : region.Flags[Index(cx, cz)];
        }

        // Safe from any thread without the lock.
        public void GetCell(int cx, int cz, out float familiarity, out double lastSeen, out bool landmark, out float clarity, out double extraAge)
        {
            MemoryRegion region = GetRegion(cx, cz, false);
            if (region == null)
            {
                familiarity = 0; lastSeen = -1; landmark = false; clarity = 0; extraAge = 0;
                return;
            }
            int i = Index(cx, cz);
            familiarity = region.Familiarity[i];
            lastSeen = region.LastSeen[i];
            landmark = (region.Flags[i] & MemoryRegion.FlagLandmark) != 0;
            clarity = region.Clarity[i] / 255f;
            extraAge = ExtraAge(region, i);
        }

        // Distance fading: the farther you are from a region, the faster it is forgotten. Each region
        // builds up extra aging while you're far from it, and each cell remembers the region's total
        // when you last saw it, so a place never un-fades as you walk back toward it. hours: in-game
        // hours since the last call (sleep and skipped time count, as for all forgetting).
        // Call while holding Sync.
        public void AdvanceAging(double x, double z, double hours)
        {
            if (hours <= 0 || !config.DistanceFadingOn()) return;
            double start = config.DistanceFadingStartsAt, full = Math.Max(start + 1, config.DistanceFadingFullAt);
            double extra = Math.Max(0, config.FarForgettingSpeed - 1);
            if (extra <= 0) return;
            const int RegionBlocks = MemoryRegion.Size * CellSize;
            foreach (var pair in regions)
            {
                int rx = (int)(pair.Key >> 32), rz = (int)pair.Key;
                double dx = rx * RegionBlocks + RegionBlocks / 2.0 - x, dz = rz * RegionBlocks + RegionBlocks / 2.0 - z;
                double t = Math.Clamp((Math.Sqrt(dx * dx + dz * dz) - start) / (full - start), 0, 1);
                if (t <= 0) continue;
                pair.Value.Aging += hours * extra * t * t * (3 - 2 * t);
                agingDirty = true;
            }
        }

        bool agingDirty;
        string AgingPath => Path.Combine(folder, "aging.txt");

        string RegionPath(int rx, int rz) => Path.Combine(folder, $"r_{rx}_{rz}.bin.gz");

        // Returns false when this world has no memory yet
        public bool LoadAll()
        {
            if (!Directory.Exists(folder)) return false;
            int loaded = 0;

            foreach (string path in Directory.GetFiles(folder, "r_*.bin.gz"))
            {
                string[] parts = Path.GetFileName(path).Split('_', '.');
                if (parts.Length < 3 || !int.TryParse(parts[1], out int rx) || !int.TryParse(parts[2], out int rz)) continue;

                try
                {
                    using var file = File.OpenRead(path);
                    using var gzip = new GZipStream(file, CompressionMode.Decompress);
                    using var reader = new BinaryReader(gzip);
                    int version = reader.ReadInt32();
                    if (version < 1 || version > FileVersion) continue;

                    var region = new MemoryRegion();
                    for (int i = 0; i < MemoryRegion.Cells; i++) region.Familiarity[i] = reader.ReadSingle();
                    for (int i = 0; i < MemoryRegion.Cells; i++) region.LastSeen[i] = reader.ReadDouble();
                    ReadBytesInto(reader, region.Flags);
                    // Traders were always real ones
                    for (int i = 0; i < MemoryRegion.Cells; i++)
                        if ((region.Flags[i] & MemoryRegion.FlagTrader) != 0) region.Flags[i] |= MemoryRegion.FlagLandmark;
                    // Memories from before clarity existed count as seen up close, so nothing suddenly blurs
                    if (version >= 2) ReadBytesInto(reader, region.Clarity);
                    else Array.Fill(region.Clarity, (byte)255);
                    if (version >= 3) for (int i = 0; i < MemoryRegion.Cells; i++) region.AgingAtSeen[i] = reader.ReadSingle();

                    lock (Sync) regions[Key(rx, rz)] = region;
                    loaded++;
                }
                catch (Exception e)
                {
                    logger.Warning("[enhancedmap] Could not read {0}, that area starts forgotten: {1}", path, e.Message);
                }
            }

            try
            {
                if (File.Exists(AgingPath))
                {
                    foreach (string line in File.ReadAllLines(AgingPath))
                    {
                        string[] parts = line.Split(' ');
                        if (parts.Length == 3 && int.TryParse(parts[0], out int rx) && int.TryParse(parts[1], out int rz)
                            && double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double aging)
                            && regions.TryGetValue(Key(rx, rz), out MemoryRegion region))
                        {
                            region.Aging = aging;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                logger.Warning("[enhancedmap] Could not read {0}: {1}", AgingPath, e.Message);
            }

            try
            {
                if (File.Exists(TraderVisitsPath))
                {
                    foreach (string line in File.ReadAllLines(TraderVisitsPath))
                    {
                        string[] parts = line.Split(' ');
                        if (parts.Length == 2 && long.TryParse(parts[0], out long id)
                            && double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double hours))
                        {
                            lock (Sync) TraderVisits[id] = hours;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                logger.Warning("[enhancedmap] Could not read {0}: {1}", TraderVisitsPath, e.Message);
            }

            logger.Notification("[enhancedmap] Loaded {0} memory regions from {1}", loaded, folder);
            return loaded > 0;
        }

        // ReadBytes keeps reading until it has them all (a single Read from a gzip stream may return fewer)
        static void ReadBytesInto(BinaryReader reader, byte[] target)
        {
            byte[] bytes = reader.ReadBytes(target.Length);
            if (bytes.Length != target.Length) throw new EndOfStreamException();
            Buffer.BlockCopy(bytes, 0, target, 0, target.Length);
        }

        // Saving: the main thread only copies the changed regions (a quick memory copy); compressing
        // and writing them happens on a background task, so exploring never hitches on a save.
        // Saves run one after another, in order. wait: true (leaving the world) finishes them all first.
        Task saving = Task.CompletedTask;
        readonly object savingOrder = new object();

        public void SaveDirty(bool wait = false)
        {
            var snapshots = new List<RegionSnapshot>();

            lock (Sync)
            {
                foreach (var pair in regions)
                {
                    MemoryRegion region = pair.Value;
                    if (!region.Dirty) continue;
                    region.Dirty = false;
                    snapshots.Add(new RegionSnapshot
                    {
                        X = (int)(pair.Key >> 32), Z = (int)pair.Key,
                        Familiarity = (float[])region.Familiarity.Clone(), LastSeen = (double[])region.LastSeen.Clone(),
                        Flags = (byte[])region.Flags.Clone(), Clarity = (byte[])region.Clarity.Clone(),
                        AgingAtSeen = (float[])region.AgingAtSeen.Clone()
                    });
                }
            }

            string traderLines = null, agingLines = null;
            lock (Sync)
            {
                if (agingDirty)
                {
                    agingDirty = false;
                    var lines = new System.Text.StringBuilder();
                    foreach (var pair in regions)
                        lines.Append((int)(pair.Key >> 32)).Append(' ').Append((int)pair.Key).Append(' ')
                            .Append(pair.Value.Aging.ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
                    agingLines = lines.ToString();
                }
                if (traderVisitsDirty)
                {
                    traderVisitsDirty = false;
                    var lines = new System.Text.StringBuilder();
                    foreach (var pair in TraderVisits)
                        lines.Append(pair.Key).Append(' ').Append(pair.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
                    traderLines = lines.ToString();
                }
            }

            Task task;
            lock (savingOrder)
            {
                if (snapshots.Count > 0) saving = saving.ContinueWith(_ => Write(snapshots), TaskScheduler.Default);
                if (traderLines != null) saving = saving.ContinueWith(_ => WriteText(TraderVisitsPath, traderLines), TaskScheduler.Default);
                if (agingLines != null) saving = saving.ContinueWith(_ => WriteText(AgingPath, agingLines), TaskScheduler.Default);
                task = saving;
            }
            if (wait) task.Wait();
        }

        void WriteText(string path, string text)
        {
            try
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(path + ".tmp", text);
                File.Move(path + ".tmp", path, true);
            }
            catch (Exception e)
            {
                logger.Warning("[enhancedmap] Could not save {0}: {1}", path, e.Message);
            }
        }

        sealed class RegionSnapshot
        {
            public int X, Z;
            public float[] Familiarity, AgingAtSeen;
            public double[] LastSeen;
            public byte[] Flags, Clarity;
        }

        void Write(List<RegionSnapshot> snapshots)
        {
            try
            {
                Directory.CreateDirectory(folder);
            }
            catch (Exception e)
            {
                logger.Warning("[enhancedmap] Could not create {0}: {1}", folder, e.Message);
                return;
            }

            foreach (RegionSnapshot snap in snapshots)
            {
                string path = RegionPath(snap.X, snap.Z);
                try
                {
                    using var mem = new MemoryStream();
                    using (var gzip = new GZipStream(mem, CompressionLevel.Fastest, true))
                    using (var writer = new BinaryWriter(gzip))
                    {
                        writer.Write(FileVersion);
                        foreach (float f in snap.Familiarity) writer.Write(f);
                        foreach (double d in snap.LastSeen) writer.Write(d);
                        writer.Write(snap.Flags);
                        writer.Write(snap.Clarity);
                        foreach (float f in snap.AgingAtSeen) writer.Write(f);
                    }

                    // Write to a temporary file first so a crash mid-write never leaves a broken region.
                    File.WriteAllBytes(path + ".tmp", mem.ToArray());
                    File.Move(path + ".tmp", path, true);
                }
                catch (Exception e)
                {
                    logger.Warning("[enhancedmap] Could not save {0}: {1}", path, e.Message);
                }
            }
        }
    }
}
