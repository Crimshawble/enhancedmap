using System;
using System.IO;
using System.Reflection;
using Newtonsoft.Json;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace EnhancedMap
{
    // Each world keeps its own settings. There is still only one settings file, the one the settings
    // menus know (ModConfig/enhancedmap.json): when a world is loaded, that world's settings are put into
    // it, before any menu mod reads it. A world you haven't played with the mod yet starts with whatever
    // you used last. With SeparateWorldSettings off, the file is left alone and every world shares it.
    public static class WorldSettings
    {
        static readonly object sync = new object(); // in singleplayer the server's side comes through here too

        static string Shared(string data) => Path.Combine(data, "ModConfig", "enhancedmap.json");
        static string Own(string data, string world) => Path.Combine(data, "ModData", "enhancedmap", world, "settings.json");
        // The settings file as the mod last saw it, so changes made by hand since then can be told apart
        static string Last(string data) => Path.Combine(data, "ModData", "enhancedmap", "last-settings.json");

        public static void Load(string data, string world, ILogger log)
        {
            if (string.IsNullOrEmpty(world)) return;
            lock (sync)
            {
                string path = Shared(data);
                // No file: a first start, or it was deleted to go back to the defaults
                if (!File.Exists(path)) return;
                EnhancedMapConfig now = Read(path), last = Read(Last(data)), own = Read(Own(data, world));

                if (now == null)
                {
                    // It can't be read (a missing comma, say): better this world's settings than the defaults
                    EnhancedMapConfig good = last != null && !last.SeparateWorldSettings ? last : own ?? last;
                    if (good == null) return;
                    if (!string.IsNullOrWhiteSpace(File.ReadAllText(path))) File.Copy(path, path + ".unreadable", true);
                    SafeFile.Write(path, ConfigFile.Write(good));
                    log?.Warning("[enhancedmap] enhancedmap.json could not be read, so your last settings are used. Your file is kept as enhancedmap.json.unreadable");
                    Write(Last(data), good);
                    return;
                }

                if (own == null || !now.SeparateWorldSettings) return;
                bool changed = false;
                foreach (FieldInfo field in Fields)
                {
                    object value = field.GetValue(now);
                    // The switch itself is for all worlds, and what was changed by hand while no world was
                    // loaded is meant for the world that's loaded next
                    if (field.Name == nameof(EnhancedMapConfig.SeparateWorldSettings) || last != null && !Same(value, field.GetValue(last))) field.SetValue(own, value);
                    else if (!Same(value, field.GetValue(own))) changed = true;
                }
                if (changed)
                {
                    SafeFile.Write(path, ConfigFile.Write(own));
                    log?.Notification("[enhancedmap] Using this world's own settings");
                }
                Write(Own(data, world), own);
                Write(Last(data), own);
            }
        }

        // Called once a world is loaded, after every change to the settings, and on leaving
        public static void Remember(string data, string world, EnhancedMapConfig config, ILogger log)
        {
            if (string.IsNullOrEmpty(world) || config == null) return;
            try
            {
                lock (sync)
                {
                    if (config.SeparateWorldSettings) Write(Own(data, world), config);
                    Write(Last(data), config);
                }
            }
            catch (Exception e)
            {
                log?.Warning("[enhancedmap] Could not save this world's settings: {0}", e.Message);
            }
        }

        // The settings file as it is this moment, or null if it can't be read
        public static EnhancedMapConfig ReadShared(string data) => Read(Shared(data));

        static FieldInfo[] Fields => typeof(EnhancedMapConfig).GetFields(BindingFlags.Public | BindingFlags.Instance);

        static bool Same(object a, object b) => a is float x && b is float y ? Math.Abs(x - y) <= 1e-5f * Math.Max(1, Math.Abs(x)) : Equals(a, b);

        static EnhancedMapConfig Read(string path)
        {
            try { return File.Exists(path) ? JsonConvert.DeserializeObject<EnhancedMapConfig>(File.ReadAllText(path)) : null; }
            catch (Exception) { return null; }
        }

        static void Write(string path, EnhancedMapConfig config)
        {
            string text = JsonConvert.SerializeObject(config, Formatting.Indented);
            if (File.Exists(path) && File.ReadAllText(path) == text) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            SafeFile.Write(path, text);
        }
    }

    // Runs ahead of every other mod, so the settings menus only ever see the right world's settings. In
    // singleplayer the server's side starts first and the menu mods read the file there as well.
    public class WorldSettingsSystem : ModSystem
    {
        public override double ExecuteOrder() => -1000;

        public override void StartPre(ICoreAPI api)
        {
            if (api is ICoreServerAPI server && server.Server.IsDedicated) return;
            try { WorldSettings.Load(api.DataBasePath, api.World.SavegameIdentifier, api.Logger); }
            catch (Exception e) { api.Logger.Warning("[enhancedmap] Could not load this world's own settings: {0}", e.Message); }
        }
    }
}
