using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using UnityEngine.Rendering;

namespace HollowPixels
{
    /// <summary>
    /// Redraws the Knight, enemies, NPCs and their effects as real pixel art while the game runs.
    ///
    /// The screen filter alone mixes a small character with whatever is behind it, so outlines and
    /// eyes blur and the character "boils" as it walks over different backgrounds. Instead, every
    /// sprite in the atlases that animated characters use is redrawn so that one art pixel is
    /// exactly one big pixel on screen (measured from how big the game draws it), with the same
    /// dominant-colour rule as the filter but looking only at the sprite itself. LayerSnapper then
    /// puts each character's art-pixel grid exactly on the screen's grid, so the filter sees whole
    /// art pixels and keeps them as they are.
    ///
    /// The art grid of each sprite starts at its mesh's bottom-left corner (in the sprite's own
    /// space), so it works the same for rotated atlas entries and for flipped characters.
    /// Atlases are redrawn on a worker thread the first time a character using them shows up, and
    /// again when the pixel size changes; the game's own texture is kept and put back when off.
    /// </summary>
    internal static class CharacterArt
    {
        private class Atlas
        {
            public string Name;
            public tk2dSpriteCollectionData Data;
            public int Index;
            public Texture Original;
            public RenderTexture Pixel;      // shown now (null = original)
            public int Block;                // pixel size Pixel was drawn for
            public float PxPerUnit;          // screen px per sprite-local unit it was drawn for
            public bool Working;
            public readonly List<float> Samples = new List<float>();      // on the Knight's plane
            public readonly List<float> FarSamples = new List<float>();   // nearer or further
            public float HeroSample;                                      // the Knight itself: always wins
            public float LastWant;                                        // last look, to wait for a steady size
            public int SkippedBlock;                                      // size at which nothing needed redrawing
            public readonly List<KeyValuePair<Material, Texture>> Retargeted = new List<KeyValuePair<Material, Texture>>();
        }

        private class Job
        {
            public Atlas Atlas;
            public int Width, Height, Block;
            public float PxPerUnit;
            public Color32[] Pixels;
            public List<SpriteShape> Sprites;
            public string Error;
            public int NoFit, TooBig, Empty, Drawn, Fine;
            public int Generation;
            public bool Cancelled;
            public long Ms;
            public string Sample;
            public bool[] Tiles;             // which 256x256 tiles the redraw changed
            public int TilesX, TilesY;
            public RenderTexture Target;     // filled tile by tile, then shown
            public int NextTile;
            public string Group;             // collection name: folder of hand-drawn replacements
            public Dictionary<string, ArtFiles.Picture> Overrides;
            public bool Export;
            public int Overridden;
        }

        private const int Tile = 256;
        private const long UploadBudgetMs = 4;   // per frame, so a redraw never stalls the game
        private static readonly List<Job> Uploads = new List<Job>();
        private static Texture2D tileTex;
        private static Color32[] tileBuf;

        private struct SpriteShape
        {
            public string Name;
            public Vector2[] Positions;   // mesh corners in sprite space (x, y)
            public Vector2[] Uvs;
        }

        private const float MaxDepth = 4f;      // only things near the Knight's plane are characters
        private const float ScanEvery = 1f;
        private const int Sub = 4;              // samples per art pixel side (fewer for small art pixels)
        private const float MinTexelsPerCell = 2f; // art pixels smaller than this many atlas pixels: leave as is

        private static readonly Dictionary<Texture, Atlas> Atlases = new Dictionary<Texture, Atlas>();
        private static readonly Dictionary<Renderer, tk2dBaseSprite> Drawn = new Dictionary<Renderer, tk2dBaseSprite>();
        private static readonly Queue<Job> Done = new Queue<Job>();
        private static float nextScan;
        private static int lastBlock = -1;
        private static volatile int generation;   // bumped when the size changes: running jobs stop

        /// <summary>Block size characters are drawn for right now (0 = original art).</summary>
        private static int WantedBlock()
        {
            var s = HollowPixelsMod.Settings;
            return s.Enabled && s.PixelCharacters && s.BlockSize > 1 ? s.BlockSize : 0;
        }

        /// <summary>Called every frame by the driver.</summary>
        public static void Update(Camera cam)
        {
            UploadStep();
            lock (Done)
            {
                while (Done.Count > 0)
                {
                    Finish(Done.Dequeue());
                }
            }

            int block = WantedBlock();
            if (block != lastBlock)
            {
                lastBlock = block;
                generation++;
                foreach (var a in Atlases.Values)
                {
                    // Off keeps the drawn art for an instant switch back; another size redraws it.
                    Unretarget(a);
                    if (block != 0 && a.Block != block)
                    {
                        Restore(a);
                        a.Samples.Clear();
                        a.FarSamples.Clear();
                        a.HeroSample = 0f;
                    }
                    else if (block != 0)
                    {
                        Retarget(a, null);
                    }
                }
                nextScan = 0f;
            }
            if (cam == null || Time.unscaledTime < nextScan)
            {
                return;
            }
            nextScan = Time.unscaledTime + ScanEvery;
            if (block == 0)
            {
                Drawn.Clear();
                return;
            }
            Scan(cam, block);
        }

        /// <summary>Draw every atlas again on the next look (hand-drawn files changed, export turned on).</summary>
        public static void Redo()
        {
            foreach (var a in Atlases.Values)
            {
                a.PxPerUnit = 0f;
                a.SkippedBlock = 0;
            }
            nextScan = 0f;
        }

        /// <summary>
        /// If this renderer shows pixel-drawn character art, where its art grid starts (world space).
        /// </summary>
        public static bool GridCorner(Renderer r, out Vector3 corner)
        {
            corner = Vector3.zero;
            if (!Drawn.TryGetValue(r, out var sprite) || sprite == null)
            {
                return false;
            }
            var def = sprite.GetCurrentSpriteDef();
            var data = DataOf(sprite);
            if (def == null || data == null || def.positions == null || def.positions.Length == 0)
            {
                return false;
            }
            var texs = data.textures;
            if (texs == null || def.materialId < 0 || def.materialId >= texs.Length
                || !Atlases.TryGetValue(texs[def.materialId], out var atlas) || !Shown(atlas))
            {
                return false;
            }
            float minX = float.MaxValue, minY = float.MaxValue;
            foreach (var p in def.positions)
            {
                minX = Mathf.Min(minX, p.x);
                minY = Mathf.Min(minY, p.y);
            }
            // The mesh is the definition scaled by the sprite's own scale; a flip mirrors the grid
            // around this same corner, so it still lines up.
            Vector3 s = sprite.scale;
            corner = sprite.transform.TransformPoint(new Vector3(minX * s.x, minY * s.y, 0f));
            return true;
        }

        /// <summary>Dev: saves every redrawn atlas as PNG.</summary>
        public static void DumpAll(string dir)
        {
            foreach (var a in Atlases.Values)
            {
                if (a.Pixel != null)
                {
                    HudDumper.SavePng(a.Pixel, System.IO.Path.Combine(dir, "charart_" + HudDumper.Safe(a.Name) + ".png"));
                }
            }
        }

        private static tk2dSpriteCollectionData DataOf(tk2dBaseSprite sprite) =>
            sprite.Collection == null ? null : sprite.Collection.inst ?? sprite.Collection;

        private static void Scan(Camera cam, int block)
        {
            Drawn.Clear();
            // Atlases of rooms left behind are gone: free their redrawn copies.
            var gone = new List<Texture>();
            foreach (var pair in Atlases)
            {
                if (pair.Key == null)
                {
                    gone.Add(pair.Key);
                }
            }
            foreach (var key in gone)
            {
                var a = Atlases[key];
                if (!a.Working)
                {
                    Restore(a);
                    Atlases.Remove(key);
                }
            }
            int mask = cam.cullingMask;
            float camZ = cam.transform.position.z;
            var heroSprite = HeroController.instance != null ? HeroController.instance.GetComponent<tk2dBaseSprite>() : null;
            var heroData = heroSprite != null ? DataOf(heroSprite) : null;
            foreach (var animator in Object.FindObjectsOfType<tk2dSpriteAnimator>())
            {
                var sprite = animator.Sprite;
                if (sprite == null || !sprite.gameObject.activeInHierarchy)
                {
                    continue;
                }
                var r = sprite.GetComponent<Renderer>();
                var data = DataOf(sprite);
                var def = sprite.GetCurrentSpriteDef();
                Vector3 pos = sprite.transform.position;
                if (r == null || data == null || def == null || data.textures == null
                    || (mask & (1 << sprite.gameObject.layer)) == 0 || Mathf.Abs(pos.z) > MaxDepth || pos.z <= camZ + 1f)
                {
                    continue;
                }
                int index = def.materialId;
                if (index < 0 || index >= data.textures.Length || data.textures[index] == null)
                {
                    continue;
                }
                Texture original = data.textures[index];
                if (UiArtSwapper.Handles(original))
                {
                    continue; // prompts, charm art: already redrawn as UI art
                }
                if (!Atlases.TryGetValue(original, out var atlas))
                {
                    atlas = new Atlas { Name = data.spriteCollectionName + "_" + index, Data = data, Index = index, Original = original };
                    Atlases[original] = atlas;
                }

                // How big the game draws this sprite: screen pixels per unit of sprite space.
                Vector3 a = cam.WorldToScreenPoint(pos);
                Vector3 b = cam.WorldToScreenPoint(pos + sprite.transform.up * Mathf.Abs(sprite.transform.lossyScale.y * sprite.scale.y));
                float pxPerUnit = (b - a).magnitude;
                if (pxPerUnit > 0.01f)
                {
                    // The size the atlas is redrawn for: the Knight's own if it uses it, else what's on the
                    // play plane (the same art can also be used for scenery nearer or further away).
                    if (HeroController.instance != null && sprite.gameObject == HeroController.instance.gameObject)
                    {
                        atlas.HeroSample = pxPerUnit;
                    }
                    else if (Mathf.Abs(pos.z) < 1f)
                    {
                        Keep(atlas.Samples, pxPerUnit);
                    }
                    else
                    {
                        Keep(atlas.FarSamples, pxPerUnit);
                    }
                }
                Drawn[r] = sprite;
                Retarget(atlas, r);

                if (atlas.Pixel != null && !atlas.Pixel.IsCreated())
                {
                    Restore(atlas); // the GPU dropped it (device reset): draw it again
                }
                if (atlas.SkippedBlock == block)
                {
                    continue;
                }
                if (atlas.Working || (atlas.HeroSample <= 0f && atlas.Samples.Count == 0 && atlas.FarSamples.Count == 0))
                {
                    continue;
                }
                if (atlas.HeroSample <= 0f && heroData != null && atlas.Data == heroData)
                {
                    continue; // the Knight's own atlas: sized by the Knight, which hasn't been looked at yet
                }
                float want = atlas.HeroSample > 0f ? atlas.HeroSample
                    : atlas.Samples.Count > 0 ? Median(atlas.Samples) : Median(atlas.FarSamples);
                if (atlas.Pixel != null && atlas.Block == block && Mathf.Abs(want / atlas.PxPerUnit - 1f) < 0.04f)
                {
                    continue;
                }
                // The camera settles for a moment after a room loads: only draw once two looks agree.
                bool steady = atlas.LastWant > 0f && Mathf.Abs(want / atlas.LastWant - 1f) < 0.04f;
                atlas.LastWant = want;
                if (!steady)
                {
                    continue;
                }
                Start(atlas, block, want);
            }
        }

        /// <summary>Recent looks only, so early ones (camera still settling) fade out.</summary>
        private static void Keep(List<float> xs, float x)
        {
            if (xs.Count >= 32)
            {
                xs.RemoveAt(0);
            }
            xs.Add(x);
        }

        private static float Median(List<float> xs)
        {
            var copy = new List<float>(xs);
            copy.Sort();
            return copy[copy.Count / 2];
        }

        // ---------------------------------------------------------------- redraw (worker thread)

        private static void Start(Atlas atlas, int block, float pxPerUnit)
        {
            string group = atlas.Data.spriteCollectionName ?? atlas.Name;
            var job = new Job
            {
                Atlas = atlas, Block = block, PxPerUnit = pxPerUnit, Sprites = new List<SpriteShape>(), Generation = generation,
                Group = group, Overrides = new Dictionary<string, ArtFiles.Picture>(), Export = HollowPixelsMod.Settings.ExportArt,
            };
            var replaced = ArtFiles.Names(group);
            foreach (var def in atlas.Data.spriteDefinitions ?? new tk2dSpriteDefinition[0])
            {
                if (def == null || def.materialId != atlas.Index || def.positions == null || def.uvs == null
                    || def.positions.Length < 3 || def.positions.Length != def.uvs.Length)
                {
                    continue;
                }
                var ps = new Vector2[def.positions.Length];
                for (int i = 0; i < ps.Length; i++)
                {
                    ps[i] = def.positions[i];
                }
                string name = def.name ?? "";
                job.Sprites.Add(new SpriteShape { Name = name, Positions = ps, Uvs = (Vector2[])def.uvs.Clone() });
                if (replaced.Contains(ArtFiles.Safe(name)) && !job.Overrides.ContainsKey(name))
                {
                    var pic = ArtFiles.Get(group, name);
                    if (pic != null)
                    {
                        job.Overrides[name] = pic;
                    }
                }
            }
            atlas.Working = true;
            if (!SystemInfo.supportsAsyncGPUReadback)
            {
                job.Pixels = Read(atlas.Original, out job.Width, out job.Height);
                if (job.Pixels == null)
                {
                    atlas.Working = false;
                    return;
                }
                Queue(job);
                return;
            }
            // Read the game's atlas back without waiting for the GPU (no stall).
            job.Width = atlas.Original.width;
            job.Height = atlas.Original.height;
            var rt = RenderTexture.GetTemporary(job.Width, job.Height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
            Graphics.Blit(atlas.Original, rt);
            AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBA32, request =>
            {
                RenderTexture.ReleaseTemporary(rt);
                if (request.hasError)
                {
                    atlas.Working = false;
                    HollowPixelsMod.Instance.LogError("Character art: could not read " + atlas.Name);
                    return;
                }
                job.Pixels = request.GetData<Color32>().ToArray();
                Queue(job);
            });
        }

        private static void Queue(Job job)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    Redraw(job);
                }
                catch (System.Exception e)
                {
                    job.Error = e.Message;
                }
                job.Ms = watch.ElapsedMilliseconds;
                lock (Done)
                {
                    Done.Enqueue(job);
                }
            });
        }

        private static Color32[] Read(Texture tex, out int w, out int h)
        {
            w = tex.width;
            h = tex.height;
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
            var previous = RenderTexture.active;
            try
            {
                Graphics.Blit(tex, rt);
                RenderTexture.active = rt;
                var copy = new Texture2D(w, h, TextureFormat.RGBA32, false);
                copy.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                var px = copy.GetPixels32();
                Object.Destroy(copy);
                return px;
            }
            catch (System.Exception e)
            {
                HollowPixelsMod.Instance.LogError("Character art: could not read " + tex.name + ": " + e.Message);
                return null;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        /// <summary>Redraws every sprite of the atlas in place. Pure arrays: safe off the main thread.</summary>
        private static void Redraw(Job job)
        {
            int w = job.Width, h = job.Height;
            Color32[] src = job.Pixels;
            var dst = (Color32[])src.Clone();
            float cell = job.Block / job.PxPerUnit; // one art pixel, in sprite-space units

            foreach (var sp in job.Sprites)
            {
                // Sprite space -> atlas pixels: an affine map fitted on three corners (checked on the rest).
                if (!Fit(sp, w, h, out var toAtlas))
                {
                    job.NoFit++;
                    continue;
                }
                var toLocal = Invert(toAtlas);
                float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
                foreach (var p in sp.Positions)
                {
                    minX = Mathf.Min(minX, p.x); minY = Mathf.Min(minY, p.y);
                    maxX = Mathf.Max(maxX, p.x); maxY = Mathf.Max(maxY, p.y);
                }
                int nx = Mathf.Max(1, Mathf.CeilToInt((maxX - minX) / cell - 0.01f));
                int ny = Mathf.Max(1, Mathf.CeilToInt((maxY - minY) / cell - 0.01f));
                if (nx * ny > 250000)
                {
                    job.TooBig++;
                    continue;
                }
                // The sprite's pixel box in the atlas.
                float u0 = float.MaxValue, v0 = float.MaxValue, u1 = float.MinValue, v1 = float.MinValue;
                foreach (var uv in sp.Uvs)
                {
                    u0 = Mathf.Min(u0, uv.x * w); v0 = Mathf.Min(v0, uv.y * h);
                    u1 = Mathf.Max(u1, uv.x * w); v1 = Mathf.Max(v1, uv.y * h);
                }
                int x0 = Mathf.Clamp(Mathf.RoundToInt(u0), 0, w), x1 = Mathf.Clamp(Mathf.RoundToInt(u1), 0, w);
                int y0 = Mathf.Clamp(Mathf.RoundToInt(v0), 0, h), y1 = Mathf.Clamp(Mathf.RoundToInt(v1), 0, h);
                if (x1 <= x0 || y1 <= y0)
                {
                    job.Empty++;
                    continue;
                }
                if (job.Sample == null)
                {
                    job.Sample = $"first sprite {x1 - x0}x{y1 - y0} atlas px -> {nx}x{ny} art px";
                }

                if (job.Generation != generation)
                {
                    job.Cancelled = true; // the size changed meanwhile: stop, a new job follows
                    return;
                }
                // One colour per art pixel, from sub x sub samples of the sprite inside it (fewer
                // when an art pixel is only a few atlas pixels wide: more would only repeat them).
                float texelsPerCell = cell * Mathf.Sqrt(Mathf.Abs(toAtlas[0] * toAtlas[4] - toAtlas[1] * toAtlas[3]));
                Color32[] cells;
                if (sp.Name != null && job.Overrides.TryGetValue(sp.Name, out var hand))
                {
                    // Drawn by hand: used as is (stretched if it was drawn for another size).
                    cells = ArtFiles.Fit(hand, nx, ny);
                    job.Overridden++;
                    job.Drawn++;
                }
                else
                {
                if (texelsPerCell < MinTexelsPerCell)
                {
                    job.Fine++; // the art is hardly finer than the screen's pixels: the filter alone does it
                    continue;
                }
                job.Drawn++;
                int sub = texelsPerCell < 2.5f ? 2 : texelsPerCell < 4.5f ? 3 : Sub;
                cells = new Color32[nx * ny];
                var samples = new Color[sub * sub];
                var weights = new float[sub * sub];
                for (int cy = 0; cy < ny; cy++)
                {
                    for (int cx = 0; cx < nx; cx++)
                    {
                        for (int sy = 0; sy < sub; sy++)
                        {
                            for (int sx = 0; sx < sub; sx++)
                            {
                                float lx = minX + (cx + (sx + 0.5f) / sub) * cell;
                                float ly = minY + (cy + (sy + 0.5f) / sub) * cell;
                                Vector2 at = Apply(toAtlas, lx, ly);
                                int px = Mathf.FloorToInt(at.x), py = Mathf.FloorToInt(at.y);
                                samples[sy * sub + sx] = px >= x0 && px < x1 && py >= y0 && py < y1
                                    ? (Color)src[py * w + px]
                                    : new Color(0, 0, 0, 0);
                            }
                        }
                        cells[cy * nx + cx] = Dominant(samples, weights);
                    }
                }
                if (job.Export && !string.IsNullOrEmpty(sp.Name))
                {
                    ArtFiles.Export(job.Block, job.Group, sp.Name, nx, ny, cells);
                }
                }

                // Paint each atlas pixel of the sprite with the art pixel its centre falls in.
                for (int py = y0; py < y1; py++)
                {
                    for (int px = x0; px < x1; px++)
                    {
                        Vector2 local = Apply(toLocal, px + 0.5f, py + 0.5f);
                        int cx = Mathf.Clamp(Mathf.FloorToInt((local.x - minX) / cell), 0, nx - 1);
                        int cy = Mathf.Clamp(Mathf.FloorToInt((local.y - minY) / cell), 0, ny - 1);
                        dst[py * w + px] = cells[cy * nx + cx];
                    }
                }
            }
            job.TilesX = (w + Tile - 1) / Tile;
            job.TilesY = (h + Tile - 1) / Tile;
            job.Tiles = new bool[job.TilesX * job.TilesY];
            for (int y = 0; y < h; y++)
            {
                int row = y * w, tileRow = y / Tile * job.TilesX;
                for (int x = 0; x < w; x++)
                {
                    Color32 a = src[row + x], b = dst[row + x];
                    if (a.r != b.r || a.g != b.g || a.b != b.b || a.a != b.a)
                    {
                        job.Tiles[tileRow + x / Tile] = true;
                    }
                }
            }
            job.Pixels = dst;
        }

        // 2x3 affine: (x, y) -> (m00 x + m01 y + m02, m10 x + m11 y + m12)
        private static bool Fit(SpriteShape sp, int w, int h, out float[] m)
        {
            m = null;
            var p = sp.Positions;
            int n = p.Length;
            for (int i = 0; i < n; i++)
            {
                for (int j = i + 1; j < n; j++)
                {
                    for (int k = j + 1; k < n; k++)
                    {
                        float det = (p[j].x - p[i].x) * (p[k].y - p[i].y) - (p[k].x - p[i].x) * (p[j].y - p[i].y);
                        if (Mathf.Abs(det) < 1e-8f)
                        {
                            continue;
                        }
                        m = Solve(p[i], p[j], p[k], sp.Uvs[i], sp.Uvs[j], sp.Uvs[k], det, w, h);
                        // Every corner must agree (diced / odd meshes don't, and are left alone).
                        for (int q = 0; q < n; q++)
                        {
                            Vector2 at = Apply(m, p[q].x, p[q].y);
                            if (Mathf.Abs(at.x - sp.Uvs[q].x * w) > 1.5f || Mathf.Abs(at.y - sp.Uvs[q].y * h) > 1.5f)
                            {
                                m = null;
                                return false;
                            }
                        }
                        return true;
                    }
                }
            }
            return false;
        }

        private static float[] Solve(Vector2 a, Vector2 b, Vector2 c, Vector2 ua, Vector2 ub, Vector2 uc, float det, int w, int h)
        {
            float[] m = new float[6];
            for (int row = 0; row < 2; row++)
            {
                float fa = (row == 0 ? ua.x : ua.y) * (row == 0 ? w : h);
                float fb = (row == 0 ? ub.x : ub.y) * (row == 0 ? w : h);
                float fc = (row == 0 ? uc.x : uc.y) * (row == 0 ? w : h);
                // f = A x + B y + C through three points.
                float A = ((fb - fa) * (c.y - a.y) - (fc - fa) * (b.y - a.y)) / det;
                float B = ((fc - fa) * (b.x - a.x) - (fb - fa) * (c.x - a.x)) / det;
                m[row * 3] = A;
                m[row * 3 + 1] = B;
                m[row * 3 + 2] = fa - A * a.x - B * a.y;
            }
            return m;
        }

        private static float[] Invert(float[] m)
        {
            float det = m[0] * m[4] - m[1] * m[3];
            float a = m[4] / det, b = -m[1] / det, c = -m[3] / det, d = m[0] / det;
            return new[] { a, b, -(a * m[2] + b * m[5]), c, d, -(c * m[2] + d * m[5]) };
        }

        private static Vector2 Apply(float[] m, float x, float y) =>
            new Vector2(m[0] * x + m[1] * y + m[2], m[3] * x + m[4] * y + m[5]);

        /// <summary>
        /// Same rule as the screen filter and the UI art: split the samples into a dark and a light
        /// group; the bigger one wins, but a clearly darker group covering 30% wins too (outlines).
        /// Solid art turns on at 30% cover; soft art (glows) keeps a stepped alpha.
        /// </summary>
        internal static Color32 Dominant(Color[] s, float[] wt)
        {
            int n = s.Length;
            float coverage = 0f, maxA = 0f, solid = 0f;
            for (int i = 0; i < n; i++)
            {
                coverage += s[i].a;
                maxA = Mathf.Max(maxA, s[i].a);
                if (s[i].a > 0.5f) solid++;
            }
            coverage /= n;
            if (coverage <= 0.001f)
            {
                return new Color32(0, 0, 0, 0);
            }
            for (int i = 0; i < n; i++)
            {
                wt[i] = solid > 0 ? (s[i].a > 0.5f ? 1f : 0f) : s[i].a;
            }

            Color dark = default, light = default;
            float dl = float.MaxValue, ll = float.MinValue;
            for (int i = 0; i < n; i++)
            {
                if (wt[i] <= 0f) continue;
                float l = Luma(s[i]);
                if (l < dl) { dl = l; dark = s[i]; }
                if (l > ll) { ll = l; light = s[i]; }
            }
            float nl = 0f, nd = 0f;
            for (int it = 0; it < 3; it++)
            {
                Color sl = default, sd = default;
                nl = nd = 0f;
                for (int i = 0; i < n; i++)
                {
                    float wgt = wt[i];
                    if (wgt <= 0f) continue;
                    if (Dist(s[i], light) < Dist(s[i], dark)) { sl += s[i] * wgt; nl += wgt; }
                    else { sd += s[i] * wgt; nd += wgt; }
                }
                if (nl > 0f) light = sl / nl;
                if (nd > 0f) dark = sd / nd;
            }
            float share = nl / Mathf.Max(nl + nd, 1e-6f);
            float thr = nl > 0f && nd > 0f && Luma(light) - Luma(dark) > 0.12f ? 0.7f : 0.5f;
            Color c = share > thr ? light : dark;
            float alpha = maxA < 0.9f ? Mathf.Round(coverage * 4f) / 4f : (coverage >= 0.3f ? 1f : 0f);
            if (alpha <= 0f)
            {
                return new Color32(0, 0, 0, 0);
            }
            c.a = alpha;
            return c;
        }

        private static float Luma(Color c) => 0.299f * c.r + 0.587f * c.g + 0.114f * c.b;

        private static float Dist(Color a, Color b) =>
            (a.r - b.r) * (a.r - b.r) + (a.g - b.g) * (a.g - b.g) + (a.b - b.b) * (a.b - b.b);

        // ---------------------------------------------------------------- swap in (main thread)

        private static void Finish(Job job)
        {
            var atlas = job.Atlas;
            atlas.Working = false;
            if (job.Cancelled || job.Generation != generation)
            {
                return;
            }
            if (job.Error != null)
            {
                HollowPixelsMod.Instance.LogError($"Character art {atlas.Name}: {job.Error}");
                atlas.Samples.Clear();
                atlas.FarSamples.Clear();
                return;
            }
            if (job.Block != WantedBlock() || atlas.Original == null)
            {
                return; // the size changed while drawing; the next scan starts again
            }
            if (job.Drawn == 0)
            {
                atlas.SkippedBlock = job.Block; // nothing to redraw at this size: keep the game's art
                return;
            }
            // Start from a GPU copy of the game's atlas, then send only the changed tiles (UploadStep).
            var target = new RenderTexture(job.Width, job.Height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default)
            {
                name = atlas.Name + " (HollowPixels x" + job.Block + ")",
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                useMipMap = false,
            };
            target.Create();
            Graphics.Blit(atlas.Original, target);
            job.Target = target;
            atlas.Working = true;
            Uploads.Add(job);
        }

        /// <summary>Sends a few changed tiles to the GPU each frame; shows the art once all are there.</summary>
        private static void UploadStep()
        {
            if (Uploads.Count == 0)
            {
                return;
            }
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (Uploads.Count > 0 && watch.ElapsedMilliseconds < UploadBudgetMs)
            {
                var job = Uploads[0];
                var atlas = job.Atlas;
                if (job.Generation != generation || atlas.Original == null || !job.Target.IsCreated())
                {
                    Uploads.RemoveAt(0);
                    atlas.Working = false;
                    job.Target.Release();
                    Object.Destroy(job.Target);
                    continue;
                }
                int total = job.TilesX * job.TilesY;
                while (job.NextTile < total && !job.Tiles[job.NextTile])
                {
                    job.NextTile++;
                }
                if (job.NextTile < total)
                {
                    CopyTile(job, job.NextTile++);
                    continue;
                }
                Uploads.RemoveAt(0);
                atlas.Working = false;
                Restore(atlas);
                atlas.Pixel = job.Target;
                atlas.Block = job.Block;
                atlas.PxPerUnit = job.PxPerUnit;
                Retarget(atlas, null);
                job.Pixels = null;
                Log(job);
            }
        }

        private static void CopyTile(Job job, int index)
        {
            if (tileTex == null)
            {
                tileTex = new Texture2D(Tile, Tile, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
                tileBuf = new Color32[Tile * Tile];
            }
            int tx = index % job.TilesX * Tile, ty = index / job.TilesX * Tile;
            int tw = Mathf.Min(Tile, job.Width - tx), th = Mathf.Min(Tile, job.Height - ty);
            for (int y = 0; y < th; y++)
            {
                System.Array.Copy(job.Pixels, (ty + y) * job.Width + tx, tileBuf, y * Tile, tw);
            }
            tileTex.SetPixels32(tileBuf);
            tileTex.Apply(false);
            Graphics.CopyTexture(tileTex, 0, 0, 0, 0, tw, th, job.Target, 0, 0, tx, ty);
        }

        private static void Log(Job job)
        {
            var atlas = job.Atlas;
            HollowPixelsMod.Instance.Log($"Character art: {atlas.Name} ({job.Drawn}/{job.Sprites.Count} sprites drawn, {job.Overridden} by hand, too fine {job.Fine}, no fit {job.NoFit}, too big {job.TooBig}, empty {job.Empty}; {job.Sample}; {job.Width}x{job.Height}, {job.Ms} ms) at x{job.Block}, {job.PxPerUnit / job.Block:0.0} art px per unit");
        }

        /// <summary>Points the atlas's materials (and this renderer's) at the pixel art.</summary>
        private static bool Shown(Atlas atlas) => atlas.Pixel != null && atlas.Block == lastBlock && atlas.Pixel.IsCreated();

        private static void Retarget(Atlas atlas, Renderer r)
        {
            if (!Shown(atlas))
            {
                return;
            }
            var mats = new List<Material>();
            if (r != null)
            {
                mats.AddRange(r.sharedMaterials);
            }
            else
            {
                var d = atlas.Data;
                if (d.materials != null) mats.AddRange(d.materials);
                if (d.materialInsts != null) mats.AddRange(d.materialInsts);
                if (d.material != null) mats.Add(d.material);
                foreach (var def in d.spriteDefinitions ?? new tk2dSpriteDefinition[0])
                {
                    if (def == null) continue;
                    if (def.material != null) mats.Add(def.material);
                    if (def.materialInst != null) mats.Add(def.materialInst);
                }
            }
            foreach (var m in mats)
            {
                if (m != null && m.mainTexture == atlas.Original)
                {
                    m.mainTexture = atlas.Pixel;
                    atlas.Retargeted.Add(new KeyValuePair<Material, Texture>(m, atlas.Original));
                }
            }
        }

        private static void Restore(Atlas atlas)
        {
            Unretarget(atlas);
            if (atlas.Pixel != null)
            {
                atlas.Pixel.Release();
                Object.Destroy(atlas.Pixel);
                atlas.Pixel = null;
            }
        }

        private static void Unretarget(Atlas atlas)
        {
            foreach (var pair in atlas.Retargeted)
            {
                if (pair.Key != null && pair.Key.mainTexture == atlas.Pixel)
                {
                    pair.Key.mainTexture = pair.Value;
                }
            }
            atlas.Retargeted.Clear();
        }
    }
}
