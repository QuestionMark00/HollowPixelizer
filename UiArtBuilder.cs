using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace HollowPixels
{
    /// <summary>
    /// Makes the pixel-art UI (charms, map, borders, HUD...) on the player's PC from the game's own
    /// textures, so none of the game's art ships with the mod. Works like tools/ui_art_kit.py
    /// (UiArtCore is the same code): needs HudDump/layout.json, which the mod writes the first time a
    /// save is loaded, then redraws each UI texture for every pixel size as soon as the game has it
    /// in memory, one texture at a time on a worker thread. Results: UiArt/b&lt;size&gt;/&lt;key&gt;.rgba.gz.
    /// Textures that already have art (from the tools or an earlier run) are skipped.
    /// </summary>
    internal static class UiArtBuilder
    {
        private class Work
        {
            public UiArtCore.Plan Plan;
            public string Error;
        }

        private static List<UiArtCore.Plan> plans;
        private static readonly HashSet<string> Started = new HashSet<string>();
        private static readonly Queue<Work> Done = new Queue<Work>();
        private static bool busy;
        private static int made;
        private static float nextCheck;

        public static bool Busy => busy;

        private static bool Complete(UiArtCore.Plan plan) =>
            UiArtCore.Sizes.All(n => File.Exists(UiArtSwapper.SourceFile(n, plan.Key)));

        /// <summary>Called every frame by the driver.</summary>
        public static void Update()
        {
            lock (Done)
            {
                while (Done.Count > 0)
                {
                    var w = Done.Dequeue();
                    busy = false;
                    if (w.Error != null)
                    {
                        HollowPixelsMod.Instance.LogError($"UI art {w.Plan.Key}: {w.Error}");
                        continue;
                    }
                    made++;
                    HollowPixelsMod.Instance.Log($"UI art made: {w.Plan.Key} ({w.Plan.Regions.Count} sprites, {UiArtCore.Sizes.Length} sizes)");
                    UiArtSwapper.Load(); // the swapper picks it up at its next check
                }
            }
            if (busy || Time.unscaledTime < nextCheck)
            {
                return;
            }
            nextCheck = Time.unscaledTime + 5f;

            if (plans == null)
            {
                if (!HudDumper.LayoutIsCurrent())
                {
                    return; // written the first time a save is loaded
                }
                try
                {
                    plans = UiArtCore.Plans(JObject.Parse(File.ReadAllText(Path.Combine(HudDumper.DumpDir, "layout.json"))));
                }
                catch (System.Exception e)
                {
                    HollowPixelsMod.Instance.LogError("UI art: could not read layout.json: " + e.Message);
                    plans = new List<UiArtCore.Plan>();
                    return;
                }
                int todo = plans.Count(p => !Complete(p));
                if (todo > 0)
                {
                    HollowPixelsMod.Instance.Log($"UI art: {todo} of {plans.Count} textures still to be made");
                }
            }

            var missing = plans.Where(p => !Started.Contains(p.Key) && !Complete(p)).ToList();
            if (missing.Count == 0)
            {
                return;
            }
            var found = UiArtSwapper.FindTextures(missing.Select(p => p.Key).ToList());
            var plan = missing.FirstOrDefault(p => found.ContainsKey(p.Key));
            if (plan == null)
            {
                return; // not loaded yet (map, journal...): try again when they are
            }
            var tex = UiArtSwapper.Original(plan.Key, found[plan.Key]);
            if (tex.width != plan.Width || tex.height != plan.Height)
            {
                Started.Add(plan.Key);
                HollowPixelsMod.Instance.LogError($"UI art {plan.Key}: texture is {tex.width}x{tex.height}, layout says {plan.Width}x{plan.Height}");
                return;
            }
            Started.Add(plan.Key);
            busy = true;
            Read(tex, plan);
        }

        /// <summary>Reads the texture back without stalling the game, then redraws it on a worker thread.</summary>
        private static void Read(Texture2D tex, UiArtCore.Plan plan)
        {
            int w = tex.width, h = tex.height;
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
            Graphics.Blit(tex, rt);
            AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBA32, request =>
            {
                RenderTexture.ReleaseTemporary(rt);
                if (request.hasError)
                {
                    lock (Done)
                    {
                        Done.Enqueue(new Work { Plan = plan, Error = "could not read the texture" });
                    }
                    return;
                }
                var bottomUp = request.GetData<byte>().ToArray();
                ThreadPool.QueueUserWorkItem(_ => Make(plan, bottomUp, w, h));
            });
        }

        private static void Make(UiArtCore.Plan plan, byte[] bottomUp, int w, int h)
        {
            var work = new Work { Plan = plan };
            try
            {
                var src = Flip(bottomUp, w, h); // UiArtCore works top row first, like the PNG tools
                foreach (int size in UiArtCore.Sizes)
                {
                    string file = UiArtSwapper.SourceFile(size, plan.Key);
                    if (File.Exists(file))
                    {
                        continue;
                    }
                    var art = Flip(UiArtCore.Draw(plan, src, size), w, h);
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    string temp = file + ".tmp";
                    using (var stream = File.Create(temp))
                    using (var gz = new GZipStream(stream, CompressionMode.Compress))
                    {
                        gz.Write(art, 0, art.Length);
                    }
                    if (File.Exists(file)) File.Delete(file);
                    File.Move(temp, file);
                }
            }
            catch (System.Exception e)
            {
                work.Error = e.Message;
            }
            lock (Done)
            {
                Done.Enqueue(work);
            }
        }

        private static byte[] Flip(byte[] rgba, int w, int h)
        {
            var flipped = new byte[rgba.Length];
            int row = w * 4;
            for (int y = 0; y < h; y++)
            {
                System.Buffer.BlockCopy(rgba, y * row, flipped, (h - 1 - y) * row, row);
            }
            return flipped;
        }
    }
}
