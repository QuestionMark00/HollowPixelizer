using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using UnityEngine;

namespace HollowPixels
{
    /// <summary>
    /// Hand-drawn replacements for the automatic pixel art, and exporting the automatic art so it can
    /// be used as a starting point.
    ///
    /// Overrides/&lt;group&gt;/&lt;name&gt;.png replaces one sprite's art: group is a character atlas's
    /// collection name (e.g. Knight) or "Scenery"; name is the sprite's name. One PNG pixel is one big
    /// pixel on screen; a picture of another size is stretched (nearest) to fit.
    /// With "Export art" on, every sprite drawn is also saved to Overrides/_export/x&lt;size&gt;/... (made
    /// from the player's own game: for personal editing, not for sharing).
    /// </summary>
    internal static class ArtFiles
    {
        public static string OverrideDir => Path.Combine(HudDumper.ModDir, "Overrides");

        public static string ExportDir(int block) => Path.Combine(Path.Combine(OverrideDir, "_export"), "x" + block);

        public sealed class Picture
        {
            public int Width, Height;
            public Color32[] Pixels;   // bottom row first, like Unity
        }

        private static readonly Dictionary<string, Picture> Loaded = new Dictionary<string, Picture>();
        private static readonly Dictionary<string, System.DateTime> LoadedTime = new Dictionary<string, System.DateTime>();
        private static readonly Dictionary<string, HashSet<string>> Listed = new Dictionary<string, HashSet<string>>();
        private static float listedAt = -100f;

        /// <summary>Forget what was read, so edited files are picked up (Ctrl+9 reload).</summary>
        public static void Reload()
        {
            Loaded.Clear();
            LoadedTime.Clear();
            Listed.Clear();
        }

        /// <summary>Names (without .png) that have a replacement in this group. Main thread; cheap after the first call.</summary>
        public static HashSet<string> Names(string group)
        {
            if (Time.unscaledTime - listedAt > 10f)
            {
                Listed.Clear(); // look at the folder again now and then
                listedAt = Time.unscaledTime;
            }
            if (Listed.TryGetValue(group, out var names))
            {
                return names;
            }
            names = new HashSet<string>();
            string dir = Path.Combine(OverrideDir, Safe(group));
            if (Directory.Exists(dir))
            {
                foreach (var f in Directory.GetFiles(dir, "*.png"))
                {
                    names.Add(Path.GetFileNameWithoutExtension(f));
                }
            }
            Listed[group] = names;
            return names;
        }

        /// <summary>The replacement picture for one sprite, or null. Main thread (uses Texture2D.LoadImage).</summary>
        public static Picture Get(string group, string name)
        {
            var names = Names(group);
            string safe = Safe(name);
            if (!names.Contains(safe))
            {
                return null;
            }
            string file = Path.Combine(Path.Combine(OverrideDir, Safe(group)), safe + ".png");
            System.DateTime time;
            try
            {
                time = File.GetLastWriteTimeUtc(file);
            }
            catch
            {
                return null;
            }
            if (Loaded.TryGetValue(file, out var pic) && LoadedTime[file] == time)
            {
                return pic;
            }
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                if (!tex.LoadImage(File.ReadAllBytes(file)))
                {
                    return null;
                }
                pic = new Picture { Width = tex.width, Height = tex.height, Pixels = tex.GetPixels32() };
            }
            catch (System.Exception e)
            {
                HollowPixelsMod.Instance.LogWarn("Could not read " + file + ": " + e.Message);
                return null;
            }
            finally
            {
                Object.Destroy(tex);
            }
            Loaded[file] = pic;
            LoadedTime[file] = time;
            return pic;
        }

        /// <summary>The picture stretched (nearest) to w x h. Pure arrays: any thread.</summary>
        public static Color32[] Fit(Picture pic, int w, int h)
        {
            if (pic.Width == w && pic.Height == h)
            {
                return pic.Pixels;
            }
            var o = new Color32[w * h];
            for (int y = 0; y < h; y++)
            {
                int sy = Mathf.Min(pic.Height - 1, y * pic.Height / h);
                for (int x = 0; x < w; x++)
                {
                    o[y * w + x] = pic.Pixels[sy * pic.Width + Mathf.Min(pic.Width - 1, x * pic.Width / w)];
                }
            }
            return o;
        }

        /// <summary>Saves the art to the export folder unless it is already there. Any thread.</summary>
        public static void Export(int block, string group, string name, int w, int h, Color32[] px)
        {
            try
            {
                string dir = Path.Combine(ExportDir(block), Safe(group));
                string file = Path.Combine(dir, Safe(name) + ".png");
                if (File.Exists(file))
                {
                    return;
                }
                Directory.CreateDirectory(dir);
                File.WriteAllBytes(file, Png(w, h, px));
            }
            catch (System.Exception e)
            {
                HollowPixelsMod.Instance.LogWarn("Could not export " + name + ": " + e.Message);
            }
        }

        public static string Safe(string s)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                s = s.Replace(c, '_');
            }
            return s;
        }

        // ------------------------------------------------------------ PNG writer (no Unity calls)

        /// <summary>RGBA PNG of w x h pixels given bottom row first. Safe off the main thread.</summary>
        public static byte[] Png(int w, int h, Color32[] px)
        {
            var raw = new byte[h * (w * 4 + 1)];
            int o = 0;
            for (int y = h - 1; y >= 0; y--) // PNG rows go top down
            {
                raw[o++] = 0; // no filter
                for (int x = 0; x < w; x++)
                {
                    var c = px[y * w + x];
                    raw[o++] = c.r; raw[o++] = c.g; raw[o++] = c.b; raw[o++] = c.a;
                }
            }
            byte[] deflated;
            using (var ms = new MemoryStream())
            {
                using (var ds = new DeflateStream(ms, CompressionMode.Compress, true))
                {
                    ds.Write(raw, 0, raw.Length);
                }
                deflated = ms.ToArray();
            }
            using (var png = new MemoryStream())
            {
                png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);
                var ihdr = new byte[13];
                Put32(ihdr, 0, (uint)w);
                Put32(ihdr, 4, (uint)h);
                ihdr[8] = 8;  // bit depth
                ihdr[9] = 6;  // RGBA
                Chunk(png, "IHDR", ihdr);
                // zlib wrapper around the deflate data: header, data, Adler-32 of the raw bytes.
                var z = new byte[deflated.Length + 6];
                z[0] = 0x78;
                z[1] = 0x9C;
                System.Array.Copy(deflated, 0, z, 2, deflated.Length);
                Put32(z, z.Length - 4, Adler(raw));
                Chunk(png, "IDAT", z);
                Chunk(png, "IEND", new byte[0]);
                return png.ToArray();
            }
        }

        private static void Chunk(Stream s, string type, byte[] data)
        {
            var len = new byte[4];
            Put32(len, 0, (uint)data.Length);
            s.Write(len, 0, 4);
            var td = new byte[4 + data.Length];
            for (int i = 0; i < 4; i++)
            {
                td[i] = (byte)type[i];
            }
            System.Array.Copy(data, 0, td, 4, data.Length);
            s.Write(td, 0, td.Length);
            var crc = new byte[4];
            Put32(crc, 0, Crc(td));
            s.Write(crc, 0, 4);
        }

        private static void Put32(byte[] b, int at, uint v)
        {
            b[at] = (byte)(v >> 24);
            b[at + 1] = (byte)(v >> 16);
            b[at + 2] = (byte)(v >> 8);
            b[at + 3] = (byte)v;
        }

        private static uint[] crcTable;

        private static uint Crc(byte[] data)
        {
            if (crcTable == null)
            {
                var t = new uint[256];
                for (uint n = 0; n < 256; n++)
                {
                    uint c = n;
                    for (int k = 0; k < 8; k++)
                    {
                        c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                    }
                    t[n] = c;
                }
                crcTable = t;
            }
            uint crc = 0xFFFFFFFFu;
            foreach (byte b in data)
            {
                crc = crcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
            }
            return crc ^ 0xFFFFFFFFu;
        }

        private static uint Adler(byte[] data)
        {
            uint a = 1, b = 0;
            foreach (byte x in data)
            {
                a = (a + x) % 65521;
                b = (b + a) % 65521;
            }
            return (b << 16) | a;
        }
    }
}
