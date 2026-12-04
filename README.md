# Enhanced Map

Enhanced Map makes the game's own map feel more natural. There's nothing to craft, draw or carry: the
map you already have simply works more like real sight and memory. It shows only what you've
actually seen, with soft, rounded edges instead of chunk squares. Far-off land is sketched in rough
shapes, night and weather limit what you take in, temporal storms scramble it, and places you don't
go back to slowly fade.

Everything can be tuned or switched off, and a few presets cover the common choices, down to just the
game's own map with nicer edges.

## What it does

### You map what you see

- The land around you is added to your map as you look at it: 64 blocks on flat ground, more from
  high ground (2 more blocks for every block you stand above the land around you, up to 256).
- **Line of sight:** only land actually in view counts. Hills, ridges, forests and walls block your
  view, so the far side of a hill or the world outside your house stays unknown until you see it.
  Glass, doors, fences, slabs and plants don't block it. You have to walk up to a cliff edge to see
  what's right below.
- **Underground:** nothing is added while you're in caves or mines.
- **Drawn even with the map closed:** the game normally only draws land onto the map while the map or
  minimap is open. Enhanced Map draws what you see as you see it, so a walk with every map closed is
  on the map afterwards.
- **Soft edges:** what you remember has soft, rounded, slightly ragged borders instead of the game's
  blocky chunk squares.

### Far-off land is sketchier

- Ground near you is remembered in full detail. Farther out, land is remembered more and more
  simply, as a sketch of its main kinds of land.
- **Far glimpse:** beyond your usual sight, out to twice as far, you catch a glimpse of the land,
  kept only as a dark sketch of its big shapes.
- **Mountains from afar:** high land that rises well above your eyes shows faintly out to your view
  distance, even from a valley floor. Only the part above your eye line shows; its foot is lost in
  the distance.
- **Taking a good look:** standing still and looking at a view slowly sharpens what you remember of
  it, a little, never past what the light and weather allow.
- Land seen from far away also stays clear for less time than land you walked through.

### Night and weather

- At night you see much less far, and remember it less clearly. Moonlight helps (a full moon most),
  unless heavy clouds hide it. Height helps far less in the dark.
- Light around you, from a torch, lantern or campfire, lets you see the few blocks it lights up.
- Fog limits sight to what the game's own fog lets you see. Rain and snow make what you see fainter.

### Memories fade

- A place you passed once stays clear for about 3 in-game days. Then it slowly loses its detail,
  turns into a simple sketch of its kinds of land (water, forest, grassland, snow and so on, in the
  map's own colors), simplifies down to only the big shapes, and darkens away until it's gone, over
  about 3 more days. The darker a place looks, the more of it you've forgotten.
- **Distance fading:** places far from where you are now are forgotten faster, up to three times as
  fast from 3,000 blocks away, so on a long journey the places far behind you fade sooner.
- **Familiar places last:** every hour spent near a place adds half a day to how long it stays
  clear. Spend about two in-game days near a place in all and it's locked in for good, like your
  home.
- When a place is completely forgotten, a quarter of its familiarity is kept, so places you keep
  returning to are learned faster each time.

### Landmarks and traders

- Ruins and other generated structures, and traders, are learned three times as fast and keep all
  their familiarity even when forgotten in between visits, so they add up over every visit. This
  starts once you've noticed them: been within 24 blocks, or had them in view. A trader hidden in the
  trees doesn't make its spot stick before you know it's there.
- Each return to a trader after two or more in-game days away adds extra familiarity. A trader you
  visit now and then is eventually remembered for good.
- Ruins count as landmarks only with Enhanced Map on the server as well (in singleplayer it always
  is).

### Markers fade with their land

- Waypoints, prospecting readings and the markers of your tamed animals disappear when their area is
  forgotten, and come back when you remember it again. Your own "you are here" marker and other
  players always show.
- **Location maps and letters:** reading one brings back the area around its marker, every time you
  read it, or at least keeps the marker on your map if you've never been there. Even story markers
  disappear otherwise, so maps are worth keeping.

### Mark what you spot

- Press **I** (changeable in the controls) while looking at something in the distance to put a
  spotted marker on your map. Aim near a ruin or trader camp and it gets that icon; otherwise it's a
  plain pin where you're looking.
- You can only mark what you can make out: not past your view distance or the fog, and in the dark
  only what's lit, like a trader's lanterns or a campfire.
- Spotted markers are ordinary waypoints. They disappear once you get there, when you forget the
  place, or when you've made more than 20 (oldest first). Edit one and it's yours to keep.
- Each new one gets the next of six bright colors.

### Temporal storms

- **Your map goes haywire:** a rust-red haze and edges, drifting dust that kicks up in strong storms,
  grainy distortion over the land, and the whole map warping and jerking. Land shows up in the wrong
  place, the whole map blacks out for a moment, forgotten places flicker back, and markers drift off
  their spots. Stronger storms do more; low temporal stability does it too, more mildly.
- After a storm most of it clears within seconds, but a mild warp and a few misplaced patches
  linger for about 45 seconds.
- **Storms damage memories:** during a storm you see less far and remember it fainter. When a storm
  ends, a few patches of what you remember within 1,500 blocks are lost (3 after a light storm, 5
  after a medium one, 8 after a heavy one). Places you're looking at, your home and other places
  locked in, and landmarks are never lost.
- Both storm parts can be switched off separately.

## Presets

Pick one in the settings (see below):

- **Full** (the default): everything above.
- **No Fade:** the same as Full, but memories only fade down to a simple sketch of the land and stay
  there, at full brightness. Places you haven't been back to still look rougher than places you know, but nothing is
  lost: waypoints and markers never disappear, and storms don't tear patches out of your memory.
- **Lite:** the same, but you see in a simple circle around you instead of by line of sight. A
  little lighter on the processor.
- **Map:** nothing is ever forgotten, but only what you can actually see gets mapped, with night and
  weather limiting your sight. Far land isn't sketchier and distance doesn't matter.
- **Map lite:** the game's own map with soft, rounded edges instead of chunk squares. Nothing else.
- **Custom:** set each part yourself: memory (on, fade to a sketch, off, or the clean vanilla map), line of sight,
  far land sketchier, night and weather, and distance fading.

Waypoints and markers are only hidden while memories fade (Full, Lite, or Custom with memory on).
Storm effects follow their own switches in every preset.

## Settings

The most useful settings are in the in-game menu of Config lib, ConfigKit or Integrated Mod Manager
(whichever you have): the preset and the Custom switches, days a place stays clear, days to fade
away, how far you see (flat ground, extra per block of height, largest), how many spotted markers to
keep, and the two storm switches. Changes apply right away, while you play.

Every setting, including those not in the menu, is in `ModConfig/enhancedmap.json`, created the first
time you play with the mod. Changes there also apply within a couple of seconds. Times are in-game
time unless they say seconds. Defaults in brackets.

**Presets and switches**
- `Preset`: `Full`, `No Fade`, `Lite`, `Map`, `Map lite` or `Custom` (Full). A preset other than Custom decides
  the next five.
- `MemoryMode`: `Memory on`, `Fade to a sketch`, `Memory off` or `Clean vanilla map` (Memory on).
- `NoFadeStopsAt`: how far memories fade with No Fade (or Fade to a sketch), 0 clear to 1 gone (0.6, a
  simple sketch, slightly darker).
- `LineOfSight`, `Clarity` (far land sketchier), `NightAndWeather`, `DistanceFading` (all true).

**Seeing**
- `SeenRadius`, `ExtraRadiusPerBlockOfHeight`, `MaxSeenRadius`: how far you see, in blocks (64, 2,
  256).
- `UndergroundDepth`: how far below the surrounding ground counts as underground (6).
- `OuterHalfFamiliaritySpeed`: land in the outer half of your sight is learned at this speed (0.5).
- `NearSightRadius`: within this many blocks, sight is traced block by block; beyond, over the land's
  height (48).
- `SightBumpTolerance`: bumps lower than this many blocks don't hide what's behind them (1.5).
- `LineOfSightBudget`: the most of one processor core line of sight may use; on slower computers its
  updates are spaced out instead (0.05, that is 5%).
- `DrawSeenLand`: draw what you see onto the map even while every map is closed (true).

**Far land**
- `SharpShareOfRadius`: share of your sight remembered in full detail; beyond it, land gets simpler
  gradually (0.35).
- `FarSightMultiplier`: how far the far glimpse reaches, as a multiple of your sight, never past your
  view distance (2).
- `FarthestHaze`: how faded the farthest land you see starts out: 0 sharp, 0.5 a sketch, 0.7 only
  the big shapes, 0.8 a dark sketch (0.8).
- `FarClearTimeShare`: how long the farthest land stays clear, compared with land near you (0.5).
- `SharpeningPerHourLooking`, `MaxLookoutSharpening`: how quickly standing and looking sharpens a
  view, and by how much at most (0.5 per hour, 0.3).
- `HighLandFromAfar`: mountains from afar (true; needs line of sight and far land sketchier).
- `HighLandRise`, `HighLandFullRise`: how many blocks above your eyes land must rise to show from
  afar, and how high for its clearest (12, 60).
- `HighLandClarity`, `HighLandFullClarity`: how clearly it's remembered, from just high enough to the
  highest; 0 is a dark sketch, 1 sharp (0.2, 0.45).

**Night and weather**
- `NightSightShare`, `MoonlitNightSightShare`: share of your usual sight at the darkest night, and
  under a full moon (0.2, 0.4).
- `NightClarity`, `PrecipitationClarity`: how clearly you remember what you see at night, and in
  heavy rain or snow (0.6, 0.7).
- `LightSightRadius`: how far light around you lets you see at night (8).

**Remembering and forgetting**
- `BaseMemoryDays`: how long a place seen once stays clear (3).
- `GhostDays`: how long a memory takes to fade, from losing detail to gone (3).
- `GhostStrength`: how quickly a fading memory turns into a sketch, 0 to 1 (0.45).
- `ExtraDaysPerHourOfFamiliarity`: extra clear days per hour spent nearby (0.5).
- `LockInHours`: hours spent nearby to remember a place for good (48).
- `FamiliarityKeptWhenForgotten`: share of familiarity kept after a place is forgotten (0.25).
- `DistanceFadingStartsAt`, `DistanceFadingFullAt`, `FarForgettingSpeed`: places farther than the
  first distance are forgotten faster, up to this many times as fast from the second (500, 3000, 3).
- `FirstInstallGraceDays`: in an existing world, how long everything already on your map stays
  remembered the first time you play it with Enhanced Map (7).
- `MapReadRadius`: how far around a location map's marker is remembered when you read it (24).
- `WaypointHideAt`: how forgotten a place must be before its markers disappear, 0 to 1 (0.9).
- `EdgeRoughness`: how ragged the edges of what you remember are, in blocks (6).

**Landmarks and traders**
- `LandmarkFamiliaritySpeed`: how much faster landmarks are learned (3).
- `LandmarkFamiliarityKeptWhenForgotten`: share of a landmark's familiarity kept when it's completely
  forgotten (1, all of it).
- `TraderLandmarkRadius`: blocks around a trader that count as a landmark (16).
- `TraderVisitBonusHours`, `TraderNewVisitAfterDays`: each visit to a trader after this many days
  away adds this much familiarity (8 hours, after 2 days).

**Spotted markers**
- `MaxSpottedMarkers`: how many are kept at once; 0 switches them off (20).
- `SpotSnapDegrees`: how close to a ruin or trader camp your crosshair must be to mark it (2.5).
- `SpotVisitRadius`: how near you must get for a spotted marker to go (24).

**Storms**
- `TemporalDistortion`: the storm effects on the map (true).
- `DistortionStartsBelowStability`, `StabilityDistortionStrength`: below this temporal stability the
  map starts to distort, up to this strength from low stability alone (0.5, 0.4).
- `StormDistortionStrength`: multiplies a storm's own strength, about 0.55 light to 0.95 heavy (1).
- `DistortionRecoverySeconds`: seconds the distortion takes to build up (60).
- `DistortionFadeOutSeconds`: seconds it takes to clear once the storm is over (8).
- `AftermathSeconds`, `AftermathWarp`: how long the mild warp and misplaced patches linger after a
  storm, and the warp's share of the storm's (45, 0.35; 0 for none).
- `StormColorFadeInSeconds`: seconds the red color takes to come on in a storm (4).
- `StormSpecks`: drifting dust during distortion (true).
- `StormDamagesMemories`: storms limit sight and cost patches of memory (true).
- `StormSightLoss`, `StormClarityLoss`: how much less far you see and how much fainter you remember
  it in a full-strength storm (0.5, 0.6).
- `StormScarsLight`, `StormScarsMedium`, `StormScarsHeavy`: patches lost when a storm ends (3, 5, 8).
- `StormScarRange`, `StormScarRadius`: within how many blocks of you, and about how many blocks
  across each patch is (1500, 48).

## Commands

- `.enhancedmap`: what you remember where you stand: how clear it is, how familiar, how far you see
  and what limits it right now.
- `.enhancedmap preview <days>`: see your map as it will be that many in-game days from now, to
  check how fast things fade (`.enhancedmap preview 0` to go back). While previewing, newly seen land
  stays hidden, and a reminder appears in chat once a minute.

For testing: `.enhancedmap storm <0 to 1|auto>` forces the storm effects at a strength (`auto` goes
back to real storms), `.enhancedmap scar [light|medium|heavy]` tears patches as a storm ending would,
and `.enhancedmap slowsight <times>` makes line of sight that many times slower, to see how it copes
on a slow computer.

## Multiplayer

Each player's memory is their own and kept on their own computer. The mod works with it on the
client only; with it on the server too, ruins count as landmarks, reading location maps brings back
their area, and spotted markers become waypoints.

## Compatibility

- Made for Vintage Story 1.22.7. Built and played on Linux; it should work on Windows and Mac too.
- Mods that replace the game's map land layer stop the fading and may cause other errors.
- Mods that add their own map layer don't work with Enhanced Map yet: their layer still shows land
  you've forgotten, with the game's blocky chunk edges.
- Cartography mods that share maps or waypoints between players don't work with Enhanced Map yet.
- Mods that replace the map with hand-drawn or physical maps aren't meant to be used with Enhanced Map.

## Installing and removing

- **New worlds** start with an empty map that fills in as you look around.
- **Existing worlds:** everything already on your map is remembered for 7 in-game days, then fades
  unless you go back.
- **Removing it:** just remove the mod. Enhanced Map never changes the game's own maps or waypoints,
  so your full map is back as it would have been.
- **Files:** settings in `ModConfig/enhancedmap.json`; each world's memory in
  `ModData/enhancedmap/<world id>/` (small, well under a megabyte for a lot of exploring). Land you see
  with every map closed is drawn into the game's own map file, the same as if you had looked at it
  with the map open.
- **Performance:** most of the work runs off the game's main thread, on the map's own thread and a
  background task for line of sight, which spaces itself out on slower computers. On weak machines
  the map may fill in a little later after a big zoom out.

## Reporting a bug

Bug reports are welcome on [GitHub](https://github.com/Crimshawble/enhancedmap/issues). The form there asks for:

- your Vintage Story and Enhanced Map versions;
- your other mods, or the modpack you play;
- what happened, what you were doing, and the steps if you can make it happen again;
- your logs: `client-main.log`, plus `server-main.log` in singleplayer or if you run the server. They
  are in the game's data folder under `Logs` (Windows: `%appdata%\VintagestoryData\Logs`, Linux:
  `~/.config/VintagestoryData/Logs`, Mac: `~/Library/Application Support/VintagestoryData/Logs`;
  launchers and modpacks may keep their own data folder);
- a screenshot, for anything you can see on the map.

## Building

Needs the .NET 10 SDK and an installed copy of Vintage Story 1.22.7 to compile against:

```
dotnet build -c Release -p:VSRefs=/path/to/vintagestory
```

The default path is `/opt/vintagestory`. A release zip holds `enhancedmap.dll` (from `bin/Release`),
`modinfo.json`, `modicon.png`, `assets/`, `README.md` and `LICENSE`.

## License

MIT, see `LICENSE`.

Enhanced Map is a hobby project, shared as is, with no guarantees.
