using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;

namespace HollowPixels
{
    /// <summary>
    /// Dev report (ModLog): everything visible on the HUD camera that is NOT drawn as pixel art yet:
    /// textures the UI art doesn't cover, texts whose font isn't a pixel font. Runs once a few
    /// seconds after a save loads, and with Ctrl+Shift+1.
    /// </summary>
    internal static class HudCheck
    {
        public static void Report()
        {
            var cams = GameCameras.instance;
            if (cams == null || cams.hudCamera == null)
            {
                return;
            }
            var log = HollowPixelsMod.Instance;
            log.Log("[HUD check] --- textures on the HUD ---");
            var seen = new HashSet<Texture>();
            foreach (var r in cams.hudCamera.GetComponentsInChildren<Renderer>(false))
            {
                if (!r.enabled || r is ParticleSystemRenderer)
                {
                    continue;
                }
                foreach (var m in r.sharedMaterials)
                {
                    var tex = m != null && m.HasProperty("_MainTex") ? m.mainTexture : null;
                    if (tex == null || !seen.Add(tex))
                    {
                        continue;
                    }
                    var sprite = r.GetComponent<tk2dBaseSprite>();
                    string what = sprite != null && sprite.Collection != null
                        ? "tk2d " + (sprite.Collection.inst ?? sprite.Collection).spriteCollectionName
                        : r is SpriteRenderer sr && sr.sprite != null ? "sprite " + sr.sprite.name : r.GetType().Name;
                    bool pixel = UiArtSwapper.Handles(tex) || tex.name.Contains("HollowPixels") || tex.filterMode == FilterMode.Point;
                    log.Log($"[HUD check] {(pixel ? "pixel " : "SMOOTH")} {tex.name} {tex.width}x{tex.height} ({what}, {m.shader.name}) at {Path(r.transform)}");
                    // Other textures the material reads (masks, alpha cut-outs).
                    foreach (string prop in m.GetTexturePropertyNames())
                    {
                        var other = m.GetTexture(prop);
                        if (prop != "_MainTex" && other != null)
                        {
                            log.Log($"[HUD check]     also {prop} = {other.name} {other.width}x{other.height} filter {other.filterMode}");
                        }
                    }
                }
            }
            log.Log("[HUD check] --- texts on the HUD ---");
            var fonts = new HashSet<string>();
            foreach (var t in cams.hudCamera.GetComponentsInChildren<TMP_Text>(false))
            {
                var mat = t.fontSharedMaterial;
                string tex = mat != null && mat.mainTexture != null ? mat.mainTexture.name : "-";
                string key = (t.font != null ? t.font.name : "-") + "|" + tex;
                if (fonts.Add(key))
                {
                    log.Log($"[HUD check] {(tex.StartsWith("px_") ? "pixel " : "SMOOTH")} TMP font {(t.font != null ? t.font.name : "-")}, atlas {tex}, \"{Short(t.text)}\" at {Path(t.transform)}");
                }
            }
            foreach (var t in cams.hudCamera.GetComponentsInChildren<UnityEngine.UI.Text>(false))
            {
                string key = "ui|" + (t.font != null ? t.font.name : "-");
                if (fonts.Add(key))
                {
                    log.Log($"[HUD check] UI.Text font {(t.font != null ? t.font.name : "-")}, material {(t.material != null ? t.material.name : "-")}, \"{Short(t.text)}\" at {Path(t.transform)}");
                }
            }
        }

        private static string Short(string s) => s == null ? "" : (s.Length > 20 ? s.Substring(0, 20) : s).Replace((char)10, ' ');

        private static string Path(Transform t)
        {
            var parts = new List<string>();
            for (int i = 0; t != null && i < 5; i++, t = t.parent)
            {
                parts.Add(t.name);
            }
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }
    }
}
