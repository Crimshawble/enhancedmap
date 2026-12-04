namespace EnhancedMap
{
    // Settings, saved as ModConfig/enhancedmap.json. Times are in-game time unless they say otherwise.
    public class EnhancedMapConfig
    {
        // A preset sets the main switches at once: "Full" (everything), "No Fade" (everything, but
        // memories only fade down to a sketch and stay there), "Lite" (no line of sight), "Map"
        // (nothing is forgotten, but only what you can actually see is mapped) and "Map lite" (the
        // game's own map with soft edges). "Custom" uses the individual settings below instead.
        // While a preset other than Custom is chosen, it decides MemoryMode, LineOfSight, Clarity,
        // NightAndWeather and DistanceFading; everything else always follows its own setting.
        public string Preset = PresetFull;

        public const string PresetFull = "Full";
        public const string PresetNoFade = "No Fade";
        public const string PresetLite = "Lite";
        public const string PresetMap = "Map";
        public const string PresetMapLite = "Map lite";
        public const string PresetCustom = "Custom";

        // How the map remembers (with the Custom preset):
        //   "Memory on": you remember what you see, and memories fade unless you return (the default)
        //   "Fade to a sketch": memories fade unless you return, but only down to a sketch of the land
        //     (NoFadeStopsAt), which then stays; markers never disappear
        //   "Memory off": you remember what you see, and nothing ever fades
        //   "Clean vanilla map": the game's own map, with soft, rounded edges instead of chunk squares
        public string MemoryMode = ModeOn;

        public const string ModeOn = "Memory on";
        public const string ModeSketch = "Fade to a sketch";
        public const string ModeOff = "Memory off";
        public const string ModeClean = "Clean vanilla map";

        // Methods, not properties, so they are not written to the settings file
        public bool Fades() => Mode() == ModeOn;
        public bool NeverForgets() => Mode() == ModeOff;
        public bool FadesToSketch() => Mode() == ModeSketch;
        public bool CleanVanillaMap() => Mode() == ModeClean;

        // The switches as the preset sets them (or the individual settings, with Custom)
        public bool LineOfSightOn() => Pick(true, false, true, false, LineOfSight);
        public bool ClarityOn() => Pick(true, true, false, false, Clarity);
        public bool NightAndWeatherOn() => Pick(true, true, true, false, NightAndWeather);
        public bool DistanceFadingOn() => Pick(true, true, false, false, DistanceFading);
        // How far a memory fades in "Fade to a sketch" (No Fade): 0 clear to 1 gone. 0.6 is a simple
        // sketch of the land, a little darker; markers stay (they disappear at WaypointHideAt)
        public float NoFadeStopsAt = 0.6f;
        public string ActivePreset() => Current().Preset;

        bool Pick(bool full, bool lite, bool map, bool mapLite, bool custom) => Current().Preset switch
        {
            PresetFull or PresetNoFade => full,
            PresetLite => lite,
            PresetMap => map,
            PresetMapLite => mapLite,
            _ => custom
        };

        // These are checked for every map cell, so the wording is read once, not every time. The cache
        // is private (never written to the settings file) and swapped as one object, so a check from
        // another thread never sees half of it.
        sealed class ModeCache { public string ForMode, ForPreset, Mode, Preset; }
        ModeCache modeCache;

        ModeCache Current()
        {
            string mode = MemoryMode, preset = Preset;
            ModeCache cache = modeCache;
            if (cache == null || !ReferenceEquals(cache.ForMode, mode) || !ReferenceEquals(cache.ForPreset, preset))
            {
                string p = NormalizedPreset(preset);
                string m = p switch
                {
                    PresetFull or PresetLite => ModeOn,
                    PresetNoFade => ModeSketch,
                    PresetMap => ModeOff,
                    PresetMapLite => ModeClean,
                    _ => Normalized(mode)
                };
                cache = new ModeCache { ForMode = mode, ForPreset = preset, Mode = m, Preset = p };
                modeCache = cache;
            }
            return cache;
        }

        string Mode() => Current().Mode;

        // Accepts the menu's wording and close variants typed by hand
        public static string NormalizedPreset(string preset)
        {
            string p = (preset ?? "").Trim().ToLowerInvariant().Replace(" ", "").Replace("-", "");
            if (p.Contains("custom")) return PresetCustom;
            if (p.Contains("nofade") || p.Contains("sketch")) return PresetNoFade;
            if (p.StartsWith("map")) return p.Contains("lite") || p.Contains("light") ? PresetMapLite : PresetMap;
            if (p.Contains("lite") || p.Contains("light")) return PresetLite;
            return PresetFull;
        }

        // Accepts the menu's wording, close variants typed by hand, and the names used before 1.3.5
        // ("Fading", "Never forget", "Off - smooth edges only")
        public static string Normalized(string mode)
        {
            string m = (mode ?? "").Trim().ToLowerInvariant().Replace(" ", "").Replace("-", "");
            if (m.Contains("clean") || m.Contains("vanilla") || m.Contains("smooth")) return ModeClean;
            if (m.Contains("sketch") || m.Contains("nofade")) return ModeSketch;
            if (m.Contains("never") || m == "memoryoff" || m == "off") return ModeOff;
            return ModeOn;
        }

        // Seeing
        public float SeenRadius = 64;
        public float ExtraRadiusPerBlockOfHeight = 2;
        public float MaxSeenRadius = 256;
        public float OuterHalfFamiliaritySpeed = 0.5f;
        public float UndergroundDepth = 6;

        // Clarity: land seen from far away is remembered less sharply. Within SharpShareOfRadius of
        // the seen radius it is sharp; from there it blurs gradually out to the far glimpse, which
        // reaches FarSightMultiplier times the seen radius (never past your view distance) and is
        // remembered at FarthestHaze (0 sharp, 0.5 a sketch, 0.7 only big shapes and darker, 0.8 a dark sketch). Far-seen land also
        // stays clear for less time, down to FarClearTimeShare of the usual at the farthest.
        public float FarSightMultiplier = 2;
        public float SharpShareOfRadius = 0.35f;
        public float FarthestHaze = 0.8f;
        public float FarClearTimeShare = 0.5f;
        // Standing still and looking at a view slowly sharpens it, by up to MaxLookoutSharpening (0 to 1)
        // beyond your sight, but never past what the light and weather allow
        public float SharpeningPerHourLooking = 0.5f;
        public float MaxLookoutSharpening = 0.3f;
        // High land from afar: past the far glimpse, out to your view distance (less in the dark, never
        // past the game's fog), land in view that rises at least HighLandRise blocks above your eyes is
        // remembered faintly, at HighLandClarity, up to HighLandFullClarity where it rises
        // HighLandFullRise blocks or more (0 is a dark sketch, 1 sharp). So mountains show on the map
        // as hazy shapes. Needs line of sight and far land hazier (Full preset, or Custom).
        public bool HighLandFromAfar = true;
        public float HighLandRise = 12;
        public float HighLandFullRise = 60;
        public float HighLandClarity = 0.2f;
        public float HighLandFullClarity = 0.45f;

        // Night and weather. At the darkest night you see NightSightShare of the usual distance
        // (more under a full moon, up to MoonlitNightSightShare), and remember it less clearly. Height
        // helps far less in the dark (its bonus is scaled twice), and the far glimpse shrinks with it.
        // Fog limits sight to what the game's own fog lets you see; rain and snow blur memories.
        // Light from a torch or lantern you stand in lets you see up to LightSightRadius around you.
        public float NightSightShare = 0.2f;
        public float MoonlitNightSightShare = 0.4f;
        public float NightClarity = 0.6f;
        public float PrecipitationClarity = 0.7f;
        public float LightSightRadius = 8;

        // Far land hazier: land seen from afar is remembered blurred, plus the far glimpse (Custom preset)
        public bool Clarity = true;
        // Night, fog, rain and snow limit how far and how clearly you see (Custom preset)
        public bool NightAndWeather = true;

        // Line of sight: only land actually in view is remembered. Within NearSightRadius blocks, sight
        // lines are traced block by block (full opaque blocks and leaves block them); beyond, over the
        // game's height map. Bumps under SightBumpTolerance blocks don't hide what's behind them.
        public bool LineOfSight = true;
        public float NearSightRadius = 48;
        public float SightBumpTolerance = 1.5f;
        // At most this share of one processor core goes to line of sight; slower computers get its
        // updates spaced out instead of slowing down
        public float LineOfSightBudget = 0.05f;

        // Remembering and forgetting
        public float BaseMemoryDays = 3;
        public float ExtraDaysPerHourOfFamiliarity = 0.5f;
        public float GhostDays = 3;
        public float GhostStrength = 0.45f;
        public float LockInHours = 48;
        public float FirstInstallGraceDays = 7;

        // Reading a location map or letter remembers the area around its marker, this far out
        public float MapReadRadius = 24;
        public float FamiliarityKeptWhenForgotten = 0.25f;

        // Distance fading: places far from where you are now are forgotten faster, from no change
        // within DistanceFadingStartsAt blocks up to FarForgettingSpeed times as fast from
        // DistanceFadingFullAt blocks on. A place never un-fades as you head back toward it.
        public bool DistanceFading = true;
        public float DistanceFadingStartsAt = 500;
        public float DistanceFadingFullAt = 3000;
        public float FarForgettingSpeed = 3;

        // Spotted markers (the I key): the most kept at once (0 switches them off), how close to a ruin or
        // trader camp the crosshair must be to mark it (degrees), and how near counts as having visited
        public int MaxSpottedMarkers = 20;
        public float SpotSnapDegrees = 2.5f;
        public float SpotVisitRadius = 24;

        // Landmarks
        public float LandmarkFamiliaritySpeed = 3;
        public float TraderLandmarkRadius = 16;
        // Share of a landmark's familiarity kept once it is completely forgotten (1 keeps it all, so
        // visits add up until it is remembered for good)
        public float LandmarkFamiliarityKeptWhenForgotten = 1;
        // Each visit to a trader, after this many in-game days away, adds extra familiarity
        public float TraderVisitBonusHours = 8;
        public float TraderNewVisitAfterDays = 2;

        // Waypoints disappear once their spot is this forgotten (0 clear, 1 gone)
        public float WaypointHideAt = 0.9f;

        // Look
        public float EdgeRoughness = 6;

        // Land you see is drawn onto the map even while every map is closed (vanilla only draws
        // while the big map or the minimap is open)
        public bool DrawSeenLand = true;

        // Temporal distortion: chunks lifting and drifting, red haze, specks.
        // From low stability (up to StabilityDistortionStrength) and storms (their strength, about
        // 0.55 light to 0.95 heavy, times StormDistortionStrength); the total is capped at 1.
        public bool TemporalDistortion = true;
        public float DistortionStartsBelowStability = 0.5f;
        public float StabilityDistortionStrength = 0.4f;
        public float StormDistortionStrength = 1f;
        public float DistortionRecoverySeconds = 60;
        // How long the distortion takes to clear once the storm (or low stability) is over
        public float DistortionFadeOutSeconds = 8;
        // After a storm, a mild warp with jerks and a few misplaced chunks linger, tapering off over
        // AftermathSeconds; AftermathWarp is the warp's share of the storm's (0 for none)
        public float AftermathSeconds = 45;
        public float AftermathWarp = 0.35f;
        public float StormColorFadeInSeconds = 4;
        public bool StormSpecks = true;

        // Storms damage memories: during a temporal storm you see up to StormSightLoss less far and
        // remember it up to StormClarityLoss less clearly (at full strength), and when a storm ends
        // that many patches of what you remember (StormScarRadius blocks across, give or take) are
        // lost within StormScarRange blocks of you. Places locked in and landmarks are never touched.
        public bool StormDamagesMemories = true;
        public float StormSightLoss = 0.5f;
        public float StormClarityLoss = 0.6f;
        public int StormScarsLight = 3;
        public int StormScarsMedium = 5;
        public int StormScarsHeavy = 8;
        public float StormScarRange = 1500;
        public float StormScarRadius = 48;
    }
}
