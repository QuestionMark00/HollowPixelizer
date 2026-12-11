using System.Collections.Generic;
using UnityEngine;

namespace HollowPixels
{
    /// <summary>
    /// Masks the HUD draws through (the soul orb's round shape: the liquid's material reads an
    /// "_AlphaTex" mask laid over the "mask" object). The liquid is pixel art, but a smooth mask
    /// would still cut it into a smooth circle, so the mask is redrawn in pixels of the UI pixel
    /// size too, measured from how big the mask object is on screen. Made from the texture in
    /// memory (tiny), so nothing is stored.
    /// </summary>
    internal static class HudMasks
    {
        private class Swap
        {
            public Material Material;
            public Texture Original;
            public Texture2D Pixel;
            public int Size;
        }

        private static readonly Dictionary<Material, Swap> Swaps = new Dictionary<Material, Swap>();
        private static readonly int AlphaTex = Shader.PropertyToID("_AlphaTex");

        /// <summary>Called with the UI pixel size (0 = original) whenever UI art is applied.</summary>
        public static void Apply(int size)
        {
            var cams = GameCameras.instance;
            if (cams == null || cams.hudCamera == null)
            {
                return;
            }
            foreach (var r in cams.hudCamera.GetComponentsInChildren<Renderer>(true))
            {
                var m = r.sharedMaterial;
                if (m == null || !m.HasProperty(AlphaTex))
                {
                    continue;
                }
                if (!Swaps.TryGetValue(m, out var swap))
                {
                    var tex = m.GetTexture(AlphaTex);
                    if (tex == null)
                    {
                        continue;
                    }
                    swap = new Swap { Material = m, Original = tex };
                    Swaps[m] = swap;
                }
                if (swap.Size == size)
                {
                    continue;
                }
                if (swap.Pixel != null)
                {
                    Object.Destroy(swap.Pixel);
                    swap.Pixel = null;
                }
                swap.Size = size;
                if (size <= 0)
                {
                    m.SetTexture(AlphaTex, swap.Original);
                    continue;
                }
                float pxPerTexel = MaskScale(cams.hudCamera, r, swap.Original);
                float texels = pxPerTexel > 0 ? size / pxPerTexel : 0;
                if (texels <= 1.15f)
                {
                    m.SetTexture(AlphaTex, swap.Original);
                    continue;
                }
                swap.Pixel = Redraw(swap.Original, texels);
                m.SetTexture(AlphaTex, swap.Pixel);
                HollowPixelsMod.Instance.Log($"HUD mask {swap.Original.name}: {pxPerTexel:0.00} px per texel, redrawn at x{size}");
            }
        }

        /// <summary>Screen pixels per mask texel: the mask spans the "mask" object next to the masked sprite.</summary>
        private static float MaskScale(Camera cam, Renderer masked, Texture tex)
        {
            Renderer area = null;
            var parent = masked.transform.parent;
            if (parent != null)
            {
                foreach (Transform child in parent)
                {
                    if (child.name == "mask" && child.GetComponent<Renderer>() is Renderer mr)
                    {
                        area = mr;
                    }
                }
            }
            var b = (area ?? masked).bounds;
            float width = Mathf.Abs(cam.WorldToScreenPoint(b.max).x - cam.WorldToScreenPoint(b.min).x);
            return width / tex.width;
        }

        private static Texture2D Redraw(Texture original, float texels)
        {
            int w = original.width, h = original.height;
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
            var previous = RenderTexture.active;
            Graphics.Blit(original, rt);
            RenderTexture.active = rt;
            var read = new Texture2D(w, h, TextureFormat.RGBA32, false);
            read.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(rt);

            var bytes = read.GetRawTextureData(); // RGBA, bottom row first: fine for a whole-texture redraw
            var art = UiArtCore.Pixelate(bytes, w, h, texels);
            read.LoadRawTextureData(art);
            read.filterMode = FilterMode.Point;
            read.wrapMode = TextureWrapMode.Clamp;
            read.name = original.name + " (HollowPixels)";
            read.Apply(false, true);
            return read;
        }
    }
}
