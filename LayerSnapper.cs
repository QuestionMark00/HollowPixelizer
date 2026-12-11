using System.Collections.Generic;
using UnityEngine;

namespace HollowPixels
{
    /// <summary>
    /// Keeps every depth layer on the big-pixel grid, not just the ground.
    ///
    /// The world camera has perspective, so scenery further back (or in front) slides across the
    /// screen at its own speed. Snapping the camera lines up only the plane the Knight stands on;
    /// every other layer still lands between big pixels and its colours shimmer while the camera
    /// moves. Right before drawing, this nudges each visible object by less than half a big pixel
    /// so that its layer sits exactly on the grid, then puts everything back after drawing. Each
    /// layer then steps in whole big pixels, like hand-made pixel-art parallax.
    ///
    /// Objects at the same depth get the same nudge, so they always move together. Depths are
    /// matched finely (1/4096 of the camera's speed): coarser groups let objects drift slowly
    /// across the grid and shimmer again (measured: ~25% more shimmer with 1/64). Objects on the
    /// Knight's plane need no nudge and are never touched.
    /// </summary>
    internal static class LayerSnapper
    {
        private struct Entry
        {
            public Transform T;
            public Renderer R;
            public int Depth;
        }

        private const float BandsPerUnit = 4096f; // parallax-speed steps per 1x camera speed (fine: no slow drift)
        private const float ScanEvery = 1f;       // seconds between looks for new objects
        private const float MinNudgePx = 0.02f;   // smaller nudges change nothing on screen

        private static readonly List<Entry> Entries = new List<Entry>();
        private static readonly List<KeyValuePair<Transform, Vector3>> Moved = new List<KeyValuePair<Transform, Vector3>>();
        private static readonly Dictionary<Transform, Vector3> Shifts = new Dictionary<Transform, Vector3>();
        private static readonly Dictionary<int, Vector3> BandFix = new Dictionary<int, Vector3>(); // x, y nudge (world units), z = size in screen px
        private static readonly Plane[] Planes = new Plane[6];
        private static float nextScan;
        private static int scanEpoch = -1;
        private static Camera scanCamera;

        /// <summary>Objects nudged last frame and the time it took (for the report).</summary>
        internal static int LastMoved;
        internal static float LastMs;
        internal static string DebugKnight = "";

        public static void Apply(Camera cam, int block, bool layers)
        {
            if (Moved.Count > 0)
            {
                Restore(); // last frame never finished drawing
            }
            if (cam.orthographic || block <= 1)
            {
                return;
            }
            var watch = System.Diagnostics.Stopwatch.StartNew();
            if (Time.unscaledTime >= nextScan || scanEpoch != PixelFilter.HistoryEpoch || scanCamera != cam)
            {
                Scan(cam);
            }

            Vector3 camPos = cam.transform.position;
            float d0 = -camPos.z; // distance from the camera to the Knight's plane
            if (d0 <= 0f)
            {
                return;
            }
            GeometryUtility.CalculateFrustumPlanes(cam, Planes);
            Shifts.Clear();
            BandFix.Clear();

            for (int i = 0; i < Entries.Count; i++)
            {
                var e = Entries[i];
                if (e.T == null || e.R == null || !e.R.enabled || !e.R.gameObject.activeInHierarchy || Shifts.ContainsKey(e.T))
                {
                    continue;
                }
                Bounds b = e.R.bounds;
                float d = b.center.z - camPos.z;
                if (d < 1f || !GeometryUtility.TestPlanesAABB(Planes, b))
                {
                    continue;
                }

                Vector3 want;
                if (CharacterArt.GridCorner(e.R, out Vector3 corner) || SceneryArt.GridCorner(e.R, out corner))
                {
                    // A pixel-drawn character or scenery piece: put its own art-pixel grid on the screen's grid.
                    Vector3 c0 = cam.WorldToScreenPoint(corner);
                    Vector3 cx = cam.WorldToScreenPoint(corner + Vector3.right);
                    Vector3 cy = cam.WorldToScreenPoint(corner + Vector3.up);
                    float ux = cx.x - c0.x, uy = cy.y - c0.y;
                    want = ux > 0f && uy > 0f
                        ? new Vector3((Mathf.Round(c0.x / block) * block - c0.x) / ux, (Mathf.Round(c0.y / block) * block - c0.y) / uy, 0f)
                        : Vector3.zero;
                }
                else if (!layers)
                {
                    continue;
                }
                else
                {
                // Which layer: how fast it moves compared with the Knight's plane.
                int band = Mathf.RoundToInt(d0 / d * BandsPerUnit);
                if (band <= 0)
                {
                    continue;
                }
                float bandDistance = d0 * BandsPerUnit / band;
                if (!BandFix.TryGetValue(band, out Vector3 fix))
                {
                    // Where the world's origin lands on screen at this depth, and how far that is from the grid.
                    float z = camPos.z + bandDistance;
                    Vector3 origin = cam.WorldToScreenPoint(new Vector3(0f, 0f, z));
                    Vector3 one = cam.WorldToScreenPoint(new Vector3(1f, 1f, z));
                    float ppu = one.x - origin.x; // screen pixels per world unit at this depth
                    float px = Mathf.Round(origin.x / block) * block - origin.x;
                    float py = Mathf.Round(origin.y / block) * block - origin.y;
                    fix = ppu > 0f
                        ? new Vector3(px / ppu, py / (one.y - origin.y), Mathf.Max(Mathf.Abs(px), Mathf.Abs(py)))
                        : Vector3.zero;
                    BandFix[band] = fix; // in world units at the band's depth
                }
                // Same screen nudge for an object a little nearer or further than the band's middle.
                // Already on the grid (the Knight's plane and things on it): no nudge.
                float scale = fix.z < MinNudgePx ? 0f : d / bandDistance;
                want = new Vector3(fix.x * scale, fix.y * scale, 0f);
                }

                // A moved parent already carried this object along.
                Vector3 inherited = Vector3.zero;
                for (var p = e.T.parent; p != null; p = p.parent)
                {
                    if (Shifts.TryGetValue(p, out Vector3 s))
                    {
                        inherited += s;
                    }
                }
                Vector3 delta = want - inherited;
                if (delta.sqrMagnitude < 1e-10f)
                {
                    continue;
                }
                Moved.Add(new KeyValuePair<Transform, Vector3>(e.T, e.T.localPosition));
                e.T.position += delta;
                Shifts[e.T] = delta;
            }
            // Dev: where the Knight's art grid lands after nudging (Ctrl+Shift+8 recordings).
            DebugKnight = "";
            var hero = FrameRecorder.Active ? HeroController.instance : null;
            if (hero != null && hero.GetComponent<tk2dBaseSprite>() is tk2dBaseSprite hs && hs.GetCurrentSpriteDef() != null)
            {
                DebugKnight = hs.GetCurrentSpriteDef().name;
                if (hero.GetComponent<Renderer>() is Renderer hr && CharacterArt.GridCorner(hr, out Vector3 kc))
                {
                    Vector3 ks = cam.WorldToScreenPoint(kc);
                    DebugKnight += $" {ks.x:0.00} {ks.y:0.00}";
                }
            }
            LastMoved = Moved.Count;
            LastMs = (float)watch.Elapsed.TotalMilliseconds;
        }

        /// <summary>Dev report: every renderer in view with its depth, layer band and nudge.</summary>
        public static void Report(Camera cam, string file)
        {
            var lines = new List<string>();
            GeometryUtility.CalculateFrustumPlanes(cam, Planes);
            float camZ = cam.transform.position.z;
            foreach (var r in Object.FindObjectsOfType<Renderer>())
            {
                if (!r.enabled || !GeometryUtility.TestPlanesAABB(Planes, r.bounds))
                {
                    continue;
                }
                Vector3 a = cam.WorldToScreenPoint(r.bounds.min), b = cam.WorldToScreenPoint(r.bounds.max);
                bool listed = Entries.Exists(e => e.R == r);
                string mat = r.sharedMaterial != null ? r.sharedMaterial.shader.name : "-";
                string extra = r is ParticleSystemRenderer ? " sim=" + r.GetComponent<ParticleSystem>().main.simulationSpace : "";
                lines.Add($"{r.GetType().Name}	{Path(r.transform)}	z={r.transform.position.z:0.00} bz={r.bounds.center.z:0.00} dz={r.bounds.size.z:0.00}"
                    + $"	screen=({a.x:0},{a.y:0})-({b.x:0},{b.y:0})	listed={listed}	layer={r.gameObject.layer}	{mat}{extra}");
            }
            System.IO.File.WriteAllLines(file, lines.ToArray());
        }

        private static string Path(Transform t)
        {
            string p = t.name;
            for (var x = t.parent; x != null; x = x.parent)
            {
                p = x.name + "/" + p;
            }
            return p;
        }

        /// <summary>Puts every nudged object back exactly where the game had it.</summary>
        public static void Restore()
        {
            for (int i = Moved.Count - 1; i >= 0; i--)
            {
                var m = Moved[i];
                if (m.Key != null)
                {
                    m.Key.localPosition = m.Value;
                }
            }
            Moved.Clear();
        }

        private static void Scan(Camera cam)
        {
            nextScan = Time.unscaledTime + ScanEvery;
            scanEpoch = PixelFilter.HistoryEpoch;
            scanCamera = cam;
            Entries.Clear();
            Transform camTransform = cam.transform;
            int mask = cam.cullingMask;
            foreach (var r in Object.FindObjectsOfType<Renderer>())
            {
                // Particles and trails draw in world space; things on the camera move with the screen.
                if (r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer
                    || (mask & (1 << r.gameObject.layer)) == 0 || r.transform.IsChildOf(camTransform))
                {
                    continue;
                }
                int depth = 0;
                for (var p = r.transform.parent; p != null; p = p.parent)
                {
                    depth++;
                }
                Entries.Add(new Entry { T = r.transform, R = r, Depth = depth });
            }
            // Parents first, so children can subtract what their parent already moved them.
            Entries.Sort((a, b) => a.Depth.CompareTo(b.Depth));
        }
    }
}
