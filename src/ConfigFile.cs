using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;

namespace EnhancedMap
{
    // Writes the settings file with a short comment above each setting. The game and the settings menu
    // mods skip comments when reading; a menu mod leaves them out when it saves, so they're put back
    // the next time the game starts.
    public static class ConfigFile
    {
        public static string Write(EnhancedMapConfig config)
        {
            var values = new Dictionary<string, string>();
            foreach (FieldInfo field in typeof(EnhancedMapConfig).GetFields(BindingFlags.Public | BindingFlags.Instance))
                values[field.Name] = JsonConvert.SerializeObject(field.GetValue(config));

            var text = new StringBuilder();
            text.Append("{\n");
            text.Append("  // Enhanced Map settings. Changes apply within a few seconds, even while you play.\n");
            text.Append("  // This file is tidied up each time you start a world, so comments of your own aren't kept.\n");
            void Add(string name)
            {
                if (!values.Remove(name, out string value)) return;
                text.Append("  ").Append(JsonConvert.ToString(name)).Append(": ").Append(value).Append(values.Count > 0 ? ",\n" : "\n");
            }
            foreach (var (setting, note) in ConfigNotes.All)
            {
                if (setting == null) text.Append("\n  // ===== ").Append(note).Append(" =====\n");
                else if (values.ContainsKey(setting))
                {
                    text.Append("\n  // ").Append(note).Append('\n');
                    Add(setting);
                }
            }
            foreach (string name in new List<string>(values.Keys)) Add(name); // any without a comment
            return text.Append("}\n").ToString();
        }
    }
}
