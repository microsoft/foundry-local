"""Render the Foundry Local logo SVG into MSIX visual asset PNGs.

The source SVG uses linear gradients that the pure-Python rasterisers
(svglib, cairosvg without the Cairo native library) can't render
faithfully on Windows. We rasterise via Microsoft Edge in headless mode
instead — Edge is always present on Windows hosts and renders SVG
gradients correctly. The resulting bitmap is then trimmed to the icon
bounding box and composed onto the target tile sizes with a small
padding so the logo never touches the tile edge.

Run from the repo root:
    python packaging/windows/render_assets.py

The default reads foundry-local-logo-color.svg from the same directory
as this script and writes PNGs into packaging/windows/assets/. The
generated PNGs are the only thing that ships in the MSIX — the SVG
source stays in packaging/windows/ but outside assets/.

Produces under packaging/windows/assets/:
    StoreLogo.png            50x50
    Square44x44Logo.png      44x44
    Square150x150Logo.png    150x150
"""
from __future__ import annotations

import argparse
import os
import subprocess
import sys
import tempfile

from PIL import Image


# Target tile sizes the AppxManifest references.
TARGETS = {
    "StoreLogo.png": 50,
    "Square44x44Logo.png": 44,
    "Square150x150Logo.png": 150,
}

# Render the SVG well above target so the downscale stays crisp.
RENDER_PX = 1024

# Fraction of the canvas the logo occupies. Leaves a margin so the icon
# does not run into the tile edge in the Start menu / taskbar / Store.
LOGO_FRACTION = 0.85


EDGE_PATHS = (
    r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
    r"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
)


def find_edge() -> str | None:
    for candidate in EDGE_PATHS:
        if os.path.isfile(candidate):
            return candidate
    return None


def rasterize_with_edge(edge_exe: str, svg_path: str, size_px: int, out_path: str) -> None:
    """Headless-render `svg_path` to a PNG at `size_px` x `size_px`."""
    svg_url = "file:///" + os.path.abspath(svg_path).replace("\\", "/")
    cmd = [
        edge_exe,
        "--headless=new",
        "--disable-gpu",
        "--no-sandbox",
        "--hide-scrollbars",
        "--default-background-color=00000000",
        "--force-device-scale-factor=1",
        f"--screenshot={out_path}",
        f"--window-size={size_px},{size_px}",
        svg_url,
    ]
    result = subprocess.run(cmd, capture_output=True, text=True)
    if result.returncode != 0 or not os.path.isfile(out_path):
        raise RuntimeError(
            f"Edge headless render failed (exit {result.returncode}):\n"
            f"{result.stdout}\n{result.stderr}"
        )


def trim_to_logo(image: Image.Image) -> Image.Image:
    """Crop transparent margin so we can re-pad consistently per tile."""
    rgba = image.convert("RGBA")
    bbox = rgba.getbbox()
    if bbox is None:
        return rgba
    return rgba.crop(bbox)


def compose_tile(logo: Image.Image, tile_size: int) -> Image.Image:
    """Centre `logo` on a transparent square tile of `tile_size` px."""
    inner = max(1, int(round(tile_size * LOGO_FRACTION)))
    # Maintain aspect ratio in case Edge produced a slightly off-square crop.
    w, h = logo.size
    longest = max(w, h)
    scale = inner / longest
    new_size = (max(1, int(round(w * scale))), max(1, int(round(h * scale))))
    resized = logo.resize(new_size, Image.LANCZOS)

    canvas = Image.new("RGBA", (tile_size, tile_size), (0, 0, 0, 0))
    offset = ((tile_size - new_size[0]) // 2, (tile_size - new_size[1]) // 2)
    canvas.paste(resized, offset, resized)
    return canvas


def main() -> int:
    script_dir = os.path.dirname(os.path.abspath(__file__))
    default_svg = os.path.join(script_dir, "foundry-local-logo-color.svg")
    default_out = os.path.join(script_dir, "assets")

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "svg",
        nargs="?",
        default=default_svg,
        help=f"Path to the source SVG (default: {default_svg}).",
    )
    parser.add_argument(
        "--out-dir",
        default=default_out,
        help=f"Output directory (default: {default_out}).",
    )
    parser.add_argument(
        "--edge",
        default=None,
        help="Path to msedge.exe (auto-detected if omitted).",
    )
    args = parser.parse_args()

    if not os.path.isfile(args.svg):
        print(f"ERROR: SVG not found: {args.svg}", file=sys.stderr)
        return 1

    edge_exe = args.edge or find_edge()
    if not edge_exe or not os.path.isfile(edge_exe):
        print(
            "ERROR: msedge.exe not found. Install Microsoft Edge or pass --edge.",
            file=sys.stderr,
        )
        return 1

    os.makedirs(args.out_dir, exist_ok=True)

    # Rasterise once at high resolution, then downsample per target.
    with tempfile.TemporaryDirectory(prefix="foundry-msix-render-") as tmpdir:
        master_png = os.path.join(tmpdir, "master.png")
        rasterize_with_edge(edge_exe, args.svg, RENDER_PX, master_png)
        master = trim_to_logo(Image.open(master_png))

        for filename, size in TARGETS.items():
            tile = compose_tile(master, size)
            out_path = os.path.join(args.out_dir, filename)
            tile.save(out_path, format="PNG", optimize=True)
            print(f"  wrote {out_path}  ({size}x{size})")

    return 0


if __name__ == "__main__":
    sys.exit(main())
