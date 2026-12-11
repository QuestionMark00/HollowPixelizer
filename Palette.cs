using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using UnityEngine.Rendering;

namespace HollowPixels
{
    /// <summary>
    /// "Palette" option: the screen in a limited set of colours, like old pixel-art games.
    ///
    /// A palette is made for each room from what the room looks like (k-means on the small pixel
    /// picture, in square-root space so dark tones get their share; seeds spread out so rare but
    /// distinct colours such as the Knight's white keep an entry, and the darkest and brightest
    /// colours always stay). It is made a moment after entering the room. While in the room it keeps
    /// learning: about once a second the picture is checked, and colours the palette cannot show
    /// (an enemy, fire or a light that was not on screen at first) replace the least used entries.
    /// Entries in use never move, so colours do not flicker. Changing the option makes a new one. The shader (Dominant pass 1) maps each pixel to
    /// the nearest palette colour, optionally mixing neighbours with a world-pinned 4x4 pattern.
    /// </summary>
    internal static class Palette
    {
        public static readonly int[] Choices = { 0, 32, 24, 16 };

        /// <summary>PaletteMode: room colours only / + learning / fixed accents + room / fixed + room + learning.</summary>
        public static readonly string[] Modes = { "Room", "Room + learn", "Fixed + room", "Fixed + room + learn" };

        private static bool Learns(int mode) => mode == 1 || mode == 3;

        private static bool HasFixed(int mode) => mode >= 2;

        /// <summary>The fixed accent colours (PaletteAccents, hex list), square-root space.</summary>
        private static Vector3[] Accents()
        {
            var list = new List<Vector3>();
            foreach (var part in (HollowPixelsMod.Settings.PaletteAccents ?? "").Split(','))
            {
                if (ColorUtility.TryParseHtmlString("#" + part.Trim().TrimStart('#'), out var c))
                {
                    list.Add(new Vector3(Mathf.Sqrt(c.r), Mathf.Sqrt(c.g), Mathf.Sqrt(c.b)));
                }
            }
            return list.ToArray();
        }

        public const int MaxColors = 32;

        /// <summary>32x1 texture of palette colours (null until the first room is sampled).</summary>
        public static Texture2D Texture { get; private set; }

        public static int Count { get; private set; }

        /// <summary>Dither strength: typical distance between neighbouring palette colours.</summary>
        public static float Spread { get; private set; }

        private static float sampleAt = 2f;
        private static float refreshAt;
        private static Vector3[] current;      // the palette in use, square-root space (worker reads a copy)
        private static float[] usage;          // share of the picture each entry covered lately
        private static float currentSpread;
        private static string resultNote;
        private static float[] keepUntil;      // an entry learned lately is not given away again before this
        private static int learnedHere;        // colours learned in this room (capped: no endless churn)
        private const int MaxLearned = 8;
        private static bool working;
        private static int builtMode = -1;     // PaletteMode the current palette was made with
        private static int fixedFrom = int.MaxValue;   // entries from here on are fixed accents (never learned over)
        private static int builtFor;           // colour count the current palette has
        private static Color32[] result;
        private static float resultSpread;
        private static int resultCount;

        /// <summary>A new room: make its own palette once it has been on screen for a moment.</summary>
        public static void RoomChanged()
        {
            sampleAt = Time.unscaledTime + 1.5f;
            refreshAt = 0;
        }

        /// <summary>Called by the filter with this frame's small picture (before any palette).</summary>
        public static void Offer(RenderTexture small)
        {
            int want = HollowPixelsMod.Settings.PaletteColors;
            int mode = HollowPixelsMod.Settings.PaletteMode;
            lock (typeof(Palette))
            {
                if (result != null)
                {
                    Upload();
                }
            }
            if (want <= 0 || working || small == null)
            {
                return;
            }
            float now = Time.unscaledTime;
            bool rebuild = (sampleAt > 0 && now >= sampleAt) || builtFor != want || builtMode != mode;
            bool refresh = !rebuild && Learns(mode) && current != null && refreshAt > 0 && now >= refreshAt && learnedHere < MaxLearned;
            if (!rebuild && !refresh)
            {
                return;
            }
            sampleAt = 0;
            refreshAt = now + 1f;
            working = true;
            var cur = refresh ? (Vector3[])current.Clone() : null;
            var accents = HasFixed(mode) ? Accents() : new Vector3[0];
            AsyncGPUReadback.Request(small, 0, TextureFormat.RGBA32, request =>
            {
                if (request.hasError)
                {
                    working = false;
                    return;
                }
                var data = request.GetData<Color32>().ToArray();
                if (refresh) ThreadPool.QueueUserWorkItem(_ => Learn(data, cur, now));
                else ThreadPool.QueueUserWorkItem(_ => Build(data, want, mode, accents));
            });
        }

        // ---------------------------------------------------------------- worker thread

        private static void Build(Color32[] pixels, int k, int mode, Vector3[] accents)
        {
            try
            {
                var rng = new System.Random(1);
                // Up to 20000 random pixels plus the 200 brightest, in square-root space.
                int n = System.Math.Min(20000, pixels.Length);
                var sample = new List<Vector3>(n + 200);
                for (int i = 0; i < n; i++)
                {
                    sample.Add(ToSqrt(pixels[rng.Next(pixels.Length)]));
                }
                var byLight = new List<int>(pixels.Length);
                for (int i = 0; i < pixels.Length; i++) byLight.Add(i);
                byLight.Sort((a, b) => Luma(pixels[a]).CompareTo(Luma(pixels[b])));
                for (int i = System.Math.Max(0, byLight.Count - 200); i < byLight.Count; i++)
                {
                    sample.Add(ToSqrt(pixels[byLight[i]]));
                }
                var darkest = ToSqrt(pixels[byLight[0]]);
                var brightest = ToSqrt(pixels[byLight[byLight.Count - 1]]);

                // Fixed accents take part of the palette; pixels they already show well are left out
                // of the room colours, so the room's entries go to the room's own tones.
                int nFixed = System.Math.Min(accents.Length, System.Math.Max(0, k - 8));
                int kRoom = k - nFixed;
                if (nFixed > 0)
                {
                    var rest = new List<Vector3>(sample.Count);
                    foreach (var s in sample)
                    {
                        bool shown = false;
                        for (int a = 0; a < nFixed && !shown; a++) shown = (s - accents[a]).sqrMagnitude < 0.07f * 0.07f;
                        if (!shown) rest.Add(s);
                    }
                    if (rest.Count >= 200) sample = rest;
                }

                // k-means++ seeds: each next seed far from those chosen.
                var centres = new List<Vector3> { sample[rng.Next(sample.Count)] };
                var dist = new float[sample.Count];
                while (centres.Count < kRoom)
                {
                    float total = 0;
                    for (int i = 0; i < sample.Count; i++)
                    {
                        float best = float.MaxValue;
                        foreach (var c in centres) best = Mathf.Min(best, (sample[i] - c).sqrMagnitude);
                        dist[i] = best;
                        total += best;
                    }
                    if (total <= 0) break;
                    float pick = (float)rng.NextDouble() * total;
                    int chosen = 0;
                    for (float acc = 0; chosen < sample.Count - 1; chosen++)
                    {
                        acc += dist[chosen];
                        if (acc >= pick) break;
                    }
                    centres.Add(sample[chosen]);
                }

                // A few rounds of k-means.
                var sums = new Vector3[centres.Count];
                var counts = new int[centres.Count];
                for (int it = 0; it < 12; it++)
                {
                    System.Array.Clear(sums, 0, sums.Length);
                    System.Array.Clear(counts, 0, counts.Length);
                    foreach (var s in sample)
                    {
                        int best = Nearest(centres, s);
                        sums[best] += s;
                        counts[best]++;
                    }
                    for (int c = 0; c < centres.Count; c++)
                    {
                        if (counts[c] > 0) centres[c] = sums[c] / counts[c];
                    }
                }

                // Keep true black-ish and the brightest colour on screen.
                centres[IndexOfLuma(centres, false)] = darkest;
                centres[IndexOfLuma(centres, true)] = brightest;
                int roomCount = centres.Count;
                for (int a = 0; a < nFixed; a++) centres.Add(accents[a]);

                // Dither strength: median distance from each colour to its nearest neighbour.
                var gaps = new List<float>();
                for (int a = 0; a < centres.Count; a++)
                {
                    float best = float.MaxValue;
                    for (int b = 0; b < centres.Count; b++)
                    {
                        if (a != b) best = Mathf.Min(best, (centres[a] - centres[b]).magnitude);
                    }
                    if (best < float.MaxValue) gaps.Add(best);
                }
                gaps.Sort();
                float spread = gaps.Count > 0 ? gaps[gaps.Count / 2] : 0.05f;

                var colours = new Color32[MaxColors];
                for (int c = 0; c < MaxColors; c++)
                {
                    var v = centres[System.Math.Min(c, centres.Count - 1)];
                    colours[c] = new Color(v.x * v.x, v.y * v.y, v.z * v.z, 1f);
                }
                lock (typeof(Palette))
                {
                    result = colours;
                    resultCount = centres.Count;
                    resultSpread = spread;
                    current = centres.ToArray();
                    usage = new float[centres.Count];
                    keepUntil = new float[centres.Count];
                    learnedHere = 0;
                    fixedFrom = roomCount;
                    builtMode = mode;
                    currentSpread = spread;
                    resultNote = null;
                }
            }
            catch (System.Exception e)
            {
                HollowPixelsMod.Instance.LogError("Palette: " + e.Message);
                working = false;
            }
        }

        /// <summary>
        /// Colours on screen now that the palette cannot show (farther than a palette step from every
        /// entry) and that cover a visible part of the picture take over the least used entries.
        /// </summary>
        private static void Learn(Color32[] pixels, Vector3[] cur, float now)
        {
            try
            {
                var rng = new System.Random();
                int k = cur.Length, n = System.Math.Min(8000, pixels.Length);
                var counts = new int[k];
                var missed = new List<Vector3>();
                float far = Mathf.Max(0.15f, 2.5f * currentSpread);     // clearly another colour, not a shade between entries
                for (int i = 0; i < n; i++)
                {
                    var s = ToSqrt(pixels[rng.Next(pixels.Length)]);
                    int best = 0;
                    float bd = float.MaxValue;
                    for (int c = 0; c < k; c++)
                    {
                        float d = (s - cur[c]).sqrMagnitude;
                        if (d < bd) { bd = d; best = c; }
                    }
                    counts[best]++;
                    if (bd > far * far) missed.Add(s);
                }
                var use = usage != null && usage.Length == k ? (float[])usage.Clone() : new float[k];
                for (int c = 0; c < k; c++) use[c] = System.Math.Max(use[c] * 0.85f, counts[c] / (float)n);
                float missedShare = missed.Count / (float)n;
                int changed = 0;
                var keep = keepUntil != null && keepUntil.Length == k ? (float[])keepUntil.Clone() : new float[k];
                if (missed.Count >= 12)
                {
                    // Group the missing colours (a few k-means rounds).
                    int m = Mathf.Clamp(Mathf.CeilToInt(missedShare * k * 1.5f), 1, 4);
                    var news = new List<Vector3>();
                    for (int j = 0; j < m; j++) news.Add(missed[(j * missed.Count) / m]);
                    var size = new int[m];
                    for (int it = 0; it < 8; it++)
                    {
                        var sums = new Vector3[m];
                        System.Array.Clear(size, 0, m);
                        foreach (var s in missed) { int b = Nearest(news, s); sums[b] += s; size[b]++; }
                        for (int j = 0; j < m; j++) if (size[j] > 0) news[j] = sums[j] / size[j];
                    }
                    // Never replace the darkest and brightest entries; take the least used first.
                    var lst = new List<Vector3>(cur);
                    int dark = IndexOfLuma(lst, false), bright = IndexOfLuma(lst, true);
                    var order = new List<int>();
                    for (int c = 0; c < k; c++) if (c != dark && c != bright && keep[c] <= now && c < fixedFrom) order.Add(c);
                    order.Sort((a, b) => use[a].CompareTo(use[b]));
                    var byNeed = new List<int>();
                    for (int j = 0; j < m; j++) byNeed.Add(j);
                    byNeed.Sort((a, b) => size[b].CompareTo(size[a]));
                    int vi = 0;
                    foreach (int j in byNeed)
                    {
                        float share = size[j] / (float)n;
                        if (size[j] < 12 || vi >= order.Count || learnedHere + changed >= MaxLearned) break;
                        // A clump still sitting near an entry (e.g. the shade just learned) is not new.
                        float nearest = float.MaxValue;
                        for (int c = 0; c < k; c++) nearest = Mathf.Min(nearest, (news[j] - cur[c]).magnitude);
                        if (nearest < far) continue;
                        int v = order[vi];
                        if (use[v] >= share * 0.5f) break;           // the old colour is still needed more
                        cur[v] = news[j];
                        use[v] = share;
                        keep[v] = now + 15f;
                        vi++;
                        changed++;
                    }
                }
                lock (typeof(Palette))
                {
                    usage = use;
                    keepUntil = keep;
                    learnedHere += changed;
                    if (changed > 0)
                    {
                        current = cur;
                        var colours = new Color32[MaxColors];
                        for (int c = 0; c < MaxColors; c++)
                        {
                            var v = cur[System.Math.Min(c, k - 1)];
                            colours[c] = new Color(v.x * v.x, v.y * v.y, v.z * v.z, 1f);
                        }
                        result = colours;
                        resultCount = k;
                        resultSpread = currentSpread;
                        resultNote = $"Palette: {changed} colour(s) learned ({missedShare * 100:0.0}% of the picture had no close colour)";
                    }
                    else
                    {
                        working = false;
                    }
                }
            }
            catch (System.Exception e)
            {
                HollowPixelsMod.Instance.LogError("Palette: " + e.Message);
                working = false;
            }
        }

        private static Vector3 ToSqrt(Color32 c) =>
            new Vector3(Mathf.Sqrt(c.r / 255f), Mathf.Sqrt(c.g / 255f), Mathf.Sqrt(c.b / 255f));

        private static float Luma(Color32 c) => 0.299f * c.r + 0.587f * c.g + 0.114f * c.b;

        private static int Nearest(List<Vector3> centres, Vector3 s)
        {
            int best = 0;
            float bestD = float.MaxValue;
            for (int c = 0; c < centres.Count; c++)
            {
                float d = (s - centres[c]).sqrMagnitude;
                if (d < bestD) { bestD = d; best = c; }
            }
            return best;
        }

        private static int IndexOfLuma(List<Vector3> centres, bool brightest)
        {
            int idx = 0;
            float val = brightest ? float.MinValue : float.MaxValue;
            for (int c = 0; c < centres.Count; c++)
            {
                var v = centres[c];
                float l = 0.299f * v.x * v.x + 0.587f * v.y * v.y + 0.114f * v.z * v.z;
                if (brightest ? l > val : l < val) { val = l; idx = c; }
            }
            return idx;
        }

        // ---------------------------------------------------------------- main thread

        private static void Upload()
        {
            if (Texture == null)
            {
                Texture = new Texture2D(MaxColors, 1, TextureFormat.RGBA32, false)
                {
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp,
                    name = "HollowPixels palette",
                };
            }
            Texture.SetPixels32(result);
            Texture.Apply(false);
            Count = resultCount;
            Spread = resultSpread;
            builtFor = resultCount;
            result = null;
            working = false;
            if (refreshAt == 0) refreshAt = Time.unscaledTime + 1f;
            HollowPixelsMod.Instance.Log(resultNote ?? $"Palette: {Count} colours for this room ({(fixedFrom < Count ? Count - fixedFrom : 0)} fixed, dither spread {Spread:0.000})");
            resultNote = null;
        }
    }
}
