"""
Builds the shareable zip of HollowPixelizer: only the mod's own code and shaders. No fonts go in
(neither Galmuri nor anything made from the game's fonts), and nothing made from the game's art:
players' copies make those on first run (FontGenerator, UiArtBuilder, CharacterArt).

The DLL comes from the release build (bin/Release, built without -p:Sound=true so chip music and
8-bit sounds stay out); the shader bundle comes from the installed mod (enabled or Disabled in Lumafly).

  dotnet build -c Release -p:ModsPath=<somewhere else>   (don't overwrite your own install)
  python package.py            -> dist/HollowPixelizer-<version>.zip
"""

import re
import sys
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
_MODS = Path(r"C:\Users\PC\Desktop\steam\steamapps\common\Hollow Knight\hollow_knight_Data\Managed\Mods")
# The local install may still be in the old "HollowPixels" folder.
_CANDIDATES = [_MODS / n for n in ("HollowPixelizer", "HollowPixels")] + [_MODS / "Disabled" / n for n in ("HollowPixelizer", "HollowPixels")]
MOD = next((p for p in _CANDIDATES if (p / "Bundles").exists()), _CANDIDATES[0])
DLL = ROOT / "bin" / "Release" / "net472" / "HollowPixelizer.dll"
DIST = ROOT / "dist"

FILES = [
    ("HollowPixelizer.dll", DLL),
    ("Bundles/hp_shaders", MOD / "Bundles" / "hp_shaders"),
    ("README.md", ROOT / "README.md"),
]


def version():
    proj = (ROOT / "HollowPixels.csproj").read_text(encoding="utf-8")
    m = re.search(r"<Version>([\d.]+)</Version>", proj)
    return m.group(1) if m else "0.1.0"


def main():
    missing = [str(src) for _, src in FILES if not src.exists()]
    if missing:
        sys.exit("Missing:\n  " + "\n  ".join(missing))

    DIST.mkdir(exist_ok=True)
    out = DIST / f"HollowPixelizer-{version()}.zip"
    with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
        for name, src in FILES:
            # Files at the zip's root: Lumafly/Scarab unpack it into Mods/HollowPixelizer/ themselves.
            z.write(src, name)
    print(f"{out}  ({out.stat().st_size / 1e6:.2f} MB, {len(FILES)} files)")
    for name, _ in FILES:
        print("  " + name)


if __name__ == "__main__":
    main()
