using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using UnityEngine.Rendering;

namespace HollowPixels
{
    /// <summary>
    /// UI pictures the prepared UI art (UiArtSwapper) does not cover, because they were not on screen
    /// when the layout was dumped: the big illustration of an ability pickup ("Mothwing Cloak"),
    /// one-off prompts and similar. Twice a second the HUD camera's visible renderers are checked; a
    /// texture shown finer than the UI pixel size is redrawn in place as blocks of its dominant colour
    /// (the same rule as the character art), one block per UI pixel on screen. The original is kept
    /// and copied back when the UI pixels are turned off or change size.
    /// </summary>
    internal static class HudExtraArt
    {
        private const float ScanEvery = 0.5f;
        private const float MaxSoftShare = 0.85f;   // nearly all see-through (vignettes, fog): left alone

        private sealed class Entry
        {
            public Texture2D Texture, Backup;
            public int Block;          // texels per block now shown (0 = original)
            public int Wanted;
            public bool Busy;
            public string Where;
        }

        private sealed class Done
        {
            public Entry Entry;
            public int Block;
            public Color32[] Pixels;   // null: leave as is (soft art)
            public string Note;
        }

        private static readonly Dictionary<Texture2D, Entry> Entries = new Dictionary<Texture2D, Entry>();
        private static readonly Queue<Done> Finished = new Queue<Done>();
        private static readonly HashSet<Texture2D> Skipped = new HashSet<Texture2D>();
        private static float nextScan;
        private static int lastUi = -1;

        public static void Update()
        {
            Upload();
            if (Time.unscaledTime < nextScan)
            {
                return;
            }
            nextScan = Time.unscaledTime + ScanEvery;
            int ui = HollowPixelsMod.UiBlock();
            if (ui != lastUi)
            {
                lastUi = ui;
                Skipped.Clear();
                foreach (var e in Entries.Values) e.Wanted = 0;
            }
            if (ui <= 0)
            {
                RestoreAll();
                return;
            }
            var cams = GameCameras.instance;
            var cam = cams != null ? cams.hudCamera : null;
            if (cam == null)
            {
                return;
            }
            foreach (var r in cam.GetComponentsInChildren<Renderer>(false))
            {
                try
                {
                    Consider(cam, r, ui);
                }
                catch (System.Exception e)
                {
                    HollowPixelsMod.Instance.LogError("HUD extra art: " + e.Message);
                }
            }
        }

        private static void Consider(Camera cam, Renderer r, int ui)
        {
            if (!r.enabled || !r.isVisible || r.GetComponent<TMPro.TMP_Text>() != null || r is ParticleSystemRenderer)
            {
                return;
            }
            var mat = r.sharedMaterial;
            var tex = mat != null ? mat.mainTexture as Texture2D : null;
            if (tex == null || Skipped.Contains(tex) || UiArtSwapper.Handles(tex) || tex.width < 16 || tex.height < 16)
            {
                return;
            }
            string tn = tex.name ?? "";
            if (tn.Contains("SDF") || tn.Contains("Font") || tn.StartsWith("HollowPixels"))
            {
                return;
            }
            // How many screen pixels one texel covers here (area based, so atlas rotation doesn't matter).
            if (!UvExtent(r, out Vector2 uvMin, out Vector2 uvMax))
            {
                return;
            }
            float tw = (uvMax.x - uvMin.x) * tex.width, th = (uvMax.y - uvMin.y) * tex.height;
            var b = r.bounds;
            Vector3 p0 = cam.WorldToScreenPoint(b.min), p1 = cam.WorldToScreenPoint(b.max);
            float sw = Mathf.Abs(p1.x - p0.x), sh = Mathf.Abs(p1.y - p0.y);
            if (tw < 4 || th < 4 || sw < 4 || sh < 4)
            {
                return;
            }
            float pxPerTexel = Mathf.Sqrt(sw * sh / (tw * th));
            int block = Mathf.RoundToInt(ui / pxPerTexel);
            if (block < 2)
            {
                return;     // already as coarse as the UI pixels
            }
            if (!Entries.TryGetValue(tex, out var e))
            {
                e = new Entry { Texture = tex, Where = PathOf(r.transform) };
                Entries[tex] = e;
            }
            if (e.Busy || e.Block == block || e.Wanted == block)
            {
                return;
            }
            e.Wanted = block;
            e.Busy = true;
            Read(e, block);
        }

        private static bool UvExtent(Renderer r, out Vector2 min, out Vector2 max)
        {
            Vector2[] uv = null;
            if (r is SpriteRenderer sr && sr.sprite != null)
            {
                uv = sr.sprite.uv;
            }
            else
            {
                var mf = r.GetComponent<MeshFilter>();
                if (mf != null && mf.sharedMesh != null) uv = mf.sharedMesh.uv;
            }
            min = new Vector2(float.MaxValue, float.MaxValue);
            max = new Vector2(float.MinValue, float.MinValue);
            if (uv == null || uv.Length == 0)
            {
                return false;
            }
            foreach (var u in uv)
            {
                min = Vector2.Min(min, u);
                max = Vector2.Max(max, u);
            }
            return max.x > min.x && max.y > min.y;
        }

        private static void Read(Entry e, int block)
        {
            var src = e.Backup != null ? (Texture)e.Backup : e.Texture;
            int w = e.Texture.width, h = e.Texture.height;
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
            Graphics.Blit(src, rt);
            AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBA32, request =>
            {
                RenderTexture.ReleaseTemporary(rt);
                if (request.hasError)
                {
                    e.Busy = false;
                    return;
                }
                var px = request.GetData<Color32>().ToArray();
                ThreadPool.QueueUserWorkItem(_ => Draw(e, block, px, w, h));
            });
        }

        /// <summary>Worker thread: blocks of the dominant colour, aligned to the texture's origin.</summary>
        private static void Draw(Entry e, int block, Color32[] px, int w, int h)
        {
            var done = new Done { Entry = e, Block = block };
            try
            {
                var outPx = new Color32[px.Length];
                var samples = new Color[block * block];
                var weights = new float[block * block];
                int lit = 0, soft = 0;
                for (int by = 0; by < h; by += block)
                {
                    for (int bx = 0; bx < w; bx += block)
                    {
                        int n = 0;
                        for (int y = by; y < Mathf.Min(by + block, h); y++)
                            for (int x = bx; x < Mathf.Min(bx + block, w); x++)
                                samples[n++] = px[y * w + x];
                        for (int i = n; i < samples.Length; i++) samples[i] = new Color(0, 0, 0, 0);
                        var c = CharacterArt.Dominant(samples, weights);
                        if (c.a > 0) { lit++; if (c.a < 250) soft++; }
                        for (int y = by; y < Mathf.Min(by + block, h); y++)
                            for (int x = bx; x < Mathf.Min(bx + block, w); x++)
                                outPx[y * w + x] = c;
                    }
                }
                if (lit == 0 || soft > MaxSoftShare * lit)
                {
                    done.Note = $"mostly see-through ({soft}/{lit} soft blocks), left as is";
                }
                else
                {
                    done.Pixels = outPx;
                }
            }
            catch (System.Exception ex)
            {
                done.Note = "failed: " + ex.Message;
            }
            lock (Finished) Finished.Enqueue(done);
        }

        private static void Upload()
        {
            while (true)
            {
                Done d;
                lock (Finished)
                {
                    if (Finished.Count == 0) return;
                    d = Finished.Dequeue();
                }
                var e = d.Entry;
                e.Busy = false;
                if (e.Texture == null || e.Wanted != d.Block)
                {
                    continue;
                }
                if (d.Pixels == null)
                {
                    Skipped.Add(e.Texture);
                    HollowPixelsMod.Instance.Log($"HUD extra art: {e.Texture.name} ({e.Where}) {d.Note}");
                    continue;
                }
                try
                {
                    var tex = e.Texture;
                    if (e.Backup == null)
                    {
                        e.Backup = new Texture2D(tex.width, tex.height, tex.format, tex.mipmapCount > 1) { name = tex.name + " (original)" };
                        Graphics.CopyTexture(tex, e.Backup);
                    }
                    var art = Encode(d.Pixels, tex);
                    int mips = Mathf.Min(art.mipmapCount, tex.mipmapCount);
                    for (int m = 0; m < mips; m++) Graphics.CopyTexture(art, 0, m, tex, 0, m);
                    Object.Destroy(art);
                    tex.filterMode = FilterMode.Point;
                    e.Block = d.Block;
                    HollowPixelsMod.Instance.Log($"HUD extra art: {tex.name} {tex.width}x{tex.height} ({e.Where}) redrawn in {d.Block}-texel blocks");
                }
                catch (System.Exception ex)
                {
                    Skipped.Add(e.Texture);
                    HollowPixelsMod.Instance.LogError($"HUD extra art {e.Texture.name}: {ex.Message}");
                }
            }
        }

        /// <summary>The picture in the game texture's own format (compressed like it), mipmaps included.</summary>
        private static Texture2D Encode(Color32[] px, Texture2D target)
        {
            bool mips = target.mipmapCount > 1;
            var t = new Texture2D(target.width, target.height, TextureFormat.RGBA32, mips);
            t.SetPixels32(px);
            t.Apply(mips);
            if (target.format == TextureFormat.DXT5 || target.format == TextureFormat.DXT1)
            {
                t.Compress(true);
            }
            else if (target.format != TextureFormat.RGBA32)
            {
                var exact = new Texture2D(target.width, target.height, target.format, mips);
                exact.SetPixels32(t.GetPixels32());
                exact.Apply(mips);
                Object.Destroy(t);
                t = exact;
            }
            if (t.format != target.format)
            {
                Object.Destroy(t);
                throw new System.Exception($"format {target.format} not supported");
            }
            return t;
        }

        private static void RestoreAll()
        {
            foreach (var e in Entries.Values)
            {
                if (e.Texture != null && e.Backup != null && e.Block != 0)
                {
                    Graphics.CopyTexture(e.Backup, e.Texture);
                    e.Block = 0;
                }
                e.Wanted = 0;
            }
        }

        private static string PathOf(Transform t)
        {
            var parts = new List<string>();
            for (var x = t; x != null && parts.Count < 4; x = x.parent) parts.Insert(0, x.name);
            return string.Join("/", parts.ToArray());
        }
    }
}
