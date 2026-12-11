using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using UnityEngine.Rendering;

namespace HollowPixels
{
    /// <summary>
    /// Redraws the scenery (plants, rocks, walls, background pieces: the game's Unity sprites) as
    /// pixel art, like CharacterArt does for characters. Each scenery object gets a small picture with
    /// one texel per big pixel on screen (measured from its depth and scale), coloured with the same
    /// dominant-colour rule as the filter but looking at that sprite alone, so outlines stay crisp
    /// instead of mixing with whatever lies behind. LayerSnapper then puts each object's texel grid on
    /// the screen's grid, so the filter keeps the texels as they are.
    ///
    /// The same sprite is used at many depths and sizes, so each size gets its own picture. Left
    /// alone: light (GlowArt), tilted or stretched objects (their texels can't sit on the grid),
    /// mostly soft art (fog, vignettes, blurred shapes), and art no finer than the screen's pixels.
    /// Atlases are read without stalling (AsyncGPUReadback) and pictures drawn on a worker thread.
    /// Hand-drawn replacements: Overrides/Scenery/&lt;sprite name&gt;.png (see ArtFiles).
    /// </summary>
    internal static class SceneryArt
    {
        private const float ScanEvery = 1f;
        private const float ScanBudgetMs = 3f;
        private const float UploadBudgetMs = 3f;
        private const int MaxSide = 512;
        private const float MinTexelsPerCell = 2f;
        private const float MaxSoftShare = 0.5f;
        private const float MaxSkew = 0.03f;
        private const string Group = "Scenery";

        private sealed class Request
        {
            public string Key, Name;
            public Sprite Sprite;
            public Vector2[] Verts, Uvs;
            public ushort[] Tris;
            public Rect Box;
            public float Cell;
            public int Nx, Ny, Sub, Block, Generation;
            public ArtFiles.Picture Hand;
            public bool Export;
            public Color32[] Cells;
            public bool Soft;
        }

        private sealed class Sheet
        {
            public Texture2D Texture;
            public Color32[] Pixels;
            public int W, H;
            public bool Reading;
            public float LastUse;
            public readonly List<Request> Waiting = new List<Request>();
        }

        private sealed class Swap
        {
            public Sprite Original, Pixel;
            public Rect Art; // the picture's box in the sprite's space (starts at the art grid's corner)
        }

        private sealed class Made
        {
            public Sprite Sprite;    // null = looked at, left alone
            public Sprite Original;
            public Rect Art;
        }

        private static readonly Dictionary<string, Made> Pictures = new Dictionary<string, Made>();
        private static readonly HashSet<string> Pending = new HashSet<string>();
        private static readonly HashSet<Sprite> Ours = new HashSet<Sprite>();
        private static readonly Dictionary<SpriteRenderer, Swap> Swaps = new Dictionary<SpriteRenderer, Swap>();
        private static readonly Dictionary<SpriteRenderer, string> Waiting = new Dictionary<SpriteRenderer, string>();
        private static readonly Dictionary<Texture2D, Sheet> Sheets = new Dictionary<Texture2D, Sheet>();
        private static readonly Queue<Request> Done = new Queue<Request>();
        private static readonly List<Request> Uploads = new List<Request>();
        private static SpriteRenderer[] scanList;
        private static int scanAt;
        private static float nextScan;
        private static int lastBlock = -1;
        private static int lastEpoch = -1;
        private static volatile int generation;
        private static int drawn, leftSoft, handCount, lastReported = -1;
        private static int seen, skipTilted, skipSkewed, skipFine, skipLight, skipOther;

        public static int WantedBlock()
        {
            var s = HollowPixelsMod.Settings;
            return s.Enabled && s.PixelScenery && s.BlockSize > 1 ? s.BlockSize : 0;
        }

        public static bool IsOurs(Sprite s) => s != null && Ours.Contains(s);

        /// <summary>Draw everything again (hand-drawn files changed, export turned on).</summary>
        public static void Redo()
        {
            lastBlock = -2; // forces a full restart on the next update
        }

        public static void Update(Camera cam)
        {
            int block = WantedBlock();
            if (block != lastBlock)
            {
                RestoreAll();
                FreeAll();
                generation++;
                lastBlock = block;
                scanList = null;
                nextScan = 0f;
            }
            Collect();
            UploadStep();
            if (block == 0 || cam == null)
            {
                return;
            }
            if (lastEpoch != PixelFilter.HistoryEpoch)
            {
                lastEpoch = PixelFilter.HistoryEpoch;
                Forget();
            }
            if (scanList == null)
            {
                if (Time.unscaledTime < nextScan)
                {
                    return;
                }
                scanList = Object.FindObjectsOfType<SpriteRenderer>();
                scanAt = 0;
            }
            Scan(cam, block);
        }

        // ------------------------------------------------------------------ main thread: look

        private static void Scan(Camera cam, int block)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            float screenH = cam.pixelHeight;
            float tanHalf = Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
            float camZ = cam.transform.position.z;
            int mask = cam.cullingMask;
            Transform camT = cam.transform;
            while (scanAt < scanList.Length)
            {
                if (watch.Elapsed.TotalMilliseconds > ScanBudgetMs)
                {
                    return; // carry on next frame
                }
                var r = scanList[scanAt++];
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy || (mask & (1 << r.gameObject.layer)) == 0
                    || r.transform.IsChildOf(camT) || r.sprite == null)
                {
                    continue;
                }
                seen++;
                var sprite = r.sprite;
                if (r.drawMode != SpriteDrawMode.Simple)
                {
                    skipOther++;
                    continue;
                }
                if (Ours.Contains(sprite))
                {
                    continue;
                }
                if (GlowArt.IsOurs(sprite) || GlowArt.LightName(sprite.name))
                {
                    skipLight++;
                    continue;
                }
                if (Swaps.TryGetValue(r, out var swap))
                {
                    if (sprite == swap.Pixel)
                    {
                        continue;
                    }
                    Swaps.Remove(r); // the game changed the sprite: look again
                }
                // Texels can only sit on the screen's grid if the object is upright and evenly scaled.
                var t = r.transform;
                Vector3 right = t.right, up = t.up;
                if (Mathf.Abs(right.y) > 0.01f || Mathf.Abs(right.z) > 0.01f || Mathf.Abs(up.x) > 0.01f || Mathf.Abs(up.z) > 0.01f)
                {
                    skipTilted++;
                    continue;
                }
                Vector3 ls = t.lossyScale;
                float sx = Mathf.Abs(ls.x), sy = Mathf.Abs(ls.y);
                if (sx < 1e-4f || sy < 1e-4f || Mathf.Abs(sx / sy - 1f) > MaxSkew)
                {
                    skipSkewed++;
                    continue;
                }
                float dist = t.position.z - camZ;
                if (dist < 1f)
                {
                    continue;
                }
                float pxPerUnit = screenH / (2f * dist * tanHalf) * sx; // screen px per sprite-space unit
                float cell = block / pxPerUnit;
                // Sizes in 0.2% steps, so objects at nearly the same depth share a picture.
                int step = Mathf.RoundToInt(Mathf.Log(cell) * 500f);
                cell = Mathf.Exp(step / 500f);
                if (cell * sprite.pixelsPerUnit < MinTexelsPerCell)
                {
                    skipFine++;
                    continue; // the art is no finer than the screen's pixels: the filter alone does it
                }
                string key = sprite.GetInstanceID() + "_" + block + "_" + step;
                if (Pictures.TryGetValue(key, out var made))
                {
                    if (made.Sprite != null)
                    {
                        Show(r, sprite, made);
                    }
                    Waiting.Remove(r);
                    continue;
                }
                Waiting[r] = key;
                if (Pending.Contains(key))
                {
                    continue;
                }
                Ask(sprite, key, cell, block);
            }
            scanList = null;
            nextScan = Time.unscaledTime + ScanEvery;
            if (Swaps.Count != lastReported)
            {
                lastReported = Swaps.Count;
                HollowPixelsMod.Instance.Log($"Scenery art: {Swaps.Count} objects shown as pixels, {Pictures.Count} sizes looked at ({drawn} drawn, {handCount} by hand, {leftSoft} soft left alone), {Waiting.Count} waiting;"
                    + $" of {seen} sprites: {skipTilted} tilted, {skipSkewed} stretched, {skipFine} too fine, {skipLight} light, {skipOther} sliced");
            }
            seen = skipTilted = skipSkewed = skipFine = skipLight = skipOther = 0;
            // A whole pass is done: let go of read atlases nobody waits for (workers keep their own
            // reference until they finish). They are big, and a later new size just reads again.
            foreach (var sheet in Sheets.Values)
            {
                if (!sheet.Reading && sheet.Waiting.Count == 0)
                {
                    sheet.Pixels = null;
                }
            }
        }

        private static void Ask(Sprite sprite, string key, float cell, int block)
        {
            var verts = sprite.vertices;
            Vector2 min = verts[0], max = verts[0];
            foreach (var v in verts)
            {
                min = Vector2.Min(min, v);
                max = Vector2.Max(max, v);
            }
            int nx = Mathf.Max(1, Mathf.CeilToInt((max.x - min.x) / cell - 0.01f));
            int ny = Mathf.Max(1, Mathf.CeilToInt((max.y - min.y) / cell - 0.01f));
            if (nx > MaxSide || ny > MaxSide || Mathf.Max(nx, ny) < 2 || sprite.texture == null)
            {
                Pictures[key] = new Made { Original = sprite };
                return;
            }
            float texels = cell * sprite.pixelsPerUnit;
            var req = new Request
            {
                Key = key, Name = sprite.name, Sprite = sprite, Verts = verts, Uvs = sprite.uv, Tris = sprite.triangles,
                Box = new Rect(min.x, min.y, nx * cell, ny * cell), Cell = cell, Nx = nx, Ny = ny,
                Sub = texels < 2.5f ? 2 : texels < 4.5f ? 3 : 4, Block = block, Generation = generation,
                Hand = ArtFiles.Get(Group, sprite.name), Export = HollowPixelsMod.Settings.ExportArt,
            };
            Pending.Add(key);
            var tex = sprite.texture;
            if (!Sheets.TryGetValue(tex, out var sheet))
            {
                sheet = new Sheet { Texture = tex };
                Sheets[tex] = sheet;
            }
            sheet.LastUse = Time.unscaledTime;
            if (sheet.Pixels != null)
            {
                Work(req, sheet);
                return;
            }
            sheet.Waiting.Add(req);
            if (!sheet.Reading)
            {
                Read(sheet);
            }
        }

        private static void Read(Sheet sheet)
        {
            sheet.Reading = true;
            var tex = sheet.Texture;
            sheet.W = tex.width;
            sheet.H = tex.height;
            var rt = RenderTexture.GetTemporary(sheet.W, sheet.H, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
            Graphics.Blit(tex, rt);
            int gen = generation;
            AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBA32, request =>
            {
                RenderTexture.ReleaseTemporary(rt);
                sheet.Reading = false;
                if (request.hasError || gen != generation)
                {
                    foreach (var q in sheet.Waiting)
                    {
                        Pending.Remove(q.Key);
                    }
                    sheet.Waiting.Clear();
                    return;
                }
                sheet.Pixels = request.GetData<Color32>().ToArray();
                sheet.LastUse = Time.unscaledTime;
                foreach (var q in sheet.Waiting)
                {
                    Work(q, sheet);
                }
                sheet.Waiting.Clear();
            });
        }

        private static void Work(Request req, Sheet sheet)
        {
            var px = sheet.Pixels;
            int w = sheet.W, h = sheet.H;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (req.Generation == generation)
                    {
                        Draw(req, px, w, h);
                    }
                }
                catch (System.Exception e)
                {
                    req.Cells = null;
                    HollowPixelsMod.Instance.LogWarn("Scenery art " + req.Name + ": " + e.Message);
                }
                lock (Done)
                {
                    Done.Enqueue(req);
                }
            });
        }

        // ------------------------------------------------------------------ worker thread: draw

        /// <summary>One colour per texel from Sub x Sub samples of the sprite inside it. Pure arrays.</summary>
        private static void Draw(Request q, Color32[] src, int w, int h)
        {
            int nx = q.Nx, ny = q.Ny;
            if (q.Hand != null)
            {
                q.Cells = ArtFiles.Fit(q.Hand, nx, ny);
                return;
            }
            int ss = q.Sub;
            int gw = nx * ss, gh = ny * ss;
            var grid = new Color32[gw * gh];
            var hit = new bool[gw * gh];
            float k = ss / q.Cell;
            var verts = q.Verts;
            var uvs = q.Uvs;
            var tris = q.Tris;
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int i0 = tris[t], i1 = tris[t + 1], i2 = tris[t + 2];
                Vector2 a = (verts[i0] - q.Box.min) * k, b = (verts[i1] - q.Box.min) * k, c = (verts[i2] - q.Box.min) * k;
                float det = (b.y - c.y) * (a.x - c.x) + (c.x - b.x) * (a.y - c.y);
                if (Mathf.Abs(det) < 1e-6f)
                {
                    continue;
                }
                int x0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.x, Mathf.Min(b.x, c.x))));
                int x1 = Mathf.Min(gw - 1, Mathf.CeilToInt(Mathf.Max(a.x, Mathf.Max(b.x, c.x))));
                int y0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.y, Mathf.Min(b.y, c.y))));
                int y1 = Mathf.Min(gh - 1, Mathf.CeilToInt(Mathf.Max(a.y, Mathf.Max(b.y, c.y))));
                for (int gy = y0; gy <= y1; gy++)
                {
                    for (int gx = x0; gx <= x1; gx++)
                    {
                        int gi = gy * gw + gx;
                        if (hit[gi])
                        {
                            continue;
                        }
                        float px = gx + 0.5f, py = gy + 0.5f;
                        float l0 = ((b.y - c.y) * (px - c.x) + (c.x - b.x) * (py - c.y)) / det;
                        float l1 = ((c.y - a.y) * (px - c.x) + (a.x - c.x) * (py - c.y)) / det;
                        float l2 = 1f - l0 - l1;
                        if (l0 < -1e-4f || l1 < -1e-4f || l2 < -1e-4f)
                        {
                            continue;
                        }
                        hit[gi] = true;
                        Vector2 uv = uvs[i0] * l0 + uvs[i1] * l1 + uvs[i2] * l2;
                        int sx = Mathf.Clamp((int)(uv.x * w), 0, w - 1);
                        int sy = Mathf.Clamp((int)(uv.y * h), 0, h - 1);
                        grid[gi] = src[sy * w + sx];
                    }
                }
            }
            var cells = new Color32[nx * ny];
            var samples = new Color[ss * ss];
            var weights = new float[ss * ss];
            int lit = 0, soft = 0;
            for (int cy = 0; cy < ny; cy++)
            {
                for (int cx = 0; cx < nx; cx++)
                {
                    for (int y = 0; y < ss; y++)
                    {
                        for (int x = 0; x < ss; x++)
                        {
                            samples[y * ss + x] = grid[(cy * ss + y) * gw + cx * ss + x];
                        }
                    }
                    var c = CharacterArt.Dominant(samples, weights);
                    cells[cy * nx + cx] = c;
                    if (c.a > 0)
                    {
                        lit++;
                        if (c.a < 255)
                        {
                            soft++;
                        }
                    }
                }
            }
            // Mostly see-through art (fog, glows, blurred shapes) is not drawn as pixels.
            q.Soft = lit == 0 || soft > MaxSoftShare * lit;
            q.Cells = cells;
            if (q.Export && !q.Soft)
            {
                ArtFiles.Export(q.Block, Group, q.Name, nx, ny, cells);
            }
        }

        // ------------------------------------------------------------------ main thread: show

        private static void Collect()
        {
            lock (Done)
            {
                while (Done.Count > 0)
                {
                    var q = Done.Dequeue();
                    Pending.Remove(q.Key);
                    if (q.Generation != generation)
                    {
                        continue;
                    }
                    if (q.Cells == null || q.Soft)
                    {
                        Pictures[q.Key] = new Made { Original = q.Sprite };
                        if (q.Soft)
                        {
                            leftSoft++;
                        }
                        continue;
                    }
                    Uploads.Add(q);
                }
            }
        }

        private static void UploadStep()
        {
            if (Uploads.Count == 0 && Waiting.Count == 0)
            {
                return;
            }
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (Uploads.Count > 0 && watch.Elapsed.TotalMilliseconds < UploadBudgetMs)
            {
                var q = Uploads[Uploads.Count - 1];
                Uploads.RemoveAt(Uploads.Count - 1);
                if (q.Generation != generation || q.Sprite == null)
                {
                    continue;
                }
                var tex = new Texture2D(q.Nx, q.Ny, TextureFormat.RGBA32, false)
                {
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp,
                    name = q.Name + " (pixel)",
                };
                tex.SetPixels32(q.Cells);
                tex.Apply(false, true);
                // The picture starts at the art grid's corner (the mesh's bottom-left) and each texel is
                // one cell; the pivot keeps the original's origin where it was.
                var pivot = new Vector2(-q.Box.xMin / q.Box.width, -q.Box.yMin / q.Box.height);
                var sprite = Sprite.Create(tex, new Rect(0, 0, q.Nx, q.Ny), pivot, 1f / q.Cell, 0, SpriteMeshType.FullRect);
                sprite.name = q.Name + " (pixel)";
                Ours.Add(sprite);
                var made = new Made { Sprite = sprite, Original = q.Sprite, Art = q.Box };
                Pictures[q.Key] = made;
                drawn++;
                if (q.Hand != null)
                {
                    handCount++;
                }
            }
            // Put the new pictures on the objects that were waiting for them.
            List<SpriteRenderer> shown = null;
            foreach (var kv in Waiting)
            {
                if (kv.Key == null)
                {
                    (shown ?? (shown = new List<SpriteRenderer>())).Add(kv.Key);
                    continue;
                }
                if (Pictures.TryGetValue(kv.Value, out var made))
                {
                    if (made.Sprite != null && kv.Key.sprite == made.Original)
                    {
                        Show(kv.Key, made.Original, made);
                    }
                    (shown ?? (shown = new List<SpriteRenderer>())).Add(kv.Key);
                }
            }
            if (shown != null)
            {
                foreach (var r in shown)
                {
                    Waiting.Remove(r);
                }
            }
        }

        /// <summary>Puts the picture on the object (callers take it off the waiting list).</summary>
        private static void Show(SpriteRenderer r, Sprite original, Made made)
        {
            Swaps[r] = new Swap { Original = original, Pixel = made.Sprite, Art = made.Art };
            r.sprite = made.Sprite;
        }

        /// <summary>
        /// If this renderer shows a pixel picture, the world position of its art grid's corner (for
        /// LayerSnapper to put on the screen's grid).
        /// </summary>
        public static bool GridCorner(Renderer renderer, out Vector3 corner)
        {
            corner = Vector3.zero;
            if (!(renderer is SpriteRenderer r) || !Swaps.TryGetValue(r, out var sw) || r.sprite != sw.Pixel)
            {
                return false;
            }
            // A flip mirrors the picture around the sprite's origin: the grid then starts at the far edge.
            float x = r.flipX ? -sw.Art.xMax : sw.Art.xMin;
            float y = r.flipY ? -sw.Art.yMax : sw.Art.yMin;
            corner = r.transform.TransformPoint(new Vector3(x, y, 0f));
            return true;
        }

        private static void RestoreAll()
        {
            foreach (var kv in Swaps)
            {
                if (kv.Key != null && kv.Key.sprite == kv.Value.Pixel)
                {
                    kv.Key.sprite = kv.Value.Original;
                }
            }
            Swaps.Clear();
            Waiting.Clear();
        }

        private static void FreeAll()
        {
            foreach (var made in Pictures.Values)
            {
                if (made.Sprite != null)
                {
                    Ours.Remove(made.Sprite);
                    Object.Destroy(made.Sprite.texture);
                    Object.Destroy(made.Sprite);
                }
            }
            Pictures.Clear();
            Pending.Clear();
            Uploads.Clear();
            Sheets.Clear();
            if (drawn > 0)
            {
                HollowPixelsMod.Instance.Log($"Scenery art: {drawn} pictures drawn ({handCount} by hand), {leftSoft} soft ones left alone");
            }
            drawn = leftSoft = handCount = 0;
        }

        /// <summary>New room: drop objects, pictures and read atlases that are gone or idle.</summary>
        private static void Forget()
        {
            var gone = new List<SpriteRenderer>();
            foreach (var r in Swaps.Keys)
            {
                if (r == null)
                {
                    gone.Add(r);
                }
            }
            foreach (var r in gone)
            {
                Swaps.Remove(r);
            }
            var dead = new List<string>();
            foreach (var kv in Pictures)
            {
                if (kv.Value.Original == null)
                {
                    if (kv.Value.Sprite != null)
                    {
                        Ours.Remove(kv.Value.Sprite);
                        Object.Destroy(kv.Value.Sprite.texture);
                        Object.Destroy(kv.Value.Sprite);
                    }
                    dead.Add(kv.Key);
                }
            }
            foreach (var k in dead)
            {
                Pictures.Remove(k);
            }
            var idle = new List<Texture2D>();
            foreach (var kv in Sheets)
            {
                if (kv.Key == null || (!kv.Value.Reading && kv.Value.Waiting.Count == 0))
                {
                    idle.Add(kv.Key);
                }
            }
            foreach (var t in idle)
            {
                Sheets.Remove(t); // the read pixels are big: keep them only while a room is being drawn
            }
            if (drawn > 0)
            {
                HollowPixelsMod.Instance.Log($"Scenery art so far: {drawn} pictures ({handCount} by hand), {leftSoft} soft ones left alone, {Pictures.Count} kept");
            }
        }
    }
}
