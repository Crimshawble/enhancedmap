# Enhanced Map

Enhanced Map gives the game's own map a memory, and new looks to choose from. You don't need to craft or carry anything: the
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
- **Soft edges:** what you remember ends in soft, slightly ragged borders instead of the game's chunk
  squares.

### Far-off land is sketchier

- Ground near you is remembered in full detail. Farther out, land is remembered more and more
  simply, as a sketch of calm colors and shorelines.
- **Far glimpse:** beyond your usual sight, out to twice as far, you catch a glimpse of the land,
  kept only as a dark sketch of its big shapes.
- **Mountains from afar:** high land that rises well above your eyes shows faintly out to your view
  distance, even from a valley floor. Only the part above your eye line shows; its foot is lost in
  the distance.
- **Taking a good look:** standing still and looking at a view slowly sharpens what you remember of
  it, a little, never past what the light and weather allow.
- Land seen from far away also stays clear for less time than land you walked through.

### Night and weather

- At night you don't see nearly as far, and you remember it less clearly. Moonlight helps (a full moon most),
  unless heavy clouds hide it. Height helps far less in the dark.
- A light helps, in either hand or placed next to you, and what it lets you see is remembered clearly:
  about 16 blocks with a torch, 24 with a small lantern and 28 with a large one. Without one, on flat
  ground, you see about 26 blocks under a clear full moon, and barely past your feet in pitch black.
- Fog limits sight to what the game's own fog lets you see. Rain and snow make what you see fainter.

### Memories fade

- A place you passed once stays clear for about 3 in-game days. Over about 3 more days it loses its
  detail, turns into a simple sketch (calm patches of the land's own colors and inked shorelines), and
  darkens away until it's gone. The darker a place looks, the more of it you've forgotten, or the less
  well you saw it.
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
  trees doesn't make its spot stick before you know it's there. Only places that show above the ground
  count: buried rooms and treasure stay secret.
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
- Marking places needs Enhanced Map on the server (singleplayer always has it).

### Drawn maps

- Drawing maps takes **parchment** and the game's **ink and quill**. Hold blank parchment in your main
  hand and ink and quill in your off hand, press **F** (the game's tool mode key) and pick **Draw a
  map** (the other choice, Write, opens the game's usual writing window), then hold right-click for a
  few seconds. Each map uses one parchment.
- The map covers 1,024 by 1,024 blocks, placed to take in as much of what you remember nearby as it can
  while keeping you on it (at least 128 blocks in from its edge). It's always drawn like the
  Simple map, in ink, whatever style and icons your own map uses. Ink doesn't fade: what you remember well
  enough is drawn in full, and what you barely remember, have forgotten or never saw stays blank. Your
  buildings and paths are drawn too. On servers that don't allow the full color map, land you explored
  with an older version may be drawn without mountains and hills until you see it again.
- **Making ink and quill without ruins:** the game's recipe needs black dye, which needs rusty gears or
  metal scraps from ruins. Enhanced Map adds a second recipe from basic things: a fired bowl with 1
  liter of water, a piece of charcoal, resin and a feather, in the crafting grid. This ink runs out
  after 15 maps (new ones, or drawing on one again), and then you get the bowl back. Writing and naming
  maps don't use it up, and the game's own ink and quill never runs out.
- **Your places are marked on it:** your waypoints with their names and your spotted markers, wherever
  you still remember the land.
- **Name your maps:** sneak and right-click a map with ink and quill in your off hand and type a name.
  It becomes the map's name in your inventory and the title when you read it. Anyone holding the map
  can rename it.
- Right-click a map to read it: besides the drawing, you see a compass, a scale and a title box (its name
  or whose map it is, who drew it and on what day). These are only on the reading screen, not part of
  the drawing. Hold a map with ink and quill in your off hand and right-click to draw on it again: it's
  drawn fresh from what you remember now and what it already showed. Its name and places stay.
- **Reading a map you drew brings its land back to mind.** Look it over for a moment and the land it
  shows comes back to your memory as a sketch (no clearer than the paper shows it), even if you had
  forgotten it; then it fades again as usual. Toward the map's borders it comes back softer, so the land
  doesn't stand out as a square. Read your maps now and then to keep an area. Blank parts
  of the paper bring nothing back, and nothing is ever made less clear. A map someone else drew is just
  paper to you.
- Each map shows a small picture of its own drawing on its paper (in slots, in hand and on the ground),
  so maps are easy to tell apart. A map's tooltip says who drew it and when.
- Drawing maps needs Enhanced Map on the server (singleplayer always has it).

### Temporal storms

- **Your map goes haywire:** a rust-red haze and edges, drifting dust that kicks up in strong storms,
  grainy distortion over the land, and the whole map warping and jerking. Land shows up in the wrong
  place, the whole map blacks out for a moment, forgotten places flicker back, and markers drift off
  their spots. Stronger storms do more; low temporal stability does it too, more mildly.
- After a storm most of it clears within seconds, but a mild warp and a few misplaced patches
  linger for about 45 seconds.
- **Storms damage memories:** during a storm you don't see as far, and you remember it fainter. When a storm
  ends, a few patches of what you remember within 1,500 blocks are lost (3 after a light storm, 5
  after a medium one, 8 after a heavy one). Places you're looking at, your home and other places
  locked in, and landmarks are never lost.
- Both storm parts can be switched off separately.

## Presets

Pick one in the settings (see below):

- **Full** (the default): everything above.
- **No Fade:** like Full, but memories only fade down to a simple sketch of the land and stay there, at
  full brightness. Places you haven't been back to still look rougher than places you know, but nothing
  is lost: waypoints and markers never disappear, and storms don't tear patches out of your memory.
- **Lite:** like Full, but you see in a simple circle around you instead of by line of sight. A
  little lighter on the processor.
- **Map:** nothing is ever forgotten, but only what you can actually see gets mapped, with night and
  weather limiting your sight. Far land isn't sketchier and distance doesn't matter.
- **Map lite:** the game's own map with soft, rounded edges instead of chunk squares. Nothing else.
- **Custom:** set each part yourself: memory (on, fade to a sketch, off, or the clean vanilla map),
  line of sight, far land sketchier, night and weather, and distance fading.

**Map style** is a separate choice that works with any preset:
- **Detailed to sketch** (the default): the detailed map, turning into a simple sketch as it's
  forgotten or seen from afar, then darkening away.
- **Detailed:** always the detailed map, only darkening away as it's forgotten.
- **Simple:** a map drawn on parchment, like a fantasy map, with little drawn icons for the land and no
  borders between its kinds. Forgotten land darkens away, icons with it.

What the icons show:

- **Forests:** round trees, spreading oaks, slim poplars, pointed conifers, pale birches in birch woods
  and the odd dead snag, thicker in some stands than others, with bushes along the edges.
- **Jungles and savannas:** vine-hung trees, tree ferns and bamboo; flat-topped acacias.
- **Deserts:** dunes, cacti where cacti grow and, rarely, a bleached skull deep in a large desert.
- **Plains, rock and hot springs:** grass in patches; stones, boulders, outcrops and standing stones on
  bare rock and gravel; steaming pools, terraces and geysers.
- **High land:** hills on rises and across rolling land, mountains on peaks and ridges, whole ranges
  across plateaus, mesas and massifs, and small sharp crags for narrow towers of rock. Mountains are
  snow-capped where there's snow.
- **Water** (Simple style only): pale blue with an inked shoreline and faint echo lines farther out.

The icons stay crisp at any zoom and thin out as you zoom out, smaller peaks giving way to bigger ones.
They need the ground's height and kinds of land, which are noted while the Simple style or any icons are
chosen, and filled in for land you explored before that (see below).

**Map icons** puts those little trees, mountains, hills and the rest on any map style, or takes them
off the Simple map:

- **Match map style:** ink and hatching on the Simple map, none on the others.
- **None:** no icons.
- **Colorized:** simple colored shapes with an ink outline.
- **Ink and hatching:** pen and ink, shaded with hatching like an old hand-drawn map. Away from the Simple
  map's parchment they take the color of the land they stand on, as if drawn straight onto the map.
- **Watercolor:** soft washes of color with thin pen lines.
- **Storybook:** bright colors with thick outlines.

Maps you draw on parchment always use ink and hatching.

**Changing settings in a world you've already explored** works on the whole map, in singleplayer and where
the server has Enhanced Map and allows the full color map. Switching to the Simple map, map icons or one
of Enhanced Map's own color schemes fills in the land you explored earlier over a few moments. Elsewhere,
land that isn't loaded can show patches with hard, square edges until you go back to it, so there it's
best to pick your map style when you start.

Waypoints and markers are only hidden while memories fade (Full, Lite, or Custom with memory on).
Storm effects follow their own switches in every preset.

## Settings

Every setting is in the in-game menu of Config lib, ConfigKit or Integrated Mod Manager (whichever you
have), with a description that says what it does and its default. The ones most people want come first; the
rest are grouped below them: seeing, far-off land, night and weather, remembering and forgetting, landmarks
and markers, maps you read and draw, storms, and map icons. Changes apply right away, while you play.

**Each world keeps its own settings.** A new world starts with the ones you used last. To share one set
of settings between all your worlds, switch off `SeparateWorldSettings` ("Separate settings for each
world" in the menu).

Without one of those mods, the same settings are in `ModConfig/enhancedmap.json`, created the first
time you play with the mod, with a short comment above each one. Changes there also apply within a
couple of seconds. The file always holds the settings of the world you played last. What you change in it
while no world is loaded goes to the world you load next, and deleting it gives that world the defaults.
If the file can't be read (a missing comma, say), your last settings are used and your file is kept beside
it as `enhancedmap.json.unreadable`.

The settings below have their defaults in brackets. Times are in-game time unless they say seconds.

**Presets and switches**
- `Preset`: `Full`, `No Fade`, `Lite`, `Map`, `Map lite` or `Custom` (Full). A preset other than Custom decides
  the next five.
- `MemoryMode`: `Memory on`, `Fade to a sketch`, `Memory off` or `Clean vanilla map` (Memory on).
- `NoFadeStopsAt`: how far memories fade with No Fade (or Fade to a sketch), 0 clear to 1 gone (0.6, a
  simple sketch, slightly darker).
- `MapStyle`: `Detailed to sketch`, `Detailed` or `Simple`, with any preset
  (Detailed to sketch).
- `MapColors`: the map's colors, with any map style (Match world). The Simple map takes a softer version of Atlas,
  Heights and Color-blind friendly, and is plain parchment with the others. You can switch while you play,
  without a restart.
  - `Match world`: the world's own setting.
  - `Medieval`: the game's default map.
  - `Full color`: the game's color-accurate map. On someone else's server it only works if the server allows it.
  - `Atlas`: bright colors by kind of land, like a printed atlas.
  - `Heights`: green lowlands up to red peaks.
  - `Color-blind friendly`: land, woods, rock and water told apart by light and dark as well as by color.

  Land you explored earlier changes too, usually within a minute (`.em` shows how far along it is). On a server
  without Enhanced Map, land around you changes right away and some of the rest only when you see it again.
- `MapIcons`: `Match map style`, `None`, `Colorized`, `Ink and hatching`, `Watercolor` or `Storybook`,
  with any map style (Match map style).
- `SymbolSize`: size of the icons (1). `SymbolDensity`: how many
  of them (1).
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
  under a full moon (0.06, 0.4).
- `NightClarity`, `PrecipitationClarity`: how clearly you remember what you see at night, and in
  heavy rain or snow (0.6, 0.7).
- `LanternSightRadius`: how far a large lantern lets you see at night, in blocks; dimmer lights reach
  less far, a torch a bit over half as far (28).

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
- `PaperMapRefreshesTo`: how clearly reading a map you drew brings its land back, 0 clear to 1 gone (0.6,
  a sketch).
- `PaperMapReadSeconds`: how long a map must be open before reading it brings its land back (1.5).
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
- `StormSightLoss`, `StormClarityLoss`: how much of your sight and of its clarity a full-strength storm
  takes away (0.5, 0.6).
- `StormScarsLight`, `StormScarsMedium`, `StormScarsHeavy`: patches lost when a storm ends (3, 5, 8).
- `StormScarRange`, `StormScarRadius`: within how many blocks of you patches are lost, and roughly how
  many blocks each reaches out from its middle (1500, 48).

## Commands

- `.em`: what you remember where you stand: how clear it is, how familiar, how far you see
  and what limits it right now.
- `.em preview <days>`: see your map as it will be that many in-game days from now, to
  check how fast things fade (`.em preview 0` to go back). While previewing, newly seen land
  stays hidden, and a reminder appears in chat once a minute.

For testing: `.em storm <0 to 1|auto>` forces the storm effects at a strength (`auto` goes
back to real storms), `.em scar [light|medium|heavy]` tears patches as a storm ending would,
and `.em slowsight <times>` makes line of sight that many times slower, to see how it copes
on a slow computer.

## Multiplayer

Each player's memory is their own and kept on their own computer. Most of the mod works with only the
player having it. These need it on the server too:

- ruins counting as landmarks;
- location maps and letters bringing back the area around their marker;
- marking what you spot with **I**;
- drawing maps on parchment, and the simpler ink and quill recipe;
- changing the look of land that isn't loaded (the server must also allow the full color map).

With Enhanced Map on the server, every player needs it too, since it adds an item.

## Compatibility

- Made for Vintage Story 1.22.7, and tested on 1.22.8 and 1.23 pre-release 5. Built and played on
  Linux; it should work on Windows and Mac too.
- Mods that replace the game's map land layer stop the fading and may cause other errors.
- Mods that add their own map layer don't fade along with it: their layer still shows land you've
  forgotten, with the game's blocky chunk edges.
- Cartography mods that share maps or waypoints between players don't work with Enhanced Map.
- Mods that replace the map with hand-drawn or physical maps aren't meant to be used with Enhanced Map.

## Installing and removing

- **New worlds** start with an empty map that fills in as you look around.
- **Existing worlds:** everything already on your map is remembered for 7 in-game days, then fades
  unless you go back.
- **Removing it:** just remove the mod. Enhanced Map never changes the game's own maps or waypoints,
  so your full map is back as it would have been.
- **Files:** settings in `ModConfig/enhancedmap.json`; each world's memory and its own settings in
  `ModData/enhancedmap/<world id>/` (well under a megabyte for a lot of exploring). While the Simple
  map, any icons or one of Enhanced Map's own color schemes is chosen, the ground's height and kind of
  land are kept there too (about 40 to 60 KB per 512 by 512 blocks explored). Land you see with every
  map closed is drawn into the game's own map file, the same as if you had looked at it with the map
  open. The server keeps the pictures of maps drawn on parchment, about 1 to 2 MB each.
- **Performance:** most of the work runs in the background, on up to a quarter of your processor's
  threads (4 at most). Line of sight spaces itself out on slower computers. On weak machines the map may
  fill in a little later after a big zoom out.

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

Needs the .NET 10 SDK and an installed copy of Vintage Story 1.22.7 or newer to compile against:

```
dotnet build -c Release -p:VSRefs=/path/to/vintagestory
```

The default path is `/opt/vintagestory`. A release zip holds `enhancedmap.dll` (from `bin/Release`),
`modinfo.json`, `modicon.png`, `assets/`, `README.md` and `LICENSE`.

## License

MIT, see `LICENSE`.

Enhanced Map is a hobby project, shared as is, with no guarantees.
