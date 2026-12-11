using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace HollowPixels
{
    /// <summary>
    /// Menu text (legacy UI Text) as pixel letters, made from the game's own fonts while drawing:
    /// the text keeps its font and gets the "UIPixelText" material, which reads the letter at the
    /// centre of each grid square of the screen and draws it as one hard square. Each text's grid is
    /// chosen from its letter size so a letter is as many pixels tall as the in-game pixel fonts
    /// (HollowPixelsMod.FontSize, 14+ per em), never coarser than the UI pixel size. Nothing is
    /// precomputed, so this needs no game-derived files and works for every language the game's
    /// fonts cover.
    /// </summary>
    internal static class PixelText
    {
        private static readonly Dictionary<Text, Material> OriginalMaterials = new Dictionary<Text, Material>();
        private static readonly Dictionary<int, Material> ByGrid = new Dictionary<int, Material>();
        private static readonly int GridId = Shader.PropertyToID("_Grid");
        private static readonly int EdgeId = Shader.PropertyToID("_Edge");

        /// <summary>A square becomes a letter pixel once this much of it is covered (thin strokes survive).</summary>
        public const float Cover = 0.3f;

        public static bool Available => PixelShaders.UiText != null;

        // Each glyph's UV box goes to the shader (GlyphBox), so samples never read a neighbour glyph.
        private const bool UseBox = true;

        /// <summary>The coarsest letter pixel allowed (the UI pixel size).</summary>
        public static int Grid()
        {
            int block = HollowPixelsMod.UiBlock();
            return block > 0 ? block : System.Math.Max(2, HollowPixelsMod.Settings.BlockSize / 2);
        }

        /// <summary>Screen pixels per letter pixel for this text: its letter size / the pixel-font em size.</summary>
        public static int GridFor(Text text)
        {
            // The text generator works in screen pixels (font size x pixelsPerUnit).
            float em = text.resizeTextForBestFit && text.cachedTextGenerator.fontSizeUsedForBestFit > 0
                ? text.cachedTextGenerator.fontSizeUsedForBestFit
                : text.fontSize * text.pixelsPerUnit;
            int grid = Mathf.Clamp(Mathf.FloorToInt(em / Mathf.Max(8, HollowPixelsMod.FontSize())), 1, Grid());
            if (Logged.Add(Mathf.RoundToInt(em) * 100 + grid))
            {
                HollowPixelsMod.Instance.Log($"Menu text: letters {em:0} px -> pixel squares of {grid} px ({text.font?.name}, \"{Short(text.text)}\")");
            }
            return grid;
        }

        private static readonly HashSet<int> Logged = new HashSet<int>();

        private static string Short(string t) => t == null ? "" : (t.Length > 16 ? t.Substring(0, 16) : t).Replace((char)10, ' ');

        private static Material MaterialFor(int grid)
        {
            if (!ByGrid.TryGetValue(grid, out var m) || m == null)
            {
                m = new Material(PixelShaders.UiText) { hideFlags = HideFlags.HideAndDontSave, name = "HollowPixels UI pixel text x" + grid };
                m.SetFloat(GridId, grid);
                m.SetFloat(EdgeId, Cover);
                ByGrid[grid] = m;
            }
            return m;
        }

        private static bool Ours(Material m) => m != null && m.shader == PixelShaders.UiText.shader;

        /// <summary>Turns pixel letters on or off for one text. Returns true if anything changed.</summary>
        public static bool Set(Text text, bool on)
        {
            if (on && Available)
            {
                var wanted = MaterialFor(GridFor(text));
                var existing = text.GetComponent<GlyphBox>();
                if (text.material == wanted && (existing != null) == UseBox)
                {
                    return false;
                }
                if (existing != null && !UseBox)
                {
                    Object.DestroyImmediate(existing);
                    text.SetVerticesDirty();
                }
                if (!OriginalMaterials.ContainsKey(text) && !Ours(text.material))
                {
                    OriginalMaterials[text] = text.material == text.defaultMaterial ? null : text.material;
                }
                if (UseBox && text.GetComponent<GlyphBox>() == null)
                {
                    text.gameObject.AddComponent<GlyphBox>();
                }
                var canvas = text.canvas;
                if (canvas != null)
                {
                    canvas.additionalShaderChannels |= AdditionalCanvasShaderChannels.TexCoord1 | AdditionalCanvasShaderChannels.TexCoord2;
                }
                text.material = wanted;
                return true;
            }
            if (!OriginalMaterials.TryGetValue(text, out var original))
            {
                return false;
            }
            text.material = original;
            var box = text.GetComponent<GlyphBox>();
            if (box != null)
            {
                Object.Destroy(box);
            }
            OriginalMaterials.Remove(text);
            return true;
        }

        // ------------------------------------------------------------ TextMesh (e.g. the geo counter)

        private static readonly Dictionary<MeshRenderer, Material> MeshOriginals = new Dictionary<MeshRenderer, Material>();

        /// <summary>
        /// The same pixel letters for an old-style TextMesh: its renderer gets its own copy of the
        /// pixel-text material showing the font's texture. (No glyph boxes here; letters sit far
        /// enough apart in the font texture for the small sampling area.)
        /// </summary>
        public static void SetTextMesh(TextMesh tm, bool on)
        {
            var r = tm.GetComponent<MeshRenderer>();
            if (r == null || tm.font == null || tm.font.material == null)
            {
                return;
            }
            if (on && Available)
            {
                var m = r.sharedMaterial;
                if (m == null || m.shader != PixelShaders.UiText.shader)
                {
                    if (!MeshOriginals.ContainsKey(r))
                    {
                        MeshOriginals[r] = m;
                    }
                    m = new Material(PixelShaders.UiText) { hideFlags = HideFlags.HideAndDontSave, name = "HollowPixels pixel TextMesh" };
                    r.sharedMaterial = m;
                    var tint = tm.GetComponent<FollowTint>() ?? tm.gameObject.AddComponent<FollowTint>();
                    tint.Original = MeshOriginals[r];
                    tint.Ours = m;
                    tint.enabled = true;
                }
                m.mainTexture = tm.font.material.mainTexture;
                m.SetFloat(GridId, GridFor(tm, r));
                m.SetFloat(EdgeId, Cover);
                return;
            }
            if (MeshOriginals.TryGetValue(r, out var original))
            {
                var tint = tm.GetComponent<FollowTint>();
                if (tint != null)
                {
                    tint.enabled = false;
                }
                var ours = r.sharedMaterial;
                r.sharedMaterial = original;
                if (ours != null && ours != original)
                {
                    Object.Destroy(ours);
                }
                MeshOriginals.Remove(r);
            }
        }

        private static int GridFor(TextMesh tm, MeshRenderer r)
        {
            var cams = GameCameras.instance;
            Camera cam = cams != null && cams.hudCamera != null && (cams.hudCamera.cullingMask & (1 << tm.gameObject.layer)) != 0
                ? cams.hudCamera : cams != null ? cams.mainCamera : null;
            if (cam == null || string.IsNullOrEmpty(tm.text))
            {
                return Grid();
            }
            var b = r.bounds;
            float height = Mathf.Abs(cam.WorldToScreenPoint(b.max).y - cam.WorldToScreenPoint(b.min).y);
            int lines = Mathf.Max(1, tm.text.Split((char)10).Length);
            float em = height / lines;
            int grid = Mathf.Clamp(Mathf.FloorToInt(em / Mathf.Max(8, HollowPixelsMod.FontSize())), 1, Grid());
            if (Logged.Add(-(Mathf.RoundToInt(em) * 100 + grid)))
            {
                HollowPixelsMod.Instance.Log($"TextMesh: letters ~{em:0} px -> pixel squares of {grid} px ({tm.font.name}, \"{Short(tm.text)}\")");
            }
            return grid;
        }

        /// <summary>
        /// The game fades some texts (the "+380" geo pickup) by changing their original material's
        /// colour; copy that colour onto ours every frame so the fade still shows.
        /// </summary>
        internal class FollowTint : MonoBehaviour
        {
            public Material Original;
            public Material Ours;
            private static readonly int ColorId = Shader.PropertyToID("_Color");

            private void LateUpdate()
            {
                if (Original != null && Ours != null && Original.HasProperty(ColorId))
                {
                    Ours.SetColor(ColorId, Original.GetColor(ColorId));
                }
            }
        }

        /// <summary>Writes each glyph's UV box into uv1 (min) and uv2 (max) for the shader.</summary>
        internal class GlyphBox : BaseMeshEffect
        {
            private static readonly List<UIVertex> Verts = new List<UIVertex>();

            public override void ModifyMesh(VertexHelper vh)
            {
                if (!IsActive())
                {
                    return;
                }
                Verts.Clear();
                vh.GetUIVertexStream(Verts);
                // The stream is triangles: 6 vertices per glyph quad.
                for (int q = 0; q + 5 < Verts.Count; q += 6)
                {
                    Vector2 min = Verts[q].uv0, max = Verts[q].uv0;
                    for (int k = 1; k < 6; k++)
                    {
                        min = Vector2.Min(min, Verts[q + k].uv0);
                        max = Vector2.Max(max, Verts[q + k].uv0);
                    }
                    for (int k = 0; k < 6; k++)
                    {
                        var v = Verts[q + k];
                        v.uv1 = min;
                        v.uv2 = max;
                        Verts[q + k] = v;
                    }
                }
                vh.Clear();
                vh.AddUIVertexTriangleStream(Verts);
            }
        }
    }
}
