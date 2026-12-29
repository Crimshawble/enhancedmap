using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace EnhancedMap
{
    // Temporal distortion on the map, after the temporal storm: the whole map warps in slow, rolling
    // waves that surge now and then, under a rust-red haze and vignette with dark specks drifting
    // across. Like the storm, it jerks now and then: the waves jump to a new shape, flick back to
    // the old one for a frame or two, then land on the new one and carry on from there. Driven by the distortion level (low stability, and storms by
    // their strength). Purely visual: memory is never touched.
    //
    // The warp: vanilla draws the map in 3 by 3 chunk sections, each one flat picture. During
    // distortion each section is drawn instead as a fine grid whose corners are pushed around by a
    // smooth wave field. The field depends only on screen position, so where two sections meet their
    // edges move identically and the map bends as one surface, without seams.
    public class StormEffect : IRenderer
    {
        class Speck
        {
            public float X, Y, VX, VY, Size, Age, Life;
        }

        class Grid
        {
            public MeshData Data;
            public MeshRef Ref;
        }

        readonly ICoreClientAPI capi;
        readonly EnhancedMapModSystem mod;
        readonly Random rand = new Random();
        readonly List<Speck> specks = new List<Speck>();
        // Warp grids: each section drawn in a frame gets its own, from one of two pools used on
        // alternate frames. Rewriting one shared grid for every section (hundreds when zoomed out)
        // made the graphics driver stall, since the card was still drawing from it.
        readonly Dictionary<int, List<Grid>>[] gridPools = { new Dictionary<int, List<Grid>>(), new Dictionary<int, List<Grid>>() };
        readonly Dictionary<int, int> gridsUsed = new Dictionary<int, int>();
        long gridFrame = -1;
        int gridParity;
        readonly Matrixf mv = new Matrixf();
        readonly Vec4f color = new Vec4f();
        readonly Vec4f plain = new Vec4f(1, 1, 1, 1);
        readonly Vec3d tmpWorld = new Vec3d();
        Vec2f tmpView = new Vec2f();

        LoadedTexture white;
        float time, haze;

        // Surges: the warp swells now and then, more often the stronger the distortion
        float surge, surgeTarget, surgeTimer;

        // Jerks. The waves' shape is set by their clock: a jerk jumps the clock ahead to a new shape,
        // flicks back to the old time for a frame or two, then settles on the new time.
        float warpTime, shownTime, jerkTimer = 6, oldTime, newTime;
        int jerkFrames, jerkFlicks;
        bool jerking, showingOld;

        LoadedTexture vignette;
        LoadedTexture background;
        DynamicMesh blackoutMesh;
        long blackoutFrame = -1;
        float blackoutTimer = 5, blackoutLeft, blackoutAgain;
        int lastBurstCount;
        object uniformsFor;
        long uniformsFrame = -1;

        // The storm's texture distortion: a coarse mosaic over the land, like the game's own storm
        // effect on surfaces; still, and tied to the land (it moves when you pan)
        LoadedTexture grain;
        DynamicMesh grainMesh;
        const int GrainSize = 512; // texels across the tile, each two blocks: about 1,000 blocks, so patches don't visibly repeat
        const int GrainGrid = 32; // most cells across and down the grain's warp grid
        float grainDriftX, grainDriftY;
        readonly float[] grainCorners = new float[(GrainGrid + 1) * (GrainGrid + 1) * 2];
        readonly Vec3d grainOrigin = new Vec3d();
        Vec2f grainView = new Vec2f();
        long lastSpeckFrame = -1;
        float windAngle, gust = 1, gustTarget = 1, gustTimer;
        DynamicMesh speckMesh;
        const int MaxSpecks = 3000;

        // Read by the section drawing patch
        public static float WarpLevel;

        const float Inset = 0.5f / 96; // half a pixel of a 96 pixel section picture

        public StormEffect(ICoreClientAPI capi, EnhancedMapModSystem mod)
        {
            this.capi = capi;
            this.mod = mod;
            capi.Event.RegisterRenderer(this, EnumRenderStage.Ortho, "enhancedmap-frames");
        }

        // Counts the frames drawn, for what is done once per frame. (Not the world's clock: it stands still while the
        // game is paused, so every paused frame looked like the same one. The map's sections were then drawn without
        // the shader set up, leaving it blank, and took new grids each frame without end.)
        long frameNumber;
        public long FrameNumber => frameNumber;
        public double RenderOrder => 0;
        public int RenderRange => 0;
        public void OnRenderFrame(float dt, EnumRenderStage stage) => frameNumber++;

        void EnsureWhite()
        {
            if (white != null) return;
            // The texture has to know its size before pixels are uploaded into it
            white = new LoadedTexture(capi, 0, 1, 1);
            capi.Render.LoadOrUpdateTextureFromRgba(new[] { -1 }, false, 0, ref white);
        }

        // Main thread, while the map is drawn, after the terrain and before waypoints
        public void Render(GuiElementMap map, float dt)
        {
            // A paused game pauses the storm on the map too
            bool paused = capi.IsGamePaused;
            if (paused) dt = 0;

            float level = mod.DistortionLevel;
            // After a storm a mild warp (and its jerks) lingers while most effects are already gone
            float warpLevel = Math.Max(level, mod.AftermathLevel * mod.Config.AftermathWarp);
            time += dt;
            if (!paused) UpdateJerk(dt, warpLevel);
            if (!jerking)
            {
                warpTime += dt;
                UpdateSurge(dt, warpLevel);
                shownTime = warpTime;
            }
            WarpLevel = warpLevel;

            // The color, smoothed between the twice-a-second updates of its level
            haze += (mod.HazeLevel - haze) * Math.Min(1, dt * 4);
            if (haze < 0.002f) haze = 0;

            if (level <= 0 && haze <= 0 && specks.Count == 0) return;
            EnsureWhite();

            DrawGrain(map, level, dt);
            if (!paused) DrawBlackout(map, level, dt);

            if (haze > 0)
            {
                color.Set(0.72f, 0.28f, 0.18f, 0.22f * haze);
                capi.Render.Render2DTexture(white.TextureId, (float)map.Bounds.renderX, (float)map.Bounds.renderY,
                    (float)map.Bounds.InnerWidth, (float)map.Bounds.InnerHeight, 52, color);
            }

            // Once per frame, though both the minimap and the big map draw
            long frame = frameNumber;
            if (frame != lastSpeckFrame && !paused)
            {
                lastSpeckFrame = frame;
                UpdateSpecks(map, dt, level);
            }
            DrawSpecks(map);

            // The vignette: edges darkened toward deep rust, the middle clear
            if (haze > 0)
            {
                EnsureVignette();
                color.Set(1, 1, 1, 0.6f * haze);
                capi.Render.Render2DTexture(vignette.TextureId, (float)map.Bounds.renderX, (float)map.Bounds.renderY,
                    (float)map.Bounds.InnerWidth, (float)map.Bounds.InnerHeight, 59, color);
            }
        }

        void EnsureVignette()
        {
            if (vignette != null) return;
            const int size = 128;
            var pixels = new int[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    // Following the map's own edges, not a circle: each side darkens gradually
                    // inward and the corners most, so no ring shows on flat colors
                    float ex = Math.Min(x + 0.5f, size - x - 0.5f) / size;
                    float ey = Math.Min(y + 0.5f, size - y - 0.5f) / size;
                    float inside = SmoothStep(0, 0.32f, ex) * SmoothStep(0, 0.32f, ey);
                    float a = (float)Math.Pow(1 - inside, 1.6);
                    pixels[y * size + x] = ((int)(a * 255) << 24) | (8 << 16) | (10 << 8) | 42; // deep rust
                }
            }
            vignette = new LoadedTexture(capi, 0, size, size);
            capi.Render.LoadOrUpdateTextureFromRgba(pixels, true, 0, ref vignette);
        }

        // Counted in frames, because the flick back to the old shape should last only a frame or two
        void UpdateJerk(float dt, float level)
        {
            if (level <= 0)
            {
                jerking = false;
                return;
            }

            if (!jerking)
            {
                jerkTimer -= dt;
                if (jerkTimer > 0) return;
                jerking = true;
                oldTime = warpTime;
                newTime = warpTime + 4 + (float)rand.NextDouble() * 10; // far enough ahead to look different
                jerkFlicks = rand.NextDouble() < 0.3 ? 2 : 1;
                showingOld = false;
                jerkFrames = rand.Next(3, 8);
                shownTime = newTime;
                return;
            }

            if (--jerkFrames > 0) return;
            if (!showingOld && jerkFlicks > 0)
            {
                showingOld = true; // back to the old shape, just for a frame or two
                jerkFlicks--;
                jerkFrames = rand.Next(1, 3);
                shownTime = oldTime;
            }
            else if (showingOld)
            {
                showingOld = false; // and to the new shape again
                jerkFrames = rand.Next(2, 6);
                shownTime = newTime;
            }
            else
            {
                // Done: carry on distorting from the new shape
                jerking = false;
                warpTime = newTime;
                shownTime = newTime;
                jerkTimer = 4 + (float)rand.NextDouble() * (16 - 8 * level); // sooner the stronger it is
            }
        }

        void UpdateSurge(float dt, float level)
        {
            surgeTimer -= dt;
            if (surgeTimer <= 0)
            {
                surgeTimer = 1.5f + (float)rand.NextDouble() * (6 - 4 * level);
                surgeTarget = rand.NextDouble() < 0.3 + 0.4 * level ? 0.6f + (float)rand.NextDouble() * 0.8f : 0;
            }
            // Swells up quickly, settles slowly
            float rate = surgeTarget > surge ? 2.5f : 0.6f;
            surge += (surgeTarget - surge) * Math.Min(1, dt * rate);
            if (surgeTarget > 0 && Math.Abs(surge - surgeTarget) < 0.05f) surgeTarget = 0;
        }

        // The warp's strength in pixels; grows much faster near full strength, where the map should be
        // barely readable
        float Amplitude(float level) => (float)GuiElement.scaled(12 * level + 34 * level * level * level) * (1 + surge);

        // How far a point on screen is pushed, in pixels (sx, sy from the map's top left corner, on a
        // map w by h). Near each edge the push toward the inside fades out, so the edge never pulls
        // away from the frame and leaves a gap: there is no map loaded beyond it to fill one.
        void Warp(float sx, float sy, float w, float h, float level, out float dx, out float dy)
        {
            float scale = (float)GuiElement.scaled(170);
            float u = sx / scale, v = sy / scale;
            float t = shownTime;
            float amplitude = Amplitude(level);

            // Rolling waves, plus a slowly drifting noise so the motion never repeats exactly
            float waveX = (float)Math.Sin(v * 1.7f + t * 0.9f) * 0.55f + (float)Math.Sin(u * 0.6f + v * 0.9f - t * 0.4f) * 0.3f;
            float waveY = (float)Math.Sin(u * 1.4f - t * 0.7f) * 0.55f + (float)Math.Sin(v * 0.7f - u * 0.8f + t * 0.5f) * 0.3f;
            float noiseX = TerrainMasker.ValueNoise(u * 0.9f + t * 0.15f, v * 0.9f, 501) - 0.5f;
            float noiseY = TerrainMasker.ValueNoise(u * 0.9f, v * 0.9f - t * 0.13f, 502) - 0.5f;

            dx = amplitude * (waveX + noiseX * 1.4f);
            dy = amplitude * (waveY + noiseY * 1.4f);

            float margin = Math.Max(1, Math.Min(w, h) * 0.18f);
            dx *= SmoothStep(0, margin, sx) * SmoothStep(0, margin, w - sx);
            dy *= SmoothStep(0, margin, sy) * SmoothStep(0, margin, h - sy);
        }

        // How far the warp pushes a point on screen (for the hand-drawn map's symbols, so they ride the
        // warp with the land under them)
        public void WarpOffset(GuiElementMap map, float sx, float sy, out float dx, out float dy)
        {
            dx = dy = 0;
            float level = WarpLevel;
            if (level <= 0) return;
            Warp(sx - (float)map.Bounds.renderX, sy - (float)map.Bounds.renderY, (float)map.Bounds.InnerWidth, (float)map.Bounds.InnerHeight, level, out dx, out dy);
        }

        // Called for each 3 by 3 chunk section of the vanilla map; returns false when it drew the
        // section itself
        public bool RenderSection(MultiChunkMapComponent component, GuiElementMap map)
        {
            float level = WarpLevel;
            if (level <= 0 || component.Texture == null || component.Texture.Disposed) return true;

            tmpWorld.Set(component.chunkCoord.X * 32, 0, component.chunkCoord.Y * 32);
            map.TranslateWorldPosToViewPos(tmpWorld, ref tmpView);
            float size = component.Texture.Width * MultiChunkRenderPatch.PixelsPerBlock(map);
            float left = (float)map.Bounds.renderX + tmpView.X;
            float top = (float)map.Bounds.renderY + tmpView.Y;

            // Sections that can't reach the map even warped (vanilla keeps them for 30 seconds off
            // screen) are skipped; the margin is the farthest the warp can push a point
            float reach = Amplitude(level) * 2.5f;
            if (left + size + reach < map.Bounds.renderX || top + size + reach < map.Bounds.renderY
                || left - reach > map.Bounds.renderX + map.Bounds.OuterWidth || top - reach > map.Bounds.renderY + map.Bounds.OuterHeight)
            {
                return false;
            }

            // Finer grids for sections drawn bigger, so the bending stays smooth
            // (coarser for small sections when zoomed out: less to send each frame, and no visible change)
            int cells = GameMath.Clamp((int)(size / GuiElement.scaled(32)), 2, 16);
            Grid grid = TakeGrid(cells);

            float[] xyz = grid.Data.xyz;
            float originX = (float)map.Bounds.renderX, originY = (float)map.Bounds.renderY;
            float mapW = (float)map.Bounds.InnerWidth, mapH = (float)map.Bounds.InnerHeight;
            int k = 0;
            for (int j = 0; j <= cells; j++)
            {
                for (int i = 0; i <= cells; i++)
                {
                    float sx = left + size * i / cells;
                    float sy = top + size * j / cells;
                    Warp(sx - originX, sy - originY, mapW, mapH, level, out float dx, out float dy);
                    xyz[k++] = sx + dx;
                    xyz[k++] = sy + dy;
                    xyz[k++] = component.renderZ;
                }
            }
            capi.Render.UpdateMesh(grid.Ref, grid.Data);

            // The map's sections are drawn one after another, so the shader is set up once per frame
            // for each map, and each section only switches the texture (zoomed out, hundreds of
            // sections setting seven values each was much of the game's slowest frames)
            IShaderProgram prog = capi.Render.GetEngineShader(EnumShaderProgram.Gui);
            long frame = frameNumber;
            if (!ReferenceEquals(uniformsFor, map) || uniformsFrame != frame)
            {
                uniformsFor = map;
                uniformsFrame = frame;
                prog.Uniform("rgbaIn", plain);
                prog.Uniform("extraGlow", 0);
                prog.Uniform("applyColor", 0);
                prog.Uniform("noTexture", 0f);
                prog.UniformMatrix("projectionMatrix", capi.Render.CurrentProjectionMatrix);
                mv.Set(capi.Render.CurrentModelviewMatrix);
                prog.UniformMatrix("modelViewMatrix", mv.Values);
            }
            prog.BindTexture2D("tex2d", component.Texture.TextureId, 0);
            capi.Render.RenderMesh(grid.Ref);
            return false;
        }

        // A flat grid of cells by cells squares; texture coordinates run from the top left, as on the
        // game's own quad, stopping half a pixel short of each edge: when the warp squeezes a
        // section, smoothing at the very edge would otherwise pick up the opposite edge of the
        // picture and draw a thin line along the section's border
        Grid TakeGrid(int cells)
        {
            long frame = frameNumber;
            if (frame != gridFrame)
            {
                gridFrame = frame;
                gridParity ^= 1;
                gridsUsed.Clear();
            }
            var pool = gridPools[gridParity];
            if (!pool.TryGetValue(cells, out List<Grid> list)) pool[cells] = list = new List<Grid>();
            gridsUsed.TryGetValue(cells, out int used);
            gridsUsed[cells] = used + 1;
            if (used < list.Count) return list[used];
            Grid made = NewGrid(cells);
            list.Add(made);
            return made;
        }

        Grid NewGrid(int cells)
        {
            Grid grid;

            int verts = (cells + 1) * (cells + 1);
            var xyz = new float[verts * 3];
            var uv = new float[verts * 2];
            var indices = new int[cells * cells * 6];
            int u = 0, n = 0;
            for (int j = 0; j <= cells; j++)
            {
                for (int i = 0; i <= cells; i++)
                {
                    uv[u++] = Inset + (1 - 2 * Inset) * i / cells;
                    uv[u++] = Inset + (1 - 2 * Inset) * j / cells;
                }
            }
            for (int j = 0; j < cells; j++)
            {
                for (int i = 0; i < cells; i++)
                {
                    int a = j * (cells + 1) + i, b = a + 1, c = a + cells + 2, d = a + cells + 1;
                    indices[n++] = a; indices[n++] = b; indices[n++] = c;
                    indices[n++] = a; indices[n++] = c; indices[n++] = d;
                }
            }

            var data = new MeshData();
            data.SetXyz(xyz);
            data.SetUv(uv);
            data.SetVerticesCount(verts);
            data.SetIndices(indices);
            data.SetIndicesCount(indices.Length);

            grid = new Grid { Data = data, Ref = capi.Render.UploadMesh(data) };
            return grid;
        }

        // Dust: a few drifting specks at low distortion; at full strength a chaotic blizzard driven
        // by a gusting, wheeling wind
        void UpdateSpecks(GuiElementMap map, float dt, float level)
        {
            bool on = level > 0 && mod.Config.StormSpecks;
            double area = map.Bounds.InnerWidth * map.Bounds.InnerHeight / (500.0 * 500.0);
            float wild = level * level * level;
            // The minimap gets as many specks as a mid-sized map, so it is properly dusty
            int wanted = on ? Math.Min(MaxSpecks, (int)((level * 40 + wild * 260) * GameMath.Clamp(area, 1, 4))) : 0;

            // The wind: a steady flow that strengthens with the storm, swelling gently and turning
            // slowly, so the dust streams evenly across the map
            windAngle += dt * (0.04f + 0.12f * wild) * (float)Math.Sin(time * 0.21 + Math.Sin(time * 0.07) * 2);
            gustTimer -= dt;
            if (gustTimer <= 0)
            {
                gustTimer = 2 + (float)rand.NextDouble() * 3;
                gustTarget = 0.8f + (float)rand.NextDouble() * 0.4f;
            }
            gust += (gustTarget - gust) * Math.Min(1, dt * 0.8f);
            float windSpeed = (0.014f + wild * 0.45f) * gust;
            float windX = (float)Math.Cos(windAngle) * windSpeed, windY = (float)Math.Sin(windAngle) * windSpeed;
            float turbulence = 0.01f + 0.2f * wild;

            // New specks appear anywhere. When calm they drift; in a storm they kick up from the ground
            // and shoot upward for a moment, as the game's storm dust does
            float rise = wild;
            int add = Math.Min(wanted - specks.Count, 2 + wanted / 10);
            for (int i = 0; i < add; i++)
            {
                specks.Add(new Speck
                {
                    X = (float)rand.NextDouble(),
                    Y = (float)rand.NextDouble(),
                    VX = (float)(rand.NextDouble() * 2 - 1) * turbulence,
                    VY = (float)(rand.NextDouble() * 2 - 1) * turbulence - rise * (0.15f + (float)rand.NextDouble() * 0.35f),
                    Size = 1.5f + (float)rand.NextDouble() * (4 + 2 * wild),
                    Life = GameMath.Lerp(3 + (float)rand.NextDouble() * 6, 0.5f + (float)rand.NextDouble() * 1.2f, rise)
                });
            }

            for (int i = specks.Count - 1; i >= 0; i--)
            {
                Speck s = specks[i];
                s.Age += dt;
                // Each speck tumbles a little on its own; storm dust speeds up as it rises
                float damp = Math.Max(0, 1 - dt * 1.5f * (1 - rise));
                s.VX = s.VX * damp + (float)(rand.NextDouble() * 2 - 1) * turbulence * dt * 3;
                s.VY = s.VY * damp + (float)(rand.NextDouble() * 2 - 1) * turbulence * dt * 3 - rise * 0.9f * dt;
                s.X += (s.VX + windX * (1 - rise * 0.7f)) * dt;
                s.Y += (s.VY + windY * (1 - rise * 0.7f)) * dt;
                if (s.X < -0.02f) s.X += 1.04f; else if (s.X > 1.02f) s.X -= 1.04f;
                if (s.Y < -0.02f) s.Y += 1.04f; else if (s.Y > 1.02f) s.Y -= 1.04f;
                if (!on && s.Age < s.Life - 1) s.Life = s.Age + 1; // fade out when the distortion ends
                if (specks.Count > wanted && s.Age < s.Life - 0.5f && rand.NextDouble() < dt) s.Life = s.Age + 0.5f;
                if (s.Age >= s.Life) specks.RemoveAt(i);
            }
        }

        void DrawGrain(GuiElementMap map, float level, float dt)
        {
            if (level < 0.05f) return;
            EnsureGrain();
            grainMesh ??= new DynamicMesh(GrainGrid * GrainGrid);

            // Each grain texel covers two blocks of land (at least two screen pixels), pinned to a
            // world point, so it sits still on the ground and scales with zoom like real texture
            float texel = Math.Max((float)GuiElement.scaled(2), 2 * MultiChunkRenderPatch.PixelsPerBlock(map));
            float tilePx = GrainSize * texel;
            map.TranslateWorldPosToViewPos(grainOrigin.Set(512000, 0, 512000), ref grainView);
            float x0 = (float)map.Bounds.renderX, y0 = (float)map.Bounds.renderY;
            float w = (float)map.Bounds.InnerWidth, h = (float)map.Bounds.InnerHeight;
            // A slow crawl, like the game's grain: drifting in a slowly turning direction with a slight
            // wobble, faster the stronger the storm (in texels)
            float crawl = (0.8f + 2.2f * level) * dt;
            float heading = time * 0.15f + (float)Math.Sin(time * 0.05f) * 2;
            grainDriftX += (float)Math.Cos(heading) * crawl;
            grainDriftY += (float)Math.Sin(heading) * crawl;
            float wobbleX = (float)Math.Sin(time * 1.3f) * 0.35f, wobbleY = (float)Math.Cos(time * 1.1f) * 0.35f;
            float u0 = -grainView.X / tilePx + (grainDriftX + wobbleX) / GrainSize;
            float v0 = -grainView.Y / tilePx + (grainDriftY + wobbleY) / GrainSize;
            grainDriftX %= GrainSize; grainDriftY %= GrainSize;

            // A grid bent by the same warp as the map sections, so the grain folds with the land
            float cellPx = (float)GuiElement.scaled(48); // the warp is smooth, so coarse cells look the same
            int across = GameMath.Clamp((int)Math.Ceiling(w / cellPx), 1, GrainGrid), down = GameMath.Clamp((int)Math.Ceiling(h / cellPx), 1, GrainGrid);
            float warpLevel = WarpLevel;
            for (int j = 0; j <= down; j++)
            {
                for (int i = 0; i <= across; i++)
                {
                    float sx = x0 + w * i / across, sy = y0 + h * j / down;
                    float dx = 0, dy = 0;
                    if (warpLevel > 0) Warp(sx - x0, sy - y0, w, h, warpLevel, out dx, out dy);
                    int k = (j * (GrainGrid + 1) + i) * 2;
                    grainCorners[k] = sx + dx;
                    grainCorners[k + 1] = sy + dy;
                }
            }
            grainMesh.Begin();
            for (int j = 0; j < down; j++)
            {
                for (int i = 0; i < across; i++)
                {
                    int a = (j * (GrainGrid + 1) + i) * 2, b = a + 2, d = a + (GrainGrid + 1) * 2, c = d + 2;
                    float ua = u0 + (w * i / across) / tilePx, ub = u0 + (w * (i + 1) / across) / tilePx;
                    float va = v0 + (h * j / down) / tilePx, vb = v0 + (h * (j + 1) / down) / tilePx;
                    grainMesh.AddQuadUv(grainCorners[a], grainCorners[a + 1], ua, va, grainCorners[b], grainCorners[b + 1], ub, va,
                        grainCorners[c], grainCorners[c + 1], ub, vb, grainCorners[d], grainCorners[d + 1], ua, vb, 51);
                }
            }

            IShaderProgram prog = capi.Render.GetEngineShader(EnumShaderProgram.Gui);
            bool started = capi.Render.CurrentActiveShader != prog;
            if (started) prog.Use();
            color.Set(1, 1, 1, Math.Min(1, level * (0.4f + 0.6f * level)));
            prog.Uniform("rgbaIn", color);
            prog.Uniform("extraGlow", 0);
            prog.Uniform("applyColor", 0);
            prog.Uniform("noTexture", 0f);
            prog.BindTexture2D("tex2d", grain.TextureId, 0);
            prog.UniformMatrix("projectionMatrix", capi.Render.CurrentProjectionMatrix);
            mv.Set(capi.Render.CurrentModelviewMatrix);
            prog.UniformMatrix("modelViewMatrix", mv.Values);
            grainMesh.UploadAndRender(capi);
            if (started) prog.Stop();
        }

        // Blackouts: in a strong storm the whole map blanks out to its empty background for a moment,
        // now and then and as each burst of misplaced chunks starts, sometimes flickering twice.
        // Markers stay on top. (Blanking chunks one by one can't happen all at once: the game
        // redraws them a batch at a time.)
        void DrawBlackout(GuiElementMap map, float level, float dt)
        {
            long frame = frameNumber;
            if (frame != blackoutFrame)
            {
                blackoutFrame = frame;
                if (blackoutLeft > 0) blackoutLeft -= dt;
                else if (blackoutAgain > 0)
                {
                    blackoutAgain -= dt;
                    if (blackoutAgain <= 0) blackoutLeft = 0.04f + (float)rand.NextDouble() * 0.12f;
                }
                if (level >= 0.5f)
                {
                    float strength = (level - 0.5f) / 0.5f;
                    blackoutTimer -= dt;
                    bool burst = StormGlitch.BurstCount != lastBurstCount;
                    lastBurstCount = StormGlitch.BurstCount;
                    if (burst || blackoutTimer <= 0)
                    {
                        if (blackoutTimer <= 0) blackoutTimer = 3 + (float)rand.NextDouble() * (14 - 8 * strength);
                        blackoutLeft = 0.05f + (float)rand.NextDouble() * (0.12f + 0.2f * strength);
                        blackoutAgain = rand.NextDouble() < 0.4 ? 0.06f + (float)rand.NextDouble() * 0.12f : 0;
                    }
                }
                else
                {
                    blackoutLeft = blackoutAgain = 0;
                    lastBurstCount = StormGlitch.BurstCount;
                }
            }
            if (blackoutLeft <= 0) return;

            EnsureBackground();
            blackoutMesh ??= new DynamicMesh(1);
            float x0 = (float)map.Bounds.renderX, y0 = (float)map.Bounds.renderY;
            float w = (float)map.Bounds.InnerWidth, h = (float)map.Bounds.InnerHeight;
            float tile = (float)GuiElement.scaled(128);
            blackoutMesh.Begin();
            blackoutMesh.AddRect(x0, y0, x0 + w, y0 + h, 51.5f, x0 / tile, y0 / tile, (x0 + w) / tile, (y0 + h) / tile);

            IShaderProgram prog = capi.Render.GetEngineShader(EnumShaderProgram.Gui);
            bool started = capi.Render.CurrentActiveShader != prog;
            if (started) prog.Use();
            prog.Uniform("rgbaIn", plain);
            prog.Uniform("extraGlow", 0);
            prog.Uniform("applyColor", 0);
            prog.Uniform("noTexture", 0f);
            prog.BindTexture2D("tex2d", background.TextureId, 0);
            prog.UniformMatrix("projectionMatrix", capi.Render.CurrentProjectionMatrix);
            mv.Set(capi.Render.CurrentModelviewMatrix);
            prog.UniformMatrix("modelViewMatrix", mv.Values);
            blackoutMesh.UploadAndRender(capi);
            if (started) prog.Stop();
        }

        // The map's empty background: the game's soil pattern, darkened as the map's inset darkens it
        // (matched against the empty map in his screenshot), tiled four by four
        void EnsureBackground()
        {
            if (background != null) return;
            int[] pixels;
            int size;
            try
            {
                BitmapRef soil = capi.Assets.Get(new AssetLocation("game", "textures/gui/backgrounds/soil.png")).ToBitmap(capi);
                int sw = soil.Width, sh = soil.Height;
                int[] source = soil.Pixels;
                size = sw * 4;
                pixels = new int[size * size];
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        int argb = source[(y % sh) * sw + x % sw];
                        int r = (int)(((argb >> 16) & 0xFF) * 0.73f), g = (int)(((argb >> 8) & 0xFF) * 0.77f), b = (int)((argb & 0xFF) * 0.82f);
                        pixels[y * size + x] = (255 << 24) | (b << 16) | (g << 8) | r;
                    }
                }
                soil.Dispose();
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[enhancedmap] Couldn't load the map background pattern, using a plain color: {0}", e.Message);
                size = 4;
                pixels = new int[size * size];
                Array.Fill(pixels, (255 << 24) | (42 << 16) | (56 << 8) | 69);
            }
            background = new LoadedTexture(capi, 0, size, size);
            capi.Render.LoadOrUpdateTextureFromRgba(pixels, true, 0, ref background);
        }

        // A coarse mosaic like the game's storm texture distortion: each texel a slightly different
        // brown, tan or grey, with broad darker smudges and a few light flecks, low in contrast, in
        // patches over part of the ground
        void EnsureGrain()
        {
            if (grain != null) return;
            var pixels = new int[GrainSize * GrainSize];
            for (int y = 0; y < GrainSize; y++)
            {
                for (int x = 0; x < GrainSize; x++)
                {
                    // Smudges: soft, broad patches that darken the mosaic (wrapping, so the tile repeats seamlessly)
                    float smudge = Tileable(x, y, 22, 721) * 0.65f + Tileable(x, y, 7, 722) * 0.35f;
                    float tone = 0.5f + (float)(rand.NextDouble() - 0.5) * 0.5f - (smudge - 0.5f) * 0.9f;
                    int r, g, b;
                    double pick = rand.NextDouble();
                    if (pick < 0.06) { r = 205; g = 182; b = 160; }        // light fleck
                    else if (pick < 0.16) { r = 118; g = 110; b = 104; }   // grey
                    else
                    {
                        float t = GameMath.Clamp(tone, 0, 1);
                        r = (int)(70 + 110 * t); g = (int)(50 + 92 * t); b = (int)(40 + 78 * t);
                    }
                    int a = (int)GameMath.Clamp(90 + 120 * Math.Abs(tone - 0.55f) + 60 * (smudge - 0.4f), 60, 210);
                    // Only some of the ground: irregular patches with soft edges, about a third of it
                    float patch = Tileable(x, y, 96, 731) * 0.7f + Tileable(x, y, 32, 732) * 0.3f;
                    float cover = SmoothStep(0.5f, 0.64f, patch);
                    a = (int)(a * cover);
                    pixels[y * GrainSize + x] = (a << 24) | (b << 16) | (g << 8) | r;
                }
            }
            grain = new LoadedTexture(capi, 0, GrainSize, GrainSize);
            capi.Render.LoadOrUpdateTextureFromRgba(pixels, false, 0, ref grain);
        }

        // Value noise that wraps around the tile's edges
        static float Tileable(int x, int y, int scale, int seed)
        {
            int cells = Math.Max(1, GrainSize / scale);
            float fx = (float)x / GrainSize * cells, fy = (float)y / GrainSize * cells;
            int ix = (int)fx, iy = (int)fy;
            float tx = fx - ix, ty = fy - iy;
            tx = tx * tx * (3 - 2 * tx); ty = ty * ty * (3 - 2 * ty);
            float Corner(int cx, int cy)
            {
                int h = unchecked((cx % cells) * 374761393 + (cy % cells) * 668265263 + seed * 1442695041);
                h = unchecked((h ^ (h >> 13)) * 1274126177);
                return ((h ^ (h >> 16)) & 0xFFFF) / 65535f;
            }
            float a = Corner(ix, iy) + (Corner(ix + 1, iy) - Corner(ix, iy)) * tx;
            float b = Corner(ix, iy + 1) + (Corner(ix + 1, iy + 1) - Corner(ix, iy + 1)) * tx;
            return a + (b - a) * ty;
        }

        // All specks in one mesh, one draw call; fading in and out by size
        void DrawSpecks(GuiElementMap map)
        {
            if (specks.Count == 0) return;
            speckMesh ??= new DynamicMesh(MaxSpecks);
            float x0 = (float)map.Bounds.renderX, y0 = (float)map.Bounds.renderY;
            float w = (float)map.Bounds.InnerWidth, h = (float)map.Bounds.InnerHeight;
            speckMesh.Begin();
            foreach (Speck s in specks)
            {
                // Short-lived storm dust pops in quickly and fades out over the last third of its life
                float fadeIn = Math.Min(0.4f, s.Life * 0.12f), fadeOut = Math.Min(0.6f, s.Life * 0.35f);
                float fade = Math.Min(SmoothStep(0, fadeIn, s.Age), SmoothStep(s.Life, s.Life - fadeOut, s.Age));
                float size = (float)GuiElement.scaled(s.Size) * fade;
                if (size < 0.3f) continue;
                float px = x0 + s.X * w, py = y0 + s.Y * h;
                if (!speckMesh.AddQuad(px, py, px + size, py, px + size, py + size, px, py + size, 58, 0)) break;
            }

            IShaderProgram prog = capi.Render.GetEngineShader(EnumShaderProgram.Gui);
            bool started = capi.Render.CurrentActiveShader != prog;
            if (started) prog.Use();
            color.Set(0.2f, 0.09f, 0.07f, 0.7f);
            prog.Uniform("rgbaIn", color);
            prog.Uniform("extraGlow", 0);
            prog.Uniform("applyColor", 0);
            prog.Uniform("noTexture", 0f);
            prog.BindTexture2D("tex2d", white.TextureId, 0);
            prog.UniformMatrix("projectionMatrix", capi.Render.CurrentProjectionMatrix);
            mv.Set(capi.Render.CurrentModelviewMatrix);
            prog.UniformMatrix("modelViewMatrix", mv.Values);
            speckMesh.UploadAndRender(capi);
            if (started) prog.Stop();
        }

        static float SmoothStep(float edge0, float edge1, float x)
        {
            float t = GameMath.Clamp((x - edge0) / (edge1 - edge0), 0, 1);
            return t * t * (3 - 2 * t);
        }

        public void Dispose()
        {
            capi.Event.UnregisterRenderer(this, EnumRenderStage.Ortho);
            foreach (var pool in gridPools)
            {
                foreach (var list in pool.Values) foreach (var grid in list) grid.Ref?.Dispose();
                pool.Clear();
            }
            gridsUsed.Clear();
            white?.Dispose();
            vignette?.Dispose();
            speckMesh?.Dispose();
            speckMesh = null;
            grainMesh?.Dispose();
            grainMesh = null;
            grain?.Dispose();
            grain = null;
            blackoutMesh?.Dispose();
            blackoutMesh = null;
            background?.Dispose();
            background = null;
            specks.Clear();
            WarpLevel = 0;
        }
    }
}
