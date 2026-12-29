using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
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
    // Add a spotted marker (client to server); Guid is made by the client so it can track the marker
    [ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
    public class EnhancedMapSpot
    {
        public string Guid, Title, Icon;
        public double X, Y, Z;
        public int Color;
    }

    // Remove a spotted marker, but only if the player hasn't edited it (client to server)
    [ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
    public class EnhancedMapUnspot
    {
        public string Guid, Title, Icon;
        public double X, Y, Z;
        public int Color;
    }

    // Spotted markers: press the key (I by default) and what's under your crosshair is marked on the
    // map, like a scope pin. A ruin or trader camp you aim near gets its own icon; anything else a
    // plain pin. Markers are real game waypoints, so the game's own editor edits or deletes them; one
    // you edit becomes yours for good. Until then Enhanced Map removes it when you visit the place or
    // forget it, and drops the oldest past the limit. Needs Enhanced Map on the server, which owns
    // waypoints.
    public class SpottedMarkers
    {
        public const string HotkeyCode = "enhancedmapspot";
        // "ruins-small" is Enhanced Map's own name: the game's small ruin icon where it has one (1.23 and
        // later), its plain ruins icon otherwise. See ResolveIcon.
        public const string IconRuins = "ruins", IconRuinsSmall = "ruins-small", IconTrader = "trader";
        // Each new marker takes the next of these, like scope pins: red, orange, yellow, green, blue,
        // purple, all from the game's own waypoint palette. Waypoint colors need a full alpha byte, as the
        // game's own waypoint commands add (Hex2Int leaves it at 0, which draws the marker see-through)
        static readonly int[] Colors = new[] { "#F15A4A", "#FDBB3A", "#F6EA5E", "#47B749", "#14A4DD", "#92479B" }
            .Select(Opaque).ToArray();
        static readonly int OldColor = Opaque("#BF9C86"); // markers made by 1.8.0
        static int Opaque(string hex) => ColorUtil.Hex2Int(hex) | (255 << 24);
        const int PatchRadius = 12; // blocks around a spotted place that are remembered (at its distance's clarity)

        class Record
        {
            public string Guid, Title, Icon;
            public double X, Y, Z, Created;
            public int Color;
        }

        class Landmark
        {
            public int X1, Z1, X2, Z2;
            public bool Trader;
        }

        readonly ICoreClientAPI capi;
        readonly EnhancedMapModSystem mod;
        readonly List<Record> records = new List<Record>();
        readonly List<Landmark> structures = new List<Landmark>();
        bool loaded, dirty;
        int nextColor;
        float checkTimer;

        public int Count => records.Count;

        // Whether a waypoint is one of your spotted markers (main thread)
        public bool IsSpotted(string guid) => guid != null && records.Any(r => r.Guid == guid);

        public SpottedMarkers(ICoreClientAPI capi, EnhancedMapModSystem mod)
        {
            this.capi = capi;
            this.mod = mod;
            capi.Input.RegisterHotKey(HotkeyCode, "Enhanced Map: Mark What You're Looking At", GlKeys.I, HotkeyType.GUIOrOtherControls);
            capi.Input.SetHotKeyHandler(HotkeyCode, _ => { Spot(); return true; });
        }

        string FilePath => mod.Store == null ? null : Path.Combine(mod.Store.Folder, "spotted.txt");

        // Structures the server told us about, with what they are (a trader camp or anything else)
        public void AddStructures(int[] boxes, string[] codes)
        {
            for (int i = 0, n = 0; i + 3 < boxes.Length; i += 4, n++)
            {
                string code = codes != null && n < codes.Length ? codes[n] ?? "" : "";
                structures.Add(new Landmark { X1 = boxes[i], Z1 = boxes[i + 1], X2 = boxes[i + 2], Z2 = boxes[i + 3], Trader = code.Contains("trader", StringComparison.OrdinalIgnoreCase) });
            }
        }

        // The key was pressed
        void Spot()
        {
            if (mod.Store == null || capi.World.Player?.Entity == null) return;
            if (mod.Config.MaxSpottedMarkers <= 0)
            {
                Say("Spotted markers are switched off in Enhanced Map's settings.");
                return;
            }
            if (!mod.ServerHasMod)
            {
                Say("Spotted markers need Enhanced Map on the server.");
                return;
            }

            EntityPlayer entity = capi.World.Player.Entity;
            EntityPos pos = entity.Pos;
            if (pos.Dimension != 0) return;
            var eye = new Vec3d(pos.X, pos.Y + entity.LocalEyePos.Y, pos.Z);
            Vec3f look = entity.Pos.GetViewVector();
            var dir = new Vec3d(look.X, look.Y, look.Z).Normalize();

            mod.SpotReach(eye, out float dayReach, out float darkReach);
            IBlockAccessor blocks = capi.World.BlockAccessor;
            Vec3d hit = Trace(blocks, eye, dir, dayReach);

            // A ruin or trader camp near the crosshair, visible, within reach (a lit one at full reach)
            Landmark best = null;
            Vec3d bestPoint = null;
            double bestAngle = double.MaxValue;
            double snap = mod.Config.SpotSnapDegrees * Math.PI / 180;
            foreach (var target in Candidates(blocks))
            {
                Vec3d to = target.point.SubCopy(eye);
                double dist = to.Length();
                if (dist < 1 || dist > dayReach) continue;
                double angle = Math.Acos(GameMath.Clamp(to.Dot(dir) / dist, -1, 1));
                double radius = Math.Max(target.mark.X2 - target.mark.X1, target.mark.Z2 - target.mark.Z1) / 2.0;
                if (angle - Math.Atan2(radius, dist) > snap || angle >= bestAngle) continue;
                if (dist > darkReach && !IsLit(blocks, target.point)) continue;
                if (!Visible(blocks, eye, target.point, target.mark)) continue;
                best = target.mark; bestPoint = target.point; bestAngle = angle;
            }

            Vec3d point;
            string icon, title;
            if (best != null)
            {
                point = bestPoint;
                icon = best.Trader ? IconTrader
                    : Math.Max(best.X2 - best.X1, best.Z2 - best.Z1) < 24 ? IconRuinsSmall : IconRuins;
                title = best.Trader ? "Spotted: trader" : "Spotted: ruins";
            }
            else
            {
                if (hit == null)
                {
                    Say("Too far to make out.");
                    return;
                }
                double dist = hit.DistanceTo(eye);
                if (dist > darkReach && !IsLit(blocks, hit))
                {
                    Say("Too dark to make out.");
                    return;
                }
                point = hit;
                icon = "0-circle";
                title = "Spotted";
            }

            double away = Math.Sqrt((point.X - eye.X) * (point.X - eye.X) + (point.Z - eye.Z) * (point.Z - eye.Z));
            if (away <= mod.Config.SpotVisitRadius)
            {
                Say("You're already there.");
                return;
            }
            EnsureLoaded();
            if (records.Any(r => r.Icon == icon && Math.Abs(r.X - point.X) < 24 && Math.Abs(r.Z - point.Z) < 24))
            {
                Say("Already spotted.");
                return;
            }

            var record = new Record
            {
                Guid = System.Guid.NewGuid().ToString("N"), Title = title, Icon = icon, X = point.X, Y = point.Y, Z = point.Z,
                Created = capi.World.Calendar.TotalHours, Color = Colors[nextColor % Colors.Length]
            };
            nextColor = (nextColor + 1) % Colors.Length;
            records.Add(record);
            dirty = true;
            mod.SendSpot(new EnhancedMapSpot { Guid = record.Guid, Title = title, Icon = icon, X = point.X, Y = point.Y, Z = point.Z, Color = record.Color });
            mod.RememberSpotted(point.X, point.Z, PatchRadius, away);
            string what = best == null ? "" : best.Trader ? ": trader" : ": ruins";
            Say($"Spotted{what}, about {away:0} blocks away.");

            // Past the limit, the oldest spotted marker goes
            while (records.Count > mod.Config.MaxSpottedMarkers) Remove(records[0]);
        }

        // Main thread, every client tick: markers whose place you've visited or forgotten go
        public void Check(float dt)
        {
            checkTimer += dt;
            if (checkTimer < 2) return;
            checkTimer = 0;
            if (mod.Store == null || capi.World.Player?.Entity == null) return;
            EnsureLoaded();

            EntityPos pos = capi.World.Player.Entity.Pos;
            double visitSq = mod.Config.SpotVisitRadius * mod.Config.SpotVisitRadius;
            foreach (Record r in records.ToArray())
            {
                double dx = r.X - pos.X, dz = r.Z - pos.Z;
                bool visited = dx * dx + dz * dz <= visitSq;
                bool forgotten = mod.Config.Fades() && mod.Store.Cover((int)Math.Floor(r.X) >> MemoryStore.CellShift, (int)Math.Floor(r.Z) >> MemoryStore.CellShift, mod.DisplayNow, mod.HoursPerDay) >= 1;
                if (visited || forgotten) Remove(r);
            }
            while (records.Count > Math.Max(0, mod.Config.MaxSpottedMarkers)) Remove(records[0]);
            if (dirty) Save();
        }

        void Remove(Record r)
        {
            records.Remove(r);
            dirty = true;
            mod.SendUnspot(new EnhancedMapUnspot { Guid = r.Guid, Title = r.Title, Icon = r.Icon, X = r.X, Y = r.Y, Z = r.Z, Color = r.Color });
        }

        IEnumerable<(Landmark mark, Vec3d point)> Candidates(IBlockAccessor blocks)
        {
            foreach (Landmark s in structures)
            {
                int cx = (s.X1 + s.X2) / 2, cz = (s.Z1 + s.Z2) / 2;
                int h = blocks.GetRainMapHeightAt(cx, cz);
                if (h <= 0) continue;
                yield return (s, new Vec3d(cx + 0.5, h + 1, cz + 0.5));
            }
            foreach (Entity e in capi.World.LoadedEntities.Values)
            {
                if (e is not EntityTradingHumanoid) continue;
                var mark = new Landmark { X1 = (int)e.Pos.X - 4, Z1 = (int)e.Pos.Z - 4, X2 = (int)e.Pos.X + 4, Z2 = (int)e.Pos.Z + 4, Trader = true };
                yield return (mark, new Vec3d(e.Pos.X, e.Pos.Y + 1.5, e.Pos.Z));
            }
        }

        // The first block along the crosshair that stops a look (solid, leaves, water, ice, glass),
        // or null if nothing is hit within reach
        Vec3d Trace(IBlockAccessor blocks, Vec3d from, Vec3d dir, double reach)
        {
            IList<Block> list = capi.World.Blocks;
            var scratch = new BlockPos(0, 0, 0, 0);
            int mapHeight = blocks.MapSizeY;
            double step = 0.5;
            for (double d = 1; d <= reach; d += step)
            {
                int x = (int)Math.Floor(from.X + dir.X * d), y = (int)Math.Floor(from.Y + dir.Y * d), z = (int)Math.Floor(from.Z + dir.Z * d);
                if (y < 0 || y >= mapHeight) return null;
                scratch.Set(x, y, z);
                int id = blocks.GetBlockId(scratch);
                if (id <= 0 || id >= list.Count) continue;
                Block block = list[id];
                if (block.BlockMaterial is EnumBlockMaterial.Plant or EnumBlockMaterial.Air) continue;
                if (!block.SideSolid.Any && block.BlockMaterial is not (EnumBlockMaterial.Water or EnumBlockMaterial.Ice or EnumBlockMaterial.Leaves or EnumBlockMaterial.Glass)) continue;
                return new Vec3d(x + 0.5, y + 1, z + 0.5);
            }
            return null;
        }

        // Nothing solid between the eye and the target, apart from the landmark's own blocks
        bool Visible(IBlockAccessor blocks, Vec3d eye, Vec3d target, Landmark mark)
        {
            Vec3d to = target.SubCopy(eye);
            double dist = to.Length();
            Vec3d hit = Trace(blocks, eye, to.Normalize(), dist);
            if (hit == null) return true;
            return hit.X >= mark.X1 - 2 && hit.X <= mark.X2 + 2 && hit.Z >= mark.Z1 - 2 && hit.Z <= mark.Z2 + 2;
        }

        // Lanterns, torches, fires: light near the place makes it visible in the dark
        static bool IsLit(IBlockAccessor blocks, Vec3d point)
        {
            var p = new BlockPos(0, 0, 0, 0);
            for (int dy = -2; dy <= 3; dy += 1)
                for (int dz = -4; dz <= 4; dz += 2)
                    for (int dx = -4; dx <= 4; dx += 2)
                    {
                        p.Set((int)point.X + dx, (int)point.Y + dy, (int)point.Z + dz);
                        if (blocks.GetLightLevel(p, EnumLightLevelType.OnlyBlockLight) >= 10) return true;
                    }
            return false;
        }

        void Say(string text) => capi.ShowChatMessage("Enhanced Map: " + text);

        void EnsureLoaded()
        {
            if (loaded || FilePath == null) return;
            loaded = true;
            try
            {
                if (!File.Exists(FilePath)) return;
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    string[] f = line.Split('\t');
                    if (f.Length == 2 && f[0] == "next")
                    {
                        int.TryParse(f[1], out nextColor);
                        continue;
                    }
                    if (f.Length < 7) continue;
                    records.Add(new Record
                    {
                        Guid = f[0], Icon = f[1], Title = f[2],
                        X = double.Parse(f[3], CultureInfo.InvariantCulture), Y = double.Parse(f[4], CultureInfo.InvariantCulture),
                        Z = double.Parse(f[5], CultureInfo.InvariantCulture), Created = double.Parse(f[6], CultureInfo.InvariantCulture),
                        Color = f.Length > 7 && int.TryParse(f[7], out int color) ? color | (255 << 24) : OldColor
                    });
                }
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[enhancedmap] Could not read {0}: {1}", FilePath, e.Message);
            }
        }

        public void Save()
        {
            if (!dirty || FilePath == null) return;
            dirty = false;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                SafeFile.Write(FilePath, string.Join('\n', new[] { "next\t" + nextColor }.Concat(records.Select(r => string.Join('\t', r.Guid, r.Icon, r.Title,
                    r.X.ToString("R", CultureInfo.InvariantCulture), r.Y.ToString("R", CultureInfo.InvariantCulture),
                    r.Z.ToString("R", CultureInfo.InvariantCulture), r.Created.ToString("R", CultureInfo.InvariantCulture),
                    r.Color.ToString(CultureInfo.InvariantCulture))))) + "\n");
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[enhancedmap] Could not save {0}: {1}", FilePath, e.Message);
            }
        }

        #region Server

        static readonly MethodInfo ResendWaypoints = typeof(WaypointMapLayer).GetMethod("ResendWaypoints", BindingFlags.NonPublic | BindingFlags.Instance);

        static WaypointMapLayer Layer(ICoreServerAPI sapi) =>
            sapi.ModLoader.GetModSystem<WorldMapManager>()?.MapLayers.OfType<WaypointMapLayer>().FirstOrDefault();

        public static void ServerAdd(ICoreServerAPI sapi, IServerPlayer player, EnhancedMapSpot msg)
        {
            WaypointMapLayer layer = Layer(sapi);
            if (layer == null || string.IsNullOrEmpty(msg.Guid)) return;
            string icon = ResolveIcon(layer, msg.Icon);
            layer.AddWaypoint(new Waypoint
            {
                Guid = msg.Guid,
                Position = new Vec3d(msg.X, msg.Y, msg.Z),
                Title = msg.Title,
                Icon = icon,
                Color = msg.Color | (255 << 24),
                ShowInWorld = false,
                Pinned = false,
                OwningPlayerUid = player.PlayerUID
            }, player);
        }

        // The game icon for a marker kind, using whatever this game version has: 1.22 has one "ruins"
        // icon, 1.23 replaced it with "ruin-surfacelarge" and "ruin-surfacesmall" (and redrew "trader")
        static string ResolveIcon(WaypointMapLayer layer, string wanted)
        {
            string[] choices = wanted switch
            {
                IconRuins => new[] { "ruin-surfacelarge", "ruins" },
                IconRuinsSmall => new[] { "ruin-surfacesmall", "ruins", "ruin-surfacelarge" },
                null or "" => Array.Empty<string>(),
                _ => new[] { wanted }
            };
            foreach (string c in choices) if (layer.WaypointIcons.ContainsKey(c)) return c;
            return layer.WaypointIcons.ContainsKey("0-circle") ? "0-circle" : "circle";
        }

        // Removes the marker only while it is still exactly as Enhanced Map made it; edited ones (and ones
        // the player already deleted) are left alone
        public static void ServerRemove(ICoreServerAPI sapi, IServerPlayer player, EnhancedMapUnspot msg)
        {
            WaypointMapLayer layer = Layer(sapi);
            if (layer == null) return;
            Waypoint wp = layer.Waypoints.FirstOrDefault(w => w.OwningPlayerUid == player.PlayerUID && w.Guid == msg.Guid)
                ?? layer.Waypoints.FirstOrDefault(w => w.OwningPlayerUid == player.PlayerUID && w.Title == msg.Title
                    && w.Position != null && Math.Abs(w.Position.X - msg.X) < 0.5 && Math.Abs(w.Position.Z - msg.Z) < 0.5);
            if (wp == null) return;
            bool untouched = wp.Title == msg.Title && (wp.Color & 0xFFFFFF) == (msg.Color & 0xFFFFFF) && !wp.Pinned && !wp.ShowInWorld
                // (markers made by older versions on 1.23 fell back to the plain circle)
                && (wp.Icon == ResolveIcon(layer, msg.Icon) || wp.Icon == msg.Icon || wp.Icon == "0-circle" || wp.Icon == "circle");
            if (!untouched) return;
            layer.Waypoints.Remove(wp);
            ResendWaypoints?.Invoke(layer, new object[] { player });
        }

        #endregion
    }
}
