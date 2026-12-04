using Vintagestory.API.Client;

namespace EnhancedMap
{
    // A flat 2D mesh rebuilt every frame (storm rifts, dust), made of quads. Done the way the game's
    // own changing meshes and the warped map sections are: uploaded once at full size with fixed
    // indices, then only the corner positions are sent each frame. Unused quads are collapsed to a
    // point so they draw nothing. (Uploading a mesh empty and growing it drew nothing at all: its
    // buffers on the graphics card had no room.)
    public class DynamicMesh
    {
        readonly MeshData data, update;
        readonly int maxQuads;
        int quads;
        // A few copies on the graphics card, used in turn, so a frame never rewrites one the card may
        // still be drawing (the minimap and the big map each draw every frame)
        const int Copies = 3;
        readonly MeshRef[] meshRefs = new MeshRef[Copies];
        readonly int[] copyQuads = new int[Copies];
        int copy;

        public DynamicMesh(int maxQuads)
        {
            this.maxQuads = maxQuads;
            data = new MeshData();
            data.SetXyz(new float[maxQuads * 4 * 3]);
            data.SetUv(new float[maxQuads * 4 * 2]);
            var indices = new int[maxQuads * 6];
            for (int q = 0; q < maxQuads; q++)
            {
                int v = q * 4, n = q * 6;
                indices[n] = v; indices[n + 1] = v + 1; indices[n + 2] = v + 2;
                indices[n + 3] = v; indices[n + 4] = v + 2; indices[n + 5] = v + 3;
            }
            data.SetIndices(indices);
            data.SetVerticesCount(maxQuads * 4);
            data.SetIndicesCount(indices.Length);
            data.XyzStatic = false;
            data.UvStatic = false;

            // What is sent each frame: the same position and texture arrays, no indices
            update = new MeshData(false);
            update.xyz = data.xyz;
            update.Uv = data.Uv;
            update.XyzStatic = false;
            update.UvStatic = false;
        }

        public void Begin() => quads = 0;

        // Corners in order around the quad. A triangle is a quad with its last corner repeated.
        public bool AddQuad(float ax, float ay, float bx, float by, float cx, float cy, float dx, float dy, float z, float tile)
        {
            if (quads >= maxQuads) return false;
            int v = quads++ * 4;
            Set(v, ax, ay, z, tile);
            Set(v + 1, bx, by, z, tile);
            Set(v + 2, cx, cy, z, tile);
            Set(v + 3, dx, dy, z, tile);
            return true;
        }

        // An upright rectangle with its own texture coordinates
        public bool AddRect(float x0, float y0, float x1, float y1, float z, float u0, float v0, float u1, float v1)
        {
            if (quads >= maxQuads) return false;
            int v = quads++ * 4;
            SetUv(v, x0, y0, z, u0, v0);
            SetUv(v + 1, x1, y0, z, u1, v0);
            SetUv(v + 2, x1, y1, z, u1, v1);
            SetUv(v + 3, x0, y1, z, u0, v1);
            return true;
        }

        // Any four corners, each with its own texture coordinates
        public bool AddQuadUv(float ax, float ay, float au, float av, float bx, float by, float bu, float bv,
            float cx, float cy, float cu, float cv, float dx, float dy, float du, float dv, float z)
        {
            if (quads >= maxQuads) return false;
            int v = quads++ * 4;
            SetUv(v, ax, ay, z, au, av);
            SetUv(v + 1, bx, by, z, bu, bv);
            SetUv(v + 2, cx, cy, z, cu, cv);
            SetUv(v + 3, dx, dy, z, du, dv);
            return true;
        }

        void SetUv(int v, float x, float y, float z, float u, float tv)
        {
            data.xyz[v * 3] = x;
            data.xyz[v * 3 + 1] = y;
            data.xyz[v * 3 + 2] = z;
            data.Uv[v * 2] = u;
            data.Uv[v * 2 + 1] = tv;
        }

        public bool AddTriangle(float ax, float ay, float bx, float by, float cx, float cy, float z, float tile) =>
            AddQuad(ax, ay, bx, by, cx, cy, cx, cy, z, tile);

        // tile 0: the whole quad samples the middle of the texture (a plain color)
        void Set(int v, float x, float y, float z, float tile)
        {
            data.xyz[v * 3] = x;
            data.xyz[v * 3 + 1] = y;
            data.xyz[v * 3 + 2] = z;
            data.Uv[v * 2] = tile > 0 ? x / tile : 0.5f;
            data.Uv[v * 2 + 1] = tile > 0 ? y / tile : 0.5f;
        }

        // Sends this frame's quads and draws them with whatever shader and texture are bound
        public void UploadAndRender(ICoreClientAPI capi)
        {
            copy = (copy + 1) % Copies;

            // Collapse anything an earlier frame left beyond this one's quads
            int stale = 0;
            foreach (int q in copyQuads) stale = System.Math.Max(stale, q);
            for (int i = quads * 4 * 3; i < stale * 4 * 3; i++) data.xyz[i] = 0;
            int send = System.Math.Max(quads, copyQuads[copy]);
            copyQuads[copy] = quads;

            if (meshRefs[copy] == null)
            {
                meshRefs[copy] = capi.Render.UploadMesh(data);
            }
            else if (send > 0)
            {
                update.SetVerticesCount(send * 4);
                capi.Render.UpdateMesh(meshRefs[copy], update);
            }
            if (send > 0) capi.Render.RenderMesh(meshRefs[copy]);
        }

        public void Dispose()
        {
            for (int i = 0; i < Copies; i++)
            {
                meshRefs[i]?.Dispose();
                meshRefs[i] = null;
                copyQuads[i] = 0;
            }
        }
    }
}
