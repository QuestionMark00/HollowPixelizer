using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using TMPro;
using UnityEngine;

namespace HollowPixels
{
    /// <summary>
    /// Makes the pixel versions of the game's own fonts on the player's PC, the first time the
    /// game's fonts are loaded (Fonts/px_&lt;font&gt;_&lt;px&gt;.png + .json, read by GamePixelFonts).
    /// Nothing derived from the game's fonts ships with the mod.
    ///
    /// The game's TextMeshPro atlases are SDF (alpha = distance to the glyph edge), so sampling
    /// them on a coarse grid and keeping what's inside gives clean pixel glyphs in the original
    /// shapes. Same method as tools/game_font_pixel.py.
    /// </summary>
    internal static class FontGenerator
    {
        private static readonly string[] Wanted =
            { "korean_body", "perpetua_tmpro", "Perpetua-SDF", "TrajanPro-Bold SDF", "trajan_bold_tmpro" };

        public static readonly int[] Sizes = { 14, 16, 18, 20, 24 };

        private const float Threshold = 0.47f;   // a bit below the edge, so thin serifs survive
        private const int Spread = 3;            // distance field reach outside a glyph (font pixels)
        private const int Pad = 2 * Spread + 1;  // gap between glyphs in the atlas
        private const int AtlasW = 2048;

        private class Glyph
        {
            public int Id;
            public float X, Y, W, H, XOffset, YOffset, XAdvance;
        }

        private class Source
        {
            public string Name, File;
            public float PointSize, Ascender, Descender, LineHeight;
            public int Width, Height;
            public float[] Alpha;          // top row first, like the glyph coordinates
            public List<Glyph> Glyphs;
        }

        private class Output
        {
            public string Stem;
            public int Height;
            public byte[] Alpha;           // AtlasW x Height, top row first
            public string Json;
        }

        private static readonly Queue<Output> Ready = new Queue<Output>();
        private static readonly HashSet<string> Started = new HashSet<string>();
        private static int working;
        private static float nextCheck;

        public static bool Busy => working > 0;

        private static string FileOf(string fontName) => fontName.Replace(' ', '_');

        private static bool HasAll(string fontName) =>
            Sizes.All(px => File.Exists(Path.Combine(PixelFont.FontDir, $"px_{FileOf(fontName)}_{px}.json")));

        /// <summary>Called every frame: starts work for fonts that appeared, saves finished atlases.</summary>
        public static void Update()
        {
            lock (Ready)
            {
                if (Ready.Count > 0)
                {
                    Save(Ready.Dequeue()); // one PNG per frame
                    if (Ready.Count == 0 && working == 0)
                    {
                        GamePixelFonts.Load(); // pick up the new files
                    }
                }
            }
            if (Time.unscaledTime < nextCheck)
            {
                return;
            }
            nextCheck = Time.unscaledTime + 3f;
            foreach (var font in Resources.FindObjectsOfTypeAll<TMP_FontAsset>())
            {
                if (font == null || font.atlas == null || System.Array.IndexOf(Wanted, font.name) < 0
                    || Started.Contains(font.name) || HasAll(font.name))
                {
                    continue;
                }
                Started.Add(font.name);
                var source = Read(font);
                if (source == null)
                {
                    continue;
                }
                HollowPixelsMod.Instance.Log($"Making pixel versions of {font.name} ({source.Glyphs.Count} glyphs)");
                Interlocked.Increment(ref working);
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        foreach (int px in Sizes)
                        {
                            var output = Build(source, px);
                            lock (Ready)
                            {
                                Ready.Enqueue(output);
                            }
                        }
                    }
                    catch (System.Exception e)
                    {
                        HollowPixelsMod.Instance.LogError($"Pixel font {source.Name}: {e}");
                    }
                    Interlocked.Decrement(ref working);
                });
            }
        }

        private static Source Read(TMP_FontAsset font)
        {
            var tex = font.atlas;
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
                var alpha = new float[w * h];
                for (int y = 0; y < h; y++)
                {
                    int from = (h - 1 - y) * w; // texture rows start at the bottom
                    for (int x = 0; x < w; x++)
                    {
                        alpha[y * w + x] = px[from + x].a / 255f;
                    }
                }
                var info = font.fontInfo;
                return new Source
                {
                    Name = font.name,
                    File = FileOf(font.name),
                    PointSize = info.PointSize,
                    Ascender = info.Ascender,
                    Descender = info.Descender,
                    LineHeight = info.LineHeight,
                    Width = w,
                    Height = h,
                    Alpha = alpha,
                    Glyphs = font.characterDictionary.Select(p => new Glyph
                    {
                        Id = p.Key, X = p.Value.x, Y = p.Value.y, W = p.Value.width, H = p.Value.height,
                        XOffset = p.Value.xOffset, YOffset = p.Value.yOffset, XAdvance = p.Value.xAdvance,
                    }).ToList(),
                };
            }
            catch (System.Exception e)
            {
                HollowPixelsMod.Instance.LogError($"Could not read font {font.name}: {e.Message}");
                return null;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        // ---------------------------------------------------------------- worker thread

        private static float Sample(Source s, float x, float y)
        {
            x = Mathf.Clamp(x - 0.5f, 0, s.Width - 1.001f);
            y = Mathf.Clamp(y - 0.5f, 0, s.Height - 1.001f);
            int x0 = (int)x, y0 = (int)y;
            float fx = x - x0, fy = y - y0;
            float[] a = s.Alpha;
            int w = s.Width;
            return a[y0 * w + x0] * (1 - fx) * (1 - fy) + a[y0 * w + x0 + 1] * fx * (1 - fy)
                 + a[(y0 + 1) * w + x0] * (1 - fx) * fy + a[(y0 + 1) * w + x0 + 1] * fx * fy;
        }

        private static bool IsHangul(int c) =>
            (c >= 0xAC00 && c <= 0xD7A3) || (c >= 0x3131 && c <= 0x318E) || (c >= 0x1100 && c <= 0x11FF);

        private class Bitmap
        {
            public int W, H, Left, Top;
            public bool[] On;
        }

        /// <summary>One glyph as on/off pixels on a grid where the em is <paramref name="px"/> pixels.</summary>
        private static Bitmap PixelGlyph(Source src, Glyph g, float s)
        {
            if (g.W <= 0 || g.H <= 0)
            {
                return null;
            }
            int left = Mathf.FloorToInt(g.XOffset * s);
            int right = Mathf.CeilToInt((g.XOffset + g.W) * s);
            int top = Mathf.CeilToInt(g.YOffset * s);
            int bottom = Mathf.FloorToInt((g.YOffset - g.H) * s);
            int w = right - left, h = top - bottom;
            if (w <= 0 || h <= 0)
            {
                return null;
            }
            var on = new bool[w * h];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    float ax = g.X + (left + x + 0.5f) / s - g.XOffset;
                    float ay = g.Y + g.YOffset - (top - (y + 0.5f)) / s;
                    bool inside = ax >= g.X - 0.5f && ax <= g.X + g.W + 0.5f && ay >= g.Y - 0.5f && ay <= g.Y + g.H + 0.5f;
                    on[y * w + x] = inside && Sample(src, ax, ay) >= Threshold;
                }
            }
            if (IsHangul(g.Id))
            {
                // Lone pixels where a thin stroke grazed a pixel centre (Latin keeps its dots).
                var keep = new bool[on.Length];
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        if (!on[y * w + x]) continue;
                        for (int dy = -1; dy <= 1 && !keep[y * w + x]; dy++)
                        {
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                int nx = x + dx, ny = y + dy;
                                if ((dx != 0 || dy != 0) && nx >= 0 && ny >= 0 && nx < w && ny < h && on[ny * w + nx])
                                {
                                    keep[y * w + x] = true;
                                    break;
                                }
                            }
                        }
                    }
                }
                on = keep;
            }
            // Trim to the ink.
            int r0 = h, r1 = -1, c0 = w, c1 = -1;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    if (!on[y * w + x]) continue;
                    r0 = Mathf.Min(r0, y); r1 = Mathf.Max(r1, y);
                    c0 = Mathf.Min(c0, x); c1 = Mathf.Max(c1, x);
                }
            }
            if (r1 < 0)
            {
                return null;
            }
            var b = new Bitmap { W = c1 - c0 + 1, H = r1 - r0 + 1, Left = left + c0, Top = top - r0 };
            b.On = new bool[b.W * b.H];
            for (int y = 0; y < b.H; y++)
            {
                for (int x = 0; x < b.W; x++)
                {
                    b.On[y * b.W + x] = on[(y + r0) * w + x + c0];
                }
            }
            return b;
        }

        private static Output Build(Source src, int px)
        {
            float s = px / src.PointSize;
            var entries = new List<KeyValuePair<Glyph, Bitmap>>();
            foreach (var g in src.Glyphs)
            {
                entries.Add(new KeyValuePair<Glyph, Bitmap>(g, PixelGlyph(src, g, s)));
            }

            // Pack in rows.
            var pos = new Dictionary<Glyph, Vector2Int>();
            int x = Pad, y = Pad, rowH = 0;
            foreach (var e in entries)
            {
                var b = e.Value;
                if (b == null) continue;
                if (x + b.W + Pad > AtlasW)
                {
                    x = Pad; y += rowH + Pad; rowH = 0;
                }
                pos[e.Key] = new Vector2Int(x, y);
                x += b.W + Pad;
                rowH = Mathf.Max(rowH, b.H);
            }
            int height = 64;
            while (height < y + rowH + Pad)
            {
                height *= 2;
            }

            // Distance field around each glyph, the way TextMeshPro's SDF shader reads it:
            // 0.5 at the edge, 0.5 +/- d / (2 * (Spread + 1)).
            var alpha = new byte[AtlasW * height];
            foreach (var e in entries)
            {
                var b = e.Value;
                if (b == null) continue;
                var p = pos[e.Key];
                for (int gy = -Spread; gy < b.H + Spread; gy++)
                {
                    for (int gx = -Spread; gx < b.W + Spread; gx++)
                    {
                        bool inside = On(b, gx, gy);
                        float best = Spread + 1.5f;
                        for (int dy = -(Spread + 1); dy <= Spread + 1; dy++)
                        {
                            for (int dx = -(Spread + 1); dx <= Spread + 1; dx++)
                            {
                                if (On(b, gx + dx, gy + dy) != inside)
                                {
                                    best = Mathf.Min(best, Mathf.Sqrt(dx * dx + dy * dy));
                                }
                            }
                        }
                        float signed = inside ? best - 0.5f : -(best - 0.5f);
                        float a = Mathf.Clamp01(0.5f + signed / (2f * (Spread + 1)));
                        alpha[(p.y + gy) * AtlasW + p.x + gx] = (byte)(a * 255f + 0.5f);
                    }
                }
            }

            var sb = new StringBuilder();
            sb.Append("{\"face\":{");
            sb.Append("\"name\":").Append(Q("px " + src.Name));
            sb.Append(",\"source\":").Append(Q(src.Name));
            sb.Append(",\"pointSize\":").Append(N(px));
            sb.Append(",\"ascender\":").Append(N(src.Ascender * s));
            sb.Append(",\"descender\":").Append(N(src.Descender * s));
            sb.Append(",\"lineHeight\":").Append(N(src.LineHeight * s));
            sb.Append(",\"capHeight\":").Append(N(src.Ascender * s * 0.7f));
            sb.Append(",\"underline\":-1,\"underlineThickness\":1");
            sb.Append(",\"tabWidth\":").Append(N(px * 2));
            sb.Append(",\"padding\":").Append(N(Spread));
            sb.Append(",\"gradientScale\":").Append(N(Spread + 1));
            sb.Append(",\"atlasWidth\":").Append(N(AtlasW));
            sb.Append(",\"atlasHeight\":").Append(N(height));
            sb.Append("},\"glyphs\":[");
            bool first = true;
            foreach (var e in entries)
            {
                var g = e.Key;
                var b = e.Value;
                if (!first) sb.Append(',');
                first = false;
                var p = b != null ? pos[g] : Vector2Int.zero;
                sb.Append("{\"id\":").Append(g.Id)
                  .Append(",\"xAdvance\":").Append(N(g.XAdvance * s))
                  .Append(",\"xOffset\":").Append(N(b != null ? b.Left : 0))
                  .Append(",\"yOffset\":").Append(N(b != null ? b.Top : 0))
                  .Append(",\"w\":").Append(b != null ? b.W : 0)
                  .Append(",\"h\":").Append(b != null ? b.H : 0)
                  .Append(",\"x\":").Append(p.x)
                  .Append(",\"y\":").Append(p.y)
                  .Append('}');
            }
            sb.Append("]}");
            return new Output { Stem = $"px_{src.File}_{px}", Height = height, Alpha = alpha, Json = sb.ToString() };
        }

        private static bool On(Bitmap b, int x, int y) =>
            x >= 0 && y >= 0 && x < b.W && y < b.H && b.On[y * b.W + x];

        // ---------------------------------------------------------------- main thread

        private static void Save(Output o)
        {
            var tex = new Texture2D(AtlasW, o.Height, TextureFormat.RGBA32, false);
            var px = new Color32[AtlasW * o.Height];
            for (int y = 0; y < o.Height; y++)
            {
                int to = (o.Height - 1 - y) * AtlasW; // PNG rows top-down, texture rows bottom-up
                for (int x = 0; x < AtlasW; x++)
                {
                    px[to + x] = new Color32(255, 255, 255, o.Alpha[y * AtlasW + x]);
                }
            }
            tex.SetPixels32(px);
            tex.Apply(false);
            Directory.CreateDirectory(PixelFont.FontDir);
            File.WriteAllBytes(Path.Combine(PixelFont.FontDir, o.Stem + ".png"), tex.EncodeToPNG());
            File.WriteAllText(Path.Combine(PixelFont.FontDir, o.Stem + ".json"), o.Json);
            Object.Destroy(tex);
            HollowPixelsMod.Instance.Log("Pixel font made: " + o.Stem);
        }

        private static string N(float f) => f.ToString("R", CultureInfo.InvariantCulture);

        private static string Q(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }
}
