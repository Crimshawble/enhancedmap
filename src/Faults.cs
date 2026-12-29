using System;
using System.Collections.Concurrent;
using System.IO;
using Vintagestory.API.Common;

namespace EnhancedMap
{
    // Something going wrong in the map is noted in the log and the game carries on: the map isn't worth a crash.
    public static class Faults
    {
        const int Told = 3; // per place, so a fault on every frame can't fill the log
        static readonly ConcurrentDictionary<string, int> seen = new ConcurrentDictionary<string, int>();

        public static void Report(ILogger logger, string where, Exception e)
        {
            int count = seen.AddOrUpdate(where, 1, (_, n) => n < int.MaxValue ? n + 1 : n);
            if (count > Told) return;
            logger?.Error("[enhancedmap] Something went wrong with {0}; the game goes on without it. {1}{2}", where, e, count == Told ? "\n(Not mentioned again until the game is restarted.)" : "");
        }
    }

    // Writes a file next to the old one and then puts it in its place, so a crash halfway never leaves a broken file
    public static class SafeFile
    {
        public static void Write(string path, byte[] bytes)
        {
            File.WriteAllBytes(path + ".tmp", bytes);
            File.Move(path + ".tmp", path, true);
        }

        public static void Write(string path, string text)
        {
            File.WriteAllText(path + ".tmp", text);
            File.Move(path + ".tmp", path, true);
        }
    }
}
