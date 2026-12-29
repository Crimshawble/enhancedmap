using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Cairo;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Path = System.IO.Path;
using HarmonyLib;
using ProtoBuf;
using SkiaSharp;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace EnhancedMap
{
    // Drawing a map: blank parchment in the main hand, ink and quill (the game's writing tool) in the off hand, "Draw a
    // map" chosen in the tool mode menu, hold right-click. A new map covers 1024 by 1024 blocks around you (maps from
    // before 1.13.36 cover 512), placed to take in as much as you remember, and shows what you remember of it, drawn in
    // your map style, with your places marked. Sneak and right-click a map with ink and quill to name it. A drawn map in
    // hand with ink and quill in the off hand is
    // drawn on again (what you remember now goes over the old picture). Right-click a map to read it.
    //
    // The picture is made by the client (memory and the map's pictures live there) and kept by the server as a
    // PNG file per map, so a map can change hands and every player sees the same paper; the item only carries
    // the map's number.
    [ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
    public class EnhancedMapDraw
    {
        public int Blocks;           // how many blocks the map spans each way
        public int ChunkX, ChunkZ;   // the map's north-west corner, in chunks
        public int MapId;   // 0: a new map from parchment
        public string Places;        // PaperPlaces.Write
        public byte[] Png;
        public string Style;
    }

    // Naming a map (sneak and right-click it with ink and quill in the off hand)
    [ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
    public class EnhancedMapName
    {
        public int MapId;
        public string Name;   // empty: no name
    }

    [ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
    public class EnhancedMapPictureRequest
    {
        public int MapId;
        public bool Thumb;  // just the small picture shown on the item (fields go by name, so this is field 2)
    }

    [ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
    public class EnhancedMapPicture
    {
        public int MapId;
        public string Places;  // the places marked on it (PaperPlaces.Write)
        public byte[] Png; // empty: the server has no picture for this map. With Thumb: see PaperMaps.Thumbnail
        public bool Thumb;
    }

    public static class PaperMaps
    {
        public const int NewMapBlocks = 1024;   // a new map's size each way
        public const int OldMapBlocks = 512;    // maps drawn before 1.13.36
        public const int Scale = 2;             // pixels per block on the paper, so lines and icons stay smooth

        // How many blocks a map spans each way
        public static int BlocksOf(ITreeAttribute a) => a.GetInt("blocks", OldMapBlocks) == NewMapBlocks ? NewMapBlocks : OldMapBlocks;
        public const float DrawSeconds = 3.5f;
        public const int MaxNameLength = 40;
        public const string ItemCode = "papermap";

        // A drawing in progress, per side (the client's and the server's entity are different objects)
        internal sealed class Job
        {
            public int ChunkX, ChunkZ, MapId, Blocks;
            public Task<PaperMapClient.Drawn> Picture; // client only
            public bool Sent;
            public int Strokes;
        }
        static readonly ConditionalWeakTable<EntityAgent, Job> jobs = new ConditionalWeakTable<EntityAgent, Job>();

        internal static bool IsDrawing(EntityAgent entity) => entity != null && jobs.TryGetValue(entity, out _);
        internal static void EndDrawing(EntityAgent entity) { if (entity != null) jobs.Remove(entity); }

        // Ink and quill (or any writing tool, as the game's books see it) in the off hand
        public static bool HasWritingTool(EntityAgent entity)
        {
            JsonObject attributes = entity?.LeftHandItemSlot?.Itemstack?.Collectible?.Attributes;
            return attributes != null && attributes["writingTool"].AsBool(false);
        }

        public static bool IsParchment(ItemStack stack)
        {
            AssetLocation code = stack?.Collectible?.Code;
            return code != null && code.Domain == "game" && code.Path == "paper-parchment";
        }

        // Whether "Draw a map" is chosen in parchment's tool mode menu (kept on the player, so the parchment stack
        // stays plain and stacks with other parchment)
        public const string DrawModeKey = "enhancedmapDrawMode";
        public static bool DrawModeOn(EntityAgent entity) => entity?.WatchedAttributes?.GetBool(DrawModeKey) == true;

        // A name as typed: one line, no markup, not too long
        public static string CleanName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            var sb = new StringBuilder();
            foreach (char c in name.Trim()) if (!char.IsControl(c) && c != '<' && c != '>') sb.Append(c);
            string clean = sb.ToString().Trim();
            return clean.Length > MaxNameLength ? clean.Substring(0, MaxNameLength).TrimEnd() : clean;
        }

        public static bool IsBlankParchment(ItemStack stack)
        {
            AssetLocation code = stack?.Collectible?.Code;
            return code != null && code.Domain == "game" && code.Path == "paper-parchment" && stack.Attributes.Count == 0;
        }

        // The game's ink and quill, for the help shown in the hand
        static ItemStack[] inkStacks;
        public static ItemStack[] InkStacks(IWorldAccessor world)
        {
            if (inkStacks != null) return inkStacks;
            Item ink = world.GetItem(new AssetLocation("game:inkandquill"));
            return inkStacks = ink != null ? new[] { new ItemStack(ink) } : Array.Empty<ItemStack>();
        }

        public static int ChunkOf(double blockCoord) => (int)Math.Floor(blockCoord / 32);

        // A map's north-west corner, in chunks (maps before 1.13.35 sat on a fixed grid of 512-block squares)
        public static void OriginOf(ITreeAttribute a, out int chunkX, out int chunkZ)
        {
            if (a.HasAttribute("chunkX"))
            {
                chunkX = a.GetInt("chunkX");
                chunkZ = a.GetInt("chunkZ");
                return;
            }
            chunkX = a.GetInt("regionX") * (OldMapBlocks / 32);
            chunkZ = a.GetInt("regionZ") * (OldMapBlocks / 32);
        }

        // Where a new map drawn at (x, z) goes: the square of that many blocks, on chunk lines, that holds as much of
        // what you remember as it can while keeping you at least an eighth of its width inside it. Of equally good
        // choices, the one most centered on you. Safe from any thread.
        public static void FrameAround(MemoryStore store, double x, double z, double now, float hoursPerDay, int blocks, out int chunkX, out int chunkZ)
        {
            int C = blocks / 32, M = Math.Max(1, C / 8), Span = 2 * (C - M) - 1;   // chunks that any choice can cover
            int pcx = ChunkOf(x), pcz = ChunkOf(z);
            int sx = pcx - (C - 1 - M), sz = pcz - (C - 1 - M);                      // the window's first chunk
            // How much is remembered in each chunk (16 memory cells, each 1 when clear and 0 when forgotten)
            var known = new float[Span * Span];
            for (int j = 0; j < Span; j++)
                for (int i = 0; i < Span; i++)
                {
                    float sum = 0;
                    for (int k = 0; k < 16; k++) sum += 1 - store.Cover((sx + i) * 4 + k % 4, (sz + j) * 4 + k / 4, now, hoursPerDay);
                    known[j * Span + i] = sum;
                }
            // Summed area table, so each choice's total is four lookups
            int S1 = Span + 1;
            var table = new double[S1 * S1];
            for (int j = 0; j < Span; j++)
                for (int i = 0; i < Span; i++)
                    table[(j + 1) * S1 + i + 1] = known[j * Span + i] + table[j * S1 + i + 1] + table[(j + 1) * S1 + i] - table[j * S1 + i];
            double best = double.MinValue;
            chunkX = pcx - C / 2; chunkZ = pcz - C / 2;
            int choices = C - 2 * M;   // corner positions along each axis
            for (int oj = 0; oj < choices; oj++)
                for (int oi = 0; oi < choices; oi++)
                {
                    double total = table[(oj + C) * S1 + oi + C] - table[oj * S1 + oi + C] - table[(oj + C) * S1 + oi] + table[oj * S1 + oi];
                    int cx0 = sx + oi, cz0 = sz + oj;
                    double off = Math.Abs(cx0 + C / 2.0 - (pcx + 0.5)) + Math.Abs(cz0 + C / 2.0 - (pcz + 0.5));
                    // A cell's worth of memory outweighs any amount of centering
                    double score = total - off * 0.01;
                    if (score > best) { best = score; chunkX = cx0; chunkZ = cz0; }
                }
        }

        // Both sides. mapId 0 starts a new map around where you stand; otherwise the map's own area is drawn again.
        internal static void StartDrawing(ItemSlot slot, EntityAgent byEntity, int mapId, int chunkX, int chunkZ, int blocks)
        {
            var job = new Job { ChunkX = chunkX, ChunkZ = chunkZ, MapId = mapId, Blocks = blocks };
            if (byEntity.World.Side == EnumAppSide.Client)
            {
                var mod = EnhancedMapModSystem.ClientInstance;
                var capi = byEntity.World.Api as ICoreClientAPI;
                if (mod?.Paper == null || mod.Store == null || !mod.Masker.Ready)
                {
                    capi?.TriggerIngameError(slot.Itemstack?.Collectible, "nomemory", Lang.Get("enhancedmap:papermap-notready"));
                    return;
                }
                if (!mod.ServerHasMod)
                {
                    capi?.TriggerIngameError(slot.Itemstack?.Collectible, "noserver", Lang.Get("enhancedmap:papermap-noserver"));
                    return;
                }
                // A new map is framed around what you remember near you (the server only checks you're on it)
                if (mapId == 0)
                {
                    FrameAround(mod.Store, byEntity.Pos.X, byEntity.Pos.Z, mod.DisplayNow, mod.HoursPerDay, job.Blocks, out int fx, out int fz);
                    job.ChunkX = fx; job.ChunkZ = fz;
                }
                job.Picture = mod.Paper.Compose(job.ChunkX, job.ChunkZ, job.Blocks, mapId);
            }
            jobs.AddOrUpdate(byEntity, job);
        }

        // Both sides: keeps the drawing going, with the sound of drawing on parchment; the client sends the
        // finished picture
        internal static bool StepDrawing(float secondsUsed, EntityAgent byEntity)
        {
            if (!jobs.TryGetValue(byEntity, out Job job)) return false;
            IWorldAccessor world = byEntity.World;
            int strokes = (int)(secondsUsed / 0.7f);
            if (strokes > job.Strokes && secondsUsed < DrawSeconds)
            {
                job.Strokes = strokes;
                IPlayer player = (byEntity as EntityPlayer)?.Player;
                world.PlaySoundAt(new AssetLocation("game:sounds/player/chalkdraw" + (world.Rand.Next(3) + 1)),
                    byEntity.Pos.X, byEntity.Pos.Y + 1, byEntity.Pos.Z, player, true, 8, 0.5f);
            }
            if (world.Side == EnumAppSide.Server) return true; // the client ends it once it has sent the picture

            if (job.Sent) return false;
            if (secondsUsed < DrawSeconds) return true;
            var capi = (ICoreClientAPI)world.Api;
            if (job.Picture == null) return false;
            if (!job.Picture.IsCompleted) return secondsUsed < DrawSeconds + 20; // still drawing a big area
            if (job.Picture.IsFaulted || job.Picture.Result?.Png == null)
            {
                if (job.Picture.IsFaulted) capi.Logger.Error("[enhancedmap] Drawing a map failed: {0}", job.Picture.Exception);
                capi.TriggerIngameError(null, "drawfailed", Lang.Get("enhancedmap:papermap-failed"));
                job.Sent = true;
                return false;
            }
            job.Sent = true;
            EnhancedMapModSystem.ClientInstance?.SendPaper(new EnhancedMapDraw
            {
                ChunkX = job.ChunkX, ChunkZ = job.ChunkZ, MapId = job.MapId, Blocks = job.Blocks,
                Png = job.Picture.Result.Png, Places = job.Picture.Result.Places,
                Style = EnhancedMapConfig.StyleFantasy, // always (the mod keeps it, in case that changes)
            });
            return false;
        }

        // ---------------------------------------------------------------- server

        // The folder a world's map pictures are kept in, on the server
        static string Folder(ICoreServerAPI sapi) =>
            sapi.GetOrCreateDataPath(Path.Combine("ModData", "enhancedmap", sapi.World.SavegameIdentifier, "papermaps"));

        // A PNG of this size, as its first bytes tell (what players send is handed on to others)
        public static bool IsPicture(byte[] png, int size)
        {
            ReadOnlySpan<byte> start = stackalloc byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82 };
            return png.Length > 33 && png.AsSpan(0, 16).SequenceEqual(start)
                && System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) == size
                && System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)) == size;
        }

        internal static void ServerDraw(ICoreServerAPI sapi, IServerPlayer player, EnhancedMapDraw msg)
        {
            EntityAgent entity = player.Entity;
            ItemSlot slot = player.InventoryManager?.ActiveHotbarSlot;
            if (entity == null || slot?.Itemstack == null || msg.Png == null || msg.Png.Length == 0 || msg.Png.Length > 16_000_000 || !IsPicture(msg.Png, msg.Blocks * Scale)) return;
            if (!HasWritingTool(entity))
            {
                player.SendIngameError("noink", Lang.GetL(player.LanguageCode, "enhancedmap:papermap-noink"));
                return;
            }

            bool fresh = msg.MapId == 0;
            if (fresh)
            {
                if (!IsBlankParchment(slot.Itemstack) || msg.Blocks != NewMapBlocks) return;
                // You're on the map (a step over its edge while drawing still counts)
                int pcx = ChunkOf(entity.Pos.X), pcz = ChunkOf(entity.Pos.Z), chunks = msg.Blocks / 32;
                if (pcx < msg.ChunkX - 1 || pcx > msg.ChunkX + chunks || pcz < msg.ChunkZ - 1 || pcz > msg.ChunkZ + chunks) return;
            }
            else if (!(slot.Itemstack.Collectible is ItemPaperMap) || slot.Itemstack.Attributes.GetInt("mapId") != msg.MapId
                     || BlocksOf(slot.Itemstack.Attributes) != msg.Blocks)
            {
                return;
            }

            int id = msg.MapId;
            if (fresh)
            {
                id = sapi.WorldManager.SaveGame.GetData("enhancedmap:papermapcount", 0) + 1;
                sapi.WorldManager.SaveGame.StoreData("enhancedmap:papermapcount", id);
            }
            try
            {
                SafeFile.Write(Path.Combine(Folder(sapi), id + ".png"), msg.Png);
                SafeFile.Write(Path.Combine(Folder(sapi), id + ".places.txt"), msg.Places?.Length <= 100_000 ? msg.Places : "");
            }
            catch (Exception e)
            {
                sapi.Logger.Error("[enhancedmap] Could not save map {0}: {1}", id, e.Message);
                return;
            }

            double now = sapi.World.Calendar.TotalDays;
            if (fresh)
            {
                Item item = sapi.World.GetItem(new AssetLocation("enhancedmap", ItemCode));
                if (item == null) return;
                var map = new ItemStack(item);
                map.Attributes.SetInt("mapId", id);
                map.Attributes.SetInt("chunkX", msg.ChunkX);
                map.Attributes.SetInt("chunkZ", msg.ChunkZ);
                map.Attributes.SetInt("blocks", msg.Blocks);
                map.Attributes.SetInt("version", 1);
                map.Attributes.SetString("drawnBy", player.PlayerName);
                map.Attributes.SetString("drawnByUid", player.PlayerUID);
                map.Attributes.SetString("style", msg.Style ?? "");
                map.Attributes.SetDouble("drawnDay", now);
                slot.TakeOut(1);
                if (slot.Empty) slot.Itemstack = map;
                else if (!player.InventoryManager.TryGiveItemstack(map, true)) sapi.World.SpawnItemEntity(map, entity.Pos.XYZ);
                slot.MarkDirty();
                sapi.Logger.Notification("[enhancedmap] {0} drew map {1} (corner at {2}, {3}; {4} KB)", player.PlayerName, id, msg.ChunkX * 32, msg.ChunkZ * 32, msg.Png.Length / 1024);
            }
            else
            {
                ITreeAttribute a = slot.Itemstack.Attributes;
                a.SetInt("version", a.GetInt("version", 1) + 1);
                a.SetString("drawnBy", player.PlayerName);
                a.SetString("drawnByUid", player.PlayerUID);
                a.SetString("style", msg.Style ?? "");
                a.SetDouble("drawnDay", now);
                slot.MarkDirty();
                sapi.Logger.Notification("[enhancedmap] {0} drew on map {1} again ({2} KB)", player.PlayerName, id, msg.Png.Length / 1024);
            }
            CarbonInk.Use(sapi, player);
        }

        internal static byte[] ServerPicture(ICoreServerAPI sapi, int mapId)
        {
            if (mapId <= 0) return Array.Empty<byte>();
            try
            {
                string path = Path.Combine(Folder(sapi), mapId + ".png");
                return File.Exists(path) ? File.ReadAllBytes(path) : Array.Empty<byte>();
            }
            catch (Exception e)
            {
                sapi.Logger.Warning("[enhancedmap] Could not read map {0}: {1}", mapId, e.Message);
                return Array.Empty<byte>();
            }
        }

        internal static string ServerPlaces(ICoreServerAPI sapi, int mapId)
        {
            if (mapId <= 0) return "";
            try
            {
                string path = Path.Combine(Folder(sapi), mapId + ".places.txt");
                return File.Exists(path) ? File.ReadAllText(path) : "";
            }
            catch (Exception e)
            {
                sapi.Logger.Warning("[enhancedmap] Could not read map {0}'s places: {1}", mapId, e.Message);
                return "";
            }
        }

        // The small picture shown on the item: how much ink covers each of ThumbSize by ThumbSize spots of the
        // map (0 none to 255 solid), worked out once per map picture and kept while the server runs
        public const int ThumbSize = 32;
        static readonly Dictionary<int, (DateTime written, byte[] ink)> thumbs = new Dictionary<int, (DateTime, byte[])>();

        internal static byte[] ServerThumbnail(ICoreServerAPI sapi, int mapId)
        {
            if (mapId <= 0) return Array.Empty<byte>();
            try
            {
                string path = Path.Combine(Folder(sapi), mapId + ".png");
                if (!File.Exists(path)) return Array.Empty<byte>();
                DateTime written = File.GetLastWriteTimeUtc(path);
                lock (thumbs)
                {
                    if (thumbs.TryGetValue(mapId, out var have) && have.written == written) return have.ink;
                }
                byte[] ink = Thumbnail(File.ReadAllBytes(path)) ?? Array.Empty<byte>();
                lock (thumbs) thumbs[mapId] = (written, ink);
                return ink;
            }
            catch (Exception e)
            {
                sapi.Logger.Warning("[enhancedmap] Could not make map {0}'s small picture: {1}", mapId, e.Message);
                return Array.Empty<byte>();
            }
        }

        // From a kept picture (PNG) to the item's small picture: for each of ThumbSize by ThumbSize spots, how much of
        // its paper the ink covers, then how much of it has land drawn (0 to 255 each; ink values first)
        public static byte[] Thumbnail(byte[] png)
        {
            byte[] decoded = PaperMapClient.Decode(png);
            if (decoded == null) return null;
            byte[] stored = PaperMapClient.Stored(decoded, 0, 0);
            int N = PaperMapClient.SizeOf(stored);
            const int T = ThumbSize;
            int Step = N / T;
            var ink = new byte[2 * T * T];
            for (int ty = 0; ty < T; ty++)
            {
                for (int tx = 0; tx < T; tx++)
                {
                    float sum = 0, land = 0;
                    for (int y = ty * Step; y < ty * Step + Step; y++)
                    {
                        int row = y * N * 4;
                        for (int x = tx * Step; x < tx * Step + Step; x++)
                        {
                            int i = row + x * 4;
                            sum += stored[i + 2] * stored[i + 1];
                            land += stored[i + 1];
                        }
                    }
                    ink[ty * T + tx] = (byte)GameMath.Clamp((int)(sum / (Step * Step * 255f) + 0.5f), 0, 255);
                    ink[T * T + ty * T + tx] = (byte)GameMath.Clamp((int)(land / (Step * Step) + 0.5f), 0, 255);
                }
            }
            return ink;
        }

        // A player names the map in their hand (with ink and quill in the off hand)
        internal static void ServerName(ICoreServerAPI sapi, IServerPlayer player, EnhancedMapName msg)
        {
            ItemSlot slot = player.InventoryManager?.ActiveHotbarSlot;
            ItemStack stack = slot?.Itemstack;
            if (stack == null || !(stack.Collectible is ItemPaperMap) || stack.Attributes.GetInt("mapId") != msg.MapId || msg.MapId <= 0) return;
            if (!HasWritingTool(player.Entity))
            {
                player.SendIngameError("noink", Lang.GetL(player.LanguageCode, "enhancedmap:papermap-noink"));
                return;
            }
            string name = CleanName(msg.Name);
            if (name.Length == 0) stack.Attributes.RemoveAttribute("name");
            else stack.Attributes.SetString("name", name);
            slot.MarkDirty();
            sapi.Logger.Notification("[enhancedmap] {0} named map {1} \"{2}\"", player.PlayerName, msg.MapId, name);
        }
    }

    // The drawn map item
    public class ItemPaperMap : Item
    {
        WorldInteraction[] help;

        public override void OnLoaded(ICoreAPI api)
        {
            base.OnLoaded(api);
            if (api.Side != EnumAppSide.Client) return;
            ItemStack[] ink = PaperMaps.InkStacks(api.World);
            help = new[]
            {
                new WorldInteraction { ActionLangCode = "enhancedmap:heldhelp-readmap", MouseButton = EnumMouseButton.Right },
                new WorldInteraction { ActionLangCode = "enhancedmap:heldhelp-redrawmap", MouseButton = EnumMouseButton.Right, Itemstacks = ink },
                new WorldInteraction { ActionLangCode = "enhancedmap:heldhelp-namemap", MouseButton = EnumMouseButton.Right, HotKeyCode = "shift", Itemstacks = ink },
            };
        }

        public override void OnHeldInteractStart(ItemSlot slot, EntityAgent byEntity, BlockSelection blockSel, EntitySelection entitySel, bool firstEvent, ref EnumHandHandling handling)
        {
            handling = EnumHandHandling.PreventDefault;
            if (!firstEvent) return;
            ITreeAttribute a = slot.Itemstack.Attributes;
            int mapId = a.GetInt("mapId");
            if (PaperMaps.HasWritingTool(byEntity) && mapId > 0 && byEntity.Controls.ShiftKey)
            {
                if (byEntity.World.Side == EnumAppSide.Client) EnhancedMapModSystem.ClientInstance?.Paper?.OpenNaming(slot.Itemstack);
                return;
            }
            if (PaperMaps.HasWritingTool(byEntity) && mapId > 0)
            {
                PaperMaps.OriginOf(a, out int ox, out int oz);
                PaperMaps.StartDrawing(slot, byEntity, mapId, ox, oz, PaperMaps.BlocksOf(a));
                return;
            }
            if (byEntity.World.Side == EnumAppSide.Client) EnhancedMapModSystem.ClientInstance?.Paper?.Open(slot.Itemstack);
        }

        public override bool OnHeldInteractStep(float secondsUsed, ItemSlot slot, EntityAgent byEntity, BlockSelection blockSel, EntitySelection entitySel)
            => PaperMaps.StepDrawing(secondsUsed, byEntity);

        public override void OnHeldInteractStop(float secondsUsed, ItemSlot slot, EntityAgent byEntity, BlockSelection blockSel, EntitySelection entitySel)
            => PaperMaps.EndDrawing(byEntity);

        public override bool OnHeldInteractCancel(float secondsUsed, ItemSlot slot, EntityAgent byEntity, BlockSelection blockSel, EntitySelection entitySel, EnumItemUseCancelReason cancelReason)
        {
            PaperMaps.EndDrawing(byEntity);
            return true;
        }

        // Each map shows a small picture of its own land on the paper, wherever it's drawn (slot, hand, ground)
        public override void OnBeforeRender(ICoreClientAPI capi, ItemStack itemstack, EnumItemRenderTarget target, ref ItemRenderInfo renderinfo)
        {
            base.OnBeforeRender(capi, itemstack, target, ref renderinfo);
            MultiTextureMeshRef mesh = EnhancedMapModSystem.ClientInstance?.Paper?.Thumbs?.MeshFor(this, itemstack);
            if (mesh != null) renderinfo.ModelRef = mesh;
        }

        // A named map is called by its name, like the game's books by their titles
        public override string GetHeldItemName(ItemStack itemStack)
        {
            string name = itemStack?.Attributes?.GetString("name");
            return string.IsNullOrEmpty(name) ? base.GetHeldItemName(itemStack) : name;
        }

        public override void GetHeldItemInfo(ItemSlot inSlot, StringBuilder dsc, IWorldAccessor world, bool withDebugInfo)
        {
            base.GetHeldItemInfo(inSlot, dsc, world, withDebugInfo);
            ITreeAttribute a = inSlot.Itemstack.Attributes;
            if (a.GetInt("mapId") <= 0)
            {
                dsc.AppendLine(Lang.Get("enhancedmap:papermap-blank"));
                return;
            }
            string by = a.GetString("drawnBy");
            if (!string.IsNullOrEmpty(by)) dsc.AppendLine(Lang.Get("enhancedmap:papermap-drawnby", by));
            double days = world.Calendar.TotalDays - a.GetDouble("drawnDay");
            if (days < 1) dsc.AppendLine(Lang.Get("enhancedmap:papermap-drawn-today"));
            else dsc.AppendLine(Lang.Get("enhancedmap:papermap-drawn-daysago", (int)days));
        }

        public override WorldInteraction[] GetHeldInteractionHelp(ItemSlot inSlot)
            => help != null ? help.Append(base.GetHeldInteractionHelp(inSlot)) : base.GetHeldInteractionHelp(inSlot);
    }

    // Drawing on blank parchment (the game's parchment is a book: a writing tool opens its writing dialog, and sneaking
    // sets it down; with "Draw a map" chosen in the tool mode menu, right-click draws instead)
    [HarmonyPatch(typeof(ItemBook), nameof(ItemBook.OnHeldInteractStart))]
    static class ParchmentDrawStartPatch
    {
        static bool Prefix(ItemSlot slot, EntityAgent byEntity, bool firstEvent, ref EnumHandHandling handling)
        {
            if (byEntity == null || slot?.Itemstack == null || !PaperMaps.HasWritingTool(byEntity)) return true;
            if (!PaperMaps.IsParchment(slot.Itemstack) || !PaperMaps.DrawModeOn(byEntity) || byEntity.Controls.ShiftKey) return true;
            // Drawing needs Enhanced Map's map item (only there when the server runs Enhanced Map)
            if (byEntity.World.GetItem(new AssetLocation("enhancedmap", PaperMaps.ItemCode)) == null) return true;
            handling = EnumHandHandling.PreventDefault;
            if (!firstEvent) return false;
            if (!PaperMaps.IsBlankParchment(slot.Itemstack))
            {
                (byEntity.World.Api as ICoreClientAPI)?.TriggerIngameError(slot.Itemstack.Collectible, "written", Lang.Get("enhancedmap:papermap-written"));
                return false;
            }
            PaperMaps.StartDrawing(slot, byEntity, 0, 0, 0, PaperMaps.NewMapBlocks);
            return false;
        }
    }

    // The book doesn't override these, so they're patched where it gets them, for a drawing in progress only
    [HarmonyPatch(typeof(CollectibleObject), nameof(CollectibleObject.OnHeldInteractStep))]
    static class ParchmentDrawStepPatch
    {
        static bool Prefix(CollectibleObject __instance, float secondsUsed, EntityAgent byEntity, ref bool __result)
        {
            if (!(__instance is ItemBook) || !PaperMaps.IsDrawing(byEntity)) return true;
            __result = PaperMaps.StepDrawing(secondsUsed, byEntity);
            return false;
        }
    }

    [HarmonyPatch(typeof(CollectibleObject), nameof(CollectibleObject.OnHeldInteractStop))]
    static class ParchmentDrawStopPatch
    {
        static void Prefix(CollectibleObject __instance, EntityAgent byEntity)
        {
            if (__instance is ItemBook) PaperMaps.EndDrawing(byEntity);
        }
    }

    [HarmonyPatch(typeof(CollectibleObject), nameof(CollectibleObject.OnHeldInteractCancel))]
    static class ParchmentDrawCancelPatch
    {
        static void Prefix(CollectibleObject __instance, EntityAgent byEntity)
        {
            if (__instance is ItemBook) PaperMaps.EndDrawing(byEntity);
        }
    }

    // The help shown while holding parchment: drawing a map
    [HarmonyPatch(typeof(ItemBook), nameof(ItemBook.GetHeldInteractionHelp))]
    static class ParchmentDrawHelpPatch
    {
        static WorldInteraction[] help;

        static void Postfix(ItemSlot inSlot, ref WorldInteraction[] __result)
        {
            if (!PaperMaps.IsParchment(inSlot?.Itemstack)) return;
            var capi = EnhancedMapModSystem.ClientInstance?.ClientApi;
            if (capi == null || capi.World.GetItem(new AssetLocation("enhancedmap", PaperMaps.ItemCode)) == null) return;
            if (help == null)
            {
                help = new[]
                {
                    new WorldInteraction
                    {
                        ActionLangCode = "enhancedmap:heldhelp-drawmode", HotKeyCode = "toolmodeselect", MouseButton = EnumMouseButton.None,
                        Itemstacks = PaperMaps.InkStacks(capi.World),
                    },
                };
            }
            __result = (__result ?? Array.Empty<WorldInteraction>()).Append(help);
        }
    }

    // Parchment's tool mode menu, with ink and quill in the off hand: Write (the game's writing dialog) or Draw a map
    static class ParchmentModes
    {
        static SkillItem[] modes;

        internal static bool Applies(ItemSlot slot, IPlayer player)
        {
            EntityAgent entity = player?.Entity;
            if (entity == null || !PaperMaps.IsParchment(slot?.Itemstack) || !PaperMaps.HasWritingTool(entity)) return false;
            return entity.World.GetItem(new AssetLocation("enhancedmap", PaperMaps.ItemCode)) != null;
        }

        internal static SkillItem[] Modes(ICoreClientAPI capi)
        {
            if (modes != null) return modes;
            ItemStack ink = PaperMaps.InkStacks(capi.World)?.FirstOrDefault();
            Item map = capi.World.GetItem(new AssetLocation("enhancedmap", PaperMaps.ItemCode));
            modes = new[]
            {
                Mode(capi, "write", "enhancedmap:papermode-write", ink),
                Mode(capi, "drawmap", "enhancedmap:papermode-draw", map != null ? new ItemStack(map) : null),
            };
            return modes;
        }

        static SkillItem Mode(ICoreClientAPI capi, string code, string langKey, ItemStack icon)
        {
            var slot = icon != null ? new DummySlot(icon) : null;
            return new SkillItem
            {
                Code = new AssetLocation("enhancedmap", code),
                Name = Lang.Get(langKey),
                RenderHandler = slot == null ? null : (AssetLocation c, float dt, double x, double y) =>
                {
                    float size = (float)GuiElement.scaled(GuiElementPassiveItemSlot.unscaledSlotSize);
                    capi.Render.RenderItemstackToGui(slot, x + size / 2, y + size / 2, 50, size / 2, ColorUtil.WhiteArgb, true, false, false);
                },
            };
        }
    }

    [HarmonyPatch(typeof(CollectibleObject), nameof(CollectibleObject.GetToolModes))]
    static class ParchmentGetModesPatch
    {
        static bool Prefix(ItemSlot slot, IClientPlayer forPlayer, ref SkillItem[] __result)
        {
            if (!ParchmentModes.Applies(slot, forPlayer) || !(forPlayer.Entity.World.Api is ICoreClientAPI capi)) return true;
            __result = ParchmentModes.Modes(capi);
            return false;
        }
    }

    [HarmonyPatch(typeof(CollectibleObject), nameof(CollectibleObject.GetToolMode))]
    static class ParchmentGetModePatch
    {
        static bool Prefix(ItemSlot slot, IPlayer byPlayer, ref int __result)
        {
            if (!ParchmentModes.Applies(slot, byPlayer)) return true;
            __result = PaperMaps.DrawModeOn(byPlayer.Entity) ? 1 : 0;
            return false;
        }
    }

    [HarmonyPatch(typeof(CollectibleObject), nameof(CollectibleObject.SetToolMode))]
    static class ParchmentSetModePatch
    {
        static bool Prefix(ItemSlot slot, IPlayer byPlayer, int toolMode)
        {
            if (!ParchmentModes.Applies(slot, byPlayer)) return true;
            byPlayer.Entity.WatchedAttributes.SetBool(PaperMaps.DrawModeKey, toolMode == 1);
            return false;
        }
    }

    // Naming a map: a small box to type its name, as the game's books take a title
    public class GuiDialogNameMap : GuiDialog
    {
        readonly int mapId;
        readonly string current;
        readonly Action<string> done;

        public GuiDialogNameMap(ICoreClientAPI capi, int mapId, string current, Action<string> done) : base(capi)
        {
            this.mapId = mapId;
            this.current = current ?? "";
            this.done = done;
        }

        public override string ToggleKeyCombinationCode => null;

        public override void OnGuiOpened()
        {
            base.OnGuiOpened();
            ElementBounds input = ElementBounds.Fixed(0, 30, 300, 30);
            ElementBounds cancel = ElementBounds.Fixed(0, 75, 0, 0).WithFixedPadding(10, 2);
            ElementBounds save = ElementBounds.Fixed(0, 75, 0, 0).WithFixedPadding(10, 2).WithAlignment(EnumDialogArea.RightFixed);
            ElementBounds bg = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
            bg.BothSizing = ElementSizing.FitToChildren;
            bg.WithChildren(input, cancel, save);
            ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);
            SingleComposer = capi.Gui.CreateCompo("enhancedmap-namemap", dialogBounds)
                .AddShadedDialogBG(bg)
                .AddDialogTitleBar(Lang.Get("enhancedmap:papermap-namedialog"), () => TryClose())
                .BeginChildElements(bg)
                    .AddTextInput(input, null, CairoFont.WhiteSmallText(), "name")
                    .AddSmallButton(Lang.Get("enhancedmap:papermap-cancel"), () => TryClose(), cancel)
                    .AddSmallButton(Lang.Get("enhancedmap:papermap-save"), Save, save)
                .EndChildElements()
                .Compose();
            GuiElementTextInput text = SingleComposer.GetTextInput("name");
            text.SetMaxLength(PaperMaps.MaxNameLength);
            // (1.23 changed what SetValue returns, so it's called by name to work on both)
            typeof(GuiElementEditableTextBase).GetMethod("SetValue", new[] { typeof(string), typeof(bool) })?.Invoke(text, new object[] { current, true });
            text.SetPlaceHolderText(Lang.Get("enhancedmap:papermap-nameplaceholder"));
            SingleComposer.FocusElement(text.TabIndex);
        }

        bool Save()
        {
            done?.Invoke(PaperMaps.CleanName(SingleComposer.GetTextInput("name").GetText()));
            TryClose();
            return true;
        }

        public override void OnKeyDown(KeyEvent args)
        {
            if (args.KeyCode == (int)GlKeys.Enter || args.KeyCode == (int)GlKeys.KeypadEnter)
            {
                Save();
                args.Handled = true;
                return;
            }
            base.OnKeyDown(args);
        }

        public override bool PrefersUngrabbedMouse => true;
    }

    // ---------------------------------------------------------------- client: drawing and reading

    public class PaperMapClient
    {
        readonly ICoreClientAPI capi;
        readonly EnhancedMapModSystem mod;
        // A map as the server keeps it: its picture (decoded BGRA, as kept) and the places marked on it
        public class Kept
        {
            public byte[] Picture;
            public PaperPlace[] Places;
        }

        // What a drawing produced, to send to the server
        public class Drawn
        {
            public byte[] Png;
            public string Places;
        }

        // Pictures by map number (the newest few)
        readonly Dictionary<int, Kept> cache = new Dictionary<int, Kept>();
        readonly LinkedList<int> cacheOrder = new LinkedList<int>();
        const int CacheSize = 8;
        readonly Dictionary<int, List<TaskCompletionSource<Kept>>> waiting = new Dictionary<int, List<TaskCompletionSource<Kept>>>();
        // Which version of each map the cached picture is
        readonly Dictionary<int, int> cachedVersion = new Dictionary<int, int>();
        GuiDialogPaperMap dialog;

        // Scratch for drawing (one drawing at a time)
        MapSymbols symbolBuilder;
        readonly ImageSurface[][] atlases = new ImageSurface[2][];
        readonly object drawLock = new object();
        const int GroundWaitMs = 10_000;

        public readonly PaperThumbs Thumbs;

        public PaperMapClient(ICoreClientAPI capi, EnhancedMapModSystem mod)
        {
            this.capi = capi;
            this.mod = mod;
            if (capi != null) Thumbs = new PaperThumbs(capi, mod);
        }

        // Main thread: a picture from the server
        public void OnPicture(EnhancedMapPicture msg)
        {
            if (msg.Thumb)
            {
                Thumbs.OnThumb(msg.MapId, msg.Png);
                return;
            }
            byte[] bgra = null;
            try
            {
                if (msg.Png != null && msg.Png.Length > 0) bgra = Decode(msg.Png);
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[enhancedmap] Could not read map {0}'s picture: {1}", msg.MapId, e.Message);
            }
            Kept kept = bgra != null ? new Kept { Picture = bgra, Places = PaperPlaces.Read(msg.Places) } : null;
            if (kept != null) Remember(msg.MapId, kept);
            if (waiting.TryGetValue(msg.MapId, out var list))
            {
                waiting.Remove(msg.MapId);
                foreach (var tcs in list) tcs.TrySetResult(kept);
            }
        }

        void Remember(int mapId, Kept kept)
        {
            cache[mapId] = kept;
            cacheOrder.Remove(mapId);
            cacheOrder.AddFirst(mapId);
            while (cacheOrder.Count > CacheSize)
            {
                cache.Remove(cacheOrder.Last.Value);
                cachedVersion.Remove(cacheOrder.Last.Value);
                cacheOrder.RemoveLast();
            }
        }

        // Main thread: the picture of a map at (at least) this version, from the cache or the server
        public Task<Kept> Picture(int mapId, int version)
        {
            if (mapId <= 0) return Task.FromResult<Kept>(null);
            if (cache.TryGetValue(mapId, out Kept have) && cachedVersion.TryGetValue(mapId, out int v) && v >= version) return Task.FromResult(have);
            var tcs = new TaskCompletionSource<Kept>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!waiting.TryGetValue(mapId, out var list))
            {
                waiting[mapId] = list = new List<TaskCompletionSource<Kept>>();
                mod.RequestPaper(mapId);
            }
            list.Add(tcs);
            return tcs.Task.ContinueWith(t =>
            {
                capi.Event.EnqueueMainThreadTask(() => { if (t.Result != null) cachedVersion[mapId] = version; }, "enhancedmap-papercache");
                return t.Result;
            });
        }

        // Whether you drew this map yourself (maps from before 1.13.33 know only the drawer's name)
        public bool IsOwnMap(ItemStack stack)
        {
            IClientPlayer player = capi.World.Player;
            if (player == null || stack?.Attributes == null) return false;
            string uid = stack.Attributes.GetString("drawnByUid");
            if (!string.IsNullOrEmpty(uid)) return uid == player.PlayerUID;
            return stack.Attributes.GetString("drawnBy") == player.PlayerName;
        }

        // Reading a map you drew brings what it shows back to mind: each memory cell to the paper's own
        // look there, but no clearer than a sketch (PaperMapRefreshesTo), and only where you remember it
        // less than that now. Blank paper changes nothing. Main thread. Returns how many cells came back.
        public int Refresh(ItemStack stack, byte[] stored)
        {
            if (mod.Store == null || stored == null || !IsOwnMap(stack)) return 0;
            ITreeAttribute a = stack.Attributes;
            PaperMaps.OriginOf(a, out int ox, out int oz);
            int changed = RefreshArea(mod.Store, mod.Config, ox, oz, stored, capi.World.Calendar.TotalHours, mod.HoursPerDay);   // its size from the picture
            if (changed > 0) capi.Logger.Notification("[enhancedmap] Read map {0}: {1} places came back to mind", a.GetInt("mapId"), changed);
            return changed;
        }

        public static int RefreshArea(MemoryStore store, EnhancedMapConfig config, int chunkX, int chunkZ, byte[] stored, double now, float hoursPerDay)
        {
            float[] covers = CoversOf(stored);
            float floor = GameMath.Clamp(config.PaperMapRefreshesTo, 0, 0.95f);
            const int C = MemoryStore.CellSize;
            int B = SizeOf(stored) / PaperMaps.Scale, Cells = B / C;
            int cx0 = chunkX * (32 / C), cz0 = chunkZ * (32 / C);
            int changed = 0;

            // Along the paper's sides the memory comes back softer and softer, ending in a ragged edge, wherever the land
            // across isn't remembered: otherwise a perfect square would stand out on the map
            float[][] beyond = new float[4][];   // how forgotten the land just past each side is: left, right, top, bottom
            for (int side = 0; side < 4; side++)
            {
                var past = new float[Cells];
                for (int k = 0; k < Cells; k++)
                {
                    // (looking some way out: a map next to this one ends softly too, and reading both should join them)
                    past[k] = 1;
                    for (int o = 1; o <= Cells / 5; o += 4)
                    {
                        int at = side % 2 == 0 ? -1 - o : Cells + o;
                        past[k] = Math.Min(past[k], side < 2 ? store.Cover(cx0 + at, cz0 + k, now, hoursPerDay) : store.Cover(cx0 + k, cz0 + at, now, hoursPerDay));
                    }
                }
                beyond[side] = new float[Cells];
                for (int k = 0; k < Cells; k++)
                {
                    float sum = 0;
                    for (int o = -3; o <= 3; o++) sum += past[Math.Clamp(k + o, 0, Cells - 1)];
                    beyond[side][k] = sum / 7;
                }
            }
            float soft = Cells / 14f, round = soft * 3f;   // cells
            float Softened(int cx, int cz, float cover)
            {
                int dx = Math.Min(cx, Cells - 1 - cx), dz = Math.Min(cz, Cells - 1 - cz);
                if (dx > round && dz > round) return cover;
                float Open(int side) => GameMath.Clamp((beyond[side][side < 2 ? cz : cx] - cover) / Math.Max(0.01f, 1 - cover), 0, 1);
                float openX = Open(cx < Cells / 2 ? 0 : 1), openZ = Open(cz < Cells / 2 ? 2 : 3);
                // Broad bays reaching in from the side, and smaller raggedness along them
                float bays = Math.Max(0, Ragged(cx0 + cx, cz0 + cz, Cells / 6f) * 1.6f - 0.5f) * soft;
                float wobble = (Ragged(cx0 + cx, cz0 + cz, 7) * 0.6f + Ragged(cx0 + cx, cz0 + cz, 3) * 0.4f - 0.5f) * soft;
                float Gone(float depth) => 1 - SmoothStep(0, soft, depth - bays + Math.Min(Math.Max(depth, 0) / 3f, 1) * wobble);
                float kept = (1 - openX * Gone(dx)) * (1 - openZ * Gone(dz));
                // and rounded corners
                if (dx < round && dz < round)
                {
                    float corner = round - (float)Math.Sqrt((round - dx) * (round - dx) + (round - dz) * (round - dz));
                    kept *= 1 - openX * openZ * Gone(corner);
                }
                return 1 - (1 - cover) * kept;
            }

            lock (store.Sync)
            {
                for (int cz = 0; cz < Cells; cz++)
                {
                    for (int cx = 0; cx < Cells; cx++)
                    {
                        float sum = 0;
                        for (int z = 0; z < C; z++)
                            for (int x = 0; x < C; x++) sum += covers[(cz * C + z) * B + cx * C + x];
                        float paper = sum / (C * C);
                        if (paper >= 0.8f) continue;   // nothing, or only the faint edge of a drawing, here
                        float back = Softened(cx, cz, Math.Max(paper, floor));
                        if (back < 0.97f && store.Refresh(cx0 + cx, cz0 + cz, back, now, hoursPerDay)) changed++;
                    }
                }
            }
            return changed;
        }

        // Naming the map in hand: the name goes to the server, which writes it on the map
        public void OpenNaming(ItemStack stack)
        {
            int mapId = stack?.Attributes?.GetInt("mapId") ?? 0;
            if (mapId <= 0) return;
            nameDialog?.TryClose();
            nameDialog = new GuiDialogNameMap(capi, mapId, stack.Attributes.GetString("name"),
                name => mod.SendPaperName(new EnhancedMapName { MapId = mapId, Name = name }));
            nameDialog.TryOpen();
        }

        GuiDialogNameMap nameDialog;

        public void Open(ItemStack stack)
        {
            dialog?.TryClose();
            dialog = new GuiDialogPaperMap(capi, this, stack);
            dialog.TryOpen();
        }

        // ---------------------------------------------------------------- drawing

        // Main thread: starts drawing the map of an area from memory, finishing on a background thread. A map
        // drawn on again goes over its old picture.
        public Task<Drawn> Compose(int chunkX, int chunkZ, int blocks, int mapId)
        {
            int version = 0;
            ItemStack held = capi.World.Player?.InventoryManager?.ActiveHotbarSlot?.Itemstack;
            if (mapId > 0 && held != null) version = held.Attributes.GetInt("version", 1);
            Task<Kept> old = mapId > 0 ? Picture(mapId, version) : Task.FromResult<Kept>(null);
            // Always the Simple map, with icons in pen and ink, whatever the map itself looks like: a quick drawing in the
            // field. That needs the ground, which the other looks don't record, so it's fetched while you draw (with a
            // margin: hills are told by how they stand over the land around them)
            const int Margin = 5;
            int across = blocks / 32;
            Task ground = mod.Ground?.FetchArea(chunkX - Margin, chunkZ - Margin, across + 2 * Margin) ?? Task.CompletedTask;
            var unnoticed = mod.UnnoticedStructures();
            float symbolSize = GameMath.Clamp(mod.Config.SymbolSize, 0.25f, 4f);
            List<PaperPlace> places = PaperPlaces.Collect(capi, mod, chunkX * 32, chunkZ * 32, blocks);   // main thread
            return Task.Run(async () =>
            {
                Kept kept = await old.ConfigureAwait(false);
                byte[] oldBgra = kept?.Picture != null ? Fit(kept.Picture, blocks * PaperMaps.Scale) : null;
                await Task.WhenAny(ground, Task.Delay(GroundWaitMs)).ConfigureAwait(false); // (without it, what's known is drawn)
                byte[] png;
                lock (drawLock) png = Draw(chunkX, chunkZ, blocks, oldBgra, symbolSize, unnoticed);
                if (png == null) return null;
                return new Drawn { Png = png, Places = PaperPlaces.Write(PaperPlaces.Merge(places, kept?.Places)) };
            });
        }

        // (internal for testing outside the game, with pictureOf giving the game's chunk pictures)
        internal byte[] Draw(int chunkX, int chunkZ, int blocks, byte[] oldBgra, float symbolSize, (int X1, int Z1, int X2, int Z2)[] unnoticed, System.Func<int, int, int[]> pictureOf = null)
        {
            const int Chunk = 32;
            int B = blocks, N = B * PaperMaps.Scale, C = B / Chunk;
            int cx0 = chunkX, cz0 = chunkZ;
            int bx0 = chunkX * Chunk, bz0 = chunkZ * Chunk;

            // The game's pictures of the area plus a chunk around it
            int W = C + 2;
            var pictures = new int[W * W][];
            using (var db = pictureOf == null ? OpenMapDb() : null)
            {
                for (int j = 0; j < W; j++)
                    for (int i = 0; i < W; i++)
                        pictures[j * W + i] = pictureOf != null ? pictureOf(cx0 - 1 + i, cz0 - 1 + j) : ChunkPicture(cx0 - 1 + i, cz0 - 1 + j, db);
            }

            // Land whose ground couldn't be had (on a server that doesn't share it) would come out nearly blank: its water,
            // woods and deserts are told from the game's medieval map instead, flat and level with the nearest land that is known
            // (lower, it would make that land look like mountains)
            HeightStore ground = mod.Heights;
            var guess = new byte[9 * HeightStore.PerChunk * HeightStore.PerChunk];
            var guessed = new List<(int X, int Z, ushort[] Heights, byte[] Kinds)>();
            for (int j = 1; ground != null && j <= C; j++)
            {
                for (int i = 1; i <= C; i++)
                {
                    int[] own = pictures[j * W + i];
                    if (own == null || ground.Version(cx0 + i - 1, cz0 + j - 1) != 0) continue;
                    var around = new int[9][];
                    for (int k = 0; k < 9; k++) around[k] = pictures[(j + k / 3 - 1) * W + i + k % 3 - 1];
                    if (!LandColors.FromPicture(around, guess)) continue;
                    const int P = HeightStore.PerChunk;
                    var kinds = new byte[P * P];
                    var flat = new ushort[P * P];
                    float level = float.NaN;
                    for (int r = 1; r <= 8 && float.IsNaN(level); r++)
                        for (int dz = -r; dz <= r && float.IsNaN(level); dz++)
                            for (int dx = -r; dx <= r && float.IsNaN(level); dx += Math.Abs(dz) == r ? 1 : 2 * r)
                                level = ground.Low(cx0 + i - 1 + dx, cz0 + j - 1 + dz);
                    if (float.IsNaN(level)) level = mod.ClientApi.World.SeaLevel + 4;
                    Array.Fill(flat, (ushort)(level * 4));
                    for (int z = 0; z < P; z++) Array.Copy(guess, (P + z) * 3 * P + P, kinds, z * P, P);
                    guessed.Add((cx0 + i - 1, cz0 + j - 1, flat, kinds));
                }
            }
            foreach (var g in guessed) ground.Put(g.X, g.Z, g.Heights, g.Kinds, stopgap: true);

            // The land as you remember it
            var land = new int[B * B];
            var covers = new float[B * B];
            Array.Fill(covers, 1f);
            var painted = new int[Chunk * Chunk];
            var pixelCover = new float[Chunk * Chunk];
            // Drawing on a map again: what the map already shows counts as remembered, so it's drawn afresh (at the
            // current detail) along with what you remember now, each spot from whichever is clearer
            float[] paperCovers = oldBgra != null && oldBgra.Length == N * N * 4 ? CoversOf(Stored(oldBgra, bx0, bz0)) : null;
            var chunkPaper = paperCovers != null ? new float[Chunk * Chunk] : null;
            var neighbors = new int[9][];
            bool anything = false;
            for (int j = 0; j < C; j++)
            {
                for (int i = 0; i < C; i++)
                {
                    int[] own = pictures[(j + 1) * W + i + 1];
                    if (own == null) continue;
                    for (int dz = -1; dz <= 1; dz++)
                        for (int dx = -1; dx <= 1; dx++)
                            neighbors[(dz + 1) * 3 + dx + 1] = pictures[(j + 1 + dz) * W + i + 1 + dx];
                    if (chunkPaper != null)
                        for (int lz = 0; lz < Chunk; lz++)
                            Array.Copy(paperCovers, (j * Chunk + lz) * B + i * Chunk, chunkPaper, lz * Chunk, Chunk);
                    if (!mod.Masker.PaintForPaper(cx0 + i, cz0 + j, neighbors, painted, pixelCover, chunkPaper)) continue;
                    anything = true;
                    for (int lz = 0; lz < Chunk; lz++)
                    {
                        for (int lx = 0; lx < Chunk; lx++)
                        {
                            int o = lz * Chunk + lx, p = (j * Chunk + lz) * B + i * Chunk + lx;
                            float f = pixelCover[o];
                            covers[p] = f;
                            int px = painted[o];
                            land[p] = px;
                        }
                    }
                }
            }
            if (!anything) return null;

            // A pen doesn't fade: what you remember well enough is drawn in full, the rest not at all
            bool[] inked = Inked(covers, B, bx0, bz0);
            anything = false;
            for (int p = 0; p < inked.Length; p++)
            {
                if (inked[p] && land[p] != 0) anything = true;
                else { inked[p] = false; land[p] &= 0x00FFFFFF; }
            }
            if (!anything) return null;

            using var paper = new ImageSurface(Format.Argb32, N, N);
            using (var ctx = new Context(paper))
            {
                ctx.Antialias = Antialias.Best;
                // Everything is drawn in blocks; the paper has Scale pixels per block. The land (a pixel per block)
                // is enlarged smoothly, the icons and shorelines are drawn at the paper's own detail.
                ctx.Scale(PaperMaps.Scale, PaperMaps.Scale);
                using (var landSurface = Surface(ToBgra(land), B))
                using (var pattern = new SurfacePattern(landSurface) { Filter = Filter.Bilinear, Extend = Extend.Pad })
                {
                    ctx.Rectangle(0, 0, B, B);
                    ctx.SetSource(pattern);
                    ctx.Fill();
                }
                DrawBuilt(ctx, cx0, cz0, B, inked, unnoticed);
                DrawSymbols(ctx, cx0, cz0, bx0, bz0, B, inked, 1, symbolSize);
            }
            paper.Flush();
            var bgra = new byte[N * N * 4];
            Marshal.Copy(paper.DataPtr, bgra, 0, bgra.Length);
            byte[] drawn = ToInk(bgra, N, true);
            for (int p = 0, i = 0; p < N * N; p++, i += 4)
                // (never 0, which stands for a picture from before this was kept; in steps, so the file stays small)
                drawn[i] = (byte)Math.Max(1, (int)(Sureness(covers[(p / N / PaperMaps.Scale) * B + p % N / PaperMaps.Scale]) * 255 + 4) & ~7);
            return Encode(drawn, N);
        }

        // Which blocks the pen draws: those remembered well enough, up to a ragged edge (fixed by world position, so drawing
        // the same memory again gives the same edge). Specks and pinholes too small to mean anything are tidied away.
        const float InkEdge = 0.72f;

        internal static bool[] Inked(float[] covers, int size, int bx0, int bz0)
        {
            var inked = new bool[covers.Length];
            for (int z = 0; z < size; z++)
            {
                for (int x = 0; x < size; x++)
                {
                    float c = covers[z * size + x];
                    if (c >= 0.85f) continue;
                    if (c > 0.6f) c += (Ragged(bx0 + x, bz0 + z, 9) * 0.65f + Ragged(bx0 + x, bz0 + z, 3.5f) * 0.35f - 0.5f) * 0.16f;
                    inked[z * size + x] = c < InkEdge;
                }
            }

            const int Smallest = 250; // blocks
            var seen = new bool[covers.Length];
            var patch = new List<int>();
            for (int start = 0; start < inked.Length; start++)
            {
                if (seen[start]) continue;
                bool kind = inked[start], fillable = true;
                patch.Clear();
                patch.Add(start);
                seen[start] = true;
                for (int k = 0; k < patch.Count; k++)
                {
                    int p = patch[k], x = p % size, z = p / size;
                    if (covers[p] >= 0.9f) fillable = false; // (forgotten or never seen: stays blank)
                    void Visit(int q)
                    {
                        if (seen[q] || inked[q] != kind) return;
                        seen[q] = true;
                        patch.Add(q);
                    }
                    if (x > 0) Visit(p - 1);
                    if (x < size - 1) Visit(p + 1);
                    if (z > 0) Visit(p - size);
                    if (z < size - 1) Visit(p + size);
                }
                if (patch.Count < Smallest && (kind || fillable)) foreach (int p in patch) inked[p] = !kind;
            }
            return inked;
        }

        // Smooth noise by world position, 0 to 1, features about this many blocks across
        static float Ragged(int x, int z, float across)
        {
            float fx = x / across, fz = z / across;
            int ix = (int)Math.Floor(fx), iz = (int)Math.Floor(fz);
            float tx = SmoothStep(0, 1, fx - ix), tz = SmoothStep(0, 1, fz - iz);
            static float At(int a, int b)
            {
                uint h = (uint)a * 374761393u + (uint)b * 668265263u;
                h = (h ^ (h >> 13)) * 1274126177u;
                return ((h ^ (h >> 16)) & 0xFFFF) / 65535f;
            }
            return GameMath.Lerp(GameMath.Lerp(At(ix, iz), At(ix + 1, iz), tx), GameMath.Lerp(At(ix, iz + 1), At(ix + 1, iz + 1), tx), tz);
        }

        // Your buildings and paths (the drawn map records where things are built): small dark marks, a house a few of
        // them, a path a dotted line. Ruins and trader camps are left out: marking them would give them away.
        void DrawBuilt(Context ctx, int cx0, int cz0, int blocks, bool[] inked, (int X1, int Z1, int X2, int Z2)[] unnoticed)
        {
            HeightStore heights = mod.Heights;
            if (heights == null) return;
            bool IsRuin(int x, int z)
            {
                if ((mod.Store.FlagsOf(x >> MemoryStore.CellShift, z >> MemoryStore.CellShift) & MemoryRegion.FlagLandmark) != 0) return true;
                if (unnoticed != null)
                    foreach (var box in unnoticed) if (x >= box.X1 - 2 && x <= box.X2 + 2 && z >= box.Z1 - 2 && z <= box.Z2 + 2) return true;
                return false;
            }
            int C = blocks / 32, P = HeightStore.PerChunk, step = 32 / P;
            var kinds = new byte[P * P];
            ctx.SetSourceRGB(58 / 255.0, 44 / 255.0, 32 / 255.0);
            for (int j = 0; j < C; j++)
            {
                for (int i = 0; i < C; i++)
                {
                    if (!heights.ReadKinds(cx0 + i, cz0 + j, kinds, 0, P)) continue;
                    for (int z = 0; z < P; z++)
                    {
                        for (int x = 0; x < P; x++)
                        {
                            if (kinds[z * P + x] != LandKind.Settlement) continue;
                            int bx = i * 32 + x * step, bz = j * 32 + z * step;
                            if (!inked[(bz + step / 2) * blocks + bx + step / 2]) continue;
                            if (IsRuin(cx0 * 32 + bx, cz0 * 32 + bz)) continue;
                            ctx.Rectangle(bx + 0.15, bz + 0.15, step - 0.3, step - 0.3);
                            ctx.SetSourceRGBA(58 / 255.0, 44 / 255.0, 32 / 255.0, 0.9);
                            ctx.Fill();
                        }
                    }
                }
            }
        }

        // The icons, and the drawn map's shorelines, as the map shows them at its usual zoom (a bigger map, shown smaller,
        // as zoomed out a little: fewer and bigger icons). land: the painted land, when it isn't the drawn map.
        // style: -1 for no icons.
        void DrawSymbols(Context ctx, int cx0, int cz0, int bx0, int bz0, int blocks, bool[] inked, int style, float symbolSize, int[] land = null)
        {
            int N = blocks, C = blocks / 32;
            float zoomOut = blocks / (float)PaperMaps.OldMapBlocks;
            symbolBuilder ??= new MapSymbols(capi, mod);
            float q = 3 * symbolSize * (1 + 0.5f * (zoomOut - 1)), passRank = 1 / (q * q);
            var all = new List<MapSymbols.Symbol>();
            var coasts = new List<float[]>();
            for (int cz = cz0 - 1; cz <= cz0 + C; cz++)
            {
                for (int cx = cx0 - 1; cx <= cx0 + C; cx++)
                {
                    MapSymbols.Symbol[] list = symbolBuilder.BuildForPaper(cx, cz, out float[] coast);
                    if (coast != null && land == null) coasts.Add(coast);
                    if (style >= 0) foreach (MapSymbols.Symbol s in list) if (s.Rank <= passRank) all.Add(s);
                }
            }

            bool InkedAt(float x, float z)
            {
                int px = Math.Clamp((int)(x - bx0), 0, N - 1), pz = Math.Clamp((int)(z - bz0), 0, N - 1);
                return inked[pz * N + px];
            }

            // Shorelines, then the echo lines out in the water, fainter
            ctx.LineCap = LineCap.Round;
            foreach (float[] coast in coasts)
            {
                for (int k = 0; k + 4 < coast.Length; k += 5)
                {
                    float x1 = coast[k] - bx0, z1 = coast[k + 1] - bz0, x2 = coast[k + 2] - bx0, z2 = coast[k + 3] - bz0;
                    if (Math.Max(x1, x2) < -2 || Math.Min(x1, x2) > N + 2 || Math.Max(z1, z2) < -2 || Math.Min(z1, z2) > N + 2) continue;
                    if (!InkedAt((coast[k] + coast[k + 2]) / 2, (coast[k + 1] + coast[k + 3]) / 2)) continue;
                    bool echo = coast[k + 4] > 0;
                    ctx.SetSourceRGBA(70 / 255.0, 54 / 255.0, 38 / 255.0, echo ? 0.35 : 0.85);
                    ctx.LineWidth = (echo ? 0.45 : 0.8) * zoomOut;
                    ctx.MoveTo(x1, z1);
                    ctx.LineTo(x2, z2);
                    ctx.Stroke();
                }
            }

            // Icons, farther north first so nearer ones stand in front
            all.Sort((a, b) => a.Z != b.Z ? a.Z.CompareTo(b.Z) : a.X.CompareTo(b.X));
            if (all.Count == 0) return;
            ImageSurface[] atlas = Atlases(style);
            foreach (MapSymbols.Symbol s in all)
            {
                float size = s.Size * q, width = size * s.Stretch;
                float x0 = s.X - bx0 - MapSymbols.StandX * width, y0 = s.Z - bz0 - MapSymbols.StandY * size;
                if (x0 > N || y0 > N || x0 + width < 0 || y0 + size < 0) continue;
                if (!InkedAt(s.X, s.Z)) continue; // (drawn whole, even if part of it stands over blank paper)
                float shown = Math.Max(size, width) * PaperMaps.Scale;
                int which = shown <= 32 * 1.15f ? 0 : shown <= 64 * 1.15f ? 1 : 2;
                int cell = 32 << which;
                int col = s.Sprite % MapSymbols.Columns, row = s.Sprite / MapSymbols.Columns;
                ctx.Save();
                ctx.Rectangle(x0, y0, width, size);
                ctx.Clip();
                ctx.Translate(x0, y0);
                ctx.Scale(width / cell, size / cell);
                ctx.SetSourceSurface(atlas[which], -col * cell, -row * cell);
                // Ink icons on land in colors: their parchment fill becomes the land's own color, as on the map
                if (style == 1 && land != null && TerrainMasker.AverageColor(land, N, (int)(s.X - bx0), (int)(s.Z - bz0), out float lr, out float lg, out float lb))
                {
                    int tint = MapSymbols.LandTint(lr, lg, lb);
                    ctx.PushGroup();
                    ctx.SetSourceSurface(atlas[which], -col * cell, -row * cell);
                    ctx.Paint();
                    ctx.Operator = Operator.Multiply;
                    ctx.SetSourceRGB((tint & 0xFF) / 255.0, ((tint >> 8) & 0xFF) / 255.0, ((tint >> 16) & 0xFF) / 255.0);
                    ctx.Paint();
                    ctx.Operator = Operator.DestIn;
                    ctx.SetSourceSurface(atlas[which], -col * cell, -row * cell);
                    ctx.Paint();
                    ctx.PopGroupToSource();
                }
                ctx.Paint();
                ctx.Restore();
            }
        }

        ImageSurface[] Atlases(int style)
        {
            int k = style == 1 ? 1 : 0;
            return atlases[k] ??= new[] { MapSymbols.AtlasSurface(32, style), MapSymbols.AtlasSurface(64, style), MapSymbols.AtlasSurface(128, style) };
        }

        // The game's picture of a chunk: from the map if it has it in hand, else from its database
        int[] ChunkPicture(int cx, int cz, Microsoft.Data.Sqlite.SqliteConnection db)
        {
            if (mod.Masker.TryGetOriginal(cx, cz, out int[] pixels)) return pixels;
            if (db == null) return null;
            try
            {
                using var command = db.CreateCommand();
                command.CommandText = "SELECT data FROM mappiece WHERE position=$pos";
                command.Parameters.AddWithValue("$pos", ((long)cz << 27) | (uint)cx);
                if (command.ExecuteScalar() is byte[] data && data.Length > 0)
                {
                    int[] p = SerializerUtil.Deserialize<MapPieceDB>(data)?.Pixels;
                    return p != null && p.Length == 32 * 32 ? p : null;
                }
            }
            catch (Exception)
            {
            }
            return null;
        }

        Microsoft.Data.Sqlite.SqliteConnection OpenMapDb()
        {
            string path = Path.Combine(capi.GetOrCreateDataPath("Maps"), capi.World.SavegameIdentifier + ".db");
            if (!File.Exists(path)) return null;
            try
            {
                var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
                connection.Open();
                return connection;
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[enhancedmap] Could not read the map's pictures for drawing: {0}", e.Message);
                return null;
            }
        }

        // ---------------------------------------------------------------- pixels

        // Maps on paper are ink drawings: black on parchment. A picture is kept as three values per pixel: how
        // dark the ink is (red), whether anything is drawn there (green; faint in maps from before 1.13.48), and how sure
        // that memory was (blue), so drawing on a map again can weigh the old drawing against the new one. Every pixel
        // is opaque. (Before 1.13.28 blue was unused; such pictures get their sureness from green.)
        const float ParchmentLight = 175;  // land this light or lighter stays bare paper (apart from its shading)

        // The drawing in color (Cairo's premultiplied BGRA) to ink. Darkness comes from two things: being darker
        // than the land around it (outlines, icons, slopes in shadow; so the drawing reads like a sketch), and a
        // little from being dark at all (forest, deep shadow).
        internal static byte[] ToInk(byte[] bgra, int n, bool flat = false)
        {
            int count = n * n;
            var light = new float[count];
            for (int p = 0, i = 0; p < count; p++, i += 4)
            {
                int a = bgra[i + 3];
                light[p] = a == 0 ? 214 : (0.114f * bgra[i] + 0.587f * bgra[i + 1] + 0.299f * bgra[i + 2]) * 255f / a;
            }
            // The land around, blank paper left out: counted in, it would put a soft shadow along the drawing's edge
            var around = new float[count];
            var weight = new float[count];
            for (int p = 0, i = 3; p < count; p++, i += 4)
            {
                weight[p] = bgra[i] / 255f;
                around[p] = light[p] * weight[p];
            }
            var scratch = new float[count];
            for (int pass = 0; pass < 3; pass++)
            {
                BoxBlur(around, scratch, n, 5 * PaperMaps.Scale);
                BoxBlur(weight, scratch, n, 5 * PaperMaps.Scale);
            }
            // The drawn map is flat colors and lines: there the steps between colors would only add a glow
            float ignored = flat ? 24 : 0;
            var stored = new byte[count * 4];
            for (int p = 0, i = 0; p < count; p++, i += 4)
            {
                float l = light[p];
                float t = (weight[p] > 0.001f ? GameMath.Clamp((around[p] / weight[p] - l - ignored) / 60f, 0, 1) * 0.9f : 0) + GameMath.Clamp((ParchmentLight - l) / 160f, 0, 1) * 0.45f;
                t = (float)Math.Pow(GameMath.Clamp(t, 0, 1), 1.1);
                stored[i + 2] = (byte)Math.Min(255, (int)(t * 255 + 4) / 8 * 8); // (in steps: a much smaller file)
                stored[i + 1] = bgra[i + 3];
                stored[i + 3] = 255;
            }
            return stored;
        }

        // A decoded picture as kept (maps drawn before the black and white look were kept in color: convert them)
        public static byte[] Stored(byte[] decoded, int bx0, int bz0)
        {
            for (int i = 3; i < decoded.Length; i += 4) if (decoded[i] != 255) return ToInk(decoded, SizeOf(decoded));
            return decoded;
        }

        // A square picture's width from its bytes
        public static int SizeOf(byte[] bgra) => (int)Math.Round(Math.Sqrt(bgra.Length / 4.0));

        // A picture at another size (older maps were drawn smaller) enlarged smoothly to the size wanted
        public static byte[] Fit(byte[] bgra, int size)
        {
            int have = SizeOf(bgra);
            if (have == size) return bgra;
            var info = new SKImageInfo(have, have, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            Marshal.Copy(bgra, 0, bitmap.GetPixels(), Math.Min(bgra.Length, have * have * 4));
            using SKBitmap resized = bitmap.Resize(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul), new SKSamplingOptions(SKFilterMode.Linear));
            return resized?.Bytes;
        }

        // A kept picture as ink for showing: premultiplied BGRA, transparent where nothing is drawn
        public static byte[] Display(byte[] stored)
        {
            var bgra = new byte[stored.Length];
            for (int i = 0; i < stored.Length; i += 4)
            {
                int a = stored[i + 2] * stored[i + 1] / 255;
                bgra[i] = (byte)(22 * a / 255);
                bgra[i + 1] = (byte)(24 * a / 255);
                bgra[i + 2] = (byte)(28 * a / 255);
                bgra[i + 3] = (byte)a;
            }
            return bgra;
        }

        static void BoxBlur(float[] v, float[] tmp, int n, int r)
        {
            float inv = 1f / (2 * r + 1);
            for (int y = 0; y < n; y++)
            {
                int row = y * n;
                float sum = 0;
                for (int k = -r; k <= r; k++) sum += v[row + Math.Clamp(k, 0, n - 1)];
                for (int x = 0; x < n; x++)
                {
                    tmp[row + x] = sum * inv;
                    sum += v[row + Math.Min(x + r + 1, n - 1)] - v[row + Math.Max(x - r, 0)];
                }
            }
            for (int x = 0; x < n; x++)
            {
                float sum = 0;
                for (int k = -r; k <= r; k++) sum += tmp[Math.Clamp(k, 0, n - 1) * n + x];
                for (int y = 0; y < n; y++)
                {
                    v[y * n + x] = sum * inv;
                    sum += tmp[Math.Min(y + r + 1, n - 1) * n + x] - tmp[Math.Max(y - r, 0) * n + x];
                }
            }
        }

        // The cover per block a kept picture was drawn from (worked back from its sureness, blue, or for pictures from
        // before sureness was kept, from how strongly its land shows, green)
        static float[] CoversOf(byte[] stored)
        {
            const int S = PaperMaps.Scale;
            int N = SizeOf(stored), B = N / S;
            var covers = new float[B * B];
            for (int z = 0; z < B; z++)
            {
                for (int x = 0; x < B; x++)
                {
                    int i = ((z * S + S / 2) * N + x * S + S / 2) * 4;
                    covers[z * B + x] = stored[i] > 0
                        ? 0.45f + 0.45f * InverseSmoothStep(1 - stored[i] / 255f)
                        : 0.6f + 0.3f * InverseSmoothStep(1 - stored[i + 1] / 255f);
                }
            }
            return covers;
        }

        static float InverseSmoothStep(float y) => 0.5f - (float)Math.Sin(Math.Asin(GameMath.Clamp(1 - 2 * y, -1, 1)) / 3);

        // How sure a memory is, from its cover: full until its detail starts to go, none once the paper would show
        // nothing of it
        static float Sureness(float cover) => 1 - SmoothStep(0.45f, 0.9f, cover);


        // The painter's colors (red in the low byte, straight alpha) to Cairo's premultiplied BGRA
        static byte[] ToBgra(int[] rgba)
        {
            var bytes = new byte[rgba.Length * 4];
            for (int i = 0; i < rgba.Length; i++)
            {
                int p = rgba[i];
                int a = (p >> 24) & 0xFF;
                if (a == 0) continue;
                bytes[i * 4] = (byte)(((p >> 16) & 0xFF) * a / 255);
                bytes[i * 4 + 1] = (byte)(((p >> 8) & 0xFF) * a / 255);
                bytes[i * 4 + 2] = (byte)((p & 0xFF) * a / 255);
                bytes[i * 4 + 3] = (byte)a;
            }
            return bytes;
        }

        public static ImageSurface Surface(byte[] bgra, int size)
        {
            var surface = new ImageSurface(Format.Argb32, size, size);
            surface.Flush();
            Marshal.Copy(bgra, 0, surface.DataPtr, Math.Min(bgra.Length, surface.Stride * size));
            surface.MarkDirty();
            return surface;
        }

        static byte[] Encode(byte[] bgra, int size)
        {
            var info = new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var bitmap = new SKBitmap(info);
            Marshal.Copy(bgra, 0, bitmap.GetPixels(), bgra.Length);
            using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }

        public static byte[] Decode(byte[] png)
        {
            using var codec = SKCodec.Create(new SKMemoryStream(png));
            if (codec == null) return null;
            if (codec.Info.Width != codec.Info.Height || codec.Info.Width < 64) return null;
            var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = SKBitmap.Decode(codec, info);
            return bitmap?.Bytes;   // at its own size (maps before 1.13.27 have a pixel per block; see Fit)
        }

        static float SmoothStep(float edge0, float edge1, float x)
        {
            float t = GameMath.Clamp((x - edge0) / (edge1 - edge0), 0, 1);
            return t * t * (3 - 2 * t);
        }

        public void Dispose()
        {
            Thumbs?.Dispose();
            dialog?.TryClose();
            nameDialog?.TryClose();
            foreach (ImageSurface[] set in atlases)
                if (set != null) foreach (ImageSurface s in set) s.Dispose();
        }
    }

    // Reading a map: the paper, full screen
    public class GuiDialogPaperMap : GuiDialog
    {
        readonly PaperMapClient client;
        readonly ItemStack stack;
        byte[] picture;
        byte[] stored;
        PaperPlace[] places;
        bool loaded;
        long readCallback;

        public GuiDialogPaperMap(ICoreClientAPI capi, PaperMapClient client, ItemStack stack) : base(capi)
        {
            this.client = client;
            this.stack = stack;
        }

        public override string ToggleKeyCombinationCode => null;

        static int OriginBlock(ITreeAttribute a, bool x)
        {
            PaperMaps.OriginOf(a, out int ox, out int oz);
            return (x ? ox : oz) * 32;
        }

        public override void OnGuiOpened()
        {
            base.OnGuiOpened();
            double side = Math.Min(capi.Render.FrameWidth, capi.Render.FrameHeight) * 0.85 / RuntimeEnv.GUIScale;
            ElementBounds sheet = ElementBounds.Fixed(0, 0, side, side);
            ElementBounds dialogBounds = ElementBounds.Fixed(EnumDialogArea.CenterMiddle, 0, 0, side, side);
            SingleComposer = capi.Gui.CreateCompo("enhancedmap-papermap", dialogBounds)
                .AddDynamicCustomDraw(sheet, DrawSheet, "sheet")
                .Compose();

            ITreeAttribute a = stack.Attributes;
            int mapId = a.GetInt("mapId");
            client.Picture(mapId, a.GetInt("version", 1)).ContinueWith(t =>
            {
                capi.Event.EnqueueMainThreadTask(() =>
                {
                    int size = PaperMaps.BlocksOf(a) * PaperMaps.Scale;
                    stored = t.IsCompletedSuccessfully && t.Result?.Picture != null
                        ? PaperMapClient.Fit(PaperMapClient.Stored(t.Result.Picture, OriginBlock(a, true), OriginBlock(a, false)), size)
                        : null;
                    places = t.IsCompletedSuccessfully ? t.Result?.Places : null;
                    picture = stored != null ? PaperMapClient.Display(stored) : null;
                    loaded = true;
                    if (!IsOpened()) return;
                    SingleComposer?.GetCustomDraw("sheet")?.Redraw();
                    // Looking it over for a moment brings your own map's land back to mind
                    if (stored != null && client.IsOwnMap(stack))
                    {
                        int ms = (int)(Math.Max(0, EnhancedMapModSystem.ClientInstance?.Config?.PaperMapReadSeconds ?? 1.5f) * 1000);
                        readCallback = capi.Event.RegisterCallback(_ => { readCallback = 0; if (IsOpened()) client.Refresh(stack, stored); }, ms);
                    }
                }, "enhancedmap-papermapshow");
            });
        }

        public override void OnGuiClosed()
        {
            base.OnGuiClosed();
            if (readCallback != 0) capi.Event.UnregisterCallback(readCallback);
            readCallback = 0;
        }

        void DrawSheet(Context ctx, ImageSurface surface, ElementBounds bounds)
        {
            double w = bounds.InnerWidth, h = bounds.InnerHeight;
            // Parchment: a warm sheet, darker toward its edges, with a faint grain
            ctx.Rectangle(0, 0, w, h);
            ctx.SetSourceRGB(232 / 255.0, 214 / 255.0, 172 / 255.0);
            ctx.Fill();
            using (var shade = new RadialGradient(w / 2, h / 2, Math.Min(w, h) * 0.3, w / 2, h / 2, Math.Max(w, h) * 0.75))
            {
                shade.AddColorStop(0, new Color(0, 0, 0, 0));
                shade.AddColorStop(1, new Color(110 / 255.0, 78 / 255.0, 40 / 255.0, 0.45));
                ctx.SetSource(shade);
                ctx.Rectangle(0, 0, w, h);
                ctx.Fill();
            }
            var rand = new Random(stack.Attributes.GetInt("mapId") * 7919 + 13);
            for (int i = 0; i < 1600; i++)
            {
                double x = rand.NextDouble() * w, y = rand.NextDouble() * h;
                ctx.SetSourceRGBA(90 / 255.0, 64 / 255.0, 30 / 255.0, 0.03 + rand.NextDouble() * 0.06);
                ctx.Rectangle(x, y, 1 + rand.NextDouble() * 2, 1 + rand.NextDouble() * 2);
                ctx.Fill();
            }

            double margin = Math.Min(w, h) * 0.05;
            double inner = Math.Min(w, h) - 2 * margin;
            if (picture != null)
            {
                ITreeAttribute a = stack.Attributes;
                int blocks = PaperMaps.BlocksOf(a), size = blocks * PaperMaps.Scale;
                using ImageSurface pic = PaperMapClient.Surface(picture, size);
                ctx.Save();
                ctx.Translate(margin, margin);
                ctx.Scale(inner / size, inner / size);
                ctx.SetSourceSurface(pic, 0, 0);
                ctx.Paint();
                ctx.Restore();
                try
                {
                    PaperPlaces.Draw(capi, ctx, places, margin, margin, inner, OriginBlock(a, true), OriginBlock(a, false), blocks,
                                     PaperPlaces.Reserved(stack, capi.World, margin, margin, inner, blocks));
                    PaperPlaces.Decorate(ctx, stack, capi.World, margin, margin, inner, blocks);
                }
                catch (Exception e)
                {
                    capi.Logger.Warning("[enhancedmap] Couldn't letter a map: {0}", e.Message);
                }
            }
            else
            {
                string text = Lang.Get(loaded ? "enhancedmap:papermap-nopicture" : "enhancedmap:papermap-loading");
                CairoFont font = CairoFont.WhiteMediumText().WithColor(new double[] { 70 / 255.0, 54 / 255.0, 38 / 255.0, 1 });
                font.SetupContext(ctx);
                TextExtents ext = ctx.TextExtents(text);
                ctx.MoveTo((w - ext.Width) / 2, h / 2);
                ctx.ShowText(text);
            }

            // A worn edge
            ctx.SetSourceRGBA(80 / 255.0, 58 / 255.0, 32 / 255.0, 0.8);
            ctx.LineWidth = 2;
            ctx.Rectangle(1, 1, w - 2, h - 2);
            ctx.Stroke();
        }

        public override bool PrefersUngrabbedMouse => true;
    }
}
