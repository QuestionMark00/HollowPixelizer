using System.Collections.Generic;
using System.Text.RegularExpressions;
using UnityEngine;

namespace HollowPixels
{
    /// <summary>
    /// "8-bit sounds": the game's sound effects rewritten in memory as old-console samples. Every
    /// short clip the game has loaded (decoded in memory, 10 s or less) is resampled to a low rate
    /// with sample-and-hold (no smoothing, so it has the gritty aliasing of old hardware), its
    /// amplitude cut to a few levels (bit depth, relative to the clip's peak) and rolled off above
    /// about 9 kHz like the chip music. NPC speech is left alone (see IsVoice). The original samples
    /// are kept (16-bit) so the option can be changed or turned off at any time. Nothing is stored on
    /// disk: the effect is made from the player's own game while it runs.
    /// </summary>
    internal static class SfxCrusher
    {
        public static readonly string[] Levels = { "Off", "Light", "Strong" };

        // (target rate in Hz, bits) per level.
        private static readonly Vector2Int[] Settings = { new Vector2Int(0, 0), new Vector2Int(16000, 6), new Vector2Int(8000, 4) };

        private const float MaxLength = 10f;
        private const float ScanEvery = 3f;
        private const float BudgetMs = 3f;

        private static readonly Dictionary<AudioClip, short[]> Originals = new Dictionary<AudioClip, short[]>();
        private static readonly Dictionary<AudioClip, int> Done = new Dictionary<AudioClip, int>();
        private static readonly HashSet<AudioClip> Skip = new HashSet<AudioClip>();
        private static readonly Queue<AudioClip> Todo = new Queue<AudioClip>();
        private static float nextScan;
        private static int lastLevel = -1;
        private static int changedSinceLog, voicesSinceLog;

        // NPC speech: talking characters, and words that mean a voice.
        private static readonly Regex VoiceWords = new Regex(
            @"talk|greet|speak|dialog|laugh|chuckle|giggle|mumble|grumble|sigh|startle|scared|impressed|taunt|yelp|gasp|sing|hum\b|_hum|voice|vox|shout|cry\b|crying|sob|scream_vo|hello|goodbye|thank|bama|look_to",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex Npc = new Regex(
            @"^(elderbug|elder|tiso|zote|nymm|bretta|sly|quirrel|cornifer|iselda|salubra|midwife|jiji|banker|millibelle|nailmaster|nailsmith|nailmsith|mato|oro|sheo|divine|brumm|grimm|mask|relic|leg_?eater|tuk|amelitia|emilitia|myla|moss_?prophet|marissa|whillo|willoh|lemm|hunter|mr_?mushroom|little_?fool|godseeker|god_?seeker|shaman|bardoon|seer|moth|hk_cloth|cloth|herrah|monomon|lurien|pale_?king|white_?lady|queen|charm|grub_?father|steel|confessor|galien|xero|gorb|marmu|markoth|no_?eyes|stag|hornet|dung_?def|ogrim|isma|grey_?prince|spa|fluke_?mum|caterpillar|grubsong|grub)[_ \-]",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SfxWords = new Regex(
            @"hit|step|foot|land|jump|door|loop|ambient|atmos|impact|throw|slash|swing|attack|whoosh|appear|disappear|teleport|explo|burst|spell|fire|pillar|flame|cast|wing|stun|sleep|lift|gate|break|shatter|splash|death|charge|dash|roll|ball|spit|sword|needle|parry|stomp|pound|wall|bounce|projectile|laser|beam|shield|block|clang|swipe|lunge|leap|dig|burrow|collect|pickup|open|close|scuttle|fly|flap|squish|pop|walk|run|spike|shoot|damage|poop|ring|crawl|grab|rumble|thud|shake|rock|smash|flame|whip|tail",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>True for NPC speech (left as it is).</summary>
        public static bool IsVoice(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (VoiceWords.IsMatch(name)) return true;
            return Npc.IsMatch(name) && !SfxWords.IsMatch(name);
        }

        public static void Update()
        {
            int level = Mathf.Clamp(HollowPixelsMod.Settings.SfxCrush, 0, Settings.Length - 1);
            if (level != lastLevel)
            {
                lastLevel = level;
                Todo.Clear();
                nextScan = 0;
            }
            if (Time.unscaledTime >= nextScan)
            {
                nextScan = Time.unscaledTime + ScanEvery;
                Scan(level);
            }
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (Todo.Count > 0 && watch.Elapsed.TotalMilliseconds < BudgetMs)
            {
                var clip = Todo.Dequeue();
                try
                {
                    Apply(clip, level);
                }
                catch (System.Exception e)
                {
                    Skip.Add(clip);
                    HollowPixelsMod.Instance.LogWarn($"8-bit sounds: {(clip != null ? clip.name : "?")}: {e.Message}");
                }
            }
            if (Todo.Count == 0 && (changedSinceLog > 0 || voicesSinceLog > 0))
            {
                HollowPixelsMod.Instance.Log($"8-bit sounds ({Levels[level]}): {changedSinceLog} clips changed, {voicesSinceLog} voices left alone");
                changedSinceLog = 0;
                voicesSinceLog = 0;
            }
        }

        private static void Scan(int level)
        {
            foreach (var clip in Resources.FindObjectsOfTypeAll<AudioClip>())
            {
                if (clip == null || Skip.Contains(clip)) continue;
                int have = Done.TryGetValue(clip, out int d) ? d : 0;
                if (have == level) continue;
                if (clip.loadType != AudioClipLoadType.DecompressOnLoad || clip.loadState != AudioDataLoadState.Loaded
                    || clip.length > MaxLength || clip.samples <= 0 || clip.name.EndsWith("(chip)") || clip.name.EndsWith("(silent)"))
                {
                    if (clip.loadState == AudioDataLoadState.Loaded) Skip.Add(clip);
                    continue;
                }
                if (IsVoice(clip.name))
                {
                    Skip.Add(clip);
                    voicesSinceLog++;
                    continue;
                }
                if (!Todo.Contains(clip)) Todo.Enqueue(clip);
            }
        }

        private static void Apply(AudioClip clip, int level)
        {
            if (clip == null) return;
            int ch = Mathf.Max(1, clip.channels), n = clip.samples * ch;
            float[] data;
            if (Originals.TryGetValue(clip, out var orig))
            {
                data = new float[orig.Length];
                for (int i = 0; i < orig.Length; i++) data[i] = orig[i] / 32767f;
            }
            else
            {
                if (level == 0) return;
                data = new float[n];
                if (!clip.GetData(data, 0)) { Skip.Add(clip); return; }
                var keep = new short[n];
                for (int i = 0; i < n; i++) keep[i] = (short)Mathf.Clamp(Mathf.RoundToInt(data[i] * 32767f), -32768, 32767);
                Originals[clip] = keep;
            }
            if (level > 0) Crush(data, ch, clip.frequency, Settings[level].x, Settings[level].y);
            clip.SetData(data, 0);
            Done[clip] = level;
            if (level == 0) Originals.Remove(clip);   // back to the game's own samples: nothing more to keep
            else changedSinceLog++;
        }

        /// <summary>Sample-and-hold to <paramref name="rate"/>, <paramref name="bits"/>-bit levels, 9 kHz roll-off.</summary>
        private static void Crush(float[] x, int ch, int freq, int rate, int bits)
        {
            int frames = x.Length / ch;
            float step = freq / (float)Mathf.Max(1000, rate);
            float peak = 1e-6f;
            for (int i = 0; i < x.Length; i++) peak = Mathf.Max(peak, Mathf.Abs(x[i]));
            float levels = 1 << (bits - 1);
            float a = Mathf.Exp(-2f * Mathf.PI * 9000f / freq);
            for (int c = 0; c < ch; c++)
            {
                float held = 0, lp = 0;
                int nextHold = 0;
                for (int f = 0; f < frames; f++)
                {
                    int i = f * ch + c;
                    if (f >= nextHold)
                    {
                        held = Mathf.Round(x[i] / peak * levels) / levels * peak;
                        nextHold = Mathf.CeilToInt((Mathf.Floor(f / step) + 1) * step);
                    }
                    lp = (1 - a) * held + a * lp;
                    x[i] = lp;
                }
            }
        }
    }
}
