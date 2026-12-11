using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace HollowPixels
{
    /// <summary>
    /// Dev tool (Ctrl+Shift+8): saves the next couple of seconds of the small pixel picture, one PNG per
    /// frame, so shimmer can be counted offline (tools/shimmer_count.py).
    /// </summary>
    internal static class FrameRecorder
    {
        private const int FrameCount = 120;

        private static readonly List<Color32[]> Frames = new List<Color32[]>();
        private static readonly List<string> Info = new List<string>();
        private static Texture2D reader;
        private static string label;
        private static int width, height;

        public static bool Active => label != null;

        /// <summary>While recording, the camera glides right by this much (world units) for a repeatable test.</summary>
        public static float PanOffset => Active && Pan ? Frames.Count * PanPerFrame : 0f;

        /// <summary>Glide the camera while recording (off: record what the game does).</summary>
        public static bool Pan = true;

        private const float PanPerFrame = 0.11f; // about the Knight's walking speed

        // A band of the final, full-size picture (after the smooth-scroll slide), to measure how far
        // the picture really moves on screen each frame.
        private static readonly List<Color32[]> Strips = new List<Color32[]>();
        private static RenderTexture stripRt;
        private static Texture2D stripReader;
        private const int StripRows = 32;
        private const float StripBottom = 0.3f; // band starts 30% up from the bottom (ground level)

        public static void CaptureFinal(RenderTexture small, Vector2 shift, int screenW, int screenH)
        {
            if (!Active)
            {
                return;
            }
            if (stripRt == null || stripRt.width != screenW)
            {
                if (stripRt != null)
                {
                    stripRt.Release();
                    Object.Destroy(stripRt);
                }
                stripRt = new RenderTexture(screenW, StripRows, 0, RenderTextureFormat.ARGB32);
                stripReader = new Texture2D(screenW, StripRows, TextureFormat.RGBA32, false);
            }
            var wrap = small.wrapMode;
            var filter = small.filterMode;
            small.wrapMode = TextureWrapMode.Clamp;
            small.filterMode = FilterMode.Point;
            Graphics.Blit(small, stripRt, new Vector2(1f, (float)StripRows / screenH), new Vector2(shift.x, StripBottom + shift.y));
            small.wrapMode = wrap;
            small.filterMode = filter;
            var before = RenderTexture.active;
            RenderTexture.active = stripRt;
            stripReader.ReadPixels(new Rect(0, 0, screenW, StripRows), 0, 0, false);
            RenderTexture.active = before;
            Strips.Add(stripReader.GetPixels32());
        }

        public static void Start(string name)
        {
            Strips.Clear();
            Frames.Clear();
            Info.Clear();
            label = name;
        }

        /// <summary>Called by the filter with each frame's small picture.</summary>
        public static void Capture(RenderTexture small)
        {
            if (!Active)
            {
                return;
            }
            if (reader == null || reader.width != small.width || reader.height != small.height)
            {
                reader = new Texture2D(small.width, small.height, TextureFormat.RGBA32, false);
            }
            var before = RenderTexture.active;
            RenderTexture.active = small;
            reader.ReadPixels(new Rect(0, 0, small.width, small.height), 0, 0, false);
            RenderTexture.active = before;
            Frames.Add(reader.GetPixels32());
            Info.Add($"{PixelFilter.CameraBlock.x} {PixelFilter.CameraBlock.y} {LayerSnapper.LastMoved} {LayerSnapper.LastMs:0.00} {LayerSnapper.DebugKnight} {PixelFilter.CameraRemainder.x:0.000} {PixelFilter.CameraRemainder.y:0.000}");
            width = small.width;
            height = small.height;
            if (Frames.Count >= FrameCount)
            {
                Save();
            }
        }

        private static void Save()
        {
            // Whatever happens while writing, the recording ends here (a failed save must not keep
            // the recorder running and piling up frames).
            try
            {
                Write();
            }
            catch (System.Exception e)
            {
                HollowPixelsMod.Instance.LogError("Could not save the recording: " + e.Message);
            }
            finally
            {
                Frames.Clear();
                Info.Clear();
                Strips.Clear();
                label = null;
            }
        }

        private static void Write()
        {
            string root = Path.Combine(HudDumper.ModDir, "Frames");
            string dir = Path.Combine(root, label);
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                }
            }
            catch (IOException)
            {
                dir = Path.Combine(root, label + "_" + System.DateTime.Now.ToString("HHmmss")); // old one is open elsewhere
            }
            Directory.CreateDirectory(dir);
            var tex = new Texture2D(width, height, TextureFormat.RGBA32, false);
            for (int i = 0; i < Frames.Count; i++)
            {
                tex.SetPixels32(Frames[i]);
                tex.Apply(false);
                File.WriteAllBytes(Path.Combine(dir, $"f{i:000}.png"), tex.EncodeToPNG());
            }
            Object.Destroy(tex);
            File.WriteAllLines(Path.Combine(dir, "frames.txt"), Info.ToArray());
            if (Strips.Count > 0 && stripRt != null)
            {
                int sw = stripRt.width;
                var all = new Texture2D(sw, StripRows * Strips.Count, TextureFormat.RGBA32, false);
                for (int i = 0; i < Strips.Count; i++)
                {
                    all.SetPixels32(0, i * StripRows, sw, StripRows, Strips[i]);
                }
                all.Apply(false);
                File.WriteAllBytes(Path.Combine(dir, "final_strips.png"), all.EncodeToPNG());
                Object.Destroy(all);
            }
            var cams = Object.FindObjectOfType<GameCameras>();
            if (cams != null && cams.mainCamera != null)
            {
                LayerSnapper.Report(cams.mainCamera, Path.Combine(dir, "renderers.txt"));
                CharacterArt.DumpAll(dir);
            }
            HollowPixelsMod.Instance.Log($"Recorded {Frames.Count} frames to {dir}");
        }
    }
}
