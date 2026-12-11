using UnityEngine;

namespace HollowPixels
{
    /// <summary>
    /// Turns a finished frame into pixel art: the screen is split into BlockSize x BlockSize
    /// squares, each square becomes the average colour of the pixels inside it, then the
    /// result is blown back up with hard edges.
    ///
    /// Two copies run: one on the main camera (the world) and one on the HUD camera, which
    /// draws last. When "pixelate HUD" is on, the HUD copy pixelates the whole finished
    /// frame (world + HUD) in one pass and the main copy only snaps the camera.
    /// </summary>
    public class PixelFilter : MonoBehaviour
    {
        /// <summary>True for the copy on the HUD camera.</summary>
        public bool IsHud;

        /// <summary>Set while a HUD copy is alive and active, so the main copy knows to step aside.</summary>
        internal static PixelFilter HudInstance;

        private Camera cam;
        private Vector3 realPosition;
        private bool snapped;

        private void Awake()
        {
            cam = GetComponent<Camera>();
        }

        private void OnDestroy()
        {
            if (HudInstance == this)
            {
                HudInstance = null;
            }
        }

        private static bool HudHandlesFrame =>
            HollowPixelsMod.Settings.PixelateHud && HudInstance != null && HudInstance.isActiveAndEnabled
            && HudInstance.cam != null && HudInstance.cam.isActiveAndEnabled;

        /// <summary>Size of one big pixel in world units, measured on the plane the Knight plays on (z = 0).</summary>
        private float WorldUnitsPerBlock()
        {
            float lowHeight = Mathf.Max(1, cam.pixelHeight / HollowPixelsMod.Settings.BlockSize);
            if (cam.orthographic)
            {
                return 2f * cam.orthographicSize / lowHeight;
            }
            float distance = Mathf.Abs(transform.position.z);
            return 2f * distance * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) / lowHeight;
        }

        // Before drawing: nudge the world camera onto the big-pixel grid, so the ground does not
        // shimmer while the camera glides. The real position is put back right after.
        private void OnPreCull()
        {
            snapped = false;
            if (!IsHud)
            {
                CameraRemainder = Vector2.zero;
            }
            var s = HollowPixelsMod.Settings;
            if (IsHud || !s.Enabled || !s.SnapCamera || s.BlockSize <= 1 || cam == null)
            {
                return;
            }

            float unit = WorldUnitsPerBlock();
            if (unit <= 0f || float.IsNaN(unit))
            {
                return;
            }

            realPosition = transform.position;
            // Dev test (Ctrl+Shift+8 recording): glide the camera the same way every time.
            Vector3 aim = realPosition + new Vector3(FrameRecorder.PanOffset, 0f, 0f);
            int bx = Mathf.RoundToInt(aim.x / unit);
            int by = Mathf.RoundToInt(aim.y / unit);
            transform.position = new Vector3(bx * unit, by * unit, realPosition.z);
            CameraBlock = new Vector2Int(bx, by);
            CameraRemainder = new Vector2(aim.x / unit - bx, aim.y / unit - by);
            snapped = true;

            // Scenery in front of and behind the Knight's plane: put each layer on the grid too.
            if (s.SnapLayers || s.PixelCharacters)
            {
                LayerSnapper.Apply(cam, s.BlockSize, s.SnapLayers);
            }
        }

        /// <summary>The world camera's position on the big-pixel grid this frame (for lining up the previous frame).</summary>
        internal static Vector2Int CameraBlock;

        /// <summary>How far (in big pixels, -0.5..0.5) the real camera sits from the snapped one this frame.</summary>
        internal static Vector2 CameraRemainder;

        /// <summary>
        /// Shift (in texture coordinates of a picture targetW x targetH big pixels) that puts the
        /// snapped picture where the real camera would have seen it: the camera sits r big pixels
        /// right of where it was drawn, so each screen pixel shows the picture r big pixels further right.
        /// Zero when smooth scroll is off or the HUD copy draws the frame (the HUD would wobble).
        /// </summary>
        private Vector2 SmoothShift(int targetW, int targetH)
        {
            var s = HollowPixelsMod.Settings;
            if (IsHud || !s.SmoothScroll || !s.SnapCamera)
            {
                return Vector2.zero;
            }
            Vector2 r = CameraRemainder;
            return new Vector2(r.x / targetW, r.y / targetH);
        }

        // The previous frame's small picture, so close calls can stick with what was shown.
        private RenderTexture history;
        private Vector2Int historyBlock;
        private bool historyValid;
        private int historyEpoch;

        /// <summary>Bumped on every room change; filters drop their remembered frame when it changes.</summary>
        internal static int HistoryEpoch;

        /// <summary>Faster than this (in big pixels per frame) counts as a jump, not camera movement.</summary>
        private const int MaxBlocksPerFrame = 6;

        internal static void ForgetHistory() => HistoryEpoch++;

        private void OnDisable()
        {
            ReleaseHistory();
        }

        private void ReleaseHistory()
        {
            if (history != null)
            {
                history.Release();
                Destroy(history);
                history = null;
            }
            historyValid = false;
        }

        private void OnPostRender()
        {
            LayerSnapper.Restore();
            if (snapped)
            {
                transform.position = realPosition;
                snapped = false;
            }
        }

        private void OnRenderImage(RenderTexture source, RenderTexture destination)
        {
            var s = HollowPixelsMod.Settings;
            bool mine = IsHud ? s.PixelateHud : !HudHandlesFrame;
            // The HUD camera draws last and sees the whole frame (world + HUD): the CRT look goes there,
            // so world and HUD share one tube. Without a HUD camera the world camera does it.
            bool crt = PixelShaders.CrtOn && (IsHud || HudInstance == null || !HudInstance.isActiveAndEnabled);
            if (!s.Enabled || s.BlockSize <= 1 || !mine)
            {
                historyValid = false;
                if (crt) PixelShaders.DrawCrt(source, destination);
                else Graphics.Blit(source, destination);
                return;
            }
            if (!crt)
            {
                Pixelate(source, destination, s.BlockSize);
                return;
            }
            var frame = RenderTexture.GetTemporary(source.width, source.height, 0, source.format);
            Pixelate(source, frame, s.BlockSize);
            PixelShaders.DrawCrt(frame, destination);
            RenderTexture.ReleaseTemporary(frame);
        }

        private void Pixelate(RenderTexture source, RenderTexture destination, int blockSize)
        {
            int targetW = Mathf.Max(1, source.width / blockSize);
            int targetH = Mathf.Max(1, source.height / blockSize);

            // Sharp mode: one pass picks each block's dominant colour.
            if (HollowPixelsMod.Settings.DominantColor && PixelShaders.Dominant != null)
            {
                if (history == null || history.width != targetW || history.height != targetH)
                {
                    ReleaseHistory();
                    history = new RenderTexture(targetW, targetH, 0, source.format) { filterMode = FilterMode.Point };
                    history.Create();
                }

                // Camera moved right/up by N blocks -> this pixel showed N blocks further right/up last frame.
                // A big jump (new room, respawn, camera cut) means last frame shows another place: forget it.
                Vector2Int moved = CameraBlock - historyBlock;
                if (historyEpoch != HistoryEpoch || Mathf.Abs(moved.x) > MaxBlocksPerFrame || Mathf.Abs(moved.y) > MaxBlocksPerFrame)
                {
                    historyValid = false;
                    historyEpoch = HistoryEpoch;
                }
                bool useHistory = historyValid && HollowPixelsMod.Settings.StableColors;

                RenderTexture small = RenderTexture.GetTemporary(targetW, targetH, 0, source.format);
                small.filterMode = FilterMode.Point;
                FilterMode before = source.filterMode;
                source.filterMode = FilterMode.Point;
                PixelShaders.DrawDominant(source, small, blockSize, useHistory ? history : null, moved);
                source.filterMode = before;
                PixelShaders.Present(small, destination, SmoothShift(targetW, targetH));
                FrameRecorder.CaptureFinal(small, SmoothShift(targetW, targetH), source.width, source.height);
                Graphics.Blit(small, history); // history keeps the unstepped colours
                Palette.Offer(history);
                FrameRecorder.Capture(small);
                historyBlock = CameraBlock;
                historyValid = true;
                RenderTexture.ReleaseTemporary(small);
                return;
            }
            historyValid = false;

            // Soft mode: shrink by halves. With bilinear filtering each halving is an exact
            // 2x2 average, so repeated halvings average the whole block.
            FilterMode sourceFilter = source.filterMode;
            source.filterMode = FilterMode.Bilinear;

            RenderTexture current = source;
            RenderTexture owned = null;
            int w = source.width;
            int h = source.height;

            while (w / 2 >= targetW && h / 2 >= targetH)
            {
                w /= 2;
                h /= 2;
                current = Step(current, ref owned, w, h);
            }
            if (w != targetW || h != targetH)
            {
                current = Step(current, ref owned, targetW, targetH);
            }

            // Blow back up with hard edges.
            current.filterMode = FilterMode.Point;
            PixelShaders.Present(current, destination, SmoothShift(targetW, targetH));

            source.filterMode = sourceFilter;
            if (owned != null)
            {
                RenderTexture.ReleaseTemporary(owned);
            }
        }

        private static RenderTexture Step(RenderTexture from, ref RenderTexture owned, int w, int h)
        {
            RenderTexture next = RenderTexture.GetTemporary(w, h, 0, from.format);
            next.filterMode = FilterMode.Bilinear;
            Graphics.Blit(from, next);
            if (owned != null)
            {
                RenderTexture.ReleaseTemporary(owned);
            }
            owned = next;
            return next;
        }
    }
}
