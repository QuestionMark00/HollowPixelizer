using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace HollowPixels
{
    /// <summary>
    /// The UI-art redraw of tools/ui_art_kit.py, in plain C# (no Unity types) so the game can make
    /// the art on the player's PC and a console test can compare it with the Python output.
    ///
    /// Every sprite of the UI atlases is shrunk so one art pixel covers &lt;size&gt; screen pixels at
    /// the size the game draws it (measured in game, HudDump/layout.json), its colours picked by
    /// the dominant-colour rule, then blown back up with hard edges into its place in the atlas.
    /// Images are RGBA bytes, top row first.
    /// </summary>
    internal static class UiArtCore
    {
        public static readonly int[] Sizes = { 2, 3, 4, 6, 8, 12 };

        // Unity sprite atlases worth redrawing (by name); others (world sprites) are left alone.
        public static readonly string[] UnityTextures =
        {
            "-UI-", "Map_Pieces", "Map_Wide", "Pause_fleurs", "-Menu-", "Buttons_Main", "Shop",
            "Stag_Map", "Achievement_icons", "Bestiary_Icons", "Bestiary_Full", "Save_Art", "Load_Icon",
        };

        public static readonly string[] Tk2dAtlases =
        {
            "HUD Cln", "HUD_Soulorb_fills", "HUD_Soulorb_Prefab", "UI_inventory_animated", "Dialogue Cln",
            "Prompts Cln", "Area Title Cln", "Charm Blocker Cln", "HUD Extras Cln", "Compass Icon Cln",
        };

        private const float DefaultScale = 1.5f;
        private const int Sub = 4;

        /// <summary>One area to redraw: a box, optionally masked to the sprite's exact shape.</summary>
        public class Region
        {
            public int X0, Y0, X1, Y1;
            public bool[] Mask;     // (X1-X0)*(Y1-Y0), null = the whole box
            public float Scale;     // screen pixels per atlas pixel
        }

        /// <summary>What to do with one texture.</summary>
        public class Plan
        {
            public string Key;      // file name in UiArt/b&lt;size&gt;/
            public string File;     // dump PNG (for the test), relative to HudDump
            public int Width, Height;
            public bool Masked;     // Unity atlases: sprites masked by their triangles
            public List<Region> Regions = new List<Region>();
        }

        public static string Safe(string name)
        {
            string s = Regex.Replace(name ?? "", "[<>:\"/\\\\|?*\\s]", "_");
            return s.Length > 0 ? s : "unnamed";
        }

        // ---------------------------------------------------------------- plans from layout.json

        public static List<Plan> Plans(JObject layout)
        {
            var plans = new List<Plan>();
            foreach (JObject tex in layout["unityTextures"] ?? new JArray())
            {
                string name = (string)tex["name"];
                // Packed sprite atlases (sactx-...) also hold world art: only the listed UI ones. Single
                // images drawn on the HUD (soul orb, inventory items, prompts) are UI by definition.
                bool atlas = name.StartsWith("sactx-");
                if (atlas ? !UnityTextures.Any(p => name.Contains(p)) : !IsHudImage(tex))
                {
                    continue;
                }
                int w = (int)tex["width"], h = (int)tex["height"];
                float scale = tex["screenPxPerTexel"] != null && tex["screenPxPerTexel"].Type != JTokenType.Null
                    ? (float)tex["screenPxPerTexel"] : 0f;
                if (scale <= 0f || scale > 6f || scale < 0.3f)
                {
                    scale = DefaultScale; // not really drawn as UI (measured on something odd)
                }
                var plan = new Plan { Key = (string)tex["key"], File = (string)tex["file"], Width = w, Height = h, Masked = true };
                foreach (JObject sp in tex["sprites"] ?? new JArray())
                {
                    var region = SpriteMask(sp, w, h);
                    if (region != null)
                    {
                        region.Scale = scale;
                        plan.Regions.Add(region);
                    }
                }
                plans.Add(plan);
            }

            foreach (JObject atlas in layout["collections"] ?? new JArray())
            {
                string name = (string)atlas["name"];
                if (Array.IndexOf(Tk2dAtlases, name) < 0)
                {
                    continue;
                }
                var scales = SpriteScales(layout, atlas);
                var textures = (JArray)atlas["textures"];
                for (int t = 0; t < textures.Count; t++)
                {
                    if (!(textures[t] is JObject info))
                    {
                        continue;
                    }
                    int w = (int)info["width"], h = (int)info["height"];
                    var plan = new Plan { Key = "tk2d_" + Safe(name) + "_" + t, File = (string)info["file"], Width = w, Height = h };
                    foreach (JObject sp in atlas["sprites"])
                    {
                        if ((int)sp["texture"] != t)
                        {
                            continue;
                        }
                        var box = PlacementBox(sp, w, h);
                        if (box != null)
                        {
                            box.Scale = scales[(int)sp["id"]];
                            plan.Regions.Add(box);
                        }
                    }
                    plans.Add(plan);
                }
            }
            return plans;
        }

        // A single image measured on the HUD, small enough to be UI (not a full-screen backdrop).
        private static bool IsHudImage(JObject tex)
        {
            float px = tex["screenPxPerTexel"] != null && tex["screenPxPerTexel"].Type != JTokenType.Null ? (float)tex["screenPxPerTexel"] : 0f;
            int w = (int)tex["width"], h = (int)tex["height"];
            return px > 0 && w <= 1024 && h <= 1024 && (tex["sprites"]?.Count() ?? 0) > 0;
        }

        /// <summary>The sprite's exact area in the atlas, from its mesh UVs and triangles.</summary>
        private static Region SpriteMask(JObject sprite, int w, int h)
        {
            var uv = sprite["uv"]?.Select(v => (float)v).ToArray() ?? new float[0];
            var tris = sprite["tris"]?.Select(v => (int)v).ToArray() ?? new int[0];
            var pts = new List<(float x, float y)>();
            for (int i = 0; i + 1 < uv.Length; i += 2)
            {
                pts.Add((uv[i] * w, (1 - uv[i + 1]) * h));
            }
            var tri = new List<(float, float)[]>();
            if (pts.Count > 0 && tris.Length >= 3)
            {
                for (int i = 0; i + 2 < tris.Length; i += 3)
                {
                    tri.Add(new[] { pts[tris[i]], pts[tris[i + 1]], pts[tris[i + 2]] });
                }
            }
            else
            {
                var r = sprite["rect"].Select(v => (float)v).ToArray();
                float x = r[0], y = r[1], rw = r[2], rh = r[3];
                var a = (x, y);
                var b = (x + rw, y);
                var c = (x + rw, y + rh);
                var d = (x, y + rh);
                tri.Add(new[] { a, b, c });
                tri.Add(new[] { a, c, d });
            }
            // Pixels whose centre is inside (or on the edge of) a triangle.
            int x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
            var on = new HashSet<long>();
            foreach (var t in tri)
            {
                int bx0 = Math.Max(0, (int)Math.Floor(t.Min(p => p.Item1))), bx1 = Math.Min(w - 1, (int)Math.Ceiling(t.Max(p => p.Item1)));
                int by0 = Math.Max(0, (int)Math.Floor(t.Min(p => p.Item2))), by1 = Math.Min(h - 1, (int)Math.Ceiling(t.Max(p => p.Item2)));
                for (int y = by0; y <= by1; y++)
                {
                    for (int x = bx0; x <= bx1; x++)
                    {
                        if (Inside(t, x + 0.5f, y + 0.5f))
                        {
                            on.Add((long)y * w + x);
                            x0 = Math.Min(x0, x); x1 = Math.Max(x1, x);
                            y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
                        }
                    }
                }
            }
            if (x1 < 0)
            {
                return null;
            }
            var region = new Region { X0 = x0, Y0 = y0, X1 = x1 + 1, Y1 = y1 + 1 };
            int rwid = region.X1 - region.X0;
            region.Mask = new bool[rwid * (region.Y1 - region.Y0)];
            foreach (long p in on)
            {
                int y = (int)(p / w), x = (int)(p % w);
                region.Mask[(y - region.Y0) * rwid + x - region.X0] = true;
            }
            return region;
        }

        private static bool Inside((float x, float y)[] t, float px, float py)
        {
            float d1 = Cross(t[0], t[1], px, py), d2 = Cross(t[1], t[2], px, py), d3 = Cross(t[2], t[0], px, py);
            const float e = 1e-4f;
            bool neg = d1 < -e || d2 < -e || d3 < -e;
            bool pos = d1 > e || d2 > e || d3 > e;
            return !(neg && pos);
        }

        private static float Cross((float x, float y) a, (float x, float y) b, float px, float py) =>
            (b.x - a.x) * (py - a.y) - (b.y - a.y) * (px - a.x);

        /// <summary>A tk2d sprite's pixel box in its atlas (4-corner sprites only).</summary>
        private static Region PlacementBox(JObject sprite, int w, int h)
        {
            var pos = sprite["positions"].Select(v => (float)v).ToArray();
            var uvs = sprite["uvs"].Select(v => (float)v).ToArray();
            if (pos.Length != 8 || uvs.Length != 8)
            {
                return null;
            }
            float cx = (pos[0] + pos[2] + pos[4] + pos[6]) / 4, cy = (pos[1] + pos[3] + pos[5] + pos[7]) / 4;
            // Needs a top-left, top-right and bottom-left corner (else degenerate).
            bool Has(bool right, bool top)
            {
                for (int i = 0; i < 4; i++)
                {
                    if ((pos[i * 2] > cx) == right && (pos[i * 2 + 1] > cy) == top) return true;
                }
                return false;
            }
            if (!Has(false, true) || !Has(true, true) || !Has(false, false))
            {
                return null;
            }
            var xs = Enumerable.Range(0, 4).Select(i => uvs[i * 2] * w).ToArray();
            var ys = Enumerable.Range(0, 4).Select(i => (1 - uvs[i * 2 + 1]) * h).ToArray();
            // Kept inside the atlas: a sprite at the edge can round one pixel past it.
            var r = new Region
            {
                X0 = Math.Max(0, (int)Math.Round(xs.Min())), Y0 = Math.Max(0, (int)Math.Round(ys.Min())),
                X1 = Math.Min(w, (int)Math.Round(xs.Max())), Y1 = Math.Min(h, (int)Math.Round(ys.Max())),
            };
            return r.X1 > r.X0 && r.Y1 > r.Y0 ? r : null;
        }

        // ---------------------------------------------------------------- per-sprite sizes (tk2d)

        private static float Median(List<float> v)
        {
            var s = v.OrderBy(x => x).ToList();
            int n = s.Count;
            return n % 2 == 1 ? s[n / 2] : (s[n / 2 - 1] + s[n / 2]) / 2f;
        }

        private static string Stem(string n) => Regex.Replace(n, @"[\s_]*\d+(\s+\d+)?$", "").ToLowerInvariant();

        /// <summary>
        /// Screen pixels per atlas pixel for every sprite of a tk2d atlas: one atlas feeds HUD
        /// elements drawn at different sizes, so each sprite gets its element's size (sprites in
        /// one animation clip family, or with the same name stem). Same as hud_pixel_kit.sprite_scales.
        /// </summary>
        public static Dictionary<int, float> SpriteScales(JObject layout, JObject atlas)
        {
            string name = (string)atlas["name"];
            var sprites = atlas["sprites"].Cast<JObject>().ToList();
            var elements = new Dictionary<string, HashSet<int>>();
            var inClip = new HashSet<int>();
            foreach (JObject clip in layout["clips"] ?? new JArray())
            {
                var members = clip["frames"].Where(f => (string)f["collection"] == name).Select(f => (int)f["id"]).ToList();
                if (members.Count == 0) continue;
                string first = Regex.Split(((string)clip["name"]).Trim(), @"[\s_]+")[0].ToLowerInvariant();
                string key = "clip|" + (string)clip["library"] + "|" + first;
                if (!elements.TryGetValue(key, out var set)) elements[key] = set = new HashSet<int>();
                set.UnionWith(members);
                inClip.UnionWith(members);
            }
            foreach (var s in sprites)
            {
                int id = (int)s["id"];
                if (inClip.Contains(id)) continue;
                string key = "name|" + Stem((string)s["name"]);
                if (!elements.TryGetValue(key, out var set)) elements[key] = set = new HashSet<int>();
                set.Add(id);
            }

            var idsByName = new Dictionary<string, List<int>>();
            var names = new Dictionary<int, string>();
            foreach (var s in sprites)
            {
                string n = (string)s["name"];
                if (!idsByName.TryGetValue(n, out var l)) idsByName[n] = l = new List<int>();
                l.Add((int)s["id"]);
                names[(int)s["id"]] = n;
            }
            var shown = new Dictionary<int, List<float>>();
            var objects = (layout["objects"] ?? new JArray()).Cast<JObject>().ToList();
            foreach (var o in objects)
            {
                float px = o["screenPxPerTexel"] != null && o["screenPxPerTexel"].Type != JTokenType.Null ? (float)o["screenPxPerTexel"] : 0f;
                if ((string)o["collection"] != name || px <= 0) continue;
                if (idsByName.TryGetValue((string)o["sprite"] ?? "", out var ids))
                {
                    foreach (int i in ids)
                    {
                        if (!shown.TryGetValue(i, out var l)) shown[i] = l = new List<float>();
                        l.Add(px);
                    }
                }
            }

            var elementSize = new Dictionary<string, float>();
            foreach (var e in elements)
            {
                var values = e.Value.Where(shown.ContainsKey).SelectMany(i => shown[i]).ToList();
                if (values.Count > 0) elementSize[e.Key] = Median(values);
            }

            // Fallback: how big this atlas (or, failing that, any HUD atlas) is drawn.
            var own = objects.Where(o => (string)o["collection"] == name).Select(PxOf).Where(v => v > 0).ToList();
            var every = objects.Select(PxOf).Where(v => v > 0).ToList();
            float fallback = (own.Count > 0 ? own : every).Count > 0 ? Median(own.Count > 0 ? own : every) : DefaultScale;

            var scales = new Dictionary<int, float>();
            foreach (var s in sprites)
            {
                int i = (int)s["id"];
                if (shown.TryGetValue(i, out var direct))
                {
                    scales[i] = Median(direct);
                    continue;
                }
                var sizes = elements.Where(e => e.Value.Contains(i) && elementSize.ContainsKey(e.Key)).Select(e => elementSize[e.Key]).ToList();
                if (sizes.Count == 0)
                {
                    var words = new HashSet<string>(Regex.Matches(names[i].ToLowerInvariant(), "[a-z]+").Cast<Match>().Select(m => m.Value));
                    sizes = elementSize.Where(e => e.Key.StartsWith("clip|") && words.Contains(e.Key.Substring(e.Key.LastIndexOf('|') + 1)))
                        .Select(e => e.Value).ToList();
                }
                scales[i] = sizes.Count > 0 ? Median(sizes) : fallback;
            }
            return scales;
        }

        private static float PxOf(JObject o) =>
            o["screenPxPerTexel"] != null && o["screenPxPerTexel"].Type != JTokenType.Null ? (float)o["screenPxPerTexel"] : 0f;

        // ---------------------------------------------------------------- drawing

        /// <summary>The plan's texture redrawn for pixel size <paramref name="size"/> (RGBA bytes, top row first).</summary>
        public static byte[] Draw(Plan plan, byte[] rgba, int size)
        {
            int w = plan.Width;
            var output = (byte[])rgba.Clone();
            foreach (var r in plan.Regions)
            {
                float texels = size / r.Scale;
                if (texels <= 1.15f)
                {
                    continue; // finer than the art itself: nothing to redraw
                }
                int rw = r.X1 - r.X0, rh = r.Y1 - r.Y0;
                var crop = new byte[rw * rh * 4];
                for (int y = 0; y < rh; y++)
                {
                    for (int x = 0; x < rw; x++)
                    {
                        if (r.Mask != null && !r.Mask[y * rw + x]) continue; // outside the sprite: transparent black
                        int s = ((r.Y0 + y) * w + r.X0 + x) * 4, d = (y * rw + x) * 4;
                        crop[d] = rgba[s]; crop[d + 1] = rgba[s + 1]; crop[d + 2] = rgba[s + 2]; crop[d + 3] = rgba[s + 3];
                    }
                }
                var art = Pixelate(crop, rw, rh, texels);
                for (int y = 0; y < rh; y++)
                {
                    for (int x = 0; x < rw; x++)
                    {
                        if (r.Mask != null && !r.Mask[y * rw + x]) continue;
                        int s = (y * rw + x) * 4, d = ((r.Y0 + y) * w + r.X0 + x) * 4;
                        output[d] = art[s]; output[d + 1] = art[s + 1]; output[d + 2] = art[s + 2]; output[d + 3] = art[s + 3];
                    }
                }
            }
            return output;
        }

        /// <summary>Same size image made of art pixels <paramref name="texels"/> atlas pixels wide.</summary>
        public static byte[] Pixelate(byte[] rgba, int w, int h, float texels)
        {
            int outW = Math.Max(1, (int)Math.Round(w / texels, MidpointRounding.ToEven));
            int outH = Math.Max(1, (int)Math.Round(h / texels, MidpointRounding.ToEven));
            int bw = outW * Sub, bh = outH * Sub;
            var big = ResizeBox(rgba, w, h, bw, bh);

            var small = new byte[outW * outH * 4];
            var rgb = new float[Sub * Sub * 3];
            var wt = new float[Sub * Sub];
            var alpha = new float[Sub * Sub];
            for (int cy = 0; cy < outH; cy++)
            {
                for (int cx = 0; cx < outW; cx++)
                {
                    float coverage = 0, maxA = 0;
                    int solid = 0;
                    for (int sy = 0; sy < Sub; sy++)
                    {
                        for (int sx = 0; sx < Sub; sx++)
                        {
                            int k = sy * Sub + sx;
                            int p = ((cy * Sub + sy) * bw + cx * Sub + sx) * 4;
                            rgb[k * 3] = big[p] / 255f; rgb[k * 3 + 1] = big[p + 1] / 255f; rgb[k * 3 + 2] = big[p + 2] / 255f;
                            alpha[k] = big[p + 3] / 255f;
                            coverage += alpha[k];
                            maxA = Math.Max(maxA, alpha[k]);
                            if (alpha[k] > 0.5f) solid++;
                        }
                    }
                    coverage /= Sub * Sub;
                    for (int k = 0; k < Sub * Sub; k++)
                    {
                        wt[k] = solid > 0 ? (alpha[k] > 0.5f ? 1f : 0f) : alpha[k];
                    }
                    Dominant(rgb, wt, out float cr, out float cg, out float cb);
                    // Solid art: on/off at 30% cover. Soft art (glows): stepped alpha.
                    float a = maxA < 0.9f ? (float)Math.Round(coverage * 4, MidpointRounding.ToEven) / 4f : (coverage >= 0.3f ? 1f : 0f);
                    int o = (cy * outW + cx) * 4;
                    if (a > 0)
                    {
                        small[o] = Byte(cr); small[o + 1] = Byte(cg); small[o + 2] = Byte(cb); small[o + 3] = Byte(a);
                    }
                }
            }

            // Back up with hard edges (nearest neighbour, like Pillow).
            var up = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                int sy = Math.Min(outH - 1, (int)((y + 0.5) * outH / h));
                for (int x = 0; x < w; x++)
                {
                    int sx = Math.Min(outW - 1, (int)((x + 0.5) * outW / w));
                    Buffer.BlockCopy(small, (sy * outW + sx) * 4, up, (y * w + x) * 4, 4);
                }
            }
            return up;
        }

        private static byte Byte(float v) => (byte)Math.Max(0, Math.Min(255, (int)(Math.Max(0f, Math.Min(1f, v)) * 255f + 0.5f)));

        private static float Luma(float r, float g, float b) => 0.299f * r + 0.587f * g + 0.114f * b;

        /// <summary>Dark and light group of the samples; the bigger wins, a clearly darker group covering 30% wins too.</summary>
        private static void Dominant(float[] rgb, float[] wt, out float r, out float g, out float b)
        {
            int n = wt.Length;
            int di = 0, li = 0;
            float dl = float.MaxValue, ll = float.MinValue;
            for (int k = 0; k < n; k++)
            {
                float l = Luma(rgb[k * 3], rgb[k * 3 + 1], rgb[k * 3 + 2]);
                float lMin = wt[k] > 0 ? l : 1e9f, lMax = wt[k] > 0 ? l : -1e9f;
                if (lMin < dl) { dl = lMin; di = k; }
                if (lMax > ll) { ll = lMax; li = k; }
            }
            float dr = rgb[di * 3], dg = rgb[di * 3 + 1], db = rgb[di * 3 + 2];
            float lr = rgb[li * 3], lg = rgb[li * 3 + 1], lb = rgb[li * 3 + 2];
            float nl = 0, nd = 0;
            for (int it = 0; it < 3; it++)
            {
                float slr = 0, slg = 0, slb = 0, sdr = 0, sdg = 0, sdb = 0;
                nl = nd = 0;
                for (int k = 0; k < n; k++)
                {
                    float x = rgb[k * 3], y = rgb[k * 3 + 1], z = rgb[k * 3 + 2];
                    float toL = (x - lr) * (x - lr) + (y - lg) * (y - lg) + (z - lb) * (z - lb);
                    float toD = (x - dr) * (x - dr) + (y - dg) * (y - dg) + (z - db) * (z - db);
                    if (toL < toD) { slr += x * wt[k]; slg += y * wt[k]; slb += z * wt[k]; nl += wt[k]; }
                    else { sdr += x * wt[k]; sdg += y * wt[k]; sdb += z * wt[k]; nd += wt[k]; }
                }
                if (nl > 0) { lr = slr / nl; lg = slg / nl; lb = slb / nl; }
                if (nd > 0) { dr = sdr / nd; dg = sdg / nd; db = sdb / nd; }
            }
            float share = nl / Math.Max(nl + nd, 1e-6f);
            float thr = nl > 0 && nd > 0 && Luma(lr, lg, lb) - Luma(dr, dg, db) > 0.12f ? 0.7f : 0.5f;
            if (share > thr) { r = lr; g = lg; b = lb; }
            else { r = dr; g = dg; b = db; }
        }

        // Pillow's BOX resize of an RGBA image: premultiplied alpha, horizontal then vertical pass,
        // each source pixel counted fully when its centre falls in the output pixel's box.
        private static byte[] ResizeBox(byte[] rgba, int w, int h, int ow, int oh)
        {
            var pre = new byte[rgba.Length];
            for (int i = 0; i < rgba.Length; i += 4)
            {
                int a = rgba[i + 3];
                pre[i] = Mul(rgba[i], a); pre[i + 1] = Mul(rgba[i + 1], a); pre[i + 2] = Mul(rgba[i + 2], a); pre[i + 3] = (byte)a;
            }
            var horizontal = Pass(pre, w, h, ow, true);
            var both = Pass(horizontal, ow, h, oh, false);
            for (int i = 0; i < both.Length; i += 4)
            {
                int a = both[i + 3];
                if (a == 0)
                {
                    both[i] = both[i + 1] = both[i + 2] = 0;
                }
                else
                {
                    both[i] = Clip(both[i] * 255.0 / a);
                    both[i + 1] = Clip(both[i + 1] * 255.0 / a);
                    both[i + 2] = Clip(both[i + 2] * 255.0 / a);
                }
            }
            return both;
        }

        private static byte Mul(int c, int a)
        {
            int t = c * a + 128;
            return (byte)((t + (t >> 8)) >> 8);
        }

        private static byte Clip(double v) => (byte)Math.Max(0, Math.Min(255, (int)(v + 0.5)));

        private static byte[] Pass(byte[] src, int w, int h, int outSize, bool horizontal)
        {
            int inSize = horizontal ? w : h;
            double scale = (double)inSize / outSize;
            double filterscale = Math.Max(scale, 1.0);
            double support = 0.5 * filterscale;
            var bounds = new int[outSize * 2];
            var coeffs = new List<double[]>();
            for (int xx = 0; xx < outSize; xx++)
            {
                double center = (xx + 0.5) * scale;
                double ss = 1.0 / filterscale;
                int xmin = Math.Max(0, (int)(center - support + 0.5));
                int xmax = Math.Min(inSize, (int)(center + support + 0.5)) - xmin;
                var k = new double[Math.Max(0, xmax)];
                double ww = 0;
                for (int x = 0; x < xmax; x++)
                {
                    double t = (x + xmin - center + 0.5) * ss;
                    double v = t > -0.5 && t <= 0.5 ? 1.0 : 0.0;
                    k[x] = v;
                    ww += v;
                }
                if (ww != 0) for (int x = 0; x < xmax; x++) k[x] /= ww;
                bounds[xx * 2] = xmin;
                bounds[xx * 2 + 1] = xmax;
                coeffs.Add(k);
            }
            int ow = horizontal ? outSize : w, oh = horizontal ? h : outSize;
            var dst = new byte[ow * oh * 4];
            for (int y = 0; y < oh; y++)
            {
                for (int x = 0; x < ow; x++)
                {
                    int o = horizontal ? x : y;
                    var k = coeffs[o];
                    int start = bounds[o * 2];
                    double r = 0, g = 0, b = 0, a = 0;
                    for (int i = 0; i < k.Length; i++)
                    {
                        int sx = horizontal ? start + i : x, sy = horizontal ? y : start + i;
                        int p = (sy * w + sx) * 4;
                        r += src[p] * k[i]; g += src[p + 1] * k[i]; b += src[p + 2] * k[i]; a += src[p + 3] * k[i];
                    }
                    int d = (y * ow + x) * 4;
                    dst[d] = Clip(r); dst[d + 1] = Clip(g); dst[d + 2] = Clip(b); dst[d + 3] = Clip(a);
                }
            }
            return dst;
        }
    }
}
