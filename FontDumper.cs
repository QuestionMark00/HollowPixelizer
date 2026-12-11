using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using TMPro;
using UnityEngine;

namespace HollowPixels
{
    /// <summary>
    /// Dev tool (keypad 6): saves the game's own TextMeshPro fonts (atlas PNG + glyph table JSON)
    /// to Mods/HollowPixels/FontDump, so tools can redraw them as pixel fonts in the game's style.
    /// The atlases are SDF: the alpha channel holds the distance to each glyph's edge.
    /// </summary>
    internal static class FontDumper
    {
        private static readonly string[] Wanted =
            { "korean_body", "perpetua_tmpro", "Perpetua-SDF", "TrajanPro-Bold SDF", "trajan_bold_tmpro" };

        public static string DumpDir => Path.Combine(HudDumper.ModDir, "FontDump");

        public static void Dump()
        {
            Directory.CreateDirectory(DumpDir);
            int saved = 0;
            foreach (var font in Resources.FindObjectsOfTypeAll<TMP_FontAsset>().Where(f => System.Array.IndexOf(Wanted, f.name) >= 0).GroupBy(f => f.name).Select(g => g.First()))
            {
                string file = font.name.Replace(' ', '_');
                if (font.atlas != null)
                {
                    HudDumper.SavePng(font.atlas, Path.Combine(DumpDir, file + ".png"));
                }

                var info = font.fontInfo;
                float gradient = font.material != null && font.material.HasProperty("_GradientScale")
                    ? font.material.GetFloat("_GradientScale") : 0f;
                var sb = new StringBuilder();
                sb.Append("{\"name\":").Append(Q(font.name));
                sb.Append(",\"pointSize\":").Append(N(info.PointSize));
                sb.Append(",\"ascender\":").Append(N(info.Ascender));
                sb.Append(",\"descender\":").Append(N(info.Descender));
                sb.Append(",\"lineHeight\":").Append(N(info.LineHeight));
                sb.Append(",\"padding\":").Append(N(info.Padding));
                sb.Append(",\"atlasWidth\":").Append(N(info.AtlasWidth));
                sb.Append(",\"atlasHeight\":").Append(N(info.AtlasHeight));
                sb.Append(",\"gradientScale\":").Append(N(gradient));
                sb.Append(",\"glyphs\":[");
                bool first = true;
                foreach (var pair in font.characterDictionary)
                {
                    var g = pair.Value;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("{\"id\":").Append(pair.Key)
                      .Append(",\"x\":").Append(N(g.x)).Append(",\"y\":").Append(N(g.y))
                      .Append(",\"w\":").Append(N(g.width)).Append(",\"h\":").Append(N(g.height))
                      .Append(",\"xOffset\":").Append(N(g.xOffset)).Append(",\"yOffset\":").Append(N(g.yOffset))
                      .Append(",\"xAdvance\":").Append(N(g.xAdvance)).Append('}');
                }
                sb.Append("]}");
                File.WriteAllText(Path.Combine(DumpDir, file + ".json"), sb.ToString());
                saved++;
                HollowPixelsMod.Instance.Log($"Font dump: {font.name} ({font.characterDictionary.Count} glyphs, atlas {info.AtlasWidth}x{info.AtlasHeight})");
            }
            HollowPixelsMod.Instance.Log($"Font dump: {saved} fonts -> {DumpDir}");
        }

        private static string N(float f) => f.ToString("R", CultureInfo.InvariantCulture);

        private static string Q(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }
}
