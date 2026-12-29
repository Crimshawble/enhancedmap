using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Microsoft.Data.Sqlite;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace EnhancedMap
{
    // Changing between the brown and the full color map (MapColors). The game keeps one finished picture per chunk,
    // so a map explored in one color has to be drawn again in the other. The new pictures are made in the background,
    // from the top of the land as the server reads it from the save (LandTopReader), while the map goes on showing
    // the old ones; then the whole map changes over at once.
    // Without Enhanced Map on the server, only loaded land can be redrawn: that happens right away, and the rest
    // follows when it's visited (SeenLandDrawer.QueueRecolor).
    public class MapRecolor
    {
        const int BatchSize = 32, BatchesAhead = 2;
        const int StorePerTick = 256;
        const double PaintMsPerTick = 8;     // of the map thread's time
        const long AnswerTimeoutMs = 20_000;
        internal static int MostAtOnce = 20_000; // chunks (80 MB of pictures); a bigger map changes over in parts, nearest first
        const int MaxRounds = 5;             // land keeps being drawn meanwhile, so it looks again a few times
        const int WorthSaying = 100;         // chunks; fewer change without a word

        enum Stage { Idle, Looking, Drawing, Storing }

        static readonly AccessTools.FieldRef<ChunkMapLayer, MapDB> MapDbOf = AccessTools.FieldRefAccess<ChunkMapLayer, MapDB>("mapdb");

        readonly ICoreClientAPI capi;
        readonly EnhancedMapModSystem mod;
        readonly Action<EnhancedMapLandRequest> send;

        volatile bool ready, worldAllows;
        volatile bool shown;            // the colors pictures are drawn in now
        bool goal, started;             // the colors worked toward
        volatile bool noServer;         // it doesn't answer, or doesn't allow it
        volatile Stage stage;
        volatile int total, done;

        string recordPath, mapPath;
        int run;                        // counts changes of mind: answers to an older one are dropped
        int round, changedSoFar;
        bool told, checkedColors, part;
        volatile bool lookFailed;
        volatile List<FastVec2i> found; // what a look through the map turned up
        readonly Queue<FastVec2i> todo = new Queue<FastVec2i>();
        readonly Dictionary<int, FastVec2i[]> waiting = new Dictionary<int, FastVec2i[]>();
        readonly ConcurrentQueue<EnhancedMapLand> answers = new ConcurrentQueue<EnhancedMapLand>();
        readonly Queue<LandTop> toDraw = new Queue<LandTop>();
        readonly Dictionary<FastVec2i, int[]> made = new Dictionary<FastVec2i, int[]>();
        readonly ConcurrentQueue<FastVec2i> changedBlocks = new ConcurrentQueue<FastVec2i>();
        readonly HashSet<FastVec2i> unreadable = new HashSet<FastVec2i>();
        readonly HashSet<FastVec2i> settled = new HashSet<FastVec2i>(); // drawn again already: never twice, whatever its colors look like
        IEnumerator<KeyValuePair<FastVec2i, int[]>> storing;
        int nextBatch;
        long lastAnswer;

        public MapRecolor(ICoreClientAPI capi, EnhancedMapModSystem mod, Action<EnhancedMapLandRequest> send)
        {
            this.capi = capi;
            this.mod = mod;
            this.send = send;
        }

        // Main thread, once the world and its memory folder are ready
        public void OnWorldReady(bool worldAllowsColor, string folder, string mapPath)
        {
            worldAllows = worldAllowsColor;
            recordPath = Path.Combine(folder, "colors.txt");
            this.mapPath = mapPath;
            // A map left in the other colors keeps them until its new pictures are ready
            string record = ReadRecord();
            bool wanted = Wanted;
            shown = record == Name(!wanted) && ServerCanHelp ? !wanted : wanted;
            ready = true;
        }

        public bool Wanted => mod.Config.FullColor(worldAllows, capi.IsSinglePlayer);

        // Whether pictures are drawn in full color right now (worldSetting: what the game would have used)
        public bool FullColor(bool worldSetting) => ready ? shown : mod.Config.FullColor(worldSetting, capi.IsSinglePlayer);

        // Shown by the .em command; null when there's nothing going on
        public string Progress => stage == Stage.Idle || total < WorthSaying ? null
            : $"Changing the map's colors: {Math.Min(100, 100L * done / Math.Max(1, total))}% ready";

        bool ServerCanHelp => !noServer && ServerCanRead(capi, mod);

        // Whether the server lets you have land that isn't loaded (see LandTopServer.Allowed)
        public bool ServerAllows => capi.IsSinglePlayer || worldAllows;

        public static bool ServerCanRead(ICoreClientAPI capi, EnhancedMapModSystem mod) => mod.ServerHasMod && capi.World.GetItem(new AssetLocation("enhancedmap", PaperMaps.ItemCode)) != null;

        static string Name(bool full) => full ? "full" : "brown";

        string ReadRecord()
        {
            try { return File.Exists(recordPath) ? File.ReadAllText(recordPath).Trim() : null; }
            catch (IOException) { return null; }
        }

        void Record(string colors)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(recordPath));
                File.WriteAllText(recordPath, colors);
            }
            catch (Exception e) { capi.Logger.Warning("[enhancedmap] Could not note the map's colors: {0}", e.Message); }
        }

        // Any thread: blocks changed here, so a picture already made is out of date
        public void OnBlocksChanged(FastVec2i cord)
        {
            if (stage != Stage.Idle) changedBlocks.Enqueue(cord);
        }

        // Main thread
        public void OnAnswer(EnhancedMapLand answer) => answers.Enqueue(answer);

        // Map thread
        public void OffThreadTick(ChunkMapLayer layer)
        {
            if (!ready) return;
            bool wanted = Wanted;
            if (!started || wanted != goal) Begin(wanted);
            try
            {
                switch (stage)
                {
                    case Stage.Looking: if (found != null) OnFound(); break;
                    case Stage.Drawing: Draw(layer); break;
                    case Stage.Storing: Store(layer); break;
                }
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[enhancedmap] Could not change the colors of land that isn't loaded; it will change when you visit it. {0}", e);
                GiveUp();
            }
        }

        void Begin(bool wanted)
        {
            string record = started ? null : ReadRecord();
            bool changedMind = started;
            started = true;
            goal = wanted;
            Clear();
            round = changedSoFar = 0; told = part = false; total = done = 0;
            unreadable.Clear();
            settled.Clear();
            if (record == Name(wanted)) { shown = wanted; return; }
            if (!ServerCanHelp) { GiveUp(); return; }
            // Until it's all ready the map stays as it is; a map already in both colors (or unknown) goes on in the new ones
            if (!changedMind && record != Name(!wanted)) shown = wanted;
            Record("mixed");
            Look();
        }

        void Clear()
        {
            run++;
            stage = Stage.Idle;
            found = null;
            todo.Clear(); waiting.Clear(); toDraw.Clear(); made.Clear();
            storing = null;
            while (changedBlocks.TryDequeue(out _)) { }
        }

        void GiveUp()
        {
            Clear();
            shown = goal;
            Record("mixed");
        }

        // Finds the pictures in the other colors, on a background thread. The map file is only read here.
        void Look()
        {
            stage = Stage.Looking;
            found = null;
            lookFailed = false;
            int thisRun = run;
            int px = mod.PlayerChunkX >> 3, pz = mod.PlayerChunkZ >> 3;
            bool full = goal;
            Task.Run(() =>
            {
                var wrong = new List<FastVec2i>();
                try
                {
                    if (File.Exists(mapPath))
                    {
                        using var connection = new SqliteConnection($"Data Source={mapPath};Mode=ReadOnly;Pooling=False");
                        connection.Open();
                        using var command = connection.CreateCommand();
                        command.CommandText = "SELECT position, data FROM mappiece";
                        using var reader = command.ExecuteReader();
                        while (reader.Read() && thisRun == Volatile.Read(ref run))
                        {
                            long position = reader.GetInt64(0);
                            if (position == 1 || reader[1] is not byte[] data) continue; // (the game keeps a block table in row 1)
                            int[] pixels;
                            try { pixels = SerializerUtil.Deserialize<MapPieceDB>(data)?.Pixels; }
                            catch (Exception) { continue; } // (a damaged picture; the game draws it again when it's visited)
                            if (pixels != null && pixels.Length == 32 * 32 && InkedMap.Is(pixels) == full)
                                wrong.Add(new FastVec2i((int)(position & ((1L << 27) - 1)), (int)(position >> 27)));
                        }
                    }
                }
                catch (Exception e)
                {
                    lookFailed = true;
                    capi.Logger.Warning("[enhancedmap] Could not look through the map for its colors: {0}", e.Message);
                }
                // Nearest first, neighbors together, so the same parts of the save are read once
                long Away(FastVec2i c) => (long)((c.X >> 3) - px) * ((c.X >> 3) - px) + (long)((c.Y >> 3) - pz) * ((c.Y >> 3) - pz);
                wrong.Sort((a, b) =>
                {
                    int c = Away(a).CompareTo(Away(b));
                    if (c == 0) c = (a.X >> 3).CompareTo(b.X >> 3);
                    if (c == 0) c = (a.Y >> 3).CompareTo(b.Y >> 3);
                    if (c == 0) c = a.X.CompareTo(b.X);
                    return c == 0 ? a.Y.CompareTo(b.Y) : c;
                });
                if (thisRun == Volatile.Read(ref run)) found = wrong;
            });
        }

        void OnFound()
        {
            List<FastVec2i> wrong = found;
            found = null;
            if (lookFailed) { GiveUp(); return; }
            wrong.RemoveAll(cord => unreadable.Contains(cord) || settled.Contains(cord));
            bool goingOn = part; // the rest of a big map
            if (wrong.Count == 0 || !goingOn && ++round > MaxRounds)
            {
                stage = Stage.Idle;
                shown = goal;
                Record(wrong.Count == 0 && unreadable.Count == 0 ? Name(goal) : "mixed");
                return;
            }
            if (!goingOn) done = 0;
            total = done + wrong.Count;
            part = wrong.Count > MostAtOnce;
            if (part) wrong.RemoveRange(MostAtOnce, wrong.Count - MostAtOnce);
            foreach (FastVec2i cord in wrong) todo.Enqueue(cord);
            if (round == 1 && !goingOn && total >= WorthSaying)
            {
                told = true;
                Say($"Enhanced Map: getting your map ready in {ColorsName(goal)}. It changes over by itself in a moment.");
            }
            lastAnswer = Environment.TickCount64;
            stage = Stage.Drawing;
        }

        string ColorsName(bool full) => full ? "full color" : mod.Config.ColorScheme() >= 0 ? EnhancedMapConfig.NormalizedColors(mod.Config.MapColors) + " colors" : "medieval colors";

        void Say(string text) => capi.Event.EnqueueMainThreadTask(() => capi.ShowChatMessage(text), "enhancedmap-colors");

        void Draw(ChunkMapLayer layer)
        {
            while (waiting.Count < BatchesAhead && todo.Count > 0 && toDraw.Count < BatchSize)
            {
                var batch = new FastVec2i[Math.Min(BatchSize, todo.Count)];
                var request = new EnhancedMapLandRequest { Batch = ++nextBatch, X = new int[batch.Length], Z = new int[batch.Length] };
                for (int i = 0; i < batch.Length; i++)
                {
                    batch[i] = todo.Dequeue();
                    request.X[i] = batch[i].X; request.Z[i] = batch[i].Y;
                }
                waiting[request.Batch] = batch;
                capi.Event.EnqueueMainThreadTask(() => send(request), "enhancedmap-land");
            }

            while (toDraw.Count < BatchSize && answers.TryDequeue(out EnhancedMapLand answer))
            {
                if (!waiting.Remove(answer.Batch, out FastVec2i[] asked)) continue;
                lastAnswer = Environment.TickCount64;
                if (answer.Refused) { noServer = true; GiveUp(); return; }
                var missing = new HashSet<FastVec2i>(asked);
                foreach (LandTop land in LandTop.Unpack(answer.Land))
                {
                    if (missing.Remove(new FastVec2i(land.X, land.Z))) toDraw.Enqueue(land);
                }
                unreadable.UnionWith(missing);
                done += missing.Count;
            }

            var watch = Stopwatch.StartNew();
            while (toDraw.Count > 0 && watch.Elapsed.TotalMilliseconds < PaintMsPerTick)
            {
                LandTop land = toDraw.Dequeue();
                var cord = new FastVec2i(land.X, land.Z);
                int[] pixels = null;
                try { pixels = LandTopPainter.Paint(layer, land, goal); }
                catch (Exception e) // (a block that can't say its color without its surroundings, say)
                {
                    if (failures++ == 0) capi.Logger.Warning("[enhancedmap] Could not draw the land at chunk {0}, {1} in other colors; it will change when you visit it. {2}", cord.X, cord.Y, e);
                }
                done++;
                if (pixels == null) { unreadable.Add(cord); continue; }
                if (!checkedColors && !Check(layer, cord, pixels)) { noServer = true; GiveUp(); return; }
                made[cord] = pixels;
            }

            if (capi.IsGamePaused) lastAnswer = Environment.TickCount64; // (nobody answers while it is)
            if (waiting.Count > 0 && Environment.TickCount64 - lastAnswer > AnswerTimeoutMs)
            {
                capi.Logger.Warning("[enhancedmap] The server didn't send the land that isn't loaded; it will change color when you visit it");
                noServer = true;
                GiveUp();
                return;
            }
            if (todo.Count > 0 || waiting.Count > 0 || toDraw.Count > 0) return;

            // Blocks changed since a picture was made: make it again
            while (changedBlocks.TryDequeue(out FastVec2i cord))
                if (made.Remove(cord)) todo.Enqueue(cord);
            if (todo.Count == 0) { storing = made.GetEnumerator(); stage = Stage.Storing; }
        }

        // One loaded chunk is drawn both ways, so a change in the game (or another mod) that made the pictures of far
        // land come out differently from the game's own is noticed instead of ending up on the map
        int checks, failures;
        bool Check(ChunkMapLayer layer, FastVec2i cord, int[] pixels)
        {
            IMapChunk mapChunk = capi.World.BlockAccessor.GetMapChunk(cord.X, cord.Y);
            if (mapChunk == null) return true;
            bool before = shown;
            int[] own;
            shown = goal; // (the game's own drawing uses the colors shown)
            try { own = layer.GenerateChunkImage(cord, mapChunk, goal); }
            catch (Exception) { return true; } // (nothing to compare with here; another chunk will do)
            finally { shown = before; }
            if (own == null) return true;
            long off = 0; int same = 0;
            for (int i = 0; i < own.Length; i++)
            {
                int d = 0;
                for (int shift = 0; shift < 24; shift += 8) d += Math.Abs(((own[i] >> shift) & 255) - ((pixels[i] >> shift) & 255));
                off += d;
                if (d == 0) same++;
            }
            double average = off / 3.0 / own.Length;
            checks++;
            capi.Logger.Notification("[enhancedmap] Far land's colors checked against the game's own: {0:0.0}% of the picture identical, {1:0.00} of 255 off on average", 100.0 * same / own.Length, average);
            if (checks >= 3) checkedColors = true;
            if (average <= 12) return true;
            capi.Logger.Warning("[enhancedmap] That's too different, so land that isn't loaded will change color when you visit it instead");
            return false;
        }

        void Store(ChunkMapLayer layer)
        {
            var batch = new Dictionary<FastVec2i, MapPieceDB>();
            bool more = true;
            while (batch.Count < StorePerTick && (more = storing.MoveNext())) batch[storing.Current.Key] = new MapPieceDB { Pixels = storing.Current.Value };
            if (batch.Count > 0) MapDbOf(layer)?.SetMapPieces(batch);
            if (more) return;

            // All there: change over
            mod.Drawer?.Save(layer); // (anything still waiting to be saved is in the old colors)
            shown = goal;
            mod.Masker?.Replace(made);
            mod.Drawer?.OnRecolored();
            changedSoFar += made.Count;
            if (told && !part)
            {
                told = false;
                Say($"Enhanced Map: your map is now in {ColorsName(goal)}."
                    + (unreadable.Count > 0 ? $" {unreadable.Count} chunks couldn't be read and will change when you visit them." : ""));
                capi.Logger.Notification("[enhancedmap] Changed {0} chunks of the map to {1}, {2} couldn't be read", changedSoFar, ColorsName(goal), unreadable.Count);
            }
            storing = null;
            settled.UnionWith(made.Keys);
            made.Clear();
            Look(); // land drawn in the old colors meanwhile
        }

        public void Dispose()
        {
            ready = false;
            Interlocked.Increment(ref run);
        }
    }

    // The server's side: reads land for MapRecolor and GroundFill on one background thread that rests as long as it works
    public class LandTopServer
    {
        const int MaxPerRequest = 64, MaxWaiting = 64;
        const int IdleMs = 5_000, StopMs = 3_000; // without requests, the save file is let go of

        readonly ICoreServerAPI sapi;
        readonly Action<EnhancedMapLand, IServerPlayer> send;
        readonly BlockingCollection<(IServerPlayer player, EnhancedMapLandRequest request)> requests =
            new BlockingCollection<(IServerPlayer, EnhancedMapLandRequest)>(MaxWaiting);
        readonly object sync = new object();
        volatile bool stopping;
        Task worker;

        public LandTopServer(ICoreServerAPI sapi, Action<EnhancedMapLand, IServerPlayer> send)
        {
            this.sapi = sapi;
            this.send = send;
        }

        // On someone else's server, only where the full color map is allowed (it shows more than the brown one)
        bool Allowed(IServerPlayer player) => !sapi.Server.IsDedicated
            || sapi.World.Config.GetAsBool("colorAccurateWorldmap", false)
            || Array.IndexOf(player.Privileges, "colorAccurateWorldmap") >= 0;

        // Main thread
        public void OnRequest(IServerPlayer player, EnhancedMapLandRequest request)
        {
            if (request?.X == null || request.Z == null || request.X.Length != request.Z.Length || request.X.Length > MaxPerRequest || stopping) return;
            if (!Allowed(player) || !requests.TryAdd((player, request)))
            {
                send(new EnhancedMapLand { Batch = request.Batch, Ground = request.Ground, Refused = true }, player);
                return;
            }
            lock (sync)
            {
                if (worker == null || worker.IsCompleted) worker = Task.Factory.StartNew(Work, TaskCreationOptions.LongRunning);
            }
        }

        void Work()
        {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            LandTopReader reader = null;
            var watch = new Stopwatch();
            double owed = 0; // rest, in milliseconds
            try
            {
                while (!stopping)
                {
                    if (!requests.TryTake(out var next, IdleMs))
                    {
                        lock (sync)
                        {
                            if (requests.Count > 0) continue;
                            worker = null;
                            return;
                        }
                    }
                    bool ground = next.request.Ground;
                    var answer = new EnhancedMapLand { Batch = next.request.Batch, Ground = ground };
                    try
                    {
                        reader ??= new LandTopReader(sapi);
                        var all = new List<LandTop>();
                        var grounds = new List<LandGround>();
                        for (int i = 0; i < next.request.X.Length && !stopping; i++)
                        {
                            watch.Restart();
                            int x = next.request.X[i], z = next.request.Z[i];
                            if (x > 0 && z > 0 && x < sapi.WorldManager.MapSizeX / 32 - 1 && z < sapi.WorldManager.MapSizeZ / 32 - 1)
                            {
                                if (ground) { if (reader.ReadGround(x, z) is LandGround under) grounds.Add(under); }
                                else if (reader.Read(x, z) is LandTop land) all.Add(land);
                            }
                            owed += watch.Elapsed.TotalMilliseconds;
                            if (owed < 3) continue;
                            Thread.Sleep((int)Math.Min(50, owed));
                            owed = 0;
                        }
                        answer.Land = ground ? LandGround.Pack(grounds) : LandTop.Pack(all);
                    }
                    catch (Exception e)
                    {
                        sapi.Logger.Warning("[enhancedmap] Could not read land from the save for the map: {0}", e);
                        answer.Refused = true;
                    }
                    if (!stopping) sapi.Event.EnqueueMainThreadTask(() => send(answer, next.player), "enhancedmap-land");
                }
            }
            finally { reader?.Dispose(); }
        }

        public void Dispose()
        {
            stopping = true;
            requests.CompleteAdding(); // (wakes the worker, so quitting doesn't wait for it)
            Task last;
            lock (sync) last = worker;
            try { last?.Wait(StopMs); }
            catch (AggregateException) { }
        }
    }

    // The climate far land's grass and leaves are tinted by, while it is drawn (LandTopPainter)
    [HarmonyPatch]
    public static class LandTopClimate
    {
        static System.Reflection.MethodBase Find() => AccessTools.Method(AccessTools.TypeByName("Vintagestory.Client.NoObf.ClientWorldMap"), "GetClimate", new[] { typeof(int), typeof(int) });
        static bool Prepare() => Find() != null;
        static System.Reflection.MethodBase TargetMethod() => Find();

        static bool Prefix(int __0, int __1, ref int __result)
        {
            LandTop land = LandTopPainter.Current;
            if (land == null) return true;
            __result = land.ClimateAt(__0, __1);
            return false;
        }
    }
}
