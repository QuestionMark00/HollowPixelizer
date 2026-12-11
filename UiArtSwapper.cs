using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using UnityEngine;

namespace HollowPixels
{
    /// <summary>
    /// UI art (charms, map, inventory borders, HUD, menu ornaments) redrawn as pixel art by
    /// tools/ui_art_kit.py for each pixel size: UiArt/b&lt;size&gt;/&lt;texture key&gt;.png, same size and
    /// layout as the game's texture. The picture is copied straight into the game's own texture on
    /// the GPU (compressed to its format first), so every sprite, material and script that uses the
    /// texture shows the new art with nothing else to rewire. The original is kept and copied back
    /// for size 0 (off).
    /// </summary>
    internal static class UiArtSwapper
    {
        private class Slot
        {
            public Texture2D Texture;     // the game's texture
            public Texture2D Backup;      // its original pixels
            public FilterMode Filter;
            public int Size;              // pixel size shown now, 0 = original
            public int Loading;           // pixel size being read from the cache (0 = none)
        }

        private class Loaded
        {
            public Slot Slot;
            public string Key;
            public int Size;
            public byte[] Data;
            public string Error;
        }

        // Compressed art read on a worker thread, waiting to be uploaded on the main thread.
        private static readonly Queue<Loaded> Ready = new Queue<Loaded>();

        public static string ArtDir => Path.Combine(HudDumper.ModDir, "UiArt");

        private static readonly Dictionary<string, Slot> Slots = new Dictionary<string, Slot>();
        private static HashSet<string> keys = new HashSet<string>();

        /// <summary>Pixel sizes that have generated art (folders b2, b3, ...).</summary>
        public static int[] Sizes { get; private set; } = new int[0];

        public static void Load()
        {
            if (!Directory.Exists(ArtDir))
            {
                return;
            }
            Sizes = Directory.GetDirectories(ArtDir, "b*")
                .Select(d => int.TryParse(Path.GetFileName(d).Substring(1), out int n) ? n : 0)
                .Where(n => n > 0).OrderBy(n => n).ToArray();
            // Every texture any size has art for.
            keys = new HashSet<string>(Sizes.SelectMany(n => Directory.GetFiles(Path.Combine(ArtDir, "b" + n)))
                .Select(f => Path.GetFileName(f))
                .Where(f => f.EndsWith(".png") || f.EndsWith(RawExt))
                .Select(f => f.EndsWith(RawExt) ? f.Substring(0, f.Length - RawExt.Length) : Path.GetFileNameWithoutExtension(f)));
            HollowPixelsMod.Instance.Log("UI art sizes: " + string.Join("/", Sizes.Select(n => n.ToString()).ToArray()));
        }

        /// <summary>True for a texture this class redraws (UI art follows the UI pixel size, not the world's).</summary>
        public static bool Handles(Texture tex) => tex != null && Slots.Values.Any(s => s.Texture == tex);

        public static int Nearest(int size) =>
            size <= 0 || Sizes.Length == 0 ? 0 : Sizes.OrderBy(s => System.Math.Abs(s - size)).First();

        /// <summary>
        /// Shows UI art at pixel size <paramref name="size"/> (0 = original). Only does work for textures
        /// whose size changed, so it is cheap to call again (it also catches textures loaded later).
        /// Returns how many textures changed.
        /// </summary>
        public static int Apply(int size)
        {
            size = Nearest(size);
            if (Sizes.Length == 0)
            {
                return 0;
            }
            var watch = System.Diagnostics.Stopwatch.StartNew();

            if (keys.Any(k => !Slots.ContainsKey(k) || Slots[k].Texture == null))
            {
                foreach (var pair in FindTextures(keys))
                {
                    AddSlot(pair.Key, pair.Value);
                }
            }

            int changed = 0;
            foreach (var pair in Slots)
            {
                var slot = pair.Value;
                if (slot.Texture == null || slot.Size == size)
                {
                    continue;
                }
                string file = size > 0 ? SourceFile(size, pair.Key) : null;
                try
                {
                    string cache = file != null ? CacheFile(size, pair.Key, slot.Texture) : null;
                    if (cache != null && File.Exists(file) && File.Exists(cache)
                        && File.GetLastWriteTimeUtc(cache) >= File.GetLastWriteTimeUtc(file))
                    {
                        // Already compressed once: read it in the background, upload when ready (see Poll).
                        if (slot.Loading != size)
                        {
                            slot.Loading = size;
                            StartLoad(slot, pair.Key, size, cache);
                        }
                        continue;
                    }
                    if (file != null && File.Exists(file))
                    {
                        if (slot.Backup == null)
                        {
                            slot.Backup = CopyOf(slot.Texture);
                        }
                        // First time at this size: compress now (slow) and keep the result for next time.
                        var art = Decode(file, slot.Texture);
                        SaveCache(cache, art.GetRawTextureData());
                        CopyInto(art, slot.Texture);
                        slot.Texture.filterMode = FilterMode.Point;
                        slot.Size = size;
                        slot.Loading = 0;
                    }
                    else if (slot.Backup != null)
                    {
                        Graphics.CopyTexture(slot.Backup, slot.Texture);
                        slot.Texture.filterMode = slot.Filter;
                        slot.Size = 0;
                        slot.Loading = 0;
                    }
                    else
                    {
                        slot.Size = size; // nothing to show for this size; leave the original
                        continue;
                    }
                    changed++;
                }
                catch (System.Exception e)
                {
                    HollowPixelsMod.Instance.LogError($"UI art {pair.Key}: {e.Message}");
                    slot.Size = size;
                }
            }
            if (changed > 0)
            {
                HollowPixelsMod.Instance.Log($"UI art: {changed} textures now at {(size > 0 ? "x" + size : "original")} ({watch.ElapsedMilliseconds} ms)");
            }
            return changed;
        }

        /// <summary>Uploads art the worker threads have read. Called every frame.</summary>
        public static void Poll()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            // A few textures per frame (about 6 ms), so switching never stalls a frame for long.
            while (watch.ElapsedMilliseconds < FrameBudgetMs)
            {
                Loaded job;
                lock (Ready)
                {
                    if (Ready.Count == 0) break;
                    job = Ready.Dequeue();
                }
                var slot = job.Slot;
                if (slot.Loading != job.Size || slot.Texture == null)
                {
                    continue; // another size was asked for meanwhile
                }
                slot.Loading = 0;
                if (job.Error != null)
                {
                    HollowPixelsMod.Instance.LogError("UI art " + job.Key + ": " + job.Error);
                    continue;
                }
                try
                {
                    var tex = slot.Texture;
                    var art = new Texture2D(tex.width, tex.height, tex.format, tex.mipmapCount > 1);
                    art.LoadRawTextureData(job.Data);
                    art.Apply(false);
                    if (slot.Backup == null)
                    {
                        slot.Backup = CopyOf(tex);
                    }
                    CopyInto(art, tex);
                    tex.filterMode = FilterMode.Point;
                    slot.Size = job.Size;
                    uploaded++;
                    uploadedSize = job.Size;
                }
                catch (System.Exception e)
                {
                    HollowPixelsMod.Instance.LogError("UI art " + job.Key + " (cache): " + e.Message);
                }
            }
            bool idle;
            lock (Ready)
            {
                idle = Ready.Count == 0;
            }
            if (idle && uploaded > 0 && Slots.Values.All(sl => sl.Loading == 0))
            {
                HollowPixelsMod.Instance.Log("UI art: " + uploaded + " textures now at x" + uploadedSize + " from cache (longest frame " + maxFrameMs + " ms)");
                uploaded = 0;
                maxFrameMs = 0;
            }
            maxFrameMs = System.Math.Max(maxFrameMs, watch.ElapsedMilliseconds);
        }

        private const long FrameBudgetMs = 6;
        private static int uploaded, uploadedSize;
        private static long maxFrameMs;

        /// <summary>Raw art made in game by UiArtBuilder: gzip of RGBA32 rows, bottom row first.</summary>
        public const string RawExt = ".rgba.gz";

        private static string SizeDir(int size) => Path.Combine(ArtDir, "b" + size);

        /// <summary>The art for a texture at a size: a PNG from the tools, or raw art made in game.</summary>
        public static string SourceFile(int size, string key)
        {
            string png = Path.Combine(SizeDir(size), key + ".png");
            return File.Exists(png) ? png : Path.Combine(SizeDir(size), key + RawExt);
        }

        private static string CacheFile(int size, string key, Texture2D target) =>
            Path.Combine(SizeDir(size), key + "." + target.format + (target.mipmapCount > 1 ? ".mips" : "") + ".gz");

        /// <summary>
        /// The game's textures for these keys (Unity atlases by name and size, tk2d atlases through
        /// their sprite collections), with the original pixels if art is already shown in them.
        /// </summary>
        public static Dictionary<string, Texture2D> FindTextures(ICollection<string> wanted)
        {
            var found = new Dictionary<string, Texture2D>();
            foreach (var tex in Resources.FindObjectsOfTypeAll<Texture2D>())
            {
                if (tex != null && !found.ContainsKey(HudDumper.TextureKey(tex)) && wanted.Contains(HudDumper.TextureKey(tex)))
                {
                    found[HudDumper.TextureKey(tex)] = tex;
                }
            }
            // tk2d atlases are all called "atlas0": find them through their sprite collections.
            var collections = new Dictionary<tk2dSpriteCollectionData, HashSet<string>>();
            HudDumper.CollectTk2d(HudDumper.Roots(), collections, null);
            foreach (var original in collections.Keys)
            {
                var data = original.inst ?? original;
                for (int i = 0; data.textures != null && i < data.textures.Length; i++)
                {
                    string key = "tk2d_" + HudDumper.Safe(data.spriteCollectionName) + "_" + i;
                    if (wanted.Contains(key) && !found.ContainsKey(key)
                        && AtlasSwapper.OriginalOf(HudDumper.Safe(data.spriteCollectionName) + "_" + i, data.textures[i]) is Texture2D t)
                    {
                        found[key] = t;
                    }
                }
            }
            return found;
        }

        /// <summary>The original pixels of a texture this class may have drawn into.</summary>
        public static Texture2D Original(string key, Texture2D tex) =>
            Slots.TryGetValue(key, out var slot) && slot.Texture == tex && slot.Backup != null ? slot.Backup : tex;

        private static void StartLoad(Slot slot, string key, int size, string cache)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var job = new Loaded { Slot = slot, Key = key, Size = size };
                try
                {
                    using (var file = File.OpenRead(cache))
                    using (var gz = new GZipStream(file, CompressionMode.Decompress))
                    using (var mem = new MemoryStream())
                    {
                        gz.CopyTo(mem);
                        job.Data = mem.ToArray();
                    }
                }
                catch (System.Exception e)
                {
                    job.Error = e.Message;
                }
                lock (Ready)
                {
                    Ready.Enqueue(job);
                }
            });
        }

        private static void SaveCache(string cache, byte[] data)
        {
            if (cache == null)
            {
                return;
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string temp = cache + ".tmp";
                    using (var file = File.Create(temp))
                    using (var gz = new GZipStream(file, CompressionMode.Compress))
                    {
                        gz.Write(data, 0, data.Length);
                    }
                    if (File.Exists(cache)) File.Delete(cache);
                    File.Move(temp, cache);
                }
                catch (System.Exception e)
                {
                    HollowPixelsMod.Instance.LogError("UI art cache: " + e.Message);
                }
            });
        }

        private static void AddSlot(string key, Texture2D tex)
        {
            if (tex != null && keys.Contains(key) && (!Slots.TryGetValue(key, out var s) || s.Texture == null))
            {
                Slots[key] = new Slot { Texture = tex, Filter = tex.filterMode };
            }
        }

        /// <summary>The PNG as a texture in the target's exact format, ready for a GPU copy.</summary>
        private static Texture2D Decode(string file, Texture2D target)
        {
            var png = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (file.EndsWith(RawExt))
            {
                byte[] raw;
                using (var stream = File.OpenRead(file))
                using (var gz = new GZipStream(stream, CompressionMode.Decompress))
                using (var mem = new MemoryStream())
                {
                    gz.CopyTo(mem);
                    raw = mem.ToArray();
                }
                if (raw.Length != target.width * target.height * 4)
                {
                    throw new System.Exception($"raw art is {raw.Length} bytes, texture needs {target.width * target.height * 4}");
                }
                Object.Destroy(png);
                png = new Texture2D(target.width, target.height, TextureFormat.RGBA32, false);
                png.LoadRawTextureData(raw);
                png.Apply(false);
            }
            else
            {
                png.LoadImage(File.ReadAllBytes(file));
            }
            if (png.width != target.width || png.height != target.height)
            {
                throw new System.Exception($"size {png.width}x{png.height} != {target.width}x{target.height}");
            }
            bool mips = target.mipmapCount > 1;
            if (png.format == target.format && !mips)
            {
                return png;
            }
            var result = new Texture2D(target.width, target.height, TextureFormat.RGBA32, mips);
            result.SetPixels32(png.GetPixels32());
            result.Apply(mips);
            Object.Destroy(png);
            if (target.format == TextureFormat.DXT5 || target.format == TextureFormat.DXT1)
            {
                result.Compress(true);
            }
            else if (target.format != TextureFormat.RGBA32)
            {
                var exact = new Texture2D(target.width, target.height, target.format, mips);
                exact.SetPixels32(result.GetPixels32());
                exact.Apply(mips);
                Object.Destroy(result);
                result = exact;
            }
            if (result.format != target.format)
            {
                throw new System.Exception($"format {result.format} != {target.format}");
            }
            return result;
        }

        private static void CopyInto(Texture2D source, Texture2D target)
        {
            int mips = Mathf.Min(source.mipmapCount, target.mipmapCount);
            for (int m = 0; m < mips; m++)
            {
                Graphics.CopyTexture(source, 0, m, target, 0, m);
            }
            Object.Destroy(source);
        }

        private static Texture2D CopyOf(Texture2D tex)
        {
            var copy = new Texture2D(tex.width, tex.height, tex.format, tex.mipmapCount > 1) { name = tex.name + " (original)" };
            Graphics.CopyTexture(tex, copy);
            return copy;
        }
    }
}
