using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace EnhancedMap
{
    // The drawn map and the map icons need the ground's height and kind of land (HeightStore), which are recorded while
    // land is loaded, and only while one of them is chosen. Land explored before that has a picture but no record, and
    // would stay bare, in hard-edged squares. Its ground is read from the save by the server instead (LandTopServer),
    // nearest land first, and the map fills in as it arrives. Without Enhanced Map on the server, or where it doesn't
    // allow it, such land fills in when it's visited.
    public class GroundFill
    {
        const int Tile = 8, BatchesAhead = 2;  // chunks across a request: neighbors together, so few are drawn twice
        const long LookAgainMs = 60_000, AnswerTimeoutMs = 20_000;
        const int WorthSaying = 100;           // chunks; fewer fill in without a word

        readonly ICoreClientAPI capi;
        readonly EnhancedMapModSystem mod;
        readonly Action<EnhancedMapLandRequest> send;

        readonly ConcurrentQueue<EnhancedMapLand> answers = new ConcurrentQueue<EnhancedMapLand>();
        readonly Dictionary<int, List<FastVec2i>> waiting = new Dictionary<int, List<FastVec2i>>();
        readonly HashSet<FastVec2i> unreadable = new HashSet<FastVec2i>();
        Queue<List<FastVec2i>> todo = new Queue<List<FastVec2i>>();
        volatile Queue<List<FastVec2i>> found;
        bool looking, told;
        volatile bool noServer, stopped;
        volatile int total, done;
        long lastLook = long.MinValue / 2, lastAnswer;
        int nextBatch, filled;

        // The ground of an area wanted at once, for a map drawn on parchment, ahead of everything else
        sealed class Area
        {
            public int X, Z, Across;
            public bool Listed;
            public readonly Queue<List<FastVec2i>> Todo = new Queue<List<FastVec2i>>();
            public readonly HashSet<int> Batches = new HashSet<int>();
            public readonly TaskCompletionSource<bool> Done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        readonly ConcurrentQueue<Area> areas = new ConcurrentQueue<Area>();
        const int AreaBatchesAhead = 4;

        public GroundFill(ICoreClientAPI capi, EnhancedMapModSystem mod, Action<EnhancedMapLandRequest> send)
        {
            this.capi = capi;
            this.mod = mod;
            this.send = send;
        }

        // Shown by the .em command; null when there's nothing going on
        public string Progress => total < WorthSaying || done >= total ? null : $"Working out the land you explored earlier: {100L * done / total}% ready";

        // Any thread: gets the ground of an area (in chunks) recorded. The task ends once it's all there, as far as it
        // can be had: what's loaded is read here, the rest comes from the server.
        public Task FetchArea(int chunkX, int chunkZ, int across)
        {
            if (stopped) return Task.CompletedTask;
            var area = new Area { X = chunkX, Z = chunkZ, Across = across };
            areas.Enqueue(area);
            return area.Done.Task;
        }

        // Main thread
        public void OnAnswer(EnhancedMapLand answer) => answers.Enqueue(answer);

        // Map thread
        public void OffThreadTick()
        {
            HeightStore heights = mod.Heights;
            if (stopped || heights == null || mod.Store == null) return;
            if (areas.TryPeek(out Area area))
            {
                try
                {
                    if (!area.Listed) ListArea(area, heights);
                    if (!noServer && (area.Todo.Count > 0 || area.Batches.Count > 0)) Work(heights, area);
                }
                catch (Exception e)
                {
                    capi.Logger.Warning("[enhancedmap] Could not get the ground for a map on parchment: {0}", e);
                    GiveUp();
                }
                if (noServer || area.Todo.Count == 0 && area.Batches.Count == 0)
                {
                    areas.TryDequeue(out _);
                    area.Done.TrySetResult(true);
                }
                return;
            }
            if (noServer) return;
            if (!mod.Config.NeedsLand())
            {
                // Chosen away: what's asked for may still come, the rest waits for next time
                if (todo.Count > 0) todo = new Queue<List<FastVec2i>>();
                if (waiting.Count == 0) { total = done = 0; lastLook = long.MinValue / 2; return; }
            }
            else if (todo.Count == 0 && waiting.Count == 0) { LookNow(heights); return; }

            try { Work(heights); }
            catch (Exception e)
            {
                capi.Logger.Warning("[enhancedmap] Could not fill in the ground of land that isn't loaded; it will fill in when you visit it. {0}", e);
                GiveUp();
            }
        }

        void GiveUp()
        {
            noServer = true;
            todo.Clear(); waiting.Clear();
            total = done = 0;
        }

        void ListArea(Area area, HeightStore heights)
        {
            area.Listed = true;
            var tiles = new Dictionary<FastVec2i, List<FastVec2i>>();
            for (int z = area.Z; z < area.Z + area.Across; z++)
            {
                for (int x = area.X; x < area.X + area.Across; x++)
                {
                    var cord = new FastVec2i(x, z);
                    if (!heights.NeedsCapture(x, z) || !mod.IsExplored(x, z) || unreadable.Contains(cord) || heights.Capture(capi, x, z)) continue;
                    var at = new FastVec2i(x / Tile, z / Tile);
                    if (!tiles.TryGetValue(at, out var tile)) tiles[at] = tile = new List<FastVec2i>();
                    tile.Add(cord);
                }
            }
            if (tiles.Count == 0 || noServer || !MapRecolor.ServerCanRead(capi, mod)) return;
            foreach (var tile in tiles.Values) area.Todo.Enqueue(tile);
            if (waiting.Count == 0) lastAnswer = Environment.TickCount64;
        }

        // Which explored land has no record, or one made under older rules. Now and then, since land can be missed.
        void LookNow(HeightStore heights)
        {
            if (looking)
            {
                if (found == null) return;
                looking = false;
                todo = found;
                found = null;
                int count = 0;
                foreach (var tile in todo) count += tile.Count;
                total = count; done = filled = 0;
                lastAnswer = Environment.TickCount64;
                if (count >= WorthSaying && !told)
                {
                    told = true;
                    capi.Event.EnqueueMainThreadTask(() => capi.ShowChatMessage("Enhanced Map: working out the land you explored earlier. Your map fills in over the next moments."), "enhancedmap-ground");
                }
                return;
            }
            long now = Environment.TickCount64;
            if (now - lastLook < LookAgainMs || !MapRecolor.ServerCanRead(capi, mod)) return;
            lastLook = now;
            looking = true;
            int px = mod.PlayerChunkX, pz = mod.PlayerChunkZ;
            var skip = new HashSet<FastVec2i>(unreadable);
            Task.Run(() =>
            {
                var order = new List<List<FastVec2i>>();
                try
                {
                    var tiles = new Dictionary<FastVec2i, List<FastVec2i>>();
                    foreach (var pair in mod.Explored)
                    {
                        if (stopped) return;
                        var cord = new FastVec2i((int)(pair.Key >> 32), (int)pair.Key);
                        if (!heights.NeedsCapture(cord.X, cord.Y) || skip.Contains(cord)) continue;
                        var at = new FastVec2i(cord.X / Tile, cord.Y / Tile);
                        if (!tiles.TryGetValue(at, out var tile)) tiles[at] = tile = new List<FastVec2i>();
                        tile.Add(cord);
                    }
                    order.AddRange(tiles.Values);
                    long Away(List<FastVec2i> t)
                    {
                        long dx = t[0].X / Tile - px / Tile, dz = t[0].Y / Tile - pz / Tile;
                        return dx * dx + dz * dz;
                    }
                    order.Sort((a, b) => Away(a).CompareTo(Away(b)));
                }
                catch (Exception e) { capi.Logger.Warning("[enhancedmap] Could not look for land without a record of its ground: {0}", e.Message); }
                found = new Queue<List<FastVec2i>>(order);
            });
        }

        void Work(HeightStore heights, Area area = null)
        {
            Queue<List<FastVec2i>> from = area?.Todo ?? todo;
            while (waiting.Count < (area != null ? AreaBatchesAhead : BatchesAhead) && from.Count > 0)
            {
                List<FastVec2i> tile = from.Dequeue();
                var request = new EnhancedMapLandRequest { Batch = ++nextBatch, Ground = true, X = new int[tile.Count], Z = new int[tile.Count] };
                for (int i = 0; i < tile.Count; i++) { request.X[i] = tile[i].X; request.Z[i] = tile[i].Y; }
                waiting[request.Batch] = tile;
                area?.Batches.Add(request.Batch);
                capi.Event.EnqueueMainThreadTask(() => { if (!stopped) send(request); }, "enhancedmap-ground");
            }

            while (answers.TryDequeue(out EnhancedMapLand answer))
            {
                if (!waiting.Remove(answer.Batch, out List<FastVec2i> asked)) continue;
                bool forArea = area != null && area.Batches.Remove(answer.Batch);
                lastAnswer = Environment.TickCount64;
                if (answer.Refused) { GiveUp(); return; }
                var missing = new HashSet<FastVec2i>(asked);
                foreach (LandGround land in LandGround.Unpack(answer.Land))
                {
                    var cord = new FastVec2i(land.X, land.Z);
                    // (recorded from the loaded land meanwhile: that is newer)
                    if (!missing.Remove(cord) || !heights.NeedsCapture(cord.X, cord.Y)) continue;
                    if (heights.Put(cord.X, cord.Y, land.Heights, land.Kinds) && mod.Config.NeedsLand()) mod.Masker?.InvalidateAround(cord);
                    if (!forArea) filled++;
                }
                unreadable.UnionWith(missing);
                if (forArea) continue;
                done += asked.Count;
                if (todo.Count == 0 && waiting.Count == 0 && total >= WorthSaying)
                    capi.Logger.Notification("[enhancedmap] Filled in the ground of {0} chunks explored earlier, {1} couldn't be read", filled, unreadable.Count);
            }

            if (capi.IsGamePaused) lastAnswer = Environment.TickCount64; // (nobody answers while it is)
            if (waiting.Count > 0 && Environment.TickCount64 - lastAnswer > AnswerTimeoutMs)
            {
                capi.Logger.Warning("[enhancedmap] The server didn't send the ground of land that isn't loaded; it will fill in when you visit it");
                GiveUp();
            }
        }

        public void Dispose() => stopped = true;
    }
}
