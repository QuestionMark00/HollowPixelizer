using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace HollowPixels
{
    /// <summary>
    /// Spores, dust, light motes and sparks are drawn with soft round textures, so after pixelation
    /// they show as blurry blobs. This gives each particle system a copy of its material with a small
    /// hard-edged texture made in game: the texture is shrunk to about as many texels as the particle
    /// covers big pixels on screen, every texel is either in (one flat colour) or out, and the
    /// particle is drawn at least one big pixel wide so tiny motes don't blink in and out.
    ///
    /// Systems that share a material are often drawn at very different sizes (far motes and near
    /// ones, background and foreground swarms), so each size gets its own copy and the game's own
    /// material is never changed. Big particles (fog, mist, smoke clouds) keep their soft look: a flat
    /// disc that size looks wrong. Turning the option off puts every original material and size back.
    /// </summary>
    internal static class ParticleArt
    {
        private const float ScanEvery = 1f;
        private const int MaxArt = 12;          // particles wider than this many big pixels stay soft
        private const float Threshold = 0.35f;  // a texel is "in" from this share of its tile's brightest texel
        private const string VariantTag = " (HollowPixels)";

        private sealed class Look
        {
            public Texture Original;
            public Texture2D Pixel;
            public Material Variant;   // copy of the system's material drawing Pixel; null = left soft
            public string Note;
        }

        /// <summary>What was done to one particle system, so it can be put back.</summary>
        private sealed class Swap
        {
            public Material Original;
            public Material Variant;
            public float MinSize;
            public string Note;
        }

        private static readonly Dictionary<string, Look> Looks = new Dictionary<string, Look>();
        private static readonly Dictionary<ParticleSystemRenderer, Swap> Swaps = new Dictionary<ParticleSystemRenderer, Swap>();
        private static readonly Dictionary<string, Texture2D> Made = new Dictionary<string, Texture2D>();
        private static ParticleSystem.Particle[] buffer = new ParticleSystem.Particle[128];
        private static int lastBlock = -1;
        private static int lastEpoch = -1;
        private static float nextScan;

        private static int WantedBlock()
        {
            var s = HollowPixelsMod.Settings;
            return s.Enabled && s.PixelParticles && s.BlockSize > 1 ? s.BlockSize : 0;
        }

        /// <summary>Called every frame by the driver.</summary>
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
            Scan(cam, block, null);
        }

        private static void Scan(Camera cam, int block, StringBuilder report)
        {
            float screenH = cam.pixelHeight;
            float tanHalf = Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
            bool apply = WantedBlock() > 0;
            foreach (var r in Object.FindObjectsOfType<ParticleSystemRenderer>())
            {
                if (!r.enabled || !r.gameObject.activeInHierarchy || (cam.cullingMask & (1 << r.gameObject.layer)) == 0)
                {
                    continue;
                }
                var ps = r.GetComponent<ParticleSystem>();
                if (ps == null)
                {
                    continue;
                }
                if (Swaps.TryGetValue(r, out var swap))
                {
                    report?.AppendLine($"{Path(r.transform)}  count={ps.particleCount}  {swap.Note}");
                    continue;
                }
                var mat = r.sharedMaterial;
                if (r.renderMode == ParticleSystemRenderMode.Mesh || r.renderMode == ParticleSystemRenderMode.None
                    || mat == null || !mat.HasProperty("_MainTex") || mat.name.EndsWith(VariantTag))
                {
                    continue;
                }
                float blocks = SizeInBlocks(ps, r, cam, screenH, tanHalf, block);
                string what = $"{Path(r.transform)}  shader={mat.shader.name}  tex={(mat.mainTexture != null ? mat.mainTexture.name + " " + mat.mainTexture.width + "x" + mat.mainTexture.height : "?")}"
                    + $"  size={blocks:0.0} big px  count={ps.particleCount}";
                if (!apply || blocks <= 0f)
                {
                    report?.AppendLine(what + (apply ? "  (nothing alive to measure yet)" : "  (off)"));
                    continue; // nothing alive to measure yet: try on the next scan
                }
                var look = LookFor(ps, mat, blocks);
                swap = new Swap { Original = mat, Variant = look.Variant, MinSize = r.minParticleSize, Note = look.Note };
                Swaps[r] = swap;
                if (look.Variant != null)
                {
                    r.sharedMaterial = look.Variant;
                    // Draw every particle at least one big pixel wide so tiny motes don't blink.
                    r.minParticleSize = Mathf.Max(swap.MinSize, block / screenH);
                }
                report?.AppendLine(what + "  " + look.Note);
            }
        }

        private static Look LookFor(ParticleSystem ps, Material mat, float blocks)
        {
            var tex = mat.mainTexture;
            if (tex == null)
            {
                return new Look { Note = "no texture" };
            }
            if (blocks > MaxArt)
            {
                return new Look { Original = tex, Note = "big: left soft" };
            }
            int tx = 1, ty = 1;
            var sheet = ps.textureSheetAnimation;
            if (sheet.enabled)
            {
                if (sheet.mode != ParticleSystemAnimationMode.Grid)
                {
                    return new Look { Original = tex, Note = "sprite sheet: left soft" };
                }
                tx = Mathf.Max(1, sheet.numTilesX);
                ty = Mathf.Max(1, sheet.numTilesY);
            }
            int art = Mathf.Clamp(Mathf.RoundToInt(blocks), 1, MaxArt);
            bool additive = IsAdditive(mat);
            string texKey = $"{tex.GetInstanceID()}_{art}_{tx}x{ty}_{(additive ? 'a' : 'b')}";
            string key = mat.GetInstanceID() + "_" + texKey;
            if (Looks.TryGetValue(key, out var look) && look.Variant != null && look.Pixel != null)
            {
                return look;
            }
            if (!Made.TryGetValue(texKey, out var pixel) || pixel == null)
            {
                pixel = Draw(tex, art, tx, ty, additive);
                if (pixel == null)
                {
                    return new Look { Original = tex, Note = "could not read texture" };
                }
                Made[texKey] = pixel;
            }
            var variant = new Material(mat) { name = mat.name + VariantTag, mainTexture = pixel };
            look = new Look
            {
                Original = tex,
                Pixel = pixel,
                Variant = variant,
                Note = $"pixel {art}x{art}{(tx * ty > 1 ? $" x{tx}x{ty} tiles" : "")} {(additive ? "additive" : "blended")}",
            };
            Looks[key] = look;
            return look;
        }

        /// <summary>How wide the system's particles show on screen, in big pixels (median of the live ones).</summary>
        private static float SizeInBlocks(ParticleSystem ps, ParticleSystemRenderer r, Camera cam, float screenH, float tanHalf, int block)
        {
            float dist = Mathf.Abs(r.bounds.center.z - cam.transform.position.z);
            if (dist < 0.1f)
            {
                return 0f;
            }
            var main = ps.main;
            float scale = main.scalingMode == ParticleSystemScalingMode.Hierarchy ? Mathf.Abs(ps.transform.lossyScale.x)
                : main.scalingMode == ParticleSystemScalingMode.Local ? Mathf.Abs(ps.transform.localScale.x) : 1f;
            if (buffer.Length < main.maxParticles && buffer.Length < 1024)
            {
                buffer = new ParticleSystem.Particle[Mathf.Min(1024, main.maxParticles)];
            }
            int n = ps.GetParticles(buffer);
            if (n <= 0)
            {
                return 0f;
            }
            var sizes = new List<float>(n);
            for (int i = 0; i < n; i++)
            {
                sizes.Add(buffer[i].GetCurrentSize(ps));
            }
            sizes.Sort();
            float size = sizes[n / 2];
            float pxPerUnit = screenH / (2f * dist * tanHalf);
            return size * scale * pxPerUnit / block;
        }

        private static bool IsAdditive(Material mat)
        {
            string name = mat.shader.name;
            if (name.IndexOf("Add", System.StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            return mat.HasProperty("_DstBlend") && mat.GetInt("_DstBlend") == (int)BlendMode.One;
        }

        /// <summary>
        /// Shrinks each tile to art x art texels and hardens it: texels at least Threshold of the tile's
        /// brightest are in, the rest are empty, and the in texels share one flat level.
        /// </summary>
        private static Texture2D Draw(Texture tex, int art, int tx, int ty, bool additive)
        {
            var src = Read(tex, out int sw, out int sh);
            if (src == null)
            {
                return null;
            }
            int w = art * tx, h = art * ty;
            // Box-average the source into w x h (premultiplied colour and alpha).
            var pr = new float[w * h];
            var pg = new float[w * h];
            var pb = new float[w * h];
            var pa = new float[w * h];
            for (int y = 0; y < h; y++)
            {
                int y0 = y * sh / h, y1 = Mathf.Max(y0 + 1, (y + 1) * sh / h);
                for (int x = 0; x < w; x++)
                {
                    int x0 = x * sw / w, x1 = Mathf.Max(x0 + 1, (x + 1) * sw / w);
                    float r = 0, g = 0, b = 0, a = 0;
                    for (int yy = y0; yy < y1; yy++)
                    {
                        for (int xx = x0; xx < x1; xx++)
                        {
                            var c = src[yy * sw + xx];
                            float ca = c.a / 255f;
                            r += c.r / 255f * ca;
                            g += c.g / 255f * ca;
                            b += c.b / 255f * ca;
                            a += ca;
                        }
                    }
                    float k = 1f / ((x1 - x0) * (y1 - y0));
                    int i = y * w + x;
                    pr[i] = r * k; pg[i] = g * k; pb[i] = b * k; pa[i] = a * k;
                }
            }

            var outPx = new Color32[w * h];
            for (int tyi = 0; tyi < ty; tyi++)
            {
                for (int txi = 0; txi < tx; txi++)
                {
                    // Brightness of a texel: light it adds (additive) or how much it covers (blended).
                    float peak = 0f, total = 0f, tr = 0, tg = 0, tb = 0;
                    for (int y = 0; y < art; y++)
                    {
                        for (int x = 0; x < art; x++)
                        {
                            int i = (tyi * art + y) * w + txi * art + x;
                            float v = additive ? Mathf.Max(pr[i], Mathf.Max(pg[i], pb[i])) : pa[i];
                            peak = Mathf.Max(peak, v);
                            total += v;
                            tr += pr[i]; tg += pg[i]; tb += pb[i];
                        }
                    }
                    if (peak < 1f / 255f)
                    {
                        continue;
                    }
                    int inside = 0;
                    for (int y = 0; y < art; y++)
                    {
                        for (int x = 0; x < art; x++)
                        {
                            int i = (tyi * art + y) * w + txi * art + x;
                            float v = additive ? Mathf.Max(pr[i], Mathf.Max(pg[i], pb[i])) : pa[i];
                            if (v >= Threshold * peak)
                            {
                                inside++;
                            }
                        }
                    }
                    // The tile's light spread over the in texels, but never much dimmer than its brightest
                    // texel: a mote one or two big pixels wide should read as a bright dot, not a grey one.
                    float level = Mathf.Clamp01(Mathf.Max(total / inside, 0.75f * peak));
                    for (int y = 0; y < art; y++)
                    {
                        for (int x = 0; x < art; x++)
                        {
                            int i = (tyi * art + y) * w + txi * art + x;
                            float v = additive ? Mathf.Max(pr[i], Mathf.Max(pg[i], pb[i])) : pa[i];
                            if (v < Threshold * peak)
                            {
                                continue;
                            }
                            if (additive)
                            {
                                // Flat colour of the tile at that level (alpha 1: the colour is the light).
                                float m = Mathf.Max(tr, Mathf.Max(tg, tb));
                                float s = m > 0f ? level / m : 0f;
                                outPx[i] = new Color32(To8(tr * s), To8(tg * s), To8(tb * s), 255);
                            }
                            else
                            {
                                // Keep each texel's own colour; only the edge is made hard.
                                float a = pa[i] > 1e-5f ? pa[i] : 1f;
                                outPx[i] = new Color32(To8(pr[i] / a), To8(pg[i] / a), To8(pb[i] / a), To8(level));
                            }
                        }
                    }
                }
            }
            var pixel = new Texture2D(w, h, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                name = tex.name + " (pixel " + art + ")",
            };
            pixel.SetPixels32(outPx);
            pixel.Apply(false, false);
            return pixel;
        }

        private static byte To8(float v) => (byte)Mathf.Clamp(Mathf.RoundToInt(v * 255f), 0, 255);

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
                HollowPixelsMod.Instance.LogError("Particle art: could not read " + tex.name + ": " + e.Message);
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
                var r = kv.Key;
                if (r != null && kv.Value.Variant != null && r.sharedMaterial == kv.Value.Variant)
                {
                    r.sharedMaterial = kv.Value.Original;
                    r.minParticleSize = kv.Value.MinSize;
                }
            }
            Swaps.Clear(); // material copies and textures stay cached for an instant switch back
        }

        /// <summary>New room: drop what belonged to objects that are gone.</summary>
        private static void Forget()
        {
            var gone = new List<ParticleSystemRenderer>();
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
            // Copies of materials and textures that belonged to unloaded scenery.
            var dead = new List<string>();
            foreach (var kv in Looks)
            {
                if (kv.Value.Original == null)
                {
                    if (kv.Value.Variant != null)
                    {
                        Object.Destroy(kv.Value.Variant);
                    }
                    dead.Add(kv.Key);
                }
            }
            foreach (var k in dead)
            {
                Looks.Remove(k);
            }
            var texDead = new List<string>();
            foreach (var kv in Made)
            {
                if (kv.Value == null)
                {
                    texDead.Add(kv.Key);
                }
            }
            foreach (var k in texDead)
            {
                Made.Remove(k);
            }
        }

        /// <summary>Dev (Ctrl+Shift+4): lists the particles on screen and what was done to each.</summary>
        public static void Report(Camera cam)
        {
            if (cam == null)
            {
                return;
            }
            var sb = new StringBuilder();
            sb.AppendLine($"Particles at x{HollowPixelsMod.Settings.BlockSize}, pixel particles {(WantedBlock() > 0 ? "on" : "off")}");
            Scan(cam, Mathf.Max(2, HollowPixelsMod.Settings.BlockSize), sb);
            string file = System.IO.Path.Combine(HudDumper.ModDir, "particles.txt");
            File.WriteAllText(file, sb.ToString());
            HollowPixelsMod.Instance.Log("Particle report: " + file);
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
