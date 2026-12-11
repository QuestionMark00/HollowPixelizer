using System.Collections.Generic;
using System.Linq;
using Modding;
using UnityEngine;

namespace HollowPixels
{
    /// <summary>Saved across all save files (HollowPixels.GlobalSettings.json in the game's save folder).</summary>
    public class GlobalSettings
    {
        public bool Enabled = true;

        /// <summary>How many screen pixels make one big pixel, per side.</summary>
        public int BlockSize = 6;

        /// <summary>Snap the camera to the big-pixel grid so the ground doesn't shimmer.</summary>
        public bool SnapCamera = true;

        /// <summary>Slide the finished picture by the part of a big pixel the camera snap left out, so
        /// slow camera moves glide instead of stepping (needs SnapCamera; not with "Pixelate HUD").</summary>
        public bool SmoothScroll = true;

        /// <summary>Also keep scenery in front of and behind the Knight on the grid (needs SnapCamera).</summary>
        public bool SnapLayers = true;

        /// <summary>Redraw the Knight, enemies and NPCs as real pixel art lined up with the screen's pixels.</summary>
        public bool PixelCharacters = true;

        /// <summary>Draw spores, dust, sparks and light motes as hard pixel dots instead of soft blobs.</summary>
        public bool PixelParticles = true;

        /// <summary>Redraw soft round light glows as a few hard-edged rings, like pixel-art light.</summary>
        public bool PixelGlows = true;

        /// <summary>
        /// Redraw scenery sprites as pixel art lined up with the screen's pixels. Off by default: measured
        /// in game it changed almost nothing (layer snapping and the filter already keep scenery crisp).
        /// </summary>
        public bool PixelScenery = false;

        /// <summary>Save every automatically drawn sprite to Overrides/_export to edit by hand.</summary>
        public bool ExportArt = false;

        /// <summary>Brightness in bands like hand-shaded pixel art: 0 = off, 1 = bands, 2 = bands + dither.</summary>
        public int LightSteps = 0;

        /// <summary>Colours on screen: 0 = all, else a palette of this many made for each room.</summary>
        public int PaletteColors = 0;

        /// <summary>Mix neighbouring palette colours with a fine pattern (smoother gradients).</summary>
        public bool PaletteDither = true;

        /// <summary>Pixelate the HUD (masks, soul, geo, inventory) together with the world.</summary>
        public bool PixelateHud = true;

        /// <summary>Each big pixel takes the block's dominant colour (sharp, like pixel art) instead of the average (soft).</summary>
        public bool DominantColor = true;

        /// <summary>Thin dark outlines win over the block's main colour (dominant mode).</summary>
        public bool KeepOutlines = true;

        /// <summary>Close calls keep last frame's colour, so still scenery doesn't flicker (dominant mode).</summary>
        public bool StableColors = true;

        /// <summary>0 = game's own fonts, 1 = game's fonts redrawn as pixels, 2 = Galmuri.</summary>
        public int PixelFontMode = 1;

        /// <summary>Galmuri7 (8 px), Galmuri9 (10 px) or Galmuri11 (12 px). Takes effect on restart.</summary>
        public string FontName = "Galmuri9";

        /// <summary>UI art (charms, map, borders) redrawn as pixels: 0 = off, 1 = half the world's pixel size, 2 = same as the world.</summary>
        public int UiPixelMode = 1;

        /// <summary>Pixel font size in pixels per em: 0 = follow the UI pixel size.</summary>
        public int FontPx = 0;

        /// <summary>Play the chiptune versions in Mods/HollowPixels/Music instead of the game's music (from the next room).</summary>
        public bool ChipMusic = true;

        /// <summary>CRT look over the whole frame: 0 = off, 1 = light, 2 = strong (beam smear, scanlines, RGB mask).</summary>
        public int Crt = 0;

        /// <summary>CRT tube shape: 0 = flat, 1 = slight curve + vignette, 2 = round + stronger vignette.</summary>
        public int CrtCurve = 1;

        /// <summary>Sound effects as old-console samples: 0 = off, 1 = light (16 kHz, 6-bit), 2 = strong (8 kHz, 4-bit). NPC speech is left alone.</summary>
        public int SfxCrush = 1;

        /// <summary>
        /// How the palette is chosen: 0 = from each room, 1 = + learns colours that appear later in the room,
        /// 2 = fixed accent colours + the room's, 3 = fixed + room + learning.
        /// </summary>
        public int PaletteMode = 3;

        /// <summary>The fixed accent colours (hex, comma separated): white, gold, orange, red, cyan, blue, violet, green.</summary>
        public string PaletteAccents = "F2F2F2,F4C973,E49A66,C36A50,55A4BE,3C6086,8E65BD,79B95B";
    }

    public class HollowPixelsMod : Mod, IGlobalSettings<GlobalSettings>, IMenuMod
    {
        internal static readonly int[] Sizes = { 2, 3, 4, 6, 8, 12 };

        internal static readonly string[] MethodNames = { "Sharp + outlines + steady", "Sharp only", "Average (soft)" };

        internal static readonly string[] FontNames = { "Galmuri7", "Galmuri9", "Galmuri11" };

        internal const int FontModeOriginal = 0;
        internal const int FontModeGame = 1;
        internal const int FontModeGalmuri = 2;
        internal static readonly string[] FontModes = { "Original", "Game font (pixel)", "Galmuri" };

        internal static readonly string[] LightModes = { "Off", "Bands", "Bands + dither" };

        internal static readonly string[] UiModes = { "Original", "Finer than world (half)", "Same as world" };

        internal static readonly string[] CameraModes = { "Free", "Snap", "Snap + smooth" };
        internal static readonly string[] RedrawModes = { "Off", "Characters", "Characters + effects" };

        /// <summary>Menu: 0 = free camera, 1 = camera and background snap to the grid, 2 = snap + smooth scroll.</summary>
        internal static int CameraMode
        {
            get => !Settings.SnapCamera ? 0 : Settings.SmoothScroll ? 2 : 1;
            set
            {
                Settings.SnapCamera = value > 0;
                Settings.SnapLayers = value > 0;
                Settings.SmoothScroll = value == 2;
            }
        }

        /// <summary>Menu: 0 = off, 1 = characters, 2 = characters + particles + glows.</summary>
        internal static int RedrawMode
        {
            get => Settings.PixelParticles || Settings.PixelGlows ? 2 : Settings.PixelCharacters ? 1 : 0;
            set
            {
                Settings.PixelCharacters = value > 0;
                Settings.PixelParticles = value == 2;
                Settings.PixelGlows = value == 2;
            }
        }

        /// <summary>Menu: UI art and text together. Pixel UI uses the game's font drawn as pixels (Galmuri only via the settings file).</summary>
        internal static int UiMode
        {
            get => Settings.UiPixelMode;
            set
            {
                Settings.UiPixelMode = value;
                if (value == 0) Settings.PixelFontMode = FontModeOriginal;
                else if (Settings.PixelFontMode == FontModeOriginal) Settings.PixelFontMode = FontModeGame;
            }
        }
        internal static readonly int[] FontSizes = { 0, 14, 16, 18, 20, 24 };

        /// <summary>Pixel size of UI art right now (0 = original art).</summary>
        internal static int UiBlock()
        {
            var s = Settings;
            if (!s.Enabled || s.UiPixelMode == 0)
            {
                return 0;
            }
            return s.UiPixelMode == 1 ? System.Math.Max(2, s.BlockSize / 2) : s.BlockSize;
        }

        /// <summary>Pixel-font size right now (px per em), following the UI pixel size unless set by hand.</summary>
        internal static int FontSize()
        {
            if (Settings.FontPx > 0)
            {
                return Settings.FontPx;
            }
            int block = UiBlock();
            if (block <= 0)
            {
                block = System.Math.Max(2, Settings.BlockSize / 2);
            }
            // Smaller UI pixels -> more pixels per letter. Serif Hangul needs at least ~14 to stay readable.
            return block <= 2 ? 24 : block <= 3 ? 20 : block <= 4 ? 16 : 14;
        }

        /// <summary>0 = sharp + outlines + steady, 1 = sharp only, 2 = average.</summary>
        internal static int Method
        {
            get => !Settings.DominantColor ? 2 : Settings.KeepOutlines && Settings.StableColors ? 0 : 1;
            set
            {
                Settings.DominantColor = value != 2;
                Settings.KeepOutlines = value == 0;
                Settings.StableColors = value == 0;
            }
        }

        // ---- Options > Mods > HollowPixels ----
        public bool ToggleButtonInsideMenu => false;

        public List<IMenuMod.MenuEntry> GetMenuData(IMenuMod.MenuEntry? toggleButtonEntry)
        {
            string[] onOff = { "Off", "On" };
            return new List<IMenuMod.MenuEntry>
            {
                // Kept short on purpose. Options left out here (colour method, Galmuri font and size,
                // font pixel size, palette dither, scenery redraw, art export) still work from the
                // settings file and their hotkeys.
                new IMenuMod.MenuEntry("Pixel art", onOff, "Turn the whole effect on or off (Ctrl+1)",
                    i => Settings.Enabled = i == 1, () => Settings.Enabled ? 1 : 0),
                new IMenuMod.MenuEntry("Pixel size", Sizes.Select(n => "x" + n).ToArray(),
                    "Screen pixels per big pixel. x6 = 640x360 on a 4K screen (Ctrl+3)",
                    i => Settings.BlockSize = Sizes[i], () => System.Math.Max(0, System.Array.IndexOf(Sizes, Settings.BlockSize))),
                new IMenuMod.MenuEntry("Pixelate HUD", onOff, "Masks, soul and geo as pixels too (Ctrl+4)",
                    i => Settings.PixelateHud = i == 1, () => Settings.PixelateHud ? 1 : 0),
                new IMenuMod.MenuEntry("Camera", CameraModes, "Move the view in whole big pixels so nothing shimmers; Smooth glides between them",
                    i => CameraMode = i, () => CameraMode),
                new IMenuMod.MenuEntry("Redraw", RedrawModes, "Redraw the Knight, enemies and NPCs (and spores, sparks, glows) as crisp pixel art (Ctrl+6)",
                    i => RedrawMode = i, () => RedrawMode),
                new IMenuMod.MenuEntry("Light steps", LightModes, "Glows and fog in brightness bands like hand-shaded pixel art (Ctrl+7)",
                    i => Settings.LightSteps = i, () => Settings.LightSteps),
                new IMenuMod.MenuEntry("Palette", Palette.Choices.Select(n => n == 0 ? "Off" : n + " colours").ToArray(),
                    "Limit the screen to a few colours chosen for each room, like old pixel-art games (Ctrl+8)",
                    i => Settings.PaletteColors = Palette.Choices[i], () => System.Math.Max(0, System.Array.IndexOf(Palette.Choices, Settings.PaletteColors))),
                new IMenuMod.MenuEntry("Palette mode", Palette.Modes,
                    "Room: colours from each room. Fixed: 8 accent colours always there. Learn: picks up colours that appear later",
                    i => Settings.PaletteMode = i, () => System.Math.Max(0, System.Math.Min(3, Settings.PaletteMode))),
                new IMenuMod.MenuEntry("CRT", new[] { "Off", "Light", "Strong" },
                    "Old TV look: dots smear sideways (dither blends), scanlines, RGB stripes",
                    i => Settings.Crt = i, () => System.Math.Max(0, System.Math.Min(2, Settings.Crt))),
                new IMenuMod.MenuEntry("CRT shape", new[] { "Flat", "Slight curve", "Round" },
                    "With CRT on: bulging glass and darker edges (vignette)",
                    i => Settings.CrtCurve = i, () => System.Math.Max(0, System.Math.Min(2, Settings.CrtCurve))),
                new IMenuMod.MenuEntry("Menus and text", UiModes, "Charms, map, borders and text as pixels: finer than the world, or the same size",
                    i => UiMode = i, () => UiMode),
#if HP_SOUND
                // Sound features: only in builds made with -p:Sound=true (not in the public release yet).
                new IMenuMod.MenuEntry("8-bit sounds", SfxCrusher.Levels, "Sound effects as gritty old-console samples (NPC voices stay as they are)",
                    i => Settings.SfxCrush = i, () => System.Math.Max(0, System.Math.Min(2, Settings.SfxCrush))),
                new IMenuMod.MenuEntry("Chiptune music", onOff, "8-bit versions of the music (tracks in the mod's Music folder); changes from the next room",
                    i => Settings.ChipMusic = i == 1, () => Settings.ChipMusic ? 1 : 0),
#endif
            };
        }

        internal static HollowPixelsMod Instance { get; private set; }

        /// <summary>Set when a room loads; the driver then measures the slowest frame (dev check).</summary>
        internal static bool RoomJustChanged;

        public static GlobalSettings Settings { get; private set; } = new GlobalSettings();

        // Class name stays HollowPixelsMod so existing settings files (HollowPixelsMod.GlobalSettings.json) keep working.
        public HollowPixelsMod() : base("HollowPixelizer")
        {
            Instance = this;
        }

        public override string GetVersion() => GetType().Assembly.GetName().Version.ToString();

        public void OnLoadGlobal(GlobalSettings s) => Settings = s ?? new GlobalSettings();

        public GlobalSettings OnSaveGlobal() => Settings;

        public override void Initialize()
        {
            var driver = new GameObject("HollowPixels Driver");
            Object.DontDestroyOnLoad(driver);
            driver.AddComponent<Driver>();
            PixelShaders.Load();
            PixelFont.Load(Settings.FontName);
            PixelFont.LoadMenuFont(Settings.FontName);
            GamePixelFonts.Load();
            UiArtSwapper.Load();
#if HP_SOUND
            ChipMusic.Load();
#endif
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged += (from, to) =>
            {
                // A new room must not borrow colours from the last room's remembered frame.
                PixelFilter.ForgetHistory();
                Palette.RoomChanged();
                // New rooms bring new texts: give them the pixel font before they first show.
                PixelFont.Apply();
                RoomJustChanged = true;
            };
            Log($"Initialized: {(Settings.Enabled ? "on" : "off")}, block size {Settings.BlockSize}, HUD {(Settings.PixelateHud ? "on" : "off")}, " +
                $"{(Settings.DominantColor ? "dominant colour" : "average")}");
        }
    }

    /// <summary>Keeps the filters on the cameras and handles the hotkeys.</summary>
    internal class Driver : MonoBehaviour
    {
        // Keys: see the constants below.
        // Ctrl + number row for players, Ctrl + Shift + number row for dev tools. Not the numpad
        // (tenkeyless keyboards) and not F-keys (DebugMod uses F1-F9 and reads them even with Ctrl).
        public const KeyCode ToggleKey = KeyCode.Alpha1;      // Ctrl+1
        public const KeyCode MethodKey = KeyCode.Alpha2;      // Ctrl+2
        public const KeyCode SizeKey = KeyCode.Alpha3;        // Ctrl+3
        public const KeyCode HudKey = KeyCode.Alpha4;         // Ctrl+4
        public const KeyCode LayerKey = KeyCode.Alpha5;       // Ctrl+5
        public const KeyCode CharacterKey = KeyCode.Alpha6;   // Ctrl+6
        public const KeyCode LightKey = KeyCode.Alpha7;       // Ctrl+7
        public const KeyCode PaletteKey = KeyCode.Alpha8;     // Ctrl+8
        public const KeyCode ReloadKey = KeyCode.Alpha9;      // Ctrl+9
        public const KeyCode SmoothKey = KeyCode.Alpha0;      // Ctrl+0
        public const KeyCode DumpKey = KeyCode.Alpha1;        // Ctrl+Shift+1
        public const KeyCode FontDumpKey = KeyCode.Alpha2;    // Ctrl+Shift+2
        public const KeyCode FontReportKey = KeyCode.Alpha3;  // Ctrl+Shift+3
        // Not Ctrl+Shift+0: Windows keeps that one for switching the keyboard language.
        public const KeyCode RecordKey = KeyCode.Alpha8;      // Ctrl+Shift+8 (camera glides), Ctrl+Shift+9 (as played)

        private static bool Ctrl => Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);

        private static bool Shift => Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);

        /// <summary>Ctrl + key (no Shift).</summary>
        private static bool Pressed(KeyCode key) => Ctrl && !Shift && Input.GetKeyDown(key);

        /// <summary>Ctrl + Shift + key (dev tools).</summary>
        private static bool DevPressed(KeyCode key) => Ctrl && Shift && Input.GetKeyDown(key);

        private static int[] Sizes => HollowPixelsMod.Sizes;

        private PixelFilter mainFilter;
        private PixelFilter hudFilter;
        private float nextSearch;
        private float nextFontCheck;
        private (int, int, int) lastLook = (-1, -1, -1);
        private bool autoDumped;
        private bool hudChecked;
        private float hitchUntil, hitchMax;
        private string hitchWhat = "the size change";
        private string message;
        private float messageUntil;

        private void Update()
        {
            // The game's cameras appear after the title screen loads; look for them twice a second until found.
            if ((mainFilter == null || hudFilter == null) && Time.unscaledTime >= nextSearch)
            {
                nextSearch = Time.unscaledTime + 0.5f;
                var cameras = Object.FindObjectOfType<GameCameras>();
                if (cameras != null)
                {
                    if (mainFilter == null && cameras.mainCamera != null)
                    {
                        mainFilter = Attach(cameras.mainCamera, false);
                    }
                    if (hudFilter == null && cameras.hudCamera != null)
                    {
                        hudFilter = Attach(cameras.hudCamera, true);
                        PixelFilter.HudInstance = hudFilter;
                        AtlasSwapper.Apply();
                    }
                }
            }

            // Dev report: what on the HUD is still smooth, once after the save has settled.
            if (!hudChecked && HeroController.instance != null && Time.timeSinceLevelLoad > 8f)
            {
                hudChecked = true;
                HudCheck.Report();
            }

            // Dev tool: the first time a game is loaded, save the HUD pictures once (if not already on disk).
            if (!autoDumped && HeroController.instance != null && Time.timeSinceLevelLoad > 2f)
            {
                autoDumped = true;
                if (!HudDumper.LayoutIsCurrent())
                {
                    HudDumper.Dump(images: false); // layout only: UI art is made from the textures in memory
                    Show("HUD dump saved");
                }
            }

            // When the pixel size or a look option changes, switch UI art and fonts right away; otherwise
            // re-check every few seconds for texts/textures that appeared since (menus, popups, new rooms).
            var look = (HollowPixelsMod.UiBlock(), HollowPixelsMod.FontSize(), HollowPixelsMod.Settings.PixelFontMode);
            if (look != lastLook || Time.unscaledTime >= nextFontCheck)
            {
                nextFontCheck = Time.unscaledTime + 3f;
                if (look != lastLook && lastLook.Item1 != look.Item1)
                {
                    Show(look.Item1 > 0 ? $"UI pixels x{UiArtSwapper.Nearest(look.Item1)}" : "UI pixels off");
                }
                lastLook = look;
                UiArtSwapper.Apply(look.Item1);
                HudMasks.Apply(UiArtSwapper.Nearest(look.Item1));
                PixelFont.Apply();
            }

            var s = HollowPixelsMod.Settings;
            if (Pressed(ToggleKey))
            {
                s.Enabled = !s.Enabled;
                Show(s.Enabled ? $"Pixel ON  (x{s.BlockSize})" : "Pixel OFF");
            }
            // How long the slowest frame was right after a size change (shows any stall).
            if (HollowPixelsMod.RoomJustChanged)
            {
                // Dev check: how long the slowest frame is while a new room is being redrawn.
                HollowPixelsMod.RoomJustChanged = false;
                hitchUntil = Time.unscaledTime + 4f;
                hitchMax = 0f;
                hitchWhat = "entering " + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            }
            if (hitchUntil > 0f)
            {
                hitchMax = Mathf.Max(hitchMax, Time.unscaledDeltaTime);
                if (Time.unscaledTime > hitchUntil)
                {
                    HollowPixelsMod.Instance.Log($"Longest frame after {hitchWhat}: {hitchMax * 1000f:0} ms");
                    hitchUntil = 0f;
                }
            }
            if (Pressed(SizeKey))
            {
                hitchUntil = Time.unscaledTime + 4f;
                hitchMax = 0f;
                hitchWhat = "the size change";
                int i = System.Array.IndexOf(Sizes, s.BlockSize);
                s.BlockSize = Sizes[(i + 1) % Sizes.Length];
                s.Enabled = true;
                Show($"Pixel size x{s.BlockSize}");
            }
            if (Pressed(HudKey))
            {
                s.PixelateHud = !s.PixelateHud;
                Show(s.PixelateHud ? "HUD pixel ON" : "HUD pixel OFF");
            }
            if (DevPressed(DumpKey))
            {
                HudDumper.Dump();
                HudCheck.Report();
                Show("HUD dump saved");
            }
            if (Pressed(MethodKey))
            {
                // Cycle: sharp + outlines + steady  ->  sharp only  ->  average  ->  back.
                HollowPixelsMod.Method = (HollowPixelsMod.Method + 1) % HollowPixelsMod.MethodNames.Length;
                s.Enabled = true;
                Show(s.DominantColor && PixelShaders.Dominant == null
                    ? "Pixel: sharp - shader missing, using average"
                    : "Pixel: " + HollowPixelsMod.MethodNames[HollowPixelsMod.Method]);
            }
            if (Pressed(SmoothKey))
            {
                s.SmoothScroll = !s.SmoothScroll;
                Show(s.SmoothScroll ? "Smooth scroll ON" : "Smooth scroll OFF");
            }
            if (Pressed(LayerKey))
            {
                s.SnapLayers = !s.SnapLayers;
                Show(s.SnapLayers ? "Background snap ON" : "Background snap OFF");
            }
            if (Pressed(LightKey))
            {
                s.LightSteps = (s.LightSteps + 1) % HollowPixelsMod.LightModes.Length;
                Show("Light steps: " + HollowPixelsMod.LightModes[s.LightSteps]);
            }
            if (Pressed(PaletteKey))
            {
                int i = System.Array.IndexOf(Palette.Choices, s.PaletteColors);
                s.PaletteColors = Palette.Choices[(i + 1) % Palette.Choices.Length];
                Show(s.PaletteColors > 0 ? $"Palette: {s.PaletteColors} colours" : "Palette off");
            }
            if (Pressed(CharacterKey))
            {
                s.PixelCharacters = !s.PixelCharacters;
                Show(s.PixelCharacters ? "Pixel characters ON" : "Pixel characters OFF");
            }
            CharacterArt.Update(mainFilter != null ? mainFilter.GetComponent<Camera>() : null);
            ParticleArt.Update(mainFilter != null ? mainFilter.GetComponent<Camera>() : null);
            if (DevPressed(KeyCode.Alpha4))
            {
                ParticleArt.Report(mainFilter != null ? mainFilter.GetComponent<Camera>() : null);
                Show("Particle report saved");
            }
            GlowArt.Update(mainFilter != null ? mainFilter.GetComponent<Camera>() : null);
            SceneryArt.Update(mainFilter != null ? mainFilter.GetComponent<Camera>() : null);
            if (DevPressed(KeyCode.Minus))
            {
                s.PixelScenery = !s.PixelScenery;
                Show(s.PixelScenery ? "Pixel scenery ON" : "Pixel scenery OFF");
            }
            if (DevPressed(KeyCode.Alpha6))
            {
                GlowArt.Report(mainFilter != null ? mainFilter.GetComponent<Camera>() : null);
                Show("Glow report saved");
            }
            if (DevPressed(KeyCode.Alpha7))
            {
                s.PixelGlows = !s.PixelGlows;
                Show(s.PixelGlows ? "Pixel glows ON" : "Pixel glows OFF");
            }
            if (DevPressed(KeyCode.Alpha5))
            {
                s.PixelParticles = !s.PixelParticles;
                Show(s.PixelParticles ? "Pixel particles ON" : "Pixel particles OFF");
            }
            UiArtSwapper.Poll();
            HudExtraArt.Update();
#if HP_SOUND
            SfxCrusher.Update();
#endif
            GamePixelFonts.Warm();
            FontGenerator.Update();
            UiArtBuilder.Update();
            if ((DevPressed(RecordKey) || DevPressed(KeyCode.Alpha9)) && !FrameRecorder.Active)
            {
                // Ctrl+Shift+8 glides the camera; Ctrl+Shift+9 records the game as it plays.
                FrameRecorder.Pan = Input.GetKeyDown(RecordKey);
                // Dev tool: record the next 2 seconds of the small picture for tools/shimmer_count.py.
                FrameRecorder.Start($"x{s.BlockSize}_{(s.SnapLayers ? "snap" : "nosnap")}_m{HollowPixelsMod.Method}_{(s.PixelCharacters ? "chars" : "nochars")}_{(s.SmoothScroll ? "smooth" : "step")}");
                HollowPixelsMod.Instance.Log("Recording frames...");
            }
            if (DevPressed(FontDumpKey))
            {
                FontDumper.Dump();
                Show("Game fonts dumped");
            }
            if (DevPressed(FontReportKey))
            {
                PixelFont.LogFonts();
                Show("Font report written to ModLog");
            }
            if (Pressed(ReloadKey))
            {
                // Re-read generated UI art (after running tools/ui_art_kit.py) and hand-drawn atlases.
                UiArtSwapper.Load();
                lastLook = (-1, -1, -1);
                // Hand-drawn sprites in Overrides/: read them again and redraw what uses them.
                ArtFiles.Reload();
                CharacterArt.Redo();
                SceneryArt.Redo();
                Show($"Reloaded art (hand-drawn atlases: {AtlasSwapper.Apply()})");
            }
        }

        private static PixelFilter Attach(Camera camera, bool isHud)
        {
            var filter = camera.GetComponent<PixelFilter>();
            if (filter == null)
            {
                filter = camera.gameObject.AddComponent<PixelFilter>();
            }
            filter.IsHud = isHud;
            HollowPixelsMod.Instance.Log($"Pixel filter attached to {camera.name} (clearFlags {camera.clearFlags}, depth {camera.depth})");
            return filter;
        }

        private void Show(string text)
        {
            message = text;
            messageUntil = Time.unscaledTime + 1.5f;
            HollowPixelsMod.Instance.Log(text);
        }

        private void OnGUI()
        {
            if (message == null || Time.unscaledTime > messageUntil)
            {
                return;
            }
            var style = new GUIStyle(GUI.skin.label) { fontSize = 28 };
            GUI.Label(new Rect(20, 20, 600, 50), message, style);
        }
    }
}
