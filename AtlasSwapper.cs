using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace HollowPixels
{
    /// <summary>
    /// Puts redrawn atlases in place of the game's HUD atlases.
    /// A file Mods/HollowPixels/Replace/&lt;Collection_Name&gt;_&lt;index&gt;.png (same size and layout as the
    /// dumped atlas, made by tools/hud_pixel_kit.py pack) replaces that atlas texture.
    /// F3 reloads the files while the game runs, so edits show up without restarting.
    /// </summary>
    internal static class AtlasSwapper
    {
        public static string ReplaceDir => Path.Combine(HudDumper.ModDir, "Replace");

        // What each atlas slot showed before we touched it, and what it shows now.
        private static readonly Dictionary<string, Texture> Originals = new Dictionary<string, Texture>();
        private static readonly Dictionary<string, Texture> Current = new Dictionary<string, Texture>();

        /// <summary>The game's own texture for an atlas slot, even while a redrawn one is shown.</summary>
        public static Texture OriginalOf(string key, Texture shown) =>
            Originals.TryGetValue(key, out var original) ? original : shown;

        /// <summary>Applies every replacement file. Returns how many atlases were swapped.</summary>
        public static int Apply()
        {
            if (!Directory.Exists(ReplaceDir))
            {
                return 0;
            }

            var collections = new Dictionary<tk2dSpriteCollectionData, HashSet<string>>();
            HudDumper.CollectTk2d(HudDumper.Roots(), collections, null);

            int swapped = 0;
            foreach (var original in collections.Keys)
            {
                var data = original.inst ?? original;
                var textures = data.textures;
                if (textures == null)
                {
                    continue;
                }

                for (int i = 0; i < textures.Length; i++)
                {
                    string key = HudDumper.Safe(data.spriteCollectionName) + "_" + i;
                    string file = Path.Combine(ReplaceDir, key + ".png");

                    if (!Originals.ContainsKey(key))
                    {
                        Originals[key] = textures[i];
                    }
                    Texture shown = Current.TryGetValue(key, out var cur) ? cur : Originals[key];

                    Texture next;
                    if (File.Exists(file))
                    {
                        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                        if (!tex.LoadImage(File.ReadAllBytes(file)))
                        {
                            HollowPixelsMod.Instance.LogError("Could not read " + file);
                            continue;
                        }
                        tex.name = key + " (HollowPixels)";
                        tex.filterMode = FilterMode.Point; // keep hand-drawn pixels crisp
                        tex.wrapMode = TextureWrapMode.Clamp;
                        next = tex;
                        swapped++;
                    }
                    else
                    {
                        next = Originals[key]; // file removed: go back to the game's picture
                    }

                    if (next == shown)
                    {
                        continue;
                    }
                    Retarget(data, shown, next);
                    textures[i] = next;
                    if (shown != Originals[key] && shown != null)
                    {
                        Object.Destroy(shown);
                    }
                    Current[key] = next;
                }
            }

            HollowPixelsMod.Instance.Log("Replacement atlases active: " + swapped);
            return swapped;
        }

        /// <summary>Points every material of the atlas that showed <paramref name="from"/> at <paramref name="to"/>.</summary>
        private static void Retarget(tk2dSpriteCollectionData data, Texture from, Texture to)
        {
            var materials = new HashSet<Material>();
            AddAll(materials, data.materials);
            AddAll(materials, data.materialInsts);
            if (data.material != null)
            {
                materials.Add(data.material);
            }
            foreach (var def in data.spriteDefinitions ?? new tk2dSpriteDefinition[0])
            {
                if (def == null)
                {
                    continue;
                }
                if (def.material != null) materials.Add(def.material);
                if (def.materialInst != null) materials.Add(def.materialInst);
            }

            foreach (var mat in materials)
            {
                if (mat != null && mat.mainTexture == from)
                {
                    mat.mainTexture = to;
                }
            }
        }

        private static void AddAll(HashSet<Material> set, Material[] list)
        {
            if (list == null)
            {
                return;
            }
            foreach (var m in list)
            {
                if (m != null)
                {
                    set.Add(m);
                }
            }
        }
    }
}
