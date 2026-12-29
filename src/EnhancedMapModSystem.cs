using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using ProtoBuf;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace EnhancedMap
{
    [ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
    public class EnhancedMapHello
    {
        public int Version = 1;
    }

    // The player read a location map or letter: remember the area around its marker
    [ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
    public class EnhancedMapRecall
    {
        public double X, Z;
    }

    // Generated structures near a player, 4 numbers each: x1, z1, x2, z2 in blocks, and each one's
    // code (a trader camp's starts with "trader")
    [ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
    public class EnhancedMapStructures
    {
        public int[] Boxes;
        public string[] Codes;
    }

    public class EnhancedMapModSystem : ModSystem
    {
        public const string ChannelName = "enhancedmap";

        public static EnhancedMapModSystem ClientInstance { get; private set; }
        public static EnhancedMapModSystem ServerInstance { get; private set; }
        bool patchedHere;

        ICoreClientAPI capi;
        public ICoreClientAPI ClientApi => capi;
        Harmony harmony;
        IClientNetworkChannel clientChannel;
        bool helloSent;
        readonly List<int[]> pendingStructures = new List<int[]>();
        // Structures the server told us about that you haven't noticed yet (x1, z1, x2, z2); they only
        // become landmarks once seen (main thread only)
        readonly HashSet<(int, int, int, int)> unnoticedStructures = new HashSet<(int, int, int, int)>();
        // How close you must get to a landmark, or how much of it must be in view, to notice it
        const float NoticeDistance = 24;
        const float NoticeInView = 0.3f;

        public EnhancedMapConfig Config { get; private set; }
        public MemoryStore Store { get; private set; }
        // The ground's height and kinds of land under the map, for the fantasy map
        public HeightStore Heights { get; private set; }
        public TerrainMasker Masker { get; private set; }

        // Chunk columns that have a picture on the game's own map (its database, plus what is drawn
        // while playing). In the "Off - smooth edges only" mode this is what counts as explored.
        public readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> Explored = new System.Collections.Concurrent.ConcurrentDictionary<long, byte>(PairKeys.Even);
        public static long ChunkKey(int chunkX, int chunkZ) => ((long)chunkX << 32) | (uint)chunkZ;
        public void MarkExplored(int chunkX, int chunkZ)
        {
            // Checking first avoids a lock: almost every chunk is already recorded
            long key = ChunkKey(chunkX, chunkZ);
            if (!Explored.ContainsKey(key)) Explored.TryAdd(key, 0);
        }
        public bool IsExplored(int chunkX, int chunkZ) => Explored.ContainsKey(ChunkKey(chunkX, chunkZ));

        // How covered a memory cell is: 0 clear to 1 gone, according to the memory mode
        public float CellCover(int cx, int cz, double now, float hoursPerDay)
        {
            if (Config.CleanVanillaMap()) return Explored.ContainsKey(ChunkKey(cx >> 2, cz >> 2)) ? 0 : 1;
            return Store.Cover(cx, cz, now, hoursPerDay);
        }
        public SeenLandDrawer Drawer { get; private set; }
        public MapRecolor Recolor { get; private set; }
        public GroundFill Ground { get; private set; }
        LandTopServer landTops;
        public LineOfSight Sight { get; private set; }
        public SpottedMarkers Spotted { get; private set; }
        public bool ServerHasMod => clientChannel?.Connected == true;

        // Whether the ground is recorded as land is seen: for the look chosen, or for maps drawn on parchment where the
        // server won't fill it in when one is drawn (GroundFill.FetchArea)
        public bool RecordsLand => Config.NeedsLand() || ServerHasMod && Recolor?.ServerAllows == false;

        // Shared with the map thread, refreshed by the main thread
        public double DisplayNow { get; private set; }
        public float HoursPerDay { get; private set; } = 24;
        public volatile int PlayerChunkX, PlayerChunkZ;
        public float DistortionLevel { get; private set; } // temporal distortion, 0 none to 1 full
        public float HazeLevel { get; private set; }       // the rust-red color, 0 none to 1 full
        public StormEffect Storm { get; private set; }
        public MapSymbols Symbols { get; private set; }
        public StormGlitch Glitch { get; private set; }
        // How much a storm is affecting what you see and remember now, 0 none to 1 a full-strength storm
        public float StormMemoryLevel { get; private set; }
        // What lingers after a storm (a mild warp with jerks, a few misplaced chunks): starts at the
        // distortion the storm ended on and tapers to nothing over AftermathSeconds
        public float AftermathLevel { get; private set; }
        bool stormWasActive;
        bool realStormWasActive;
        EnumTempStormStrength realStormClass;

        double previewHours;
        float? distortionOverride;
        double lastSeeTotalHours = -1;
        double lastLookX = double.MinValue, lastLookZ, lastAgingHours = -1;
        float lastInViewShare = 1;
        float lastSeenRadius, lastFarRadius, lastHighLandRadius, lastSightShare = 1, lastConditionClarity = 1, lastSun, lastMoon, lastClouds;
        int lastLight;
        bool lastUnderground;
        float saveTimer, configCheckTimer, previewReminderTimer;

        // Settings live in ModConfig/enhancedmap.json, edited by hand or through the in-game menu of
        // Config lib or ConfigKit (both read assets/enhancedmap/config/configlib-patches.json and
        // write that same file). Changes are picked up while playing.
        const string ConfigFileName = "enhancedmap.json";
        DateTime configFileTime;

        EnhancedMapConfig ReadConfig()
        {
            try
            {
                return capi.LoadModConfig<EnhancedMapConfig>(ConfigFileName);
            }
            catch (Exception e)
            {
                capi.Logger.Error("[enhancedmap] {0} could not be read: {1}", ConfigFileName, e.Message);
                return null;
            }
        }

        void StoreConfig()
        {
            try
            {
                string path = Path.Combine(capi.GetOrCreateDataPath("ModConfig"), ConfigFileName);
                string text = ConfigFile.Write(Config);
                if (!File.Exists(path) || File.ReadAllText(path) != text) File.WriteAllText(path, text);
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[enhancedmap] Could not write {0}: {1}", ConfigFileName, e.Message);
            }
        }

        // A file that can't be read (a missing comma, say) is about to be replaced with the defaults, so
        // a copy is kept for its owner to fix
        void KeepUnreadableConfig()
        {
            try
            {
                string path = Path.Combine(capi.DataBasePath, "ModConfig", ConfigFileName);
                if (!File.Exists(path) || string.IsNullOrWhiteSpace(File.ReadAllText(path))) return;
                File.Copy(path, path + ".unreadable", true);
                capi.Logger.Warning("[enhancedmap] Using the default settings. Your old file is kept as {0}.unreadable", ConfigFileName);
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[enhancedmap] Could not keep a copy of {0}: {1}", ConfigFileName, e.Message);
            }
        }

        DateTime ConfigFileTime()
        {
            string path = Path.Combine(capi.DataBasePath, "ModConfig", ConfigFileName);
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        }

        void ReloadConfigIfChanged()
        {
            DateTime time = ConfigFileTime();
            if (time == configFileTime) return;
            configFileTime = time;

            EnhancedMapConfig fresh = ReadConfig();
            if (fresh == null) return; // a half-written or broken file: keep the current settings

            try
            {
                string colorsBefore = EnhancedMapConfig.NormalizedColors(Config.MapColors);
                // Copied into the existing settings object, which the rest of the mod holds on to.
                // Only the settings themselves: constants (the memory mode names) can't be set.
                foreach (var field in typeof(EnhancedMapConfig).GetFields())
                {
                    if (field.IsLiteral || field.IsInitOnly) continue;
                    field.SetValue(Config, field.GetValue(fresh));
                }
                RememberSettings();
                Masker.RequestFullRedraw();
                capi.Logger.Notification("[enhancedmap] Settings reloaded from {0}", ConfigFileName);
                if (EnhancedMapConfig.NormalizedColors(Config.MapColors) != colorsBefore) SayColors();
            }
            catch (Exception e)
            {
                // Never let a settings change take the game down
                capi.Logger.Error("[enhancedmap] Could not apply the changed settings: {0}", e);
            }
        }

        void RememberSettings() => WorldSettings.Remember(capi.DataBasePath, capi.World.SavegameIdentifier, Config, capi.Logger);

        // On leaving: a change made in the last moments, not picked up yet, still counts for this world
        void RememberLastSettings()
        {
            if (Store == null) return; // never got as far as playing
            if (ConfigFileTime() == configFileTime) return;
            WorldSettings.Remember(capi.DataBasePath, capi.World.SavegameIdentifier, WorldSettings.ReadShared(capi.DataBasePath), capi.Logger);
        }

        // A word in the chat when the map's colors are changed, so a choice never seems to do nothing
        void SayColors()
        {
            string colors = EnhancedMapConfig.NormalizedColors(Config.MapColors);
            string text = $"Enhanced Map: map colors set to {colors}.";
            if (Config.FantasyMap() && Config.ColorScheme() < 0)
                text += colors == EnhancedMapConfig.ColorsMatch ? " The Simple map is plain parchment."
                    : " The Simple map stays plain parchment with that one: pick Atlas, Heights or Color-blind friendly to color it, or another map style.";
            else if (colors == EnhancedMapConfig.ColorsFull && !Recolor.Wanted)
                text += " This server doesn't allow the full color map, so the map stays as it was.";
            capi.ShowChatMessage(text);
        }

        // The mod was called Memory Map (mod ID memorymap) before 1.10.0. Its settings file and each
        // world's memory folder are copied over once, the first time they're needed, so nothing is lost.
        // The old files are left as they were.
        const string OldModId = "memorymap";

        void CarryOverFromMemoryMap()
        {
            try
            {
                string dir = Path.Combine(capi.DataBasePath, "ModConfig");
                string fresh = Path.Combine(dir, ConfigFileName), old = Path.Combine(dir, OldModId + ".json");
                if (File.Exists(fresh) || !File.Exists(old)) return;
                File.Copy(old, fresh);
                capi.Logger.Notification("[enhancedmap] Carried over your settings from {0}.json (Memory Map)", OldModId);
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[enhancedmap] Could not carry over Memory Map's settings: {0}", e.Message);
            }
        }

        void CarryOverMemoryFolder(string folder)
        {
            try
            {
                string old = Path.Combine(capi.GetOrCreateDataPath("ModData"), OldModId, capi.World.SavegameIdentifier);
                if (Directory.Exists(folder) || !Directory.Exists(old)) return;
                Directory.CreateDirectory(folder);
                foreach (string file in Directory.GetFiles(old))
                {
                    File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
                }
                capi.Logger.Notification("[enhancedmap] Carried over this world's memory from Memory Map ({0} files)", Directory.GetFiles(folder).Length);
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[enhancedmap] Could not carry over this world's memory from Memory Map: {0}", e.Message);
            }
        }

        public override bool ShouldLoad(EnumAppSide side) => true;

        // After the vanilla map system, so its layers are registered before ours is placed among them
        public override double ExecuteOrder() => 0.2;

        public override void Start(ICoreAPI api)
        {
            api.RegisterItemClass("EnhancedMapPaperMap", typeof(ItemPaperMap));
            api.RegisterCollectibleBehaviorClass("EnhancedMapCarbonInk", typeof(CarbonInk));

            // Patches are applied once per process: in singleplayer the client and the server share one
            if (!Harmony.HasAnyPatches(Mod.Info.ModID))
            {
                harmony = new Harmony(Mod.Info.ModID);
                // One by one: if a game update moves something, only what needed it is lost, not the whole mod
                foreach (Type type in AccessTools.GetTypesFromAssembly(typeof(EnhancedMapModSystem).Assembly))
                {
                    // (only the patches: it takes other classes for one too, if a method of theirs is called Prepare or the like)
                    if (!type.IsDefined(typeof(HarmonyAttribute), true)) continue;
                    try { harmony.CreateClassProcessor(type).Patch(); }
                    catch (Exception e)
                    {
                        api.Logger.Warning("[enhancedmap] {0} doesn't fit this version of the game, so that part is off; please check for an update. {1}", type.Name, e);
                    }
                }
                patchedHere = true;
            }

            var manager = api.ModLoader.GetModSystem<WorldMapManager>();
            if (manager == null) return;

            // Map layers are drawn in the order they were registered. Ours draws the temporal
            // distortion, so it goes right after the terrain: above it, below waypoints and players.
            var layers = manager.MapLayerRegistry.ToList();
            manager.MapLayerRegistry.Clear();
            bool placed = false;
            foreach (var layer in layers)
            {
                if (layer.Key == "enhancedmap") continue;
                manager.MapLayerRegistry[layer.Key] = layer.Value;
                if (layer.Key == "chunks")
                {
                    manager.MapLayerRegistry["enhancedmap"] = typeof(EnhancedMapLayer);
                    placed = true;
                }
            }
            if (!placed) manager.MapLayerRegistry["enhancedmap"] = typeof(EnhancedMapLayer);
            manager.LayerGroupPositions["enhancedmap"] = 0;
        }

        #region Client

        public override void StartClientSide(ICoreClientAPI api)
        {
            capi = api;
            ClientInstance = this;

            CarryOverFromMemoryMap();
            Config = ReadConfig();
            if (Config == null)
            {
                KeepUnreadableConfig();
                Config = new EnhancedMapConfig();
            }
            // Older files may hold a mode name from before 1.3.5; the file is rewritten with the current one
            Config.MemoryMode = EnhancedMapConfig.Normalized(Config.MemoryMode);
            // Settings files from before presets (1.7.2) start on Custom, so nobody's settings change
            // under them; new players get the Full preset
            string configPath = Path.Combine(capi.DataBasePath, "ModConfig", ConfigFileName);
            try
            {
                string saved = File.Exists(configPath) ? File.ReadAllText(configPath) : null;
                if (saved != null && !saved.Contains("\"Preset\"")) Config.Preset = EnhancedMapConfig.PresetCustom;
                // The darkest night was a fifth of day sight until 1.13.63; files that still hold that old
                // default (not a value you chose) get the new one
                if (saved != null && !saved.Contains("\"LanternSightRadius\"") && Math.Abs(Config.NightSightShare - 0.2f) < 0.001f)
                    Config.NightSightShare = new EnhancedMapConfig().NightSightShare;
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[enhancedmap] Could not check {0} for a preset: {1}", ConfigFileName, e.Message);
            }
            Config.Preset = EnhancedMapConfig.NormalizedPreset(Config.Preset);
            Config.MapStyle = EnhancedMapConfig.NormalizedStyle(Config.MapStyle);
            Config.MapIcons = EnhancedMapConfig.NormalizedIcons(Config.MapIcons);
            Config.MapColors = EnhancedMapConfig.NormalizedColors(Config.MapColors);
            StoreConfig(); // adds any new settings to the file
            configFileTime = ConfigFileTime();

            Masker = new TerrainMasker(this);
            SectionTexture.Forget();
            Storm = new StormEffect(api, this);
            Symbols = new MapSymbols(api, this);
            Glitch = new StormGlitch(this);
            Recolor = new MapRecolor(api, this, request => clientChannel.SendPacket(request));
            Ground = new GroundFill(api, this, request => clientChannel.SendPacket(request));
            Drawer = new SeenLandDrawer(api, this);
            Sight = new LineOfSight(api, this);
            Spotted = new SpottedMarkers(api, this);
            if (!Masker.Ready)
            {
                api.Logger.Warning("[enhancedmap] The vanilla map code has changed (loadFromChunkPixels not found). The map will not fade; please check for an update.");
            }


            clientChannel = api.Network.RegisterChannel(ChannelName)
                .RegisterMessageType<EnhancedMapHello>()
                .RegisterMessageType<EnhancedMapStructures>()
                .RegisterMessageType<EnhancedMapRecall>()
                .RegisterMessageType<EnhancedMapSpot>()
                .RegisterMessageType<EnhancedMapUnspot>()
                .RegisterMessageType<EnhancedMapDraw>()
                .RegisterMessageType<EnhancedMapPictureRequest>()
                .RegisterMessageType<EnhancedMapPicture>()
                .RegisterMessageType<EnhancedMapName>()
                .RegisterMessageType<EnhancedMapLandRequest>()
                .RegisterMessageType<EnhancedMapLand>()
                .SetMessageHandler<EnhancedMapStructures>(OnStructuresReceived)
                .SetMessageHandler<EnhancedMapRecall>(OnRecall)
                .SetMessageHandler<EnhancedMapPicture>(msg => Paper?.OnPicture(msg))
                .SetMessageHandler<EnhancedMapLand>(msg => { if (msg.Ground) Ground?.OnAnswer(msg); else Recolor?.OnAnswer(msg); });
            Paper = new PaperMapClient(api, this);

            api.Event.LevelFinalize += OnLevelFinalize;
            api.Event.LeaveWorld += () =>
            {
                RememberLastSettings();
                Spotted?.Save();
                Store?.SaveDirty(wait: true);
                Heights?.SaveDirty(wait: true);
            };
            // Five times a second, so newly seen land flows onto the map rather than arriving in steps
            api.Event.RegisterGameTickListener(OnClientTick, 200);

            RegisterCommands();
        }

        void OnLevelFinalize()
        {
            string folder = Path.Combine(capi.GetOrCreateDataPath("ModData"), "enhancedmap", capi.World.SavegameIdentifier);
            CarryOverMemoryFolder(folder);
            RememberSettings();
            var store = new MemoryStore(Config, folder, capi.Logger);
            UpdateTime();
            Explored.Clear();
            foreach (var (x, z) in ReadVanillaMapChunks()) MarkExplored(x, z);
            if (!store.LoadAll())
            {
                int chunks = SeedFromVanillaMap(store);
                if (chunks > 0)
                {
                    capi.Logger.Notification("[enhancedmap] First time in this world: {0} chunks of your existing map start out remembered, clear for {1} in-game days", chunks, Config.FirstInstallGraceDays);
                }
                else
                {
                    capi.Logger.Notification("[enhancedmap] No memory yet for this world, so the map starts out forgotten");
                }
            }
            Heights = new HeightStore(folder, capi.Logger);
            Store = store;
            Masker.RequestFullRedraw();
            Drawer.OnWorldReady(folder, VanillaMapPath);

            lock (store.Sync)
            {
                foreach (int[] boxes in pendingStructures) MarkStructures(boxes);
                pendingStructures.Clear();
            }
        }

        // First install in an existing world: everything already on the vanilla map counts as seen,
        // and stays clear for FirstInstallGraceDays before fading on the normal schedule. The
        // vanilla map database is only read, never changed.
        int SeedFromVanillaMap(MemoryStore store)
        {
            double now = capi.World.Calendar.TotalHours;
            // Seen "in the future" by the extra grace, so it stays clear until now plus the grace
            double seenAt = now + Math.Max(0, Config.FirstInstallGraceDays - Config.BaseMemoryDays) * HoursPerDay;
            List<(int x, int z)> mapped = ReadVanillaMapChunks();
            lock (store.Sync)
            {
                foreach (var (x, z) in mapped) store.SeedChunk(x, z, seenAt);
            }
            return mapped.Count;
        }

        // Where the game keeps this world's map (1.23 asks the same way)
        string VanillaMapPath => Path.Combine(capi.GetOrCreateDataPath("Maps"), capi.World.SavegameIdentifier + ".db");

        // Every chunk column with a picture in the game's own map database. Only read, never changed.
        List<(int x, int z)> ReadVanillaMapChunks()
        {
            var chunks = new List<(int x, int z)>();
            string path = VanillaMapPath;
            if (!File.Exists(path)) return chunks;
            try
            {
                using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT position FROM mappiece";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    long position = reader.GetInt64(0);
                    if (position == 1) continue; // vanilla also keeps a block id table in this row
                    // The vanilla map's chunk key: z above the low 27 bits, x in them
                    chunks.Add(((int)(position & ((1L << 27) - 1)), (int)(position >> 27)));
                }
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[enhancedmap] Could not read the existing map from {0}: {1}", path, e.Message);
            }
            return chunks;
        }

        void UpdateTime()
        {
            HoursPerDay = capi.World.Calendar.HoursPerDay;
            DisplayNow = capi.World.Calendar.TotalHours + previewHours;
        }

        void OnClientTick(float dt)
        {
            try { Tick(dt); }
            catch (Exception e) { Faults.Report(capi.Logger, "remembering the land around you", e); }
        }

        void Tick(float dt)
        {
            if (Store == null || capi.World.Player?.Entity == null) return;
            UpdateTime();

            if (!helloSent && clientChannel.Connected)
            {
                clientChannel.SendPacket(new EnhancedMapHello());
                helloSent = true;
            }

            See(dt);
            AdvanceDistanceFading();
            Spotted.Check(dt);
            UpdateDistortion(dt);
            Glitch.Update(dt, DistortionLevel, AftermathLevel);

            // A quiet reminder while previewing, since newly seen land stays hidden until it ends
            if (previewHours != 0)
            {
                previewReminderTimer += dt;
                if (previewReminderTimer >= 60)
                {
                    previewReminderTimer = 0;
                    capi.ShowChatMessage($"Enhanced Map: still previewing {previewHours / HoursPerDay:0.#} in-game days ahead. Use .em preview 0 to go back.");
                }
            }

            configCheckTimer += dt;
            if (configCheckTimer >= 2)
            {
                configCheckTimer = 0;
                ReloadConfigIfChanged();
            }

            saveTimer += dt;
            if (saveTimer >= 10)
            {
                saveTimer = 0;
                Store.SaveDirty();
                Heights?.SaveDirty();
            }
        }

        void See(float dt)
        {
            EntityPlayer entity = capi.World.Player.Entity;
            EntityPos pos = entity.Pos;
            PlayerChunkX = (int)pos.X / 32;
            PlayerChunkZ = (int)pos.Z / 32;

            double now = capi.World.Calendar.TotalHours;
            // Familiarity grows with in-game time, but no faster than one in-game hour per real minute,
            // so sleeping or skipping time doesn't count as time spent looking around
            double gainHours = lastSeeTotalHours < 0 ? 0 : GameMath.Clamp(now - lastSeeTotalHours, 0, dt / 60.0);
            lastSeeTotalHours = now;

            if (pos.Dimension != 0) return; // only the normal world

            double eyeY = pos.Y + entity.LocalEyePos.Y;
            float heightRadius = SeenRadius(pos.X, pos.Z, eyeY, out bool underground, out float heightBonus);
            lastUnderground = underground;
            if (underground)
            {
                lastSeenRadius = lastFarRadius = lastHighLandRadius = 0;
                return;
            }

            // Night, fog, rain and snow shrink how far you see and how clearly you remember it
            float sightShare = SightConditions(pos.X, pos.Z, eyeY, out float conditionClarity, out float weatherClarity, out float fogReach, out float lightRadius);
            if (!Config.NightAndWeatherOn())
            {
                sightShare = conditionClarity = weatherClarity = 1;
                fogReach = float.MaxValue;
                lightRadius = 0;
            }
            // A temporal storm: you see less far, and remember it blurred
            if (Config.StormDamagesMemories && Config.NightAndWeatherOn() && StormMemoryLevel > 0)
            {
                sightShare *= 1 - Config.StormSightLoss * StormMemoryLevel;
                float stormClarity = 1 - Config.StormClarityLoss * StormMemoryLevel;
                conditionClarity *= stormClarity;
                weatherClarity *= stormClarity;
            }
            bool clarityOn = Config.ClarityOn();
            // In the dark, height helps much less (distant valleys can't be made out), and the far
            // glimpse shrinks toward nothing; a torch or lantern only lets you see what's around you
            float sightRadius = Math.Min((heightRadius - heightBonus) * sightShare + heightBonus * sightShare * sightShare, fogReach);
            float farMultiplier = 1 + (Config.FarSightMultiplier - 1) * sightShare;
            float radius = Math.Max(lightRadius, sightRadius);
            // Without clarity there is no far glimpse: what you see is all remembered sharp
            float farRadius = !clarityOn ? radius : Math.Max(radius, Math.Min(Math.Min(sightRadius * farMultiplier, ViewDistance()), fogReach));
            // Mountains and other high land in view are glimpsed out to your view distance (in the dark
            // only as far as night sight allows; never through the game's fog)
            bool highLand = Config.HighLandFromAfar && clarityOn && Config.LineOfSightOn();
            float outerRadius = !highLand ? farRadius : Math.Max(farRadius, Math.Min(ViewDistance() * sightShare, fogReach));
            lastSeenRadius = radius;
            lastFarRadius = farRadius;
            lastHighLandRadius = highLand ? outerRadius : 0;
            lastSightShare = sightShare;
            lastConditionClarity = conditionClarity;

            // Looking around only sharpens what you see while you stand still (moving slower than a
            // block a second since the last look)
            double movedSq = lastLookX == double.MinValue ? double.MaxValue : (pos.X - lastLookX) * (pos.X - lastLookX) + (pos.Z - lastLookZ) * (pos.Z - lastLookZ);
            lastLookX = pos.X; lastLookZ = pos.Z;
            float lookHours = movedSq < dt * dt ? (float)gainHours : 0;

            // What is actually in view (worked out in the background; the latest pass is used)
            LineOfSight.Result inView = null;
            if (Config.LineOfSightOn())
            {
                Sight.Request(pos.X, eyeY, pos.Z, farRadius, outerRadius, dt);
                inView = Sight.Latest;
            }
            var visibleChunks = new HashSet<long>(PairKeys.Even);

            int px = (int)pos.X, pz = (int)pos.Z;
            int cellRange = (int)Math.Ceiling(outerRadius / MemoryStore.CellSize) + 1;
            int pcx = px >> MemoryStore.CellShift, pcz = pz >> MemoryStore.CellShift;
            float radiusSq = radius * radius;
            float farSq = farRadius * farRadius;
            float outerSq = outerRadius * outerRadius;
            float innerSq = radiusSq / 4;
            float lightSq = lightRadius * lightRadius;
            float sharpUntil = radius * Config.SharpShareOfRadius;
            float half = MemoryStore.CellSize / 2f;

            // Only land the game has actually loaded can be seen. Flying fast, some chunks near your
            // path never arrive from the server; remembering them would leave memories with no
            // picture behind them (dark holes with chunk-shaped edges on the map).
            int chunkX0 = (pcx - cellRange) >> 2, chunkZ0 = (pcz - cellRange) >> 2;
            int chunksAcross = ((pcx + cellRange) >> 2) - chunkX0 + 1;
            int chunksDown = ((pcz + cellRange) >> 2) - chunkZ0 + 1;
            var loaded = new bool[chunksAcross * chunksDown];
            for (int j = 0; j < chunksDown; j++)
                for (int i = 0; i < chunksAcross; i++)
                    loaded[j * chunksAcross + i] = IsChunkLoaded(chunkX0 + i, chunkZ0 + j);

            // Traders make their surroundings landmarks once you've noticed them: been close to them, or
            // had them in view (within the seen radius, not the far glimpse). One hidden in the trees
            // doesn't make its spot stick before you know it's there.
            Entity[] traders = capi.World.GetEntitiesAround(pos.XYZ, radius, 64, e => e is EntityTradingHumanoid)
                .Where(t => Noticed(t.Pos.X, t.Pos.Z, t.Pos.X, t.Pos.Z, pos, inView)).ToArray();

            lock (Store.Sync)
            {
                foreach (Entity trader in traders)
                {
                    int tr = (int)Math.Ceiling(Config.TraderLandmarkRadius / MemoryStore.CellSize);
                    int tcx = (int)trader.Pos.X >> MemoryStore.CellShift, tcz = (int)trader.Pos.Z >> MemoryStore.CellShift;
                    for (int cz = tcz - tr; cz <= tcz + tr; cz++)
                        for (int cx = tcx - tr; cx <= tcx + tr; cx++)
                            Store.MarkLandmark(cx, cz, trader: true);
                }

                // Ruins and other structures likewise become landmarks once noticed
                if (unnoticedStructures.Count > 0)
                {
                    List<(int, int, int, int)> noticed = null;
                    foreach (var box in unnoticedStructures)
                    {
                        if (!Noticed(box.Item1, box.Item2, box.Item3, box.Item4, pos, inView, radius)) continue;
                        (noticed ??= new List<(int, int, int, int)>()).Add(box);
                    }
                    if (noticed != null)
                    {
                        foreach (var box in noticed)
                        {
                            unnoticedStructures.Remove(box);
                            MarkNoticed(box);
                        }
                    }
                }

                for (int cz = pcz - cellRange; cz <= pcz + cellRange; cz++)
                {
                    for (int cx = pcx - cellRange; cx <= pcx + cellRange; cx++)
                    {
                        double dx = (cx << MemoryStore.CellShift) + half - pos.X;
                        double dz = (cz << MemoryStore.CellShift) + half - pos.Z;
                        double distSq = dx * dx + dz * dz;
                        // The spot you stand on counts even in pitch black, when you see barely past your feet
                        if (cx == pcx && cz == pcz) distSq = 0;
                        if (distSq > outerSq) continue;
                        if (!loaded[((cz >> 2) - chunkZ0) * chunksAcross + (cx >> 2) - chunkX0]) continue;

                        // How clearly high land in view shows from afar (0 when it isn't high or isn't in view)
                        float high = highLand && inView != null ? HighLandClarity(inView.RiseAt(cx, cz)) * conditionClarity : 0;
                        if (distSq > farSq)
                        {
                            // Past the far glimpse: only high land, faintly, and only as a look
                            if (high <= 0) continue;
                            visibleChunks.Add(ChunkKey(cx >> 2, cz >> 2));
                            Store.See(cx, cz, now, HoursPerDay, 0, false, high, 0, high);
                            continue;
                        }

                        // Hidden land (behind a ridge, outside your walls) isn't seen; partly hidden land
                        // is seen as much as it shows
                        float inSight = 1;
                        if (inView != null)
                        {
                            inSight = inView.At(cx, cz);
                            if (inSight < 0.05f) continue;
                        }
                        visibleChunks.Add(ChunkKey(cx >> 2, cz >> 2));

                        // Sharp near you, blurring gradually out to the far glimpse. Land lit around you
                        // escapes the darkness, but not the rain or snow.
                        float sight, lookCap = conditionClarity;
                        if (lightRadius > 0 && distSq <= lightSq) sight = lookCap = weatherClarity;
                        else
                        {
                            float dist = (float)Math.Sqrt(distSq);
                            sight = dist <= sharpUntil ? 1 : 1 - SmoothStep01((dist - sharpUntil) / Math.Max(1, farRadius - sharpUntil));
                            sight *= conditionClarity;
                        }
                        sight *= inSight;
                        sight = Math.Max(sight, high);
                        if (!clarityOn) sight = lookCap = 1;

                        // Familiarity only builds within the seen radius; the far glimpse is only a look
                        float gain = distSq > radiusSq ? 0 : (float)gainHours * inSight * (distSq <= innerSq ? 1 : Config.OuterHalfFamiliaritySpeed);
                        Store.See(cx, cz, now, HoursPerDay, gain, true, sight, lookHours, lookCap);
                    }
                }

                // Each visit to a trader, after some days away, is worth extra familiarity, so traders
                // you come back to now and then are remembered better and better
                if (gainHours > 0)
                {
                    foreach (Entity trader in traders)
                    {
                        if (!Store.VisitTrader(trader.EntityId, now, Config.TraderNewVisitAfterDays * HoursPerDay)) continue;
                        int tr = (int)Math.Ceiling(Config.TraderLandmarkRadius / MemoryStore.CellSize);
                        int tcx = (int)trader.Pos.X >> MemoryStore.CellShift, tcz = (int)trader.Pos.Z >> MemoryStore.CellShift;
                        for (int cz = tcz - tr; cz <= tcz + tr; cz++)
                            for (int cx = tcx - tr; cx <= tcx + tr; cx++)
                                Store.AddFamiliarity(cx, cz, Config.TraderVisitBonusHours);
                    }
                }
            }

            if (inView != null) Drawer.QueueChunks(visibleChunks);
            else Drawer.QueueSeen(pos.X, pos.Z, farRadius);
            lastInViewShare = inView?.VisibleShare ?? 1;
        }

        // How far the spotting key reaches: in daylight to your view distance (and the game's fog); in
        // the dark only as far as night sight allows, unless the place is lit
        public void SpotReach(Vec3d eye, out float dayReach, out float darkReach)
        {
            dayReach = darkReach = ViewDistance();
            if (!Config.NightAndWeatherOn()) return;
            float share = SightConditions(eye.X, eye.Z, eye.Y, out _, out _, out float fogReach, out _);
            dayReach = Math.Min(dayReach, fogReach);
            darkReach = dayReach * share;
        }

        public void SendSpot(EnhancedMapSpot msg) => clientChannel.SendPacket(msg);
        // Maps drawn on paper (PaperMaps)
        public PaperMapClient Paper { get; private set; }
        public void SendPaper(EnhancedMapDraw msg) => clientChannel.SendPacket(msg);
        public void SendPaperName(EnhancedMapName msg) => clientChannel.SendPacket(msg);
        public void RequestPaper(int mapId, bool thumb = false) => clientChannel.SendPacket(new EnhancedMapPictureRequest { MapId = mapId, Thumb = thumb });
        public void SendUnspot(EnhancedMapUnspot msg) => clientChannel.SendPacket(msg);

        // A spotted place is remembered too, around the marker, as clearly as its distance allows
        public void RememberSpotted(double x, double z, float radius, double away)
        {
            float sight = 1;
            if (Config.ClarityOn())
            {
                float sharpUntil = lastSeenRadius * Config.SharpShareOfRadius;
                sight = away <= sharpUntil ? 1 : 1 - SmoothStep01((float)(away - sharpUntil) / Math.Max(1, lastFarRadius - sharpUntil));
                sight = Math.Max(0.1f, sight * lastConditionClarity);
            }
            double now = capi.World.Calendar.TotalHours;
            int r = (int)Math.Ceiling(radius / MemoryStore.CellSize);
            int pcx = (int)Math.Floor(x) >> MemoryStore.CellShift, pcz = (int)Math.Floor(z) >> MemoryStore.CellShift;
            var chunks = new HashSet<long>(PairKeys.Even);
            lock (Store.Sync)
            {
                for (int cz = pcz - r; cz <= pcz + r; cz++)
                    for (int cx = pcx - r; cx <= pcx + r; cx++)
                    {
                        if ((cx - pcx) * (cx - pcx) + (cz - pcz) * (cz - pcz) > r * r) continue;
                        Store.See(cx, cz, now, HoursPerDay, 0, false, sight, 0, sight);
                        chunks.Add(ChunkKey(cx >> 2, cz >> 2));
                    }
            }
            Drawer.QueueChunks(chunks);
        }

        // Places far from you are forgotten faster (in-game time, so sleep and skipped time count too)
        void AdvanceDistanceFading()
        {
            double now = capi.World.Calendar.TotalHours;
            double hours = lastAgingHours < 0 ? 0 : now - lastAgingHours;
            lastAgingHours = now;
            EntityPos pos = capi.World.Player.Entity.Pos;
            if (hours <= 0 || pos.Dimension != 0) return;
            lock (Store.Sync) Store.AdvanceAging(pos.X, pos.Z, hours);
        }

        // How clearly land rising this many blocks above your eyes shows from afar (0 below HighLandRise)
        float HighLandClarity(float rise)
        {
            if (!(rise >= Config.HighLandRise)) return 0;
            float t = SmoothStep01((rise - Config.HighLandRise) / Math.Max(1, Config.HighLandFullRise - Config.HighLandRise));
            return Config.HighLandClarity + (Config.HighLandFullClarity - Config.HighLandClarity) * t;
        }

        static float SmoothStep01(float t)
        {
            t = GameMath.Clamp(t, 0, 1);
            return t * t * (3 - 2 * t);
        }

        int ViewDistance()
        {
            int blocks = capi.Settings.Int["viewDistance"];
            return blocks > 0 ? blocks : 512;
        }

        // Returns the share of the usual seeing distance you have now (darkness), and through out
        // parameters how clearly you remember what you see, how far the game's fog lets you see, and
        // how far light (held, or lighting the spot you stand in) lets you see regardless.
        float SightConditions(double x, double z, double eyeY, out float clarity, out float weatherClarity, out float fogReach, out float lightRadius)
        {
            IGameCalendar calendar = capi.World.Calendar;
            var eye = new BlockPos((int)x, (int)eyeY, (int)z, 0);

            ClimateCondition climate = capi.World.BlockAccessor.GetClimateAt(eye, EnumGetClimateMode.NowValues);
            float precipitation = GameMath.Clamp(climate?.Rainfall ?? 0, 0, 1);

            // Daylight: the sun's strength where you are (0 night to 1 full day), so dusk and dawn change
            // it gradually. Moonlight (its phase and how high it stands) helps at night, unless heavy
            // clouds hide it (light and broken clouds don't); rain or snow means heavy clouds overhead.
            // (GetDayLightStrength was used before 1.4.3: it stays well above 0 at night, so nights
            // counted as nearly full day.)
            var sky = calendar as IClientGameCalendar;
            float sun = GameMath.Clamp(sky?.SunLightStrength ?? calendar.GetDayLightStrength(x, z), 0, 1);
            float moonLight = GameMath.Clamp(sky?.MoonLightStrength ?? calendar.MoonPhaseBrightness, 0, 1);
            float day = SmoothStep01(sun / 0.5f);
            float clouds = Math.Max(GameMath.Clamp(climate?.RainCloudOverlay ?? 0, 0, 1), precipitation);
            float moon = moonLight * (1 - SmoothStep01((clouds - 0.6f) / 0.3f));
            lastSun = sun; lastMoon = moonLight; lastClouds = clouds;
            float nightShare = Config.NightSightShare + (Config.MoonlitNightSightShare - Config.NightSightShare) * moon;
            float share = nightShare + (1 - nightShare) * day;

            weatherClarity = 1 - (1 - Config.PrecipitationClarity) * precipitation;
            clarity = (Config.NightClarity + (1 - Config.NightClarity) * day) * weatherClarity;

            // The game's own fog: past where it is nearly opaque, nothing can be seen
            float density = capi.Ambient.BlendedFogDensity;
            float fogMin = capi.Ambient.BlendedFogMin;
            if (fogMin >= 0.85f) fogReach = 0;
            else fogReach = density <= 0.00001f ? float.MaxValue : (float)(-Math.Log(0.1 + fogMin) / density);

            // Light: the brighter of what you hold (either hand) and what lights the spot you stand in. A held
            // light only draws a glow in the game, so the light level of the spot doesn't include it.
            byte[] held = capi.World.Player.Entity.LightHsv;
            lastLight = Math.Max(held != null && held.Length > 2 ? held[2] : 0,
                                 capi.World.BlockAccessor.GetLightLevel(eye, EnumLightLevelType.OnlyBlockLight));
            lightRadius = Math.Min(LightReach(lastLight, Config.LanternSightRadius), fogReach);
            return share;
        }

        // How many blocks a light lets you see at night, from its brightness (the game's light levels): a large
        // lantern (20) the full distance, a small one (18) and a torch (14) less, embers and candles next to nothing
        internal static float LightReach(int light, float lanternReach) => lanternReach * GameMath.Clamp((light - 6) / 14f, 0, 1);

        // The chunk column has arrived from the server, at least at its surface
        bool IsChunkLoaded(int chunkX, int chunkZ)
        {
            IBlockAccessor blocks = capi.World.BlockAccessor;
            IMapChunk mapChunk = blocks.GetMapChunk(chunkX, chunkZ);
            if (mapChunk?.RainHeightMap == null) return false;
            int surfaceY = mapChunk.RainHeightMap[16 * 32 + 16];
            return blocks.GetChunk(chunkX, surfaceY / 32, chunkZ) is IClientChunk chunk && chunk.LoadedFromServer;
        }

        // Grows with how high you stand above the land around you. Zero when underground.
        float SeenRadius(double x, double z, double eyeY, out bool underground, out float heightBonus)
        {
            heightBonus = 0;
            var heights = new List<int>(24);
            IBlockAccessor blocks = capi.World.BlockAccessor;
            for (int ring = 1; ring <= 2; ring++)
            {
                int dist = ring * 32;
                for (int i = 0; i < 12; i++)
                {
                    double angle = i * Math.PI / 6;
                    int h = blocks.GetRainMapHeightAt((int)(x + Math.Cos(angle) * dist), (int)(z + Math.Sin(angle) * dist));
                    if (h > 0) heights.Add(h);
                }
            }

            underground = false;
            if (heights.Count == 0) return Config.SeenRadius;

            heights.Sort();
            float lowGround = heights[heights.Count / 4];    // ignores treetops and roofs
            float typicalGround = heights[heights.Count / 2];

            int sunlight = blocks.GetLightLevel(new BlockPos((int)x, (int)eyeY, (int)z, 0), EnumLightLevelType.OnlySunLight);
            if (sunlight < 3 && eyeY < lowGround - Config.UndergroundDepth)
            {
                underground = true;
                return 0;
            }

            float above = Math.Max(0, (float)(eyeY - typicalGround));
            float radius = Math.Min(Config.MaxSeenRadius, Config.SeenRadius + Config.ExtraRadiusPerBlockOfHeight * above);
            heightBonus = Math.Max(0, radius - Config.SeenRadius);
            return radius;
        }

        // Low temporal stability distorts the map a little; a storm much more, the stronger the storm
        void UpdateDistortion(float dt)
        {
            float target = 0, hazeTarget = 0, stormTarget = 0;
            bool storm = false;
            if (distortionOverride.HasValue)
            {
                // Testing: behaves like a storm of that strength (0 is the storm ending)
                target = hazeTarget = stormTarget = distortionOverride.Value;
                storm = distortionOverride.Value > 0;
            }
            else
            {
                // The storm's own strength: about 0.55 for a light storm, 0.7 medium, 0.95 heavy.
                // Taken from the storm's class rather than the game's glitch strength, which other
                // mods may lower to tone down the screen effect (it read 0.16, so the map barely warped).
                // Storms affect memory even with the visual effects switched off.
                var temporal = capi.ModLoader.GetModSystem<SystemTemporalStability>();
                bool active = temporal?.StormData?.nowStormActive == true;
                float strength = 0;
                if (active)
                {
                    strength = temporal.StormData.nextStormStrength switch
                    {
                        EnumTempStormStrength.Light => 0.58f,
                        EnumTempStormStrength.Medium => 0.72f,
                        EnumTempStormStrength.Heavy => 0.95f,
                        _ => temporal.StormStrength
                    };
                    stormTarget = strength;
                    realStormClass = temporal.StormData.nextStormStrength;
                }

                if (Config.TemporalDistortion && capi.World.Config.GetBool("temporalStability", true))
                {
                    double stability = capi.World.Player.Entity.WatchedAttributes.GetDouble("temporalStability", 1);
                    float start = Config.DistortionStartsBelowStability;
                    float fromStability = start > 0 ? GameMath.Clamp((float)((start - stability) / start), 0, 1) * Config.StabilityDistortionStrength : 0;
                    target += fromStability;
                    hazeTarget = fromStability;

                    // The color is fully on during any storm
                    if (active)
                    {
                        target += strength * Config.StormDistortionStrength;
                        hazeTarget = 1;
                        storm = true;
                    }
                }
            }
            target = GameMath.Clamp(target, 0, 1);

            // Builds up across the whole range in DistortionRecoverySeconds, and clears much faster,
            // in DistortionFadeOutSeconds, once it is over
            float step = dt / Math.Max(1, Config.DistortionRecoverySeconds);
            float fadeStep = dt / Math.Max(0.5f, Config.DistortionFadeOutSeconds);
            DistortionLevel = Ease(DistortionLevel, target, target < DistortionLevel ? fadeStep : step);

            // The color comes on within a few seconds when a storm starts, otherwise changes slowly
            float hazeStep = hazeTarget < HazeLevel ? fadeStep
                : storm ? dt / Math.Max(0.5f, Config.StormColorFadeInSeconds) : step;
            HazeLevel = Ease(HazeLevel, hazeTarget, hazeStep);
            StormMemoryLevel = Ease(StormMemoryLevel, stormTarget, stormTarget < StormMemoryLevel ? fadeStep : step);

            if (storm) AftermathLevel = 0;
            else
            {
                if (stormWasActive) AftermathLevel = DistortionLevel;
                AftermathLevel = Math.Max(0, AftermathLevel - dt / Math.Max(1, Config.AftermathSeconds));
            }
            stormWasActive = storm;

            // When a real storm you lived through ends, it leaves holes in what you remember
            bool realStorm = !distortionOverride.HasValue && stormTarget > 0;
            if (realStormWasActive && !realStorm && !distortionOverride.HasValue) ScarFromStorm(realStormClass);
            realStormWasActive = realStorm;
        }

        // Tears patches out of your memory, as many as the storm's class calls for. Only while
        // memories fade; places locked in and landmarks are never touched.
        public int ScarFromStorm(EnumTempStormStrength strength)
        {
            if (!Config.StormDamagesMemories || !Config.Fades() || Store == null) return 0;
            int patches = strength switch
            {
                EnumTempStormStrength.Heavy => Config.StormScarsHeavy,
                EnumTempStormStrength.Medium => Config.StormScarsMedium,
                _ => Config.StormScarsLight
            };
            if (patches <= 0) return 0;
            EntityPos pos = capi.World.Player.Entity.Pos;
            float radius = Math.Max(8, Config.StormScarRadius);
            int made;
            lock (Store.Sync)
            {
                made = Store.Scar(new Random(), pos.X, pos.Z, patches, Config.StormScarRange, Math.Max(64, lastFarRadius), radius * 0.6f, radius * 1.4f);
            }
            if (made > 0)
            {
                Masker?.RequestFullRedraw();
                capi.Logger.Notification("[enhancedmap] The {0} temporal storm tore {1} patches out of your memory", strength.ToString().ToLowerInvariant(), made);
            }
            return made;
        }

        static float Ease(float level, float target, float step)
        {
            level = level < target ? Math.Min(target, level + step) : Math.Max(target, level - step);
            // Snaps to nothing only on the way down: rising from zero, one tick's step can be smaller
            // than this (it was, from 1.8.4's faster ticks), and the level never got off the ground
            return target <= 0 && level < 0.005f ? 0 : level;
        }

        // Creature and item markers on the map: hidden where the land is forgotten or never seen.
        // Players always show.
        public static bool IsEntityForgotten(Entity entity)
        {
            if (entity == null || entity is EntityPlayer) return false;
            return IsPositionForgotten(entity.Pos.X, entity.Pos.Z);
        }

        public static bool IsWaypointForgotten(Waypoint waypoint)
        {
            if (waypoint?.Position == null) return false;
            return IsPositionForgotten(waypoint.Position.X, waypoint.Position.Z);
        }

        // Map markers of any kind disappear once the land under them is this forgotten
        public static bool IsPositionForgotten(double x, double z)
        {
            var mod = ClientInstance;
            if (mod?.Store == null) return false;

            // Markers are only ever hidden in the Fading mode, where forgetting is the point
            if (!mod.Config.Fades()) return false;
            int cx = (int)Math.Floor(x) >> MemoryStore.CellShift;
            int cz = (int)Math.Floor(z) >> MemoryStore.CellShift;
            return mod.Store.Cover(cx, cz, mod.DisplayNow, mod.HoursPerDay) >= mod.Config.WaypointHideAt;
        }

        // Reading a location map or letter brings back the area around its marker, as if just seen
        void OnRecall(EnhancedMapRecall msg)
        {
            if (Store == null || msg == null) return;
            double now = capi.World.Calendar.TotalHours;
            float radius = Config.MapReadRadius;
            int cx0 = (int)Math.Floor((msg.X - radius) / MemoryStore.CellSize), cx1 = (int)Math.Floor((msg.X + radius) / MemoryStore.CellSize);
            int cz0 = (int)Math.Floor((msg.Z - radius) / MemoryStore.CellSize), cz1 = (int)Math.Floor((msg.Z + radius) / MemoryStore.CellSize);
            float half = MemoryStore.CellSize / 2f;
            lock (Store.Sync)
            {
                for (int cz = cz0; cz <= cz1; cz++)
                {
                    for (int cx = cx0; cx <= cx1; cx++)
                    {
                        double dx = cx * MemoryStore.CellSize + half - msg.X, dz = cz * MemoryStore.CellSize + half - msg.Z;
                        if (dx * dx + dz * dz <= radius * radius) Store.See(cx, cz, now, HoursPerDay, 0, false);
                    }
                }
            }
            capi.Logger.Notification("[enhancedmap] Read a map: remembering the area around {0:0}, {1:0}", msg.X, msg.Z);
        }

        void OnStructuresReceived(EnhancedMapStructures msg)
        {
            if (msg?.Boxes == null) return;
            Spotted?.AddStructures(msg.Boxes, msg.Codes);
            if (Store == null)
            {
                pendingStructures.Add(msg.Boxes);
                return;
            }
            lock (Store.Sync) MarkStructures(msg.Boxes);
        }

        // Structures become landmarks only once you notice them (see the seeing tick); until then they
        // wait here. Ones already marked in an earlier session stay marked in memory.
        void MarkStructures(int[] boxes)
        {
            for (int i = 0; i + 3 < boxes.Length; i += 4)
            {
                var box = (boxes[i], boxes[i + 1], boxes[i + 2], boxes[i + 3]);
                // Noticed before 1.13.42, when landmarks were marked differently
                if (MarkedByOlderVersion(box)) MarkNoticed(box);
                else unnoticedStructures.Add(box);
            }
        }

        // Main thread: the ruins and camps near you that you haven't noticed (boxes in blocks). Noticed ones are
        // landmarks in memory (MemoryRegion.FlagLandmark).
        public (int X1, int Z1, int X2, int Z2)[] UnnoticedStructures() => System.Linq.Enumerable.ToArray(unnoticedStructures);

        // Call while holding Store.Sync
        void MarkNoticed((int, int, int, int) box)
        {
            for (int cz = box.Item2 >> MemoryStore.CellShift; cz <= box.Item4 >> MemoryStore.CellShift; cz++)
                for (int cx = box.Item1 >> MemoryStore.CellShift; cx <= box.Item3 >> MemoryStore.CellShift; cx++)
                    Store.MarkLandmark(cx, cz);
        }

        bool MarkedByOlderVersion((int, int, int, int) box)
        {
            for (int cz = box.Item2 >> MemoryStore.CellShift; cz <= box.Item4 >> MemoryStore.CellShift; cz++)
                for (int cx = box.Item1 >> MemoryStore.CellShift; cx <= box.Item3 >> MemoryStore.CellShift; cx++)
                    if ((Store.FlagsOf(cx, cz) & (MemoryRegion.FlagOldLandmark | MemoryRegion.FlagLandmark)) != MemoryRegion.FlagOldLandmark) return false;
            return true;
        }

        // Whether a place (a box in blocks) counts as noticed: you're within NoticeDistance of it, or
        // (within reach, if given) enough of it is in view. Without line of sight, being within reach is enough.
        bool Noticed(double x1, double z1, double x2, double z2, EntityPos pos, LineOfSight.Result inView, float reach = float.MaxValue)
        {
            double dx = Math.Max(0, Math.Max(x1 - pos.X, pos.X - x2));
            double dz = Math.Max(0, Math.Max(z1 - pos.Z, pos.Z - z2));
            double dist = Math.Sqrt(dx * dx + dz * dz);
            if (dist <= NoticeDistance) return true;
            if (dist > reach) return false;
            if (inView == null) return true;
            for (int cz = (int)z1 >> MemoryStore.CellShift; cz <= (int)z2 >> MemoryStore.CellShift; cz++)
                for (int cx = (int)x1 >> MemoryStore.CellShift; cx <= (int)x2 >> MemoryStore.CellShift; cx++)
                    if (inView.At(cx, cz) >= NoticeInView) return true;
            return false;
        }

        void RegisterCommands()
        {
            var parsers = capi.ChatCommands.Parsers;
            // (other mods may use ".em" as well: then both mods' subcommands work under it; the old name still works too)
            capi.ChatCommands.GetOrCreate("em").WithAlias("enhancedmap")
                .WithDescription("Enhanced Map: what you remember here")
                .HandleWith(_ => TextCommandResult.Success(Info()))
                .BeginSubCommand("preview")
                    .WithDescription("Show the map as it would look this many in-game days from now (0 to go back to normal)")
                    .WithArgs(parsers.Double("days"))
                    .HandleWith(args =>
                    {
                        previewHours = (double)args[0] * HoursPerDay;
                        previewReminderTimer = 0;
                        UpdateTime();
                        Masker.RequestFullRedraw();
                        return TextCommandResult.Success(previewHours == 0 ? "Map back to the present." : $"Map shows {args[0]} in-game days from now. Use .em preview 0 to go back.");
                    })
                .EndSubCommand()
                .BeginSubCommand("slowsight")
                    .WithDescription("Testing: work out line of sight this many times per pass, as a slower computer would take (1 for normal)")
                    .WithArgs(parsers.Int("times"))
                    .HandleWith(args =>
                    {
                        int times = GameMath.Clamp((int)args[0], 1, 100);
                        Sight.SimulatedSlowdown = times;
                        return TextCommandResult.Success(times == 1 ? "Line of sight back to normal speed."
                            : $"Line of sight now works {times} times as hard per pass. Watch .em: passes should get spaced out to stay within the budget.");
                    })
                .EndSubCommand()
                .BeginSubCommand("storm")
                    .WithDescription("Force temporal distortion to a level from 0 to 1 for testing, or 'auto' for normal")
                    .WithArgs(parsers.Word("level"))
                    .HandleWith(args =>
                    {
                        string word = (string)args[0];
                        if (word == "auto")
                        {
                            distortionOverride = null;
                            return TextCommandResult.Success("Temporal distortion follows stability and storms again.");
                        }
                        if (!float.TryParse(word, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float level))
                        {
                            return TextCommandResult.Error("Give a number from 0 to 1, or 'auto'.");
                        }
                        distortionOverride = GameMath.Clamp(level, 0, 1);
                        return TextCommandResult.Success($"Temporal distortion forced to {distortionOverride:0.##} (it eases in over about {Config.DistortionRecoverySeconds:0} seconds).");
                    })
                .EndSubCommand()
                .BeginSubCommand("scar")
                    .WithDescription("Testing: tear patches out of your memory as a storm of this strength would when it ends (light, medium or heavy)")
                    .WithArgs(parsers.OptionalWord("strength"))
                    .HandleWith(args =>
                    {
                        string word = ((string)args[0] ?? "medium").ToLowerInvariant();
                        var strength = word.StartsWith("h") ? EnumTempStormStrength.Heavy : word.StartsWith("l") ? EnumTempStormStrength.Light : EnumTempStormStrength.Medium;
                        if (!Config.StormDamagesMemories) return TextCommandResult.Error("Storms damage memories is switched off in the settings.");
                        if (!Config.Fades()) return TextCommandResult.Error("Storm scars only happen while memories fade (memory on).");
                        int made = ScarFromStorm(strength);
                        return TextCommandResult.Success(made > 0 ? $"A {word} storm's worth of scars: {made} patches of your memory are gone." : "Found nothing remembered to scar nearby.");
                    })
                .EndSubCommand();
        }

        string Info()
        {
            if (Store == null) return "Enhanced Map is still loading.";
            EntityPos pos = capi.World.Player.Entity.Pos;
            int cx = (int)pos.X >> MemoryStore.CellShift, cz = (int)pos.Z >> MemoryStore.CellShift;

            float familiarity; double lastSeen; bool landmark; float clarity; float cover; double extraAge;
            lock (Store.Sync)
            {
                Store.GetCell(cx, cz, out familiarity, out lastSeen, out landmark, out clarity, out extraAge);
                cover = Store.CoverOf(familiarity, lastSeen, clarity, DisplayNow, HoursPerDay, extraAge);
            }
            float haze = Store.HazeOf(clarity);

            string state;
            if (lastSeen < 0) state = "never seen";
            else if (familiarity >= Config.LockInHours) state = "locked in for good";
            else if (cover <= haze)
            {
                double clearHours = (Config.BaseMemoryDays + Config.ExtraDaysPerHourOfFamiliarity * familiarity) * HoursPerDay
                    * (Config.FarClearTimeShare + (1 - Config.FarClearTimeShare) * clarity);
                double clearUntil = lastSeen + clearHours - extraAge;
                state = $"clear for {(clearUntil - DisplayNow) / HoursPerDay:0.#} more in-game days if you left now";
            }
            else if (cover < 1) state = $"fading ({cover * 100:0}% covered)";
            else state = "forgotten";

            return string.Join("\n", new[]
            {
                $"Preset: {Config.ActivePreset()}{(Config.FantasyMap() ? ", drawn map" : Config.AlwaysDetailed() ? ", detailed map" : "")}, {(Config.ColorScheme() >= 0 ? EnhancedMapConfig.NormalizedColors(Config.MapColors) + " colors" : Drawer.FullColor ? "full color" : "medieval colors")} (memory {(Config.Fades() ? "on" : Config.FadesToSketch() ? "fades to a sketch" : Config.NeverForgets() ? "off" : "off, clean vanilla map")}, line of sight {(Config.LineOfSightOn() ? "on" : "off")}, far land hazier {(Config.ClarityOn() ? "on" : "off")}, night and weather {(Config.NightAndWeatherOn() ? "on" : "off")}, distance fading {(Config.DistanceFadingOn() ? "on" : "off")})",
                Recolor.Progress,
                Ground.Progress,
                $"Seen radius: {(lastUnderground ? "none (underground)" : $"{lastSeenRadius:0} blocks, far glimpse to {lastFarRadius:0}{(lastHighLandRadius > lastFarRadius ? $", high land to {lastHighLandRadius:0}" : "")}")}",
                $"Sight now: {lastSightShare * 100:0}% of the usual distance, remembered {lastConditionClarity * 100:0}% as clearly (night and weather)",
                $"Sky: sun {lastSun:0.00}, moon {lastMoon:0.00}, clouds {lastClouds:0.00}; light with you {lastLight}",
                Config.LineOfSightOn() ? $"In view: {lastInViewShare * 100:0}% of the land within reach (line of sight)" : "Line of sight: off",
                Config.LineOfSightOn() ? $"Line of sight cost: last pass {Sight.LastPassMs:0.0} ms, next pass no sooner than {Sight.MinIntervalSeconds:0.00} s ({Config.LineOfSightBudget * 100:0.#}% budget), {Sight.Passes} passes, {Sight.SkippedByBudget} waits{(Sight.SimulatedSlowdown > 1 ? $", simulated {Sight.SimulatedSlowdown} times slower" : "")}" : null,
                $"Here: {familiarity:0.#} in-game hours of familiarity (locks in at {Config.LockInHours:0}), clarity {clarity * 100:0}%, {state}",
                $"Landmark: {(landmark ? "yes" : "no")}",
                $"Temporal distortion: {DistortionLevel * 100:0}%{(distortionOverride.HasValue ? " (forced)" : "")}",
                StormMemoryLevel > 0.01f && Config.StormDamagesMemories ? $"Storm on your memory: {StormMemoryLevel * 100:0}% (sight {(1 - Config.StormSightLoss * StormMemoryLevel) * 100:0}%, clarity {(1 - Config.StormClarityLoss * StormMemoryLevel) * 100:0}%)" : null,
                $"Map pictures drawn of land you saw this session: {Drawer.DrawnThisSession}",
                previewHours != 0 ? $"Previewing {previewHours / HoursPerDay:0.#} in-game days ahead" : null
            }.Where(line => line != null));
        }

        #endregion

        #region Server

        ICoreServerAPI sapi;
        IServerNetworkChannel serverChannel;
        readonly Dictionary<string, HashSet<long>> structuresSent = new Dictionary<string, HashSet<long>>();

        public override void StartServerSide(ICoreServerAPI api)
        {
            sapi = api;
            ServerInstance = this;
            BuriedStructures.Load(api);
            landTops = new LandTopServer(api, (answer, player) => serverChannel.SendPacket(answer, player));
            serverChannel = api.Network.RegisterChannel(ChannelName)
                .RegisterMessageType<EnhancedMapHello>()
                .RegisterMessageType<EnhancedMapStructures>()
                .RegisterMessageType<EnhancedMapRecall>()
                .RegisterMessageType<EnhancedMapSpot>()
                .RegisterMessageType<EnhancedMapUnspot>()
                .RegisterMessageType<EnhancedMapDraw>()
                .RegisterMessageType<EnhancedMapPictureRequest>()
                .RegisterMessageType<EnhancedMapPicture>()
                .RegisterMessageType<EnhancedMapName>()
                .RegisterMessageType<EnhancedMapLandRequest>()
                .RegisterMessageType<EnhancedMapLand>()
                .SetMessageHandler<EnhancedMapLandRequest>((player, msg) => landTops.OnRequest(player, msg))
                .SetMessageHandler<EnhancedMapDraw>((player, msg) => PaperMaps.ServerDraw(sapi, player, msg))
                .SetMessageHandler<EnhancedMapName>((player, msg) => PaperMaps.ServerName(sapi, player, msg))
                .SetMessageHandler<EnhancedMapPictureRequest>((player, msg) =>
                    serverChannel.SendPacket(msg.Thumb
                        ? new EnhancedMapPicture { MapId = msg.MapId, Png = PaperMaps.ServerThumbnail(sapi, msg.MapId), Thumb = true }
                        : new EnhancedMapPicture { MapId = msg.MapId, Png = PaperMaps.ServerPicture(sapi, msg.MapId), Places = PaperMaps.ServerPlaces(sapi, msg.MapId) }, player))
                .SetMessageHandler<EnhancedMapHello>((player, _) => structuresSent[player.PlayerUID] = new HashSet<long>(PairKeys.Even))
                .SetMessageHandler<EnhancedMapSpot>((player, msg) => SpottedMarkers.ServerAdd(sapi, player, msg))
                .SetMessageHandler<EnhancedMapUnspot>((player, msg) => SpottedMarkers.ServerRemove(sapi, player, msg));

            api.Event.PlayerDisconnect += player => structuresSent.Remove(player.PlayerUID);
            api.Event.RegisterGameTickListener(dt =>
            {
                try { SendNearbyStructures(dt); }
                catch (Exception e) { Faults.Report(api.Logger, "telling players about ruins and traders", e); }
            }, 5000);
            // Before the game closes the save, so nothing still holds it open
            api.Event.ServerRunPhase(EnumServerRunPhase.Shutdown, () => landTops?.Dispose());
        }

        // Tells each player's Enhanced Map about structures (ruins, traders' wagons, story places)
        // around them, so it can treat them as landmarks. Only players who have the mod are sent anything.
        void SendNearbyStructures(float dt)
        {
            const int range = 512; // as far as the spotting key and the far glimpse can reach
            IBlockAccessor blocks = sapi.World.BlockAccessor;

            foreach (var pair in structuresSent)
            {
                if (sapi.World.PlayerByUid(pair.Key) is not IServerPlayer player || player.ConnectionState != EnumClientState.Playing) continue;
                EntityPos pos = player.Entity?.Pos;
                if (pos == null || pos.Dimension != 0) continue;

                var boxes = new List<int>();
                var codes = new List<string>();
                var min = new BlockPos((int)pos.X - range, 0, (int)pos.Z - range, 0);
                var max = new BlockPos((int)pos.X + range, blocks.MapSizeY - 1, (int)pos.Z + range, 0);

                blocks.WalkStructures(min, max, structure =>
                {
                    Cuboidi box = structure.Location;
                    long key = ((long)box.X1 << 40) ^ ((long)box.Y1 << 20) ^ box.Z1;
                    if (pair.Value.Contains(key)) return;

                    // Only structures that reach the surface count; buried ones can't be seen. Null while
                    // its land isn't loaded yet: asked again next time.
                    bool? buried = BuriedStructures.Is(blocks, structure);
                    if (buried == null) return;
                    pair.Value.Add(key);
                    if (buried == true) return;

                    boxes.AddRange(new[] { box.X1, box.Z1, box.X2, box.Z2 });
                    codes.Add(structure.Code ?? "");
                });

                if (boxes.Count > 0) serverChannel.SendPacket(new EnhancedMapStructures { Boxes = boxes.ToArray(), Codes = codes.ToArray() }, player);
            }
        }

        // A player read a location map or letter (see LocatorMapReadPatch): their Enhanced Map
        // remembers the area around its marker. Only players who have the mod are sent anything.
        public void SendRecall(IServerPlayer player, Vec3d marker)
        {
            if (!structuresSent.ContainsKey(player.PlayerUID)) return;
            serverChannel.SendPacket(new EnhancedMapRecall { X = marker.X, Z = marker.Z }, player);
        }

        #endregion

        public override void Dispose()
        {
            if (capi != null)
            {
                Store?.SaveDirty(wait: true);
                Heights?.SaveDirty(wait: true);
                Masker?.Dispose();
                MultiChunkRenderPatch.Dispose();
                Storm?.Dispose();
                Symbols?.Dispose();
                Drawer?.Dispose();
                Recolor?.Dispose();
                Ground?.Dispose();
                Paper?.Dispose();
                PaperPlaces.DisposeIcons();
                if (ClientInstance == this) ClientInstance = null;
            }
            landTops?.Dispose();
            if (ServerInstance == this) ServerInstance = null;
            if (patchedHere) harmony?.UnpatchAll(Mod.Info.ModID);
        }
    }
}
