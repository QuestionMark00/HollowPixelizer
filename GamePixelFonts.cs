using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityEngine;

namespace HollowPixels
{
    /// <summary>
    /// Pixel versions of the game's own fonts (korean_body, Perpetua, Trajan) in several sizes,
    /// made by tools/game_font_pixel.py from the game's SDF atlases (Fonts/px_&lt;font&gt;_&lt;px&gt;).
    /// One size at a time is swapped INTO the game's font assets in place (atlas, glyph table,
    /// metrics, and every material that shows the atlas), so texts keep their own material effects
    /// (glow, shadow) and layout; only the letters become pixels. Size 0 puts the originals back.
    /// </summary>
    internal static class GamePixelFonts
    {
        private class PixelSet
        {
            public FaceInfo Face;
            public TMP_Glyph[] Glyphs;
            public Texture2D Atlas;          // made on the main thread from Png
            public byte[] Png;
            public string Name;
            public float GradientScale;

            // The same set in the game font's own units (see MakeLogical): what goes into the font asset.
            public FaceInfo LogicalFace;
            public TMP_Glyph[] LogicalGlyphs;
            public float Unit = 1f;           // logical units per pixel-atlas texel
        }

        private class Swap
        {
            public string Source;                                   // the game's font asset name
            public readonly Dictionary<int, string> Files = new Dictionary<int, string>(); // px -> json path
            public readonly Dictionary<int, PixelSet> Loaded = new Dictionary<int, PixelSet>();
            public readonly Dictionary<int, PixelSet> Prepared = new Dictionary<int, PixelSet>(); // read in the background

            public TMP_FontAsset Font;
            public FaceInfo OriginalFace;
            public TMP_Glyph[] OriginalGlyphs;
            public Texture2D OriginalAtlas;
            public int AppliedSize;                                 // 0 = original
        }

        private struct MaterialState
        {
            public float Gradient, Width, Height, WeightNormal, WeightBold;
        }

        private static readonly List<Swap> Swaps = new List<Swap>();
        private static readonly Dictionary<Material, MaterialState> MaterialOriginals = new Dictionary<Material, MaterialState>();

        private static bool hooked;
        private static bool swappedOnce;

        /// <summary>
        /// A text that was hidden when the font changed keeps its old letter positions, and would
        /// read them from the new atlas when it shows up (scrambled letters, e.g. the map legend).
        /// So every TextMeshPro text lays itself out again when it turns on.
        /// </summary>
        private static void Hook()
        {
            if (hooked)
            {
                return;
            }
            hooked = true;
            On.TMPro.TextMeshProUGUI.OnEnable += (orig, self) =>
            {
                orig(self);
                if (swappedOnce)
                {
                    self.havePropertiesChanged = true;
                    self.SetAllDirty();
                }
            };
            On.TMPro.TextMeshPro.OnEnable += (orig, self) =>
            {
                orig(self);
                if (swappedOnce)
                {
                    self.havePropertiesChanged = true;
                    self.SetAllDirty();
                }
            };
        }

        /// <summary>Pixel sizes (px per em) generated for every font.</summary>
        public static int[] Sizes { get; private set; } = new int[0];

        public static void Load()
        {
            Hook();
            if (!Directory.Exists(PixelFont.FontDir))
            {
                return;
            }
            foreach (string json in Directory.GetFiles(PixelFont.FontDir, "px_*_*.json"))
            {
                string stem = Path.GetFileNameWithoutExtension(json);      // px_<font>_<size>
                int cut = stem.LastIndexOf('_');
                if (!int.TryParse(stem.Substring(cut + 1), out int size) || !File.Exists(Path.ChangeExtension(json, ".png")))
                {
                    continue;
                }
                string source = (string)JObject.Parse(File.ReadAllText(json))["face"]["source"];
                var swap = Swaps.FirstOrDefault(s => s.Source == source);
                if (swap == null)
                {
                    swap = new Swap { Source = source };
                    Swaps.Add(swap);
                }
                swap.Files[size] = json;
            }
            Sizes = Swaps.SelectMany(s => s.Files.Keys).Distinct().OrderBy(x => x).ToArray();
            // Read every size now, off the main thread, so switching sizes later doesn't stall.
            var work = Swaps.SelectMany(sw => sw.Files.Select(f => new { Swap = sw, Size = f.Key, Json = f.Value })).ToList();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                foreach (var w in work)
                {
                    try
                    {
                        var set = ReadSet(w.Json);
                        lock (w.Swap.Prepared)
                        {
                            w.Swap.Prepared[w.Size] = set;
                        }
                    }
                    catch (System.Exception e)
                    {
                        HollowPixelsMod.Instance.LogError("Pixel font " + w.Json + ": " + e.Message);
                    }
                }
            });
            HollowPixelsMod.Instance.Log($"Game pixel fonts: {string.Join(", ", Swaps.Select(s => s.Source).ToArray())} " +
                                         $"in sizes {string.Join("/", Sizes.Select(x => x.ToString()).ToArray())}");
        }

        /// <summary>Makes one prepared font texture per call (main thread), so all sizes are ready early.</summary>
        public static void Warm()
        {
            foreach (var swap in Swaps)
            {
                lock (swap.Prepared)
                {
                    foreach (var pair in swap.Prepared)
                    {
                        if (pair.Value.Atlas == null)
                        {
                            MakeAtlas(pair.Value);
                            return;
                        }
                    }
                }
            }
        }

        private static void MakeAtlas(PixelSet set)
        {
            var atlas = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            atlas.LoadImage(set.Png);
            atlas.name = set.Name;
            atlas.filterMode = FilterMode.Point;
            atlas.wrapMode = TextureWrapMode.Clamp;
            set.Atlas = atlas;
            set.Png = null;
            set.Face.AtlasWidth = atlas.width;
            set.Face.AtlasHeight = atlas.height;
        }

        private static PixelSet LoadSet(Swap swap, int size, string json)
        {
            PixelSet set;
            lock (swap.Prepared)
            {
                swap.Prepared.TryGetValue(size, out set);
            }
            if (set == null)
            {
                set = ReadSet(json);
            }
            if (set.Atlas == null)
            {
                MakeAtlas(set);
            }
            return set;
        }

        /// <summary>Glyph table, metrics and PNG bytes: no Unity objects, so safe on a worker thread.</summary>
        private static PixelSet ReadSet(string json)
        {
            var data = JObject.Parse(File.ReadAllText(json));
            var f = data["face"];

            var glyphs = data["glyphs"].Select(g => new TMP_Glyph
            {
                id = (int)g["id"],
                x = (float)g["x"],
                y = (float)g["y"],
                width = (float)g["w"],
                height = (float)g["h"],
                xOffset = (float)g["xOffset"],
                yOffset = (float)g["yOffset"],
                xAdvance = (float)g["xAdvance"],
                scale = 1f,
            }).ToArray();

            float ascender = (float)f["ascender"];
            float descender = (float)f["descender"];
            return new PixelSet
            {
                Png = File.ReadAllBytes(Path.ChangeExtension(json, ".png")),
                Name = Path.GetFileNameWithoutExtension(json),
                Glyphs = glyphs,
                GradientScale = (float)f["gradientScale"],
                Face = new FaceInfo
                {
                    Name = (string)f["name"],
                    PointSize = (float)f["pointSize"],
                    Scale = 1f,
                    CharacterCount = glyphs.Length,
                    LineHeight = (float)f["lineHeight"],
                    Baseline = 0f,
                    Ascender = ascender,
                    CapHeight = (float)f["capHeight"],
                    Descender = descender,
                    CenterLine = (ascender + descender) / 2f,
                    SuperscriptOffset = ascender,
                    SubscriptOffset = descender,
                    SubSize = 0.5f,
                    Underline = (float)f["underline"],
                    UnderlineThickness = (float)f["underlineThickness"],
                    TabWidth = (float)f["tabWidth"],
                    Padding = (float)f["padding"],
                },
            };
        }

        /// <summary>
        /// Puts a pixel set into the game font's own units. TextMeshPro multiplies a text's line,
        /// paragraph, word and character spacing and the font's kerning by fontSize / PointSize, and
        /// those numbers were set for the game font's PointSize (117 for Perpetua, 49 for Korean). With
        /// the pixel set's PointSize (14-24) they grew up to 8 times: the trial board's yes/no text broke
        /// into two pages, a box that can't turn pages, and the game locked up. So the font keeps its
        /// original PointSize and Scale, and every metric, glyph box and the atlas size that UVs are
        /// divided by are multiplied by the same factor: letters land on exactly the same pixels.
        /// </summary>
        private static void MakeLogical(Swap swap, PixelSet set)
        {
            var o = swap.OriginalFace;
            var p = set.Face;
            float scale = o.Scale > 0f ? o.Scale : 1f;
            float f = o.PointSize > 0f && p.PointSize > 0f ? o.PointSize / (scale * p.PointSize) : 1f;
            set.Unit = f;
            set.LogicalFace = new FaceInfo
            {
                Name = p.Name,
                PointSize = f == 1f ? p.PointSize : o.PointSize,
                Scale = f == 1f ? p.Scale : scale,
                CharacterCount = p.CharacterCount,
                LineHeight = p.LineHeight * f,
                Baseline = p.Baseline * f,
                Ascender = p.Ascender * f,
                CapHeight = p.CapHeight * f,
                Descender = p.Descender * f,
                CenterLine = p.CenterLine * f,
                SuperscriptOffset = p.SuperscriptOffset * f,
                SubscriptOffset = p.SubscriptOffset * f,
                SubSize = p.SubSize,
                Underline = p.Underline * f,
                UnderlineThickness = p.UnderlineThickness * f,
                TabWidth = p.TabWidth * f,
                Padding = p.Padding * f,
                AtlasWidth = p.AtlasWidth * f,
                AtlasHeight = p.AtlasHeight * f,
            };
            set.LogicalGlyphs = set.Glyphs.Select(g => new TMP_Glyph
            {
                id = g.id,
                x = g.x * f,
                y = g.y * f,
                width = g.width * f,
                height = g.height * f,
                xOffset = g.xOffset * f,
                yOffset = g.yOffset * f,
                xAdvance = g.xAdvance * f,
                scale = g.scale,
            }).ToArray();
            HollowPixelsMod.Instance.Log($"Pixel font {set.Name} in {swap.Source} units: x{f:0.###} (point size {o.PointSize})");
        }

        /// <summary>The generated size closest to <paramref name="px"/> (0 stays 0).</summary>
        public static int Nearest(int px) =>
            px <= 0 || Sizes.Length == 0 ? 0 : Sizes.OrderBy(s => System.Math.Abs(s - px)).First();

        /// <summary>Shows the game fonts at pixel size <paramref name="size"/> (0 = the originals). Safe to call often.</summary>
        public static void Apply(int size)
        {
            if (Swaps.Count == 0)
            {
                return;
            }
            size = Nearest(size);
            bool changed = false;

            if (Swaps.Any(s => s.Font == null))
            {
                foreach (var asset in Resources.FindObjectsOfTypeAll<TMP_FontAsset>())
                {
                    var swap = Swaps.FirstOrDefault(s => s.Font == null && s.Source == asset.name);
                    if (swap != null)
                    {
                        swap.Font = asset;
                        swap.OriginalFace = asset.fontInfo;
                        swap.OriginalGlyphs = asset.characterDictionary.Values.ToArray();
                        swap.OriginalAtlas = asset.atlas;
                    }
                }
            }

            foreach (var swap in Swaps)
            {
                if (swap.Font == null || swap.AppliedSize == size)
                {
                    continue;
                }
                PixelSet set = null;
                if (size > 0 && swap.Files.TryGetValue(size, out var json))
                {
                    if (!swap.Loaded.TryGetValue(size, out set))
                    {
                        set = LoadSet(swap, size, json);
                        swap.Loaded[size] = set;
                    }
                }
                if (set != null && set.LogicalFace == null)
                {
                    MakeLogical(swap, set);
                }
                var font = swap.Font;
                font.AddFaceInfo(set != null ? set.LogicalFace : swap.OriginalFace);
                font.AddGlyphInfo(set != null ? set.LogicalGlyphs : swap.OriginalGlyphs);
                font.atlas = set != null ? set.Atlas : swap.OriginalAtlas;
                font.ReadFontDefinition();
                swap.AppliedSize = set != null ? size : 0;
                changed = true;
                swappedOnce = true;
            }

            // Every material showing one of these fonts (its own, presets with glow or shadow, fallback
            // copies TextMeshPro made) must show the atlas that is in the font now.
            foreach (var material in Resources.FindObjectsOfTypeAll<Material>())
            {
                if (material == null || !material.HasProperty("_MainTex") || material.mainTexture == null)
                {
                    continue;
                }
                var tex = material.mainTexture;
                var swap = Swaps.FirstOrDefault(s => s.Font != null && (s.OriginalAtlas == tex || s.Loaded.Values.Any(l => l.Atlas == tex)));
                if (swap == null || swap.Font.atlas == tex)
                {
                    continue;
                }
                if (!MaterialOriginals.ContainsKey(material))
                {
                    MaterialOriginals[material] = new MaterialState
                    {
                        Gradient = Get(material, "_GradientScale"),
                        Width = Get(material, "_TextureWidth"),
                        Height = Get(material, "_TextureHeight"),
                        WeightNormal = Get(material, "_WeightNormal"),
                        WeightBold = Get(material, "_WeightBold"),
                    };
                }
                var state = MaterialOriginals[material];
                material.mainTexture = swap.Font.atlas;
                if (swap.AppliedSize > 0)
                {
                    // In logical units (see MakeLogical): the shader's sharpness and the material
                    // padding then come out the same as with the pixel atlas's own numbers.
                    var set = swap.Loaded[swap.AppliedSize];
                    Set(material, "_GradientScale", set.GradientScale * set.Unit);
                    Set(material, "_TextureWidth", set.Atlas.width * set.Unit);
                    Set(material, "_TextureHeight", set.Atlas.height * set.Unit);
                    // Pixel letters don't fake bold by growing the outline.
                    Set(material, "_WeightNormal", 0f);
                    Set(material, "_WeightBold", 0f);
                }
                else
                {
                    Set(material, "_GradientScale", state.Gradient);
                    Set(material, "_TextureWidth", state.Width);
                    Set(material, "_TextureHeight", state.Height);
                    Set(material, "_WeightNormal", state.WeightNormal);
                    Set(material, "_WeightBold", state.WeightBold);
                }
                ShaderUtilities.UpdateShaderRatios(material, false);
                changed = true;
            }

            if (changed)
            {
                foreach (var text in Resources.FindObjectsOfTypeAll<TMP_Text>())
                {
                    if (text != null && text.gameObject.scene.IsValid())
                    {
                        text.SetAllDirty();
                    }
                }
            }
        }

        private static float Get(Material m, string p) => m.HasProperty(p) ? m.GetFloat(p) : 0f;

        private static void Set(Material m, string p, float v)
        {
            if (m.HasProperty(p))
            {
                m.SetFloat(p, v);
            }
        }
    }
}
