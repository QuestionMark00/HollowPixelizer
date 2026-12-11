using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace HollowPixels
{
    /// <summary>
    /// The round light glows in the scenery (lamps, light shafts' halos, glowing bubbles) are soft
    /// gradient sprites, so after pixelation they still look like blurry photos. Pixel art draws such
    /// light as a few hard-edged rings. This finds glow sprites (soft, round-ish, fading to nothing at
    /// the edge, bright) and gives each glowing object a redrawn sprite: one texel per big pixel it
    /// covers on screen, with its light in a few hard steps.
    ///
    /// Every object keeps its own copy (the same glow is used at many sizes and depths); turning the
    /// option off puts the original sprites back.
    /// </summary>
    internal static class GlowArt
    {
        private const float ScanEvery = 0.5f;
        private const float BudgetMs = 6f;      // texture reading per scan; the rest waits for the next one
        private const int Probe = 40;           // glow test runs on the sprite shrunk to this size
        private const float MinBlocks = 4f;     // smaller glows are already dots
        private const int MaxArt = 256;
        private const int Steps = 4;            // light levels of a pixel glow

        private sealed class Kind
        {
            public bool Glow;
            public string Why;
        }

        private sealed class Swap
        {
            public Sprite Original;
            public Sprite Pixel;    // null = not a glow / left alone
            public string Note;
        }

        private static readonly Dictionary<Sprite, Kind> Kinds = new Dictionary<Sprite, Kind>();
        private static readonly Dictionary<SpriteRenderer, Swap> Swaps = new Dictionary<SpriteRenderer, Swap>();
        private static readonly Dictionary<string, Sprite> Made = new Dictionary<string, Sprite>();
        private static readonly HashSet<Sprite> Ours = new HashSet<Sprite>();
        private static readonly Dictionary<Texture2D, Color32[]> Pixels = new Dictionary<Texture2D, Color32[]>();
        private static int lastBlock = -1;
        private static int lastEpoch = -1;
        private static float nextScan;

        private static int WantedBlock()
        {
            var s = HollowPixelsMod.Settings;
            return s.Enabled && s.PixelGlows && s.BlockSize > 1 ? s.BlockSize : 0;
        }

        public static void Update(Camera cam)
        {
            int block = WantedBlock();
            if (block != lastBlock)
            {
                RestoreAll();
                lastBlock = block;
                nextScan = 0f;
            }
            if (block == 0 || cam == null || Time.unscaledTime < nextScan)
            {
                return;
            }
            nextScan = Time.unscaledTime + ScanEvery;
            if (lastEpoch != PixelFilter.HistoryEpoch)
            {
                lastEpoch = PixelFilter.HistoryEpoch;
                Forget();
            }
            Scan(cam, block, null, null);
        }

        private static void Scan(Camera cam, int block, StringBuilder report, string sampleDir)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            float screenH = cam.pixelHeight;
            float tanHalf = Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
            bool apply = WantedBlock() > 0;
            int samples = 0;
            bool finished = true;
            foreach (var r in Object.FindObjectsOfType<SpriteRenderer>())
            {
                if (report == null && watch.Elapsed.TotalMilliseconds > BudgetMs)
                {
                    nextScan = 0f; // more to look at: carry on next frame
                    finished = false;
                    break;
                }
                if (!r.enabled || !r.gameObject.activeInHierarchy || (cam.cullingMask & (1 << r.gameObject.layer)) == 0)
                {
                    continue;
                }
                var sprite = r.sprite;
                if (sprite == null)
                {
                    continue;
                }
                if (Swaps.TryGetValue(r, out var swap))
                {
                    if (sprite == swap.Pixel || (swap.Pixel == null && sprite == swap.Original))
                    {
                        if (report != null && swap.Pixel != null)
                        {
                            report.AppendLine($"{Path(r.transform)}  {swap.Note}");
                        }
                        continue;
                    }
                    Swaps.Remove(r); // the game changed the sprite: look again
                }
                if (Ours.Contains(sprite))
                {
                    continue;
                }
                var kind = KindOf(sprite, r.sharedMaterial);
                if (kind == null)
                {
                    continue;
                }
                if (!kind.Glow)
                {
                    Swaps[r] = new Swap { Original = sprite };
                    continue;
                }
                float dist = Mathf.Abs(r.bounds.center.z - cam.transform.position.z);
                if (dist < 0.1f)
                {
                    continue;
                }
                float pxPerUnit = screenH / (2f * dist * tanHalf);
                Vector3 size = r.bounds.size;
                float wBlocks = size.x * pxPerUnit / block;
                float hBlocks = size.y * pxPerUnit / block;
                string what = $"{Path(r.transform)}  sprite={sprite.name}  shader={(r.sharedMaterial != null ? r.sharedMaterial.shader.name : "?")}  {wBlocks:0}x{hBlocks:0} big px  ({kind.Why})";
                if (Mathf.Max(wBlocks, hBlocks) < MinBlocks)
                {
                    Swaps[r] = new Swap { Original = sprite };
                    report?.AppendLine(what + "  small: left alone");
                    continue;
                }
                // Lights wider than half the screen (the Knight's own light, room haze) are the
                // room's lighting, not a glow: rings that size read as a target, not as light.
                if (Mathf.Max(wBlocks, hBlocks) > screenH / block / 2f)
                {
                    Swaps[r] = new Swap { Original = sprite };
                    report?.AppendLine(what + "  room light: left alone");
                    continue;
                }
                if (!apply)
                {
                    report?.AppendLine(what + "  (off)");
                    continue;
                }
                bool additive = IsAdditive(r.sharedMaterial);
                var pixel = PixelSprite(sprite, wBlocks, hBlocks, additive);
                if (pixel != null && sampleDir != null && samples < 8)
                {
                    SaveSample(sprite, pixel, sampleDir);
                    samples++;
                }
                swap = new Swap { Original = sprite, Pixel = pixel, Note = what + (pixel != null ? $"  -> {pixel.texture.width}x{pixel.texture.height}" : "  could not draw") };
                Swaps[r] = swap;
                if (pixel != null)
                {
                    r.sprite = pixel;
                }
                report?.AppendLine(swap.Note);
            }
            if (finished)
            {
                Pixels.Clear(); // read textures are kept only until a whole pass is done
            }
        }

        /// <summary>Glow or not (cached per sprite); null if the texture can't be looked at.</summary>
        private static Kind KindOf(Sprite sprite, Material mat)
        {
            if (Kinds.TryGetValue(sprite, out var kind))
            {
                return kind;
            }
            var tex = sprite.texture;
            // Only sprites named like light are looked at: reading every scenery atlas would stall
            // the game on each new room, and blurry scenery must not be mistaken for light.
            if (!LightName(sprite.name))
            {
                kind = new Kind { Glow = false, Why = "name" };
                Kinds[sprite] = kind;
                return kind;
            }
            if (tex == null)
            {
                kind = new Kind { Glow = false, Why = "no texture" };
                Kinds[sprite] = kind;
                return kind;
            }
            var probe = Shrink(sprite, Probe, Probe);
            if (probe == null)
            {
                return null;
            }
            kind = Classify(probe, Probe, Probe, IsAdditive(mat));
            Kinds[sprite] = kind;
            return kind;
        }

        private static readonly string[] LightWords = { "light", "glow", "haze", "flare", "shine", "bloom", "lamp" };

        public static bool IsOurs(Sprite s) => s != null && Ours.Contains(s);

        internal static bool LightName(string name)
        {
            string n = name.ToLowerInvariant();
            foreach (var w in LightWords)
            {
                if (n.Contains(w))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// A glow: bright, fades to nothing at the border, mostly gradient (few hard edges), and its
        /// light is gathered in the middle rather than spread across the picture.
        /// </summary>
        private static Kind Classify(float[][] p, int w, int h, bool additive)
        {
            float[] v = Value(p, additive);
            float peak = 0f;
            for (int i = 0; i < v.Length; i++)
            {
                peak = Mathf.Max(peak, v[i]);
            }
            if (peak < 0.08f)
            {
                return new Kind { Why = "faint" };
            }
            // Border: the outer ring should be (nearly) empty.
            float border = 0f;
            int nb = 0;
            for (int x = 0; x < w; x++)
            {
                border += v[x] + v[(h - 1) * w + x];
                nb += 2;
            }
            for (int y = 1; y < h - 1; y++)
            {
                border += v[y * w] + v[y * w + w - 1];
                nb += 2;
            }
            border /= nb * peak;
            // Gradient share and edge steepness.
            int lit = 0, mid = 0;
            int ns = 0;
            float cx = 0f, cy = 0f, sum = 0f;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    float t = v[y * w + x] / peak;
                    if (t > 0.03f)
                    {
                        lit++;
                        if (t < 0.75f)
                        {
                            mid++;
                        }
                    }
                    if (x + 1 < w)
                    {
                        float d = Mathf.Abs(v[y * w + x + 1] - v[y * w + x]) / peak;
                        if (d > 0.18f)
                        {
                            ns++;
                        }
                    }
                    cx += x * t;
                    cy += y * t;
                    sum += t;
                }
            }
            float midShare = lit > 0 ? (float)mid / lit : 0f;
            float edgeShare = lit > 0 ? (float)ns / lit : 1f;
            // Light gathered in the middle: brightness near the light's centre vs. its average.
            cx /= sum;
            cy /= sum;
            float centre = v[Mathf.Clamp(Mathf.RoundToInt(cy), 0, h - 1) * w + Mathf.Clamp(Mathf.RoundToInt(cx), 0, w - 1)] / peak;
            // Colour: a glow is light, not a dark smudge.
            float lr = 0, lg = 0, lb = 0, la = 0;
            for (int i = 0; i < w * h; i++)
            {
                lr += p[0][i]; lg += p[1][i]; lb += p[2][i]; la += p[3][i];
            }
            float luma = la > 0f ? (0.299f * lr + 0.587f * lg + 0.114f * lb) / la : 0f;
            string why = $"border {border:0.00} gradient {midShare:0.00} edges {edgeShare:0.00} centre {centre:0.00} luma {luma:0.00}";
            bool glow = border < 0.06f && midShare > 0.55f && edgeShare < 0.04f && centre > 0.6f && (additive || luma > 0.4f);
            return new Kind { Glow = glow, Why = why };
        }

        private static float[] Value(float[][] p, bool additive)
        {
            int n = p[3].Length;
            var v = new float[n];
            for (int i = 0; i < n; i++)
            {
                v[i] = additive ? Mathf.Max(p[0][i], Mathf.Max(p[1][i], p[2][i])) : p[3][i];
            }
            return v;
        }

        /// <summary>The sprite's own box (its mesh's extent, local units).</summary>
        private static Rect LocalBox(Sprite sprite)
        {
            var verts = sprite.vertices;
            Vector2 min = verts[0], max = verts[0];
            foreach (var v in verts)
            {
                min = Vector2.Min(min, v);
                max = Vector2.Max(max, v);
            }
            return Rect.MinMaxRect(min.x, min.y, max.x, max.y);
        }

        /// <summary>
        /// The sprite's picture box-averaged to w x h over its LocalBox: premultiplied r, g, b and alpha.
        /// Sampled through the sprite's own triangles, so tightly packed (and rotated) atlas sprites work
        /// and neighbours in the atlas never leak in.
        /// </summary>
        private static float[][] Shrink(Sprite sprite, int w, int h)
        {
            var tex = sprite.texture;
            if (!Pixels.TryGetValue(tex, out var src))
            {
                src = Read(tex);
                if (src == null)
                {
                    return null;
                }
                Pixels[tex] = src;
            }
            int tw = tex.width, th = tex.height;
            Rect box = LocalBox(sprite);
            if (box.width <= 0f || box.height <= 0f)
            {
                return null;
            }
            float srcPerTexel = box.width * sprite.pixelsPerUnit / w;
            int ss = Mathf.Clamp(Mathf.CeilToInt(srcPerTexel), 1, 4);
            int gw = w * ss, gh = h * ss;
            var o = new[] { new float[w * h], new float[w * h], new float[w * h], new float[w * h] };
            var hit = new bool[gw * gh];
            var verts = sprite.vertices;
            var uvs = sprite.uv;
            var tris = sprite.triangles;
            float kx = gw / box.width, ky = gh / box.height;
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int i0 = tris[t], i1 = tris[t + 1], i2 = tris[t + 2];
                Vector2 a = new Vector2((verts[i0].x - box.xMin) * kx, (verts[i0].y - box.yMin) * ky);
                Vector2 b = new Vector2((verts[i1].x - box.xMin) * kx, (verts[i1].y - box.yMin) * ky);
                Vector2 c = new Vector2((verts[i2].x - box.xMin) * kx, (verts[i2].y - box.yMin) * ky);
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
                        if (hit[gy * gw + gx])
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
                        hit[gy * gw + gx] = true;
                        Vector2 uv = uvs[i0] * l0 + uvs[i1] * l1 + uvs[i2] * l2;
                        int sx = Mathf.Clamp((int)(uv.x * tw), 0, tw - 1);
                        int sy = Mathf.Clamp((int)(uv.y * th), 0, th - 1);
                        var col = src[sy * tw + sx];
                        float ca = col.a / 255f;
                        int i = (gy / ss) * w + gx / ss;
                        o[0][i] += col.r / 255f * ca;
                        o[1][i] += col.g / 255f * ca;
                        o[2][i] += col.b / 255f * ca;
                        o[3][i] += ca;
                    }
                }
            }
            float k = 1f / (ss * ss);
            for (int ch = 0; ch < 4; ch++)
            {
                for (int i = 0; i < w * h; i++)
                {
                    o[ch][i] *= k;
                }
            }
            return o;
        }

        /// <summary>The glow redrawn at one texel per big pixel with its light in Steps hard levels.</summary>
        private static Sprite PixelSprite(Sprite sprite, float wBlocks, float hBlocks, bool additive)
        {
            Rect box = LocalBox(sprite);
            float aspect = box.height / Mathf.Max(1e-5f, box.width);
            // The art grid follows the glow's size on screen (objects are often stretched), so its
            // texels come out square big pixels.
            int w = Mathf.Clamp(Mathf.RoundToInt(wBlocks), 2, MaxArt);
            int h = Mathf.Clamp(Mathf.RoundToInt(hBlocks), 2, MaxArt);
            string key = $"{sprite.GetInstanceID()}_{w}x{h}";
            if (Made.TryGetValue(key, out var made) && made != null)
            {
                return made;
            }
            var p = Shrink(sprite, w, h);
            if (p == null)
            {
                return null;
            }
            float[] v = Value(p, additive);
            float peak = 0f;
            for (int i = 0; i < v.Length; i++)
            {
                peak = Mathf.Max(peak, v[i]);
            }
            var px = new Color32[w * h];
            for (int i = 0; i < v.Length; i++)
            {
                float t = peak > 0f ? v[i] / peak : 0f;
                // Steps on a square-root curve (the dim outskirts get rings too), nothing below the first.
                // Rounded a little down, so the outskirts never come out brighter than the soft glow.
                float q = Mathf.Floor(Mathf.Sqrt(t) * Steps + 0.3f) / Steps;
                q *= q;
                if (q <= 0f)
                {
                    continue;
                }
                float level = q * peak;
                if (additive)
                {
                    float s = v[i] > 1e-5f ? level / v[i] : 0f;
                    px[i] = new Color32(To8(p[0][i] * s), To8(p[1][i] * s), To8(p[2][i] * s), 255);
                }
                else
                {
                    float a = p[3][i] > 1e-5f ? p[3][i] : 1f;
                    px[i] = new Color32(To8(p[0][i] / a), To8(p[1][i] / a), To8(p[2][i] / a), To8(level));
                }
            }
            // A sprite's texels are square in its own space, but the art grid may not be (stretched
            // objects). Paint the art onto a finer texture of the sprite's own shape; each art texel
            // covers a whole number of its texels to within a quarter.
            const int Fine = 4;
            int tw = Mathf.Min(1024, w * Fine);
            int th = Mathf.Clamp(Mathf.RoundToInt(tw * aspect), 1, 2048);
            var fine = new Color32[tw * th];
            for (int y = 0; y < th; y++)
            {
                int ay = Mathf.Min(h - 1, y * h / th);
                for (int x = 0; x < tw; x++)
                {
                    fine[y * tw + x] = px[ay * w + Mathf.Min(w - 1, x * w / tw)];
                }
            }
            var tex = new Texture2D(tw, th, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                name = sprite.name + " (pixel glow)",
            };
            tex.SetPixels32(fine);
            tex.Apply(false, false);
            // Same size and pivot as the original: tw texels span the original's width.
            Vector2 pivot = new Vector2(-box.xMin / box.width, -box.yMin / box.height);
            float ppu = tw / box.width;
            var pixel = Sprite.Create(tex, new Rect(0, 0, tw, th), pivot, ppu, 0, SpriteMeshType.FullRect);
            pixel.name = sprite.name + " (pixel glow)";
            Made[key] = pixel;
            Ours.Add(pixel);
            return pixel;
        }

        private static void SaveSample(Sprite sprite, Sprite pixel, string sampleDir)
        {
            Rect box = LocalBox(sprite);
            Directory.CreateDirectory(sampleDir);
            File.WriteAllBytes(System.IO.Path.Combine(sampleDir, Safe(sprite.name) + "_pixel.png"), pixel.texture.EncodeToPNG());
            int ow = Mathf.Clamp(Mathf.FloorToInt(box.width * sprite.pixelsPerUnit), 2, 256);
            int oh = Mathf.Clamp(Mathf.RoundToInt(ow * box.height / box.width), 2, 256);
            var orig = Shrink(sprite, ow, oh);
            if (orig == null)
            {
                return;
            }
            var ot = new Texture2D(ow, oh, TextureFormat.RGBA32, false);
            var op = new Color32[ow * oh];
            for (int i = 0; i < op.Length; i++)
            {
                float a = orig[3][i] > 1e-5f ? orig[3][i] : 1f;
                op[i] = new Color32(To8(orig[0][i] / a), To8(orig[1][i] / a), To8(orig[2][i] / a), To8(orig[3][i]));
            }
            ot.SetPixels32(op);
            ot.Apply(false);
            File.WriteAllBytes(System.IO.Path.Combine(sampleDir, Safe(sprite.name) + "_orig.png"), ot.EncodeToPNG());
            Object.Destroy(ot);
        }

        private static string Safe(string s)
        {
            foreach (char c in System.IO.Path.GetInvalidFileNameChars())
            {
                s = s.Replace(c, '_');
            }
            return s;
        }

        private static bool IsAdditive(Material mat)
        {
            if (mat == null)
            {
                return false;
            }
            if (mat.shader.name.IndexOf("Add", System.StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            return mat.HasProperty("_DstBlend") && mat.GetInt("_DstBlend") == (int)UnityEngine.Rendering.BlendMode.One;
        }

        private static byte To8(float v) => (byte)Mathf.Clamp(Mathf.RoundToInt(v * 255f), 0, 255);

        private static Color32[] Read(Texture2D tex)
        {
            int w = tex.width, h = tex.height;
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
                HollowPixelsMod.Instance.LogError("Glow art: could not read " + tex.name + ": " + e.Message);
                return null;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        private static void RestoreAll()
        {
            foreach (var kv in Swaps)
            {
                if (kv.Key != null && kv.Value.Pixel != null && kv.Key.sprite == kv.Value.Pixel)
                {
                    kv.Key.sprite = kv.Value.Original;
                }
            }
            Swaps.Clear(); // drawn sprites stay cached for an instant switch back
        }

        /// <summary>New room: drop what belonged to objects that are gone.</summary>
        private static void Forget()
        {
            var gone = new List<SpriteRenderer>();
            foreach (var kv in Swaps)
            {
                if (kv.Key == null)
                {
                    gone.Add(kv.Key);
                }
            }
            foreach (var r in gone)
            {
                Swaps.Remove(r);
            }
            var deadKinds = new List<Sprite>();
            foreach (var kv in Kinds)
            {
                if (kv.Key == null)
                {
                    deadKinds.Add(kv.Key);
                }
            }
            foreach (var s in deadKinds)
            {
                Kinds.Remove(s);
            }
            // Drawn glows whose original sprite is gone: free them.
            var used = new HashSet<Sprite>();
            foreach (var sw in Swaps.Values)
            {
                if (sw.Pixel != null)
                {
                    used.Add(sw.Pixel);
                }
            }
            var dead = new List<string>();
            foreach (var kv in Made)
            {
                if (kv.Value != null && !used.Contains(kv.Value))
                {
                    Ours.Remove(kv.Value);
                    Object.Destroy(kv.Value.texture);
                    Object.Destroy(kv.Value);
                    dead.Add(kv.Key);
                }
                else if (kv.Value == null)
                {
                    dead.Add(kv.Key);
                }
            }
            foreach (var k in dead)
            {
                Made.Remove(k);
            }
        }

        /// <summary>Dev (Ctrl+Shift+6): lists the glows on screen and saves a few before/after pictures.</summary>
        public static void Report(Camera cam)
        {
            if (cam == null)
            {
                return;
            }
            string dir = System.IO.Path.Combine(HudDumper.ModDir, "Glows");
            var sb = new StringBuilder();
            sb.AppendLine($"Glows at x{HollowPixelsMod.Settings.BlockSize}, pixel glows {(WantedBlock() > 0 ? "on" : "off")}");
            // Look at everything again so the samples get written.
            RestoreAll();
            Scan(cam, Mathf.Max(2, HollowPixelsMod.Settings.BlockSize), sb, dir);
            // Also list the soft sprites that were judged not to be glows, to tune the test.
            sb.AppendLine("-- not glows (largest 40 on screen) --");
            var rest = new List<KeyValuePair<float, string>>();
            foreach (var r in Object.FindObjectsOfType<SpriteRenderer>())
            {
                if (r.sprite != null && r.isVisible && Kinds.TryGetValue(r.sprite, out var k) && !k.Glow)
                {
                    float area = r.bounds.size.x * r.bounds.size.y;
                    rest.Add(new KeyValuePair<float, string>(area, $"{Path(r.transform)}  sprite={r.sprite.name}  ({k.Why})"));
                }
            }
            rest.Sort((a, b) => b.Key.CompareTo(a.Key));
            for (int i = 0; i < rest.Count && i < 40; i++)
            {
                sb.AppendLine(rest[i].Value);
            }
            Directory.CreateDirectory(dir);
            File.WriteAllText(System.IO.Path.Combine(dir, "glows.txt"), sb.ToString());
            HollowPixelsMod.Instance.Log("Glow report: " + dir);
        }

        private static string Path(Transform t)
        {
            string p = t.name;
            for (int i = 0; i < 2 && t.parent != null; i++)
            {
                t = t.parent;
                p = t.name + "/" + p;
            }
            return p;
        }
    }
}
