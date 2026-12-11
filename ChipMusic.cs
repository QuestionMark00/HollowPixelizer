using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.Networking;

namespace HollowPixels
{
    /// <summary>
    /// Chiptune music. The game plays a track as a MusicCue: one AudioClip per channel (Main, Sub,
    /// Action, ...), all the same length and kept in sync. When a cue is applied, every clip that has a
    /// chip version in Mods/HollowPixels/Music is swapped for it:
    ///   "&lt;clip name&gt;.ogg"  - the chip version (same sample count as the original, so sync and loops hold)
    ///   "&lt;clip name&gt;.mute" - an empty file: that channel plays silence (its part is already in a chip
    ///                        version on another channel, e.g. a bass layer mixed into the main one)
    /// The files are made on this PC by tools/chiptune and are never shipped.
    /// </summary>
    internal static class ChipMusic
    {
        private static string Dir => Path.Combine(HudDumper.ModDir, "Music");

        private static readonly Dictionary<string, AudioClip> Chips = new Dictionary<string, AudioClip>();
        private static readonly HashSet<string> Mutes = new HashSet<string>();
        private static readonly Dictionary<string, AudioClip> Silences = new Dictionary<string, AudioClip>();

        // Every channel we touched, with the game's own clip, so turning the option off puts it back.
        private static readonly Dictionary<object, AudioClip> Originals = new Dictionary<object, AudioClip>();

        private static readonly FieldInfo ChannelInfosField =
            typeof(MusicCue).GetField("channelInfos", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static FieldInfo clipField;

        private static bool loading;

        internal static bool Ready { get; private set; }

        public static void Load()
        {
            On.AudioManager.ApplyMusicCue += OnApplyMusicCue;
            if (!Directory.Exists(Dir))
            {
                HollowPixelsMod.Instance.Log("Chip music: no Music folder, nothing to swap");
                return;
            }
            foreach (var f in Directory.GetFiles(Dir, "*.mute"))
            {
                Mutes.Add(Path.GetFileNameWithoutExtension(f));
            }
            var go = new GameObject("HollowPixels ChipMusic");
            UnityEngine.Object.DontDestroyOnLoad(go);
            runner = go.AddComponent<Runner>();
            runner.StartCoroutine(LoadAll());
        }

        private class Runner : MonoBehaviour { }

        private static Runner runner;

        private static IEnumerator LoadAll()
        {
            loading = true;
            var t0 = Time.realtimeSinceStartup;
            foreach (var f in Directory.GetFiles(Dir, "*.ogg"))
            {
                string name = Path.GetFileNameWithoutExtension(f);
                using (var req = UnityWebRequestMultimedia.GetAudioClip(new Uri(f).AbsoluteUri, AudioType.OGGVORBIS))
                {
                    var dh = (DownloadHandlerAudioClip)req.downloadHandler;
                    // Kept as Vorbis and decoded while playing, like the game's own music: 70+ tracks
                    // decoded up front took 1.5 GB (compressed alone was ignored).
                    dh.streamAudio = true;
                    dh.compressed = true;
                    yield return req.SendWebRequest();
                    if (req.isNetworkError || req.isHttpError)
                    {
                        HollowPixelsMod.Instance.LogError($"Chip music: could not load {name}: {req.error}");
                        continue;
                    }
                    var clip = dh.audioClip;
                    if (clip == null)
                    {
                        HollowPixelsMod.Instance.LogError($"Chip music: {name} decoded to nothing");
                        continue;
                    }
                    clip.name = name + " (chip)";
                    Chips[name] = clip;
                }
            }
            loading = false;
            Ready = true;
            HollowPixelsMod.Instance.Log($"Chip music: {Chips.Count} tracks, {Mutes.Count} muted layers, loaded in {Time.realtimeSinceStartup - t0:0.0} s");
        }

        private static void OnApplyMusicCue(On.AudioManager.orig_ApplyMusicCue orig, AudioManager self, MusicCue musicCue,
            float delayTime, float transitionTime, bool applySnapshot)
        {
            try
            {
                Swap(musicCue);
            }
            catch (Exception e)
            {
                HollowPixelsMod.Instance.LogError("Chip music: " + e);
            }
            orig(self, musicCue, delayTime, transitionTime, applySnapshot);
            if (musicCue != null && runner != null)
            {
                runner.StartCoroutine(ReportSources(self, musicCue.name));
            }
        }

        /// <summary>Put chip (or game) clips into the cue's channels according to the option.</summary>
        private static void Swap(MusicCue cue)
        {
            if (cue == null || ChannelInfosField == null)
            {
                return;
            }
            if (!(ChannelInfosField.GetValue(cue) is Array infos))
            {
                return;
            }
            bool on = HollowPixelsMod.Settings.ChipMusic && !loading;
            foreach (var info in infos)
            {
                if (info == null)
                {
                    continue;
                }
                if (clipField == null)
                {
                    clipField = info.GetType().GetField("clip", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (clipField == null)
                    {
                        HollowPixelsMod.Instance.LogError("Chip music: MusicChannelInfo.clip not found");
                        return;
                    }
                }
                var current = clipField.GetValue(info) as AudioClip;
                if (!Originals.TryGetValue(info, out var original))
                {
                    original = current;
                }
                if (original == null)
                {
                    continue;
                }
                AudioClip want = original;
                if (on)
                {
                    if (Chips.TryGetValue(original.name, out var chip))
                    {
                        // The files are cut to the game clip's length; Unity may count one sample more or less
                        // (drift of a sample per loop, inaudible). Only a decoded clip can be refitted.
                        if (Math.Abs(chip.samples - original.samples) > 2)
                        {
                            if (chip.loadType == AudioClipLoadType.DecompressOnLoad)
                            {
                                chip = Fit(chip, original);
                                Chips[original.name] = chip;
                            }
                            else
                            {
                                HollowPixelsMod.Instance.LogWarn($"Chip music: {original.name} is {chip.samples} samples, the game's {original.samples}");
                            }
                        }
                        want = chip;
                    }
                    else if (Mutes.Contains(original.name))
                    {
                        want = Silence(original);
                    }
                }
                if (want != current)
                {
                    Originals[info] = original;
                    clipField.SetValue(info, want);
                    HollowPixelsMod.Instance.Log($"Chip music: cue '{cue.name}' {original.name} -> {want.name}");
                }
            }
        }

        /// <summary>A copy of the chip clip cut or padded to the game clip's exact length (channels loop in sync).</summary>
        private static AudioClip Fit(AudioClip chip, AudioClip like)
        {
            int ch = chip.channels;
            var src = new float[chip.samples * ch];
            chip.GetData(src, 0);
            var dst = new float[like.samples * ch];
            Array.Copy(src, dst, Math.Min(src.Length, dst.Length));
            var fit = AudioClip.Create(chip.name, like.samples, ch, chip.frequency, false);
            fit.SetData(dst, 0);
            HollowPixelsMod.Instance.Log($"Chip music: {like.name} fitted {chip.samples} -> {like.samples} samples");
            return fit;
        }

        private static readonly FieldInfo MusicSourcesField =
            typeof(AudioManager).GetField("musicSources", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        /// <summary>A few seconds after a cue: what the music sources actually play (check that the swap took).</summary>
        private static IEnumerator ReportSources(AudioManager am, string cue)
        {
            yield return new WaitForSecondsRealtime(4f);
            if (am == null || !(MusicSourcesField?.GetValue(am) is AudioSource[] srcs))
            {
                yield break;
            }
            var parts = new List<string>();
            foreach (var s in srcs)
            {
                if (s != null && s.clip != null)
                {
                    parts.Add($"{s.clip.name} [{(s.isPlaying ? "playing" : "stopped")}, vol {s.volume:0.00}, t {s.time:0.0}s]");
                }
            }
            HollowPixelsMod.Instance.Log($"Chip music: after cue '{cue}': " + string.Join("; ", parts.ToArray()));
        }

        private static AudioClip Silence(AudioClip like)
        {
            if (!Silences.TryGetValue(like.name, out var s))
            {
                // Same length and format as the layer it stands in for, so the cue stays in sync.
                s = AudioClip.Create(like.name + " (silent)", Math.Max(1, like.samples), Math.Max(1, like.channels), like.frequency, false);
                Silences[like.name] = s;
            }
            return s;
        }
    }
}
