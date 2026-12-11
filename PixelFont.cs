using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityEngine;

namespace HollowPixels
{
    /// <summary>
    /// Swaps the game's Korean font for a pixel font (Galmuri, SIL OFL).
    /// The atlas (Fonts/&lt;name&gt;.png) and glyph table (Fonts/&lt;name&gt;.json) come from
    /// tools/font_atlas.py; here they become a TextMeshPro font, since the game's old
    /// TextMeshPro can't build fonts from TTF files. Characters Galmuri lacks fall back to
    /// the original font.
    /// </summary>
    internal static class PixelFont
    {
        /// <summary>Galmuri as a TextMeshPro font, built at runtime from the atlas.</summary>
        public static TMP_FontAsset Font { get; private set; }

        public static string FontDir => Path.Combine(HudDumper.ModDir, "Fonts");

        public static void Load(string name)
        {
            string png = Path.Combine(FontDir, name + ".png");
            string json = Path.Combine(FontDir, name + ".json");
            if (!File.Exists(png) || !File.Exists(json))
            {
                // Galmuri isn't shipped in the public release; only the optional PixelFontMode 2 uses it.
                HollowPixelsMod.Instance.Log("No Galmuri font (" + name + "): PixelFontMode 2 is off");
                return;
            }

            var atlas = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            atlas.LoadImage(File.ReadAllBytes(png));
            atlas.name = name + " atlas";
            atlas.filterMode = FilterMode.Point;
            atlas.wrapMode = TextureWrapMode.Clamp;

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

            gradientScale = f["gradientScale"] != null ? (float)f["gradientScale"] : 4f;
            float ascender = (float)f["ascender"];
            float descender = (float)f["descender"];
            var face = new FaceInfo
            {
                Name = name,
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
                AtlasWidth = atlas.width,
                AtlasHeight = atlas.height,
            };

            var font = ScriptableObject.CreateInstance<TMP_FontAsset>();
            font.name = "HollowPixels " + name;
            font.hideFlags = HideFlags.DontUnloadUnusedAsset;
            font.fontAssetType = TMP_FontAsset.FontAssetTypes.Bitmap;
            font.AddFaceInfo(face);
            font.AddGlyphInfo(glyphs);
            font.AddKerningInfo(new KerningTable());
            font.atlas = atlas;
            font.fallbackFontAssets = new List<TMP_FontAsset>();
            font.fontWeights = new TMP_FontWeights[10];

            Shader shader = Shader.Find("TextMeshPro/Bitmap") ?? Shader.Find("TextMeshPro/Mobile/Bitmap");
            if (shader == null)
            {
                HollowPixelsMod.Instance.LogError("No TextMeshPro bitmap shader in the game; pixel font disabled");
                return;
            }
            font.material = new Material(shader) { name = font.name + " material", mainTexture = atlas };
            font.ReadFontDefinition();
            Font = font;
            HollowPixelsMod.Instance.Log($"Pixel font {name} ready: {glyphs.Length} characters, shader {shader.name}");
        }

        /// <summary>Dev tool (keypad 9): which fonts the texts on screen actually use, to ModLog.</summary>
        public static void LogFonts()
        {
            var log = new System.Text.StringBuilder("Font report\n");
            var changers = Resources.FindObjectsOfTypeAll<ChangeFontByLanguage>();
            log.AppendLine($"ChangeFontByLanguage: {changers.Length}, fontKO: " +
                string.Join(", ", changers.Select(c => c.fontKO != null ? c.fontKO.name : "null").Distinct().ToArray()));

            foreach (var group in Resources.FindObjectsOfTypeAll<TMP_Text>()
                         .Where(t => t != null && t.gameObject.scene.IsValid())
                         .GroupBy(t => t.font))
            {
                var font = group.Key;
                string fallbacks = font != null && font.fallbackFontAssets != null
                    ? string.Join(", ", font.fallbackFontAssets.Where(x => x != null).Select(x => x.name).ToArray()) : "";
                var sample = group.FirstOrDefault(t => !string.IsNullOrEmpty(t.text));
                log.AppendLine($"TMP font {(font != null ? font.name : "null")}: {group.Count()} texts; fallbacks [{fallbacks}]; " +
                               $"e.g. {group.First().name} \"{(sample != null ? Short(sample.text) : "")}\"");
            }
            foreach (var group in Resources.FindObjectsOfTypeAll<UnityEngine.UI.Text>()
                         .Where(t => t != null && t.gameObject.scene.IsValid())
                         .GroupBy(t => t.font))
            {
                var sample = group.FirstOrDefault(t => !string.IsNullOrEmpty(t.text));
                log.AppendLine($"UI.Text font {(group.Key != null ? group.Key.name : "null")}: {group.Count()} texts; " +
                               $"e.g. {group.First().name} \"{(sample != null ? Short(sample.text) : "")}\"");
            }
            var global = TMP_Settings.fallbackFontAssets;
            log.AppendLine("TMP global fallbacks: " + (global == null ? "none" :
                string.Join(", ", global.Where(x => x != null).Select(x => x.name).ToArray())));
            HollowPixelsMod.Instance.Log(log.ToString());
        }

        private static string Short(string s) => s.Length > 24 ? s.Substring(0, 24).Replace("\n", " ") + "..." : s.Replace("\n", " ");

        private static bool sdfReady;
        private static float gradientScale = 4f;

        /// <summary>
        /// TextMeshPro draws fallback glyphs with a copy of the main font's SDF material, taking the
        /// gradient settings from the fallback's own material. So our font wears a copy of the game's
        /// Korean SDF material with our atlas in it. The atlas is hard 0/1 alpha read with point
        /// filtering, so the SDF shader still draws crisp square pixels.
        /// </summary>
        private static bool MatchKoreanMaterial(TMP_FontAsset korean)
        {
            if (korean == null || korean.material == null)
            {
                return false;
            }
            var atlas = Font.atlas;
            var material = new Material(korean.material) { name = Font.name + " material" };
            material.mainTexture = atlas;
            material.SetFloat("_TextureWidth", atlas.width);
            material.SetFloat("_TextureHeight", atlas.height);
            // Our atlas holds a distance field this wide (tools/font_atlas.py); the shader also grows
            // each glyph's box by it, which stays inside the empty gap around every glyph.
            material.SetFloat("_GradientScale", gradientScale);
            // Bold text grows SDF glyphs by these weights; tuned for the original font they turn
            // pixel glyphs into blobs. Pixel fonts don't fake bold.
            material.SetFloat("_WeightNormal", 0f);
            material.SetFloat("_WeightBold", 0f);
            Font.material = material;
            Font.materialHashCode = material.GetInstanceID();
            Font.fontAssetType = TMP_FontAsset.FontAssetTypes.SDF;
            Font.ReadFontDefinition();
            sdfReady = true;
            HollowPixelsMod.Instance.Log($"Pixel font uses a copy of {korean.name}'s material ({material.shader.name})");
            return true;
        }

        // ---------------------------------------------------------------- menus (legacy UI.Text)

        /// <summary>Galmuri as a Unity font (from the hp_fonts bundle) for the menus' UI.Text.</summary>
        public static Font MenuFont { get; private set; }

        /// <summary>Fonts in hp_fonts by name, e.g. HKPixelTitle16 / HKPixelBody16: the game's Trajan / Perpetua
        /// (+ Korean) redrawn as pixel TTFs (tools/make_pixel_ttf.py) in each size, for menus.</summary>
        private static readonly Dictionary<string, Font> MenuFonts = new Dictionary<string, Font>();

        // Only the game's own UI fonts; other mods (DebugMod's Arial etc.) are left alone.
        private static readonly HashSet<string> LoggedTextMeshFonts = new HashSet<string>();
        private static readonly HashSet<string> GameUiFonts = new HashSet<string> { "TrajanPro-Bold", "TrajanPro-Regular", "Perpetua" };
        private static readonly Dictionary<UnityEngine.UI.Text, Font> UiOriginals = new Dictionary<UnityEngine.UI.Text, Font>();

        public static void LoadMenuFont(string name)
        {
            string path = Path.Combine(Path.Combine(HudDumper.ModDir, "Bundles"), "hp_fonts");
            if (!File.Exists(path))
            {
                HollowPixelsMod.Instance.Log("No menu font bundle: menu text uses the game's font drawn as pixels");
                return;
            }
            var bundle = AssetBundle.LoadFromFile(path);
            var fonts = bundle == null ? new Font[0] : bundle.LoadAllAssets<Font>();
            MenuFont = fonts.FirstOrDefault(f => f.name == name);
            foreach (var font in fonts)
            {
                MenuFonts[font.name] = font;
            }
            // Glyphs are drawn without anti-aliasing; keep them sharp when scaled.
            UnityEngine.Font.textureRebuilt += font =>
            {
                if (System.Array.IndexOf(fonts, font) >= 0 && font.material != null && font.material.mainTexture != null)
                {
                    font.material.mainTexture.filterMode = FilterMode.Point;
                }
            };
            HollowPixelsMod.Instance.Log("Menu fonts loaded: " + string.Join(", ", fonts.Select(f => f.name).ToArray()));
        }

        // ---------------------------------------------------------------- apply

        /// <summary>
        /// Puts the pixel font on the game's texts, or takes it off when the option is off:
        ///  - TextMeshPro texts draw Korean through the "korean_body" fallback of their Latin font,
        ///    so Galmuri goes first in those fallback lists (Latin stays as it was).
        ///  - Menu UI.Text uses Trajan/Perpetua with Unity's automatic fallback for Hangul, which
        ///    can't be changed at runtime, so those texts switch to Galmuri outright.
        /// </summary>
        public static void Apply()
        {
            int mode = HollowPixelsMod.Settings.PixelFontMode;
            bool on = mode == HollowPixelsMod.FontModeGalmuri;
            bool changed = false;

            // "Game font": the game's own fonts redrawn as pixels (in the size that matches the UI), swapped in place.
            int size = GamePixelFonts.Nearest(HollowPixelsMod.FontSize());
            GamePixelFonts.Apply(mode == HollowPixelsMod.FontModeGame ? size : 0);

            // (Until the game's Korean font is loaded, TextMeshPro waits for the next check.)
            var allFonts = Font != null ? Resources.FindObjectsOfTypeAll<TMP_FontAsset>() : new TMP_FontAsset[0];
            if (Font != null && (sdfReady || MatchKoreanMaterial(allFonts.FirstOrDefault(a => a.name == "korean_body"))))
            {
                foreach (var asset in allFonts)
                {
                    var list = asset.fallbackFontAssets;
                    if (asset == Font || list == null)
                    {
                        continue;
                    }
                    bool hasKorean = list.Any(f => f != null && f.name == "korean_body");
                    bool hasOurs = list.Contains(Font);
                    if (on && hasKorean && !hasOurs)
                    {
                        list.Insert(0, Font);
                        changed = true;
                        HollowPixelsMod.Instance.LogDebug("Pixel font is now the Korean fallback of " + asset.name);
                    }
                    else if (!on && hasOurs)
                    {
                        list.Remove(Font);
                        changed = true;
                    }
                }
                if (changed)
                {
                    // Re-lay out texts already on screen so they pick up the new fallback.
                    foreach (var text in Resources.FindObjectsOfTypeAll<TMP_Text>())
                    {
                        if (text != null && text.gameObject.scene.IsValid())
                        {
                            text.SetAllDirty();
                        }
                    }
                }
            }

            foreach (var text in Resources.FindObjectsOfTypeAll<UnityEngine.UI.Text>())
            {
                if (text == null || !text.gameObject.scene.IsValid())
                {
                    continue;
                }
                Font original = UiOriginals.TryGetValue(text, out var known) ? known : text.font;
                if (original == null || !GameUiFonts.Contains(original.name))
                {
                    continue;
                }
                // Game font as pixels: the game's own font, drawn as pixel letters by a shader.
                bool pixelText = mode == HollowPixelsMod.FontModeGame && PixelText.Available;
                Font wanted = pixelText ? original : MenuFontFor(mode, original.name, size) ?? original;
                if (text.font != wanted)
                {
                    UiOriginals[text] = original;
                    text.font = wanted;
                }
                PixelText.Set(text, pixelText);
            }

            // Old-style TextMesh texts (the geo counter) in the game's fonts.
            foreach (var tm in Object.FindObjectsOfType<TextMesh>())
            {
                if (tm.font != null && GameUiFonts.Contains(tm.font.name))
                {
                    PixelText.SetTextMesh(tm, mode == HollowPixelsMod.FontModeGame && PixelText.Available);
                }
                else if (tm.font != null && LoggedTextMeshFonts.Add(tm.font.name))
                {
                    HollowPixelsMod.Instance.Log("TextMesh font left as is: " + tm.font.name + " (" + tm.name + ")");
                }
            }
        }

        /// <summary>Which font a menu text that originally used <paramref name="originalName"/> should show now (null = its own).</summary>
        private static Font MenuFontFor(int mode, string originalName, int size)
        {
            if (mode == HollowPixelsMod.FontModeGalmuri)
            {
                return MenuFont;
            }
            if (mode == HollowPixelsMod.FontModeGame)
            {
                string family = originalName.StartsWith("Trajan") ? "HKPixelTitle" : "HKPixelBody";
                return MenuFonts.TryGetValue(family + size, out var sized) ? sized
                    : MenuFonts.TryGetValue(family, out var plain) ? plain : null;
            }
            return null;
        }
    }
}
