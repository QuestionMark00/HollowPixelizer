using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace HollowPixels
{
    /// <summary>
    /// Dev tool: saves every picture the HUD and menus use (tk2d atlases and Unity sprites) as PNG,
    /// plus report.txt (human readable) and layout.json (for tools/hud_pixel_kit.py): where each
    /// sprite sits in its atlas and how many screen pixels one atlas pixel covers.
    /// </summary>
    internal static class HudDumper
    {
        public static string ModDir => Path.GetDirectoryName(typeof(HudDumper).Assembly.Location);

        public static string DumpDir => Path.Combine(ModDir, "HudDump");

        /// <summary>Bump when layout.json gains fields, so the next game start re-dumps automatically.</summary>
        public const int LayoutVersion = 4;

        public static bool LayoutIsCurrent()
        {
            string path = Path.Combine(DumpDir, "layout.json");
            return File.Exists(path) && File.ReadAllText(path).Contains("\"version\":" + LayoutVersion);
        }

        /// <summary>The objects whose pictures count as "HUD and UI".</summary>
        public static List<GameObject> Roots()
        {
            var roots = new List<GameObject>();
            var cams = GameCameras.instance;
            if (cams != null && cams.hudCamera != null)
            {
                roots.Add(cams.hudCamera.gameObject);
            }
            if (UIManager.instance != null)
            {
                roots.Add(UIManager.instance.gameObject);
            }
            return roots;
        }

        /// <summary>Every tk2d atlas and animation library used under the roots, with who uses it.</summary>
        public static void CollectTk2d(
            List<GameObject> roots,
            Dictionary<tk2dSpriteCollectionData, HashSet<string>> collections,
            Dictionary<tk2dSpriteAnimation, HashSet<string>> libraries)
        {
            foreach (var root in roots)
            {
                foreach (var sprite in root.GetComponentsInChildren<tk2dBaseSprite>(true))
                {
                    if (sprite.Collection != null)
                    {
                        Use(collections, sprite.Collection, PathOf(sprite.transform));
                    }
                }
                foreach (var animator in root.GetComponentsInChildren<tk2dSpriteAnimator>(true))
                {
                    if (animator.Library == null)
                    {
                        continue;
                    }
                    if (libraries != null)
                    {
                        Use(libraries, animator.Library, PathOf(animator.transform));
                    }
                    // Animations may pull frames from collections no sprite is showing yet.
                    foreach (var clip in animator.Library.clips ?? new tk2dSpriteAnimationClip[0])
                    {
                        foreach (var frame in clip?.frames ?? new tk2dSpriteAnimationFrame[0])
                        {
                            if (frame.spriteCollection != null)
                            {
                                Use(collections, frame.spriteCollection, "(animation " + animator.Library.name + ")");
                            }
                        }
                    }
                }
            }
        }

        /// <param name="images">Also save every atlas as PNG (the tools need them; the mod itself only needs layout.json).</param>
        public static void Dump(bool images = true)
        {
            var roots = Roots();
            if (roots.Count == 0)
            {
                HollowPixelsMod.Instance.Log("HUD dump: no HUD camera yet");
                return;
            }

            Directory.CreateDirectory(Path.Combine(DumpDir, "atlases"));
            Directory.CreateDirectory(Path.Combine(DumpDir, "sprites"));

            var report = new StringBuilder();
            report.AppendLine("HollowPixels HUD/UI dump  " + DateTime.Now);
            report.AppendLine("Screen " + Screen.width + "x" + Screen.height);
            report.AppendLine();

            var collections = new Dictionary<tk2dSpriteCollectionData, HashSet<string>>();
            var libraries = new Dictionary<tk2dSpriteAnimation, HashSet<string>>();
            var unitySprites = new Dictionary<Sprite, HashSet<string>>();
            CollectTk2d(roots, collections, libraries);

            foreach (var root in roots)
            {
                foreach (var sr in root.GetComponentsInChildren<SpriteRenderer>(true))
                {
                    if (sr.sprite != null)
                    {
                        Use(unitySprites, sr.sprite, PathOf(sr.transform));
                    }
                }
                foreach (var img in root.GetComponentsInChildren<UnityEngine.UI.Image>(true))
                {
                    if (img.sprite != null)
                    {
                        Use(unitySprites, img.sprite, PathOf(img.transform));
                    }
                }
            }

            var savedTextures = new HashSet<int>();
            int tk2dSpriteTotal = 0;
            var json = new Json();
            var hudCam = GameCameras.instance != null ? GameCameras.instance.hudCamera : null;

            json.Open("{");
            json.Field("screenWidth", Screen.width);
            json.Field("screenHeight", Screen.height);
            json.Field("blockSize", HollowPixelsMod.Settings.BlockSize);
            if (hudCam != null)
            {
                json.Field("hudOrthographic", hudCam.orthographic);
                json.Field("hudOrthoSize", hudCam.orthographicSize);
                json.Field("hudPixelHeight", hudCam.pixelHeight);
            }

            // ---- tk2d atlases ----
            report.AppendLine("==================== TK2D ATLASES (" + collections.Count + ") ====================");
            json.Key("collections");
            json.Open("[");
            foreach (var pair in collections.OrderBy(p => p.Key.spriteCollectionName))
            {
                var data = pair.Key.inst ?? pair.Key;
                var allDefs = data.spriteDefinitions ?? new tk2dSpriteDefinition[0];
                var defs = allDefs.Where(d => d != null && d.Valid).ToArray();
                tk2dSpriteTotal += defs.Length;
                report.AppendLine();
                report.AppendLine("## " + data.spriteCollectionName + "  (" + defs.Length + " sprites, premultipliedAlpha=" + data.premultipliedAlpha + ")");
                report.AppendLine("   used by: " + string.Join(", ", pair.Value.Take(8).ToArray()) + (pair.Value.Count > 8 ? " ..." : ""));

                json.Open("{");
                json.Field("name", data.spriteCollectionName);
                json.Field("file", Safe(data.spriteCollectionName));
                json.Field("premultipliedAlpha", data.premultipliedAlpha);

                var textures = data.textures ?? new Texture[0];
                json.Key("textures");
                json.Open("[");
                for (int t = 0; t < textures.Length; t++)
                {
                    // Always dump the game's own picture, never our redrawn one.
                    var tex = AtlasSwapper.OriginalOf(Safe(data.spriteCollectionName) + "_" + t, textures[t]);
                    if (tex == null)
                    {
                        json.Raw("null");
                        continue;
                    }
                    string file = "atlases/" + Safe(data.spriteCollectionName) + "_" + t + ".png";
                    report.AppendLine("   texture " + t + ": " + tex.name + " " + tex.width + "x" + tex.height + " -> " + file);
                    if (images && savedTextures.Add(tex.GetInstanceID()))
                    {
                        SavePng(tex, Path.Combine(DumpDir, file));
                    }
                    json.Open("{");
                    json.Field("file", file);
                    json.Field("width", tex.width);
                    json.Field("height", tex.height);
                    json.Close("}");
                }
                json.Close("]");

                json.Key("sprites");
                json.Open("[");
                for (int i = 0; i < allDefs.Length; i++)
                {
                    var d = allDefs[i];
                    if (d == null || !d.Valid)
                    {
                        continue;
                    }
                    var tex = d.materialId >= 0 && d.materialId < textures.Length ? textures[d.materialId] : null;
                    report.AppendLine("     - " + d.name + "  tex" + d.materialId + " " + PixelRect(d, tex) + (d.flipped != tk2dSpriteDefinition.FlipMode.None ? "  (rotated in atlas)" : ""));

                    json.Open("{");
                    json.Field("id", i);
                    json.Field("name", d.name);
                    json.Field("texture", d.materialId);
                    json.Field("rotated", d.flipped != tk2dSpriteDefinition.FlipMode.None);
                    json.Field("texelSize", new[] { d.texelSize.x, d.texelSize.y });
                    json.Field("uvs", (d.uvs ?? new Vector2[0]).SelectMany(u => new[] { u.x, u.y }).ToArray());
                    json.Field("positions", (d.positions ?? new Vector3[0]).SelectMany(p => new[] { p.x, p.y }).ToArray());
                    json.Close("}");
                }
                json.Close("]");
                json.Close("}");
            }
            json.Close("]");

            // ---- where HUD sprites are drawn, and how big ----
            json.Key("objects");
            json.Open("[");
            foreach (var root in roots)
            {
                foreach (var sprite in root.GetComponentsInChildren<tk2dBaseSprite>(true))
                {
                    var def = sprite.CurrentSprite;
                    if (sprite.Collection == null || def == null)
                    {
                        continue;
                    }
                    var scale = sprite.transform.lossyScale;
                    json.Open("{");
                    json.Field("path", PathOf(sprite.transform));
                    json.Field("collection", (sprite.Collection.inst ?? sprite.Collection).spriteCollectionName);
                    json.Field("sprite", def.name);
                    json.Field("active", sprite.gameObject.activeInHierarchy);
                    json.Field("lossyScale", new[] { scale.x, scale.y });
                    if (hudCam != null && hudCam.orthographic && hudCam.orthographicSize > 0f)
                    {
                        // Screen pixels covered by one atlas pixel of this sprite.
                        float pxPerWorld = hudCam.pixelHeight / (2f * hudCam.orthographicSize);
                        json.Field("screenPxPerTexel", Mathf.Abs(def.texelSize.y * scale.y) * pxPerWorld);
                    }
                    json.Close("}");
                }
            }
            json.Close("]");

            // ---- animations: which sprites play together (a clip belongs to one HUD element) ----
            json.Key("clips");
            json.Open("[");
            foreach (var library in libraries.Keys)
            {
                foreach (var clip in library.clips ?? new tk2dSpriteAnimationClip[0])
                {
                    if (clip == null || clip.Empty)
                    {
                        continue;
                    }
                    json.Open("{");
                    json.Field("library", library.name);
                    json.Field("name", clip.name);
                    json.Key("frames");
                    json.Open("[");
                    foreach (var frame in (clip.frames ?? new tk2dSpriteAnimationFrame[0]).GroupBy(f => new { f.spriteCollection, f.spriteId }).Select(g => g.First()))
                    {
                        if (frame.spriteCollection == null)
                        {
                            continue;
                        }
                        var col = frame.spriteCollection.inst ?? frame.spriteCollection;
                        json.Open("{");
                        json.Field("collection", col.spriteCollectionName);
                        json.Field("id", frame.spriteId);
                        json.Close("}");
                    }
                    json.Close("]");
                    json.Close("}");
                }
            }
            json.Close("]");

            // ---- Unity sprite atlases (charms, map, menus): every loaded sprite's box, and how big it is drawn ----
            WriteUnityTextures(json, unitySprites.Keys, hudCam);

            json.Field("version", LayoutVersion);
            json.Close("}");
            File.WriteAllText(Path.Combine(DumpDir, "layout.json"), json.ToString());

            // ---- tk2d animations ----
            int frameTotal = 0;
            report.AppendLine();
            report.AppendLine("==================== TK2D ANIMATIONS (" + libraries.Count + " libraries) ====================");
            foreach (var pair in libraries.OrderBy(p => p.Key.name))
            {
                var clips = pair.Key.clips ?? new tk2dSpriteAnimationClip[0];
                report.AppendLine();
                report.AppendLine("## " + pair.Key.name + "  (" + clips.Length + " clips)  used by: " + string.Join(", ", pair.Value.Take(4).ToArray()));
                foreach (var clip in clips)
                {
                    if (clip == null || clip.Empty)
                    {
                        continue;
                    }
                    var frames = clip.frames ?? new tk2dSpriteAnimationFrame[0];
                    frameTotal += frames.Length;
                    var unique = frames.Select(f => f.spriteId).Distinct().Count();
                    report.AppendLine("   " + clip.name + ": " + frames.Length + " frames (" + unique + " unique) @ " + clip.fps + " fps");
                }
            }

            // ---- Unity sprites (menus, UI images) ----
            report.AppendLine();
            report.AppendLine("==================== UNITY SPRITES (" + unitySprites.Count + ") ====================");
            foreach (var group in unitySprites.Keys.Where(sp => sp.texture != null).GroupBy(sp => sp.texture).OrderBy(g => g.Key.name))
            {
                var tex = group.Key;
                string file = "sprites/" + Safe(tex.name) + "_" + tex.GetInstanceID() + ".png";
                report.AppendLine();
                report.AppendLine("## texture " + tex.name + " " + tex.width + "x" + tex.height + " -> " + file);
                if (images && savedTextures.Add(tex.GetInstanceID()))
                {
                    SavePng(tex, Path.Combine(DumpDir, file));
                }
                foreach (var sp in group)
                {
                    Rect r;
                    try { r = sp.textureRect; } catch { r = sp.rect; }
                    report.AppendLine("   - " + sp.name + " [" + (int)r.x + "," + (int)(tex.height - r.yMax) + " " + (int)r.width + "x" + (int)r.height + "]  used by: " + string.Join(", ", unitySprites[sp].Take(3).ToArray()));
                }
            }

            var summary = new StringBuilder();
            summary.AppendLine("SUMMARY");
            summary.AppendLine("  tk2d atlases: " + collections.Count + ", sprites in them: " + tk2dSpriteTotal);
            summary.AppendLine("  tk2d animation libraries: " + libraries.Count + ", total frames: " + frameTotal);
            summary.AppendLine("  Unity sprites: " + unitySprites.Count + " on " + unitySprites.Keys.Where(sp => sp.texture != null).Select(sp => sp.texture).Distinct().Count() + " textures");
            summary.AppendLine("  PNG files written: " + savedTextures.Count);
            summary.AppendLine();

            File.WriteAllText(Path.Combine(DumpDir, "report.txt"), summary.ToString() + report);
            HollowPixelsMod.Instance.Log("HUD dump written to " + DumpDir + "\n" + summary);
        }

        /// <summary>Key the mod and tools use for a Unity texture: its name and size.</summary>
        public static string TextureKey(Texture tex) => Safe(tex.name) + "_" + tex.width + "x" + tex.height;

        private static void WriteUnityTextures(Json json, IEnumerable<Sprite> used, Camera hudCam)
        {
            var textures = used.Where(s => s != null && s.texture != null).Select(s => s.texture).Distinct().ToList();
            var allSprites = Resources.FindObjectsOfTypeAll<Sprite>();

            // On-screen size of each sprite where something draws it right now.
            var scales = new Dictionary<Texture2D, List<float>>();
            float pxPerWorld = hudCam != null && hudCam.orthographic && hudCam.orthographicSize > 0
                ? hudCam.pixelHeight / (2f * hudCam.orthographicSize) : 0f;
            foreach (var root in Roots())
            {
                foreach (var sr in root.GetComponentsInChildren<SpriteRenderer>(true))
                {
                    if (sr.sprite == null || sr.sprite.texture == null || pxPerWorld <= 0f)
                    {
                        continue;
                    }
                    float v = Mathf.Abs(sr.transform.lossyScale.y) / sr.sprite.pixelsPerUnit * pxPerWorld;
                    if (v > 0f) AddScale(scales, sr.sprite.texture, v);
                }
                foreach (var img in root.GetComponentsInChildren<UnityEngine.UI.Image>(true))
                {
                    if (img.sprite == null || img.sprite.texture == null || img.type != UnityEngine.UI.Image.Type.Simple || img.canvas == null)
                    {
                        continue;
                    }
                    var corners = new Vector3[4];
                    img.rectTransform.GetWorldCorners(corners);
                    var canvas = img.canvas.rootCanvas;
                    float height;
                    if (canvas.renderMode == RenderMode.ScreenSpaceOverlay)
                    {
                        height = Mathf.Abs(corners[1].y - corners[0].y);
                    }
                    else
                    {
                        var cam = canvas.worldCamera != null ? canvas.worldCamera : hudCam;
                        if (cam == null) continue;
                        height = Mathf.Abs(cam.WorldToScreenPoint(corners[1]).y - cam.WorldToScreenPoint(corners[0]).y);
                    }
                    float v = height / Mathf.Max(1f, img.sprite.rect.height);
                    if (v > 0f && !float.IsInfinity(v)) AddScale(scales, img.sprite.texture, v);
                }
            }

            json.Key("unityTextures");
            json.Open("[");
            foreach (var tex in textures)
            {
                json.Open("{");
                json.Field("key", TextureKey(tex));
                json.Field("name", tex.name);
                json.Field("file", "sprites/" + Safe(tex.name) + "_" + tex.GetInstanceID() + ".png");
                json.Field("width", tex.width);
                json.Field("height", tex.height);
                json.Field("format", tex.format.ToString());
                json.Field("mipmaps", tex.mipmapCount);
                if (scales.TryGetValue(tex, out var list) && list.Count > 0)
                {
                    list.Sort();
                    json.Field("screenPxPerTexel", list[list.Count / 2]);
                }
                json.Key("sprites");
                json.Open("[");
                foreach (var sp in allSprites.Where(s => s != null && s.texture == tex))
                {
                    Rect r;
                    bool packedTight = false;
                    try { r = sp.textureRect; } catch { r = sp.rect; packedTight = true; }
                    json.Open("{");
                    json.Field("name", sp.name);
                    // Pixels from the top-left, like the dumped PNG.
                    json.Field("rect", new[] { r.x, tex.height - r.yMax, r.width, r.height });
                    json.Field("rotated", sp.packed && sp.packingRotation != SpritePackingRotation.None);
                    json.Field("tight", packedTight || (sp.packed && sp.packingMode == SpritePackingMode.Tight));
                    // Exact shape in the atlas: mesh UVs (0..1, bottom-left origin) and triangle indices.
                    json.Field("uv", sp.uv.SelectMany(u => new[] { u.x, u.y }).ToArray());
                    json.Field("tris", sp.triangles.Select(t => (float)t).ToArray());
                    json.Close("}");
                }
                json.Close("]");
                json.Close("}");
            }
            json.Close("]");
        }

        private static void AddScale(Dictionary<Texture2D, List<float>> map, Texture2D tex, float value)
        {
            if (!map.TryGetValue(tex, out var list))
            {
                list = new List<float>();
                map[tex] = list;
            }
            list.Add(value);
        }

        public static void Use<T>(Dictionary<T, HashSet<string>> map, T key, string user)
        {
            if (!map.TryGetValue(key, out var users))
            {
                users = new HashSet<string>();
                map[key] = users;
            }
            users.Add(user);
        }

        private static string PathOf(Transform t)
        {
            var parts = new List<string>();
            for (; t != null && parts.Count < 4; t = t.parent)
            {
                parts.Insert(0, t.name);
            }
            return string.Join("/", parts.ToArray());
        }

        /// <summary>The sprite's box in the atlas, in pixels from the top-left: [x,y wxh].</summary>
        private static string PixelRect(tk2dSpriteDefinition d, Texture tex)
        {
            if (tex == null || d.uvs == null || d.uvs.Length == 0)
            {
                return "[?]";
            }
            float minX = d.uvs.Min(u => u.x), maxX = d.uvs.Max(u => u.x);
            float minY = d.uvs.Min(u => u.y), maxY = d.uvs.Max(u => u.y);
            int x = Mathf.RoundToInt(minX * tex.width);
            int y = Mathf.RoundToInt((1f - maxY) * tex.height);
            int w = Mathf.RoundToInt((maxX - minX) * tex.width);
            int h = Mathf.RoundToInt((maxY - minY) * tex.height);
            return "[" + x + "," + y + " " + w + "x" + h + "]";
        }

        /// <summary>File-name-safe version of a collection or texture name (also used for Replace/ files).</summary>
        public static string Safe(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return "unnamed";
            }
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(c, '_');
            }
            return name.Replace(' ', '_');
        }

        /// <summary>Game textures aren't CPU-readable, so copy through the GPU first.</summary>
        internal static void SavePng(Texture tex, string path)
        {
            var rt = RenderTexture.GetTemporary(tex.width, tex.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
            var previous = RenderTexture.active;
            try
            {
                Graphics.Blit(tex, rt);
                RenderTexture.active = rt;
                var copy = new Texture2D(tex.width, tex.height, TextureFormat.RGBA32, false);
                copy.ReadPixels(new Rect(0, 0, tex.width, tex.height), 0, 0);
                copy.Apply();
                File.WriteAllBytes(path, copy.EncodeToPNG());
                UnityEngine.Object.Destroy(copy);
            }
            catch (Exception e)
            {
                HollowPixelsMod.Instance.LogError("Could not save " + tex.name + ": " + e.Message);
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        /// <summary>Tiny JSON writer (the game's Newtonsoft is fine too, but this keeps the mod dependency-free).</summary>
        private class Json
        {
            private readonly StringBuilder sb = new StringBuilder();
            private bool needComma;

            public void Open(string bracket) { Sep(); sb.Append(bracket); needComma = false; }
            public void Close(string bracket) { sb.Append(bracket); needComma = true; }
            public void Key(string key) { Sep(); sb.Append(Quote(key)).Append(':'); needComma = false; }
            public void Raw(string value) { Sep(); sb.Append(value); needComma = true; }
            public void Field(string key, string value) { Key(key); Raw(value == null ? "null" : Quote(value)); }
            public void Field(string key, int value) { Key(key); Raw(value.ToString(CultureInfo.InvariantCulture)); }
            public void Field(string key, float value) { Key(key); Raw(Num(value)); }
            public void Field(string key, bool value) { Key(key); Raw(value ? "true" : "false"); }
            public void Field(string key, float[] values) { Key(key); Raw("[" + string.Join(",", values.Select(Num).ToArray()) + "]"); }
            public override string ToString() => sb.ToString();

            private void Sep() { if (needComma) sb.Append(','); }
            private static string Num(float f) => float.IsNaN(f) || float.IsInfinity(f) ? "0" : f.ToString("R", CultureInfo.InvariantCulture);
            private static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n") + "\"";
        }
    }
}
