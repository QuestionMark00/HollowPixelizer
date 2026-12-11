using System.IO;
using System.Linq;
using UnityEngine;

namespace HollowPixels
{
    /// <summary>
    /// Loads the shader bundle (Mods/HollowPixels/Bundles/hp_shaders), built from
    /// HollowColorsUnity/Assets/HollowPixels with Unity 2020.2.2f1. Without it the mod falls back to averaging.
    /// </summary>
    internal static class PixelShaders
    {
        /// <summary>"Dominant colour" downscale material, or null if the bundle is missing.</summary>
        public static Material Dominant { get; private set; }

        /// <summary>Menu text drawn as pixel letters (legacy UI Text), or null.</summary>
        public static Material UiText { get; private set; }

        /// <summary>CRT look over the finished frame (beam smear, scanlines, RGB mask), or null.</summary>
        public static Material Crt { get; private set; }

        private static readonly int BlurId = Shader.PropertyToID("_Blur");
        private static readonly int ScanId = Shader.PropertyToID("_Scan");
        private static readonly int MaskId = Shader.PropertyToID("_Mask");
        private static readonly int CurveId = Shader.PropertyToID("_Curve");
        private static readonly int VignetteId = Shader.PropertyToID("_Vignette");

        /// <summary>CRT tube shape presets: (curvature, vignette) for flat / slight / round.</summary>
        private static readonly Vector2[] CrtShapes = { Vector2.zero, new Vector2(0.06f, 0.25f), new Vector2(0.12f, 0.4f) };

        /// <summary>CRT strength presets: (horizontal blend in big pixels, scanline depth, mask strength).</summary>
        private static readonly Vector3[] CrtLevels = { Vector3.zero, new Vector3(0.35f, 0.35f, 0.12f), new Vector3(0.5f, 0.6f, 0.25f) };

        /// <summary>True when the CRT look should be drawn this frame.</summary>
        public static bool CrtOn
        {
            get
            {
                var s = HollowPixelsMod.Settings;
                return Crt != null && s.Enabled && s.Crt > 0 && s.BlockSize > 1;
            }
        }

        /// <summary>Draws the CRT look from source into destination (one big pixel = BlockSize screen pixels).</summary>
        public static void DrawCrt(RenderTexture source, RenderTexture destination)
        {
            var s = HollowPixelsMod.Settings;
            var l = CrtLevels[Mathf.Clamp(s.Crt, 0, CrtLevels.Length - 1)];
            Crt.SetFloat(BlockId, s.BlockSize);
            Crt.SetFloat(BlurId, l.x);
            Crt.SetFloat(ScanId, l.y);
            Crt.SetFloat(MaskId, l.z);
            var shape = CrtShapes[Mathf.Clamp(s.CrtCurve, 0, CrtShapes.Length - 1)];
            Crt.SetFloat(CurveId, shape.x);
            Crt.SetFloat(VignetteId, shape.y);
            Graphics.Blit(source, destination, Crt, 0);
        }

        private static readonly int BlockId = Shader.PropertyToID("_Block");
        private static readonly int OutSizeId = Shader.PropertyToID("_OutSize");

        public static void Load()
        {
            string path = Path.Combine(Path.Combine(HudDumper.ModDir, "Bundles"), "hp_shaders");
            if (!File.Exists(path))
            {
                HollowPixelsMod.Instance.LogWarn("No shader bundle at " + path + " - using plain averaging");
                return;
            }

            var bundle = AssetBundle.LoadFromFile(path);
            if (bundle == null)
            {
                HollowPixelsMod.Instance.LogError("Could not open " + path);
                return;
            }

            var shader = bundle.LoadAllAssets<Shader>().FirstOrDefault(s => s.name == "Hidden/HollowPixels/Dominant");
            if (shader == null || !shader.isSupported)
            {
                HollowPixelsMod.Instance.LogError("Dominant-colour shader missing or not supported on this GPU");
                return;
            }

            Dominant = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            var text = bundle.LoadAllAssets<Shader>().FirstOrDefault(s => s.name == "Hidden/HollowPixels/UIPixelText");
            if (text != null && text.isSupported)
            {
                UiText = new Material(text) { hideFlags = HideFlags.HideAndDontSave, name = "HollowPixels UI pixel text" };
            }
            var crt = bundle.LoadAllAssets<Shader>().FirstOrDefault(s => s.name == "Hidden/HollowPixels/CRT");
            if (crt != null && crt.isSupported)
            {
                Crt = new Material(crt) { hideFlags = HideFlags.HideAndDontSave, name = "HollowPixels CRT" };
            }
            HollowPixelsMod.Instance.Log("Dominant-colour shader loaded (" + Dominant.passCount + " passes), pixel text shader " + (UiText != null ? "loaded" : "missing") +
                ", CRT shader " + (Crt != null ? "loaded" : "missing"));
        }

        private static readonly int PrevTexId = Shader.PropertyToID("_PrevTex");
        private static readonly int PrevShiftId = Shader.PropertyToID("_PrevShift");
        private static readonly int UseHistoryId = Shader.PropertyToID("_UseHistory");
        private static readonly int DarkBiasId = Shader.PropertyToID("_DarkBias");

        /// <summary>
        /// Shrinks source into target, each pixel the dominant colour of its block (dark outlines
        /// favoured). With a previous frame, close calls keep last frame's choice to stop flicker.
        /// </summary>
        public static void DrawDominant(RenderTexture source, RenderTexture target, int block,
            RenderTexture previous, Vector2Int cameraMovedBlocks)
        {
            var s = HollowPixelsMod.Settings;
            Dominant.SetFloat(BlockId, block);
            Dominant.SetVector(OutSizeId, new Vector4(target.width, target.height, 0, 0));
            Dominant.SetFloat(DarkBiasId, s.KeepOutlines ? 0.3f : 0.5f);
            Dominant.SetFloat(UseHistoryId, previous != null ? 1f : 0f);
            Dominant.SetTexture(PrevTexId, previous != null ? previous : Texture2D.blackTexture);
            Dominant.SetVector(PrevShiftId, new Vector4(cameraMovedBlocks.x, cameraMovedBlocks.y, 0, 0));
            Graphics.Blit(source, target, Dominant, 0); // pass 0 only (pass 1 is the light steps)
        }

        private static readonly int StepsId = Shader.PropertyToID("_Steps");
        private static readonly int DitherId = Shader.PropertyToID("_Dither");
        private static readonly int DitherOffsetId = Shader.PropertyToID("_DitherOffset");
        private static readonly int PaletteTexId = Shader.PropertyToID("_PaletteTex");
        private static readonly int PaletteCountId = Shader.PropertyToID("_PaletteCount");
        private static readonly int PaletteSpreadId = Shader.PropertyToID("_PaletteSpread");

        /// <summary>Brightness steps used by "light steps" (on a square-root curve).</summary>
        public const int LightStepCount = 8;

        /// <summary>
        /// Blows the small picture up to the screen. With "light steps" on, brightness is drawn in a
        /// few bands (optionally dithered), so glows and fog look hand-shaded instead of blurred.
        /// </summary>
        public static void Present(RenderTexture small, RenderTexture destination, Vector2 shift)
        {
            var s = HollowPixelsMod.Settings;
            int mode = s.LightSteps;
            bool palette = s.PaletteColors > 0 && Palette.Count > 0 && Palette.Texture != null;
            bool shading = (mode != 0 || palette) && Dominant != null && Dominant.passCount >= 2;
            if (!shading)
            {
                Enlarge(small, destination, shift);
                return;
            }
            Dominant.SetFloat(StepsId, mode > 0 ? LightStepCount : 0f);
            Dominant.SetFloat(DitherId, mode == 2 ? 1f : 0f);
            Dominant.SetFloat(PaletteCountId, palette ? Palette.Count : 0f);
            Dominant.SetFloat(PaletteSpreadId, palette && s.PaletteDither ? Palette.Spread : 0f);
            if (palette)
            {
                Dominant.SetTexture(PaletteTexId, Palette.Texture);
            }
            var cam = PixelFilter.CameraBlock;
            Dominant.SetVector(DitherOffsetId, new Vector4(cam.x, cam.y, 0, 0));
            if (shift == Vector2.zero)
            {
                Graphics.Blit(small, destination, Dominant, 1);
                return;
            }
            // Pass 1 works one big pixel at a time, so it can run on the small picture first and the
            // shifted enlargement comes after.
            var shaded = RenderTexture.GetTemporary(small.width, small.height, 0, small.format);
            shaded.filterMode = FilterMode.Point;
            Graphics.Blit(small, shaded, Dominant, 1);
            Enlarge(shaded, destination, shift);
            RenderTexture.ReleaseTemporary(shaded);
        }

        /// <summary>Blows the small picture up with hard edges, slid by shift (texture coordinates) for
        /// smooth scrolling. The edge big pixels stretch over the sliver the slide uncovers.</summary>
        private static void Enlarge(RenderTexture small, RenderTexture destination, Vector2 shift)
        {
            if (shift == Vector2.zero)
            {
                Graphics.Blit(small, destination);
                return;
            }
            var wrap = small.wrapMode;
            small.wrapMode = TextureWrapMode.Clamp;
            Graphics.Blit(small, destination, Vector2.one, shift);
            small.wrapMode = wrap;
        }
    }
}
