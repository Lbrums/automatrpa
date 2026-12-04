#!/usr/bin/env python3
"""Draws automatrpa.ico, the installers' icon, from the site's logo (automatrpa-site/public/favicon.svg): a dark
rounded square with a cyan-to-violet outline, the letter A drawn as a path and three nodes. Pillow only; run it again
after a change to the logo and commit the result (ADR-014)."""

from pathlib import Path

from PIL import Image, ImageDraw

CYAN = (0x22, 0xD3, 0xEE)
VIOLET = (0x8B, 0x5C, 0xF6)
TEAL = (0x5E, 0xEA, 0xD4)
BACKGROUND = (0x0B, 0x0E, 0x14)


def mix(a: tuple[int, int, int], b: tuple[int, int, int], t: float) -> tuple[int, int, int, int]:
    return (round(a[0] + (b[0] - a[0]) * t), round(a[1] + (b[1] - a[1]) * t), round(a[2] + (b[2] - a[2]) * t), 255)


def draw(size: int) -> Image.Image:
    scale = 8  # drawn large, then reduced, for smooth edges
    s = size * scale
    u = s / 32  # one unit of the 32x32 logo
    gradient = Image.new("RGBA", (s, s))
    pixels = gradient.load()
    for y in range(s):
        for x in range(s):
            pixels[x, y] = mix(CYAN, VIOLET, (x + y) / (2 * s))
    shape = Image.new("L", (s, s), 0)
    pen = ImageDraw.Draw(shape)
    width = max(1, round(2.4 * u))
    pen.rounded_rectangle([1 * u, 1 * u, 31 * u, 31 * u], radius=8 * u, outline=255, width=max(1, round(2 * u)))
    pen.line([(9 * u, 22 * u), (16 * u, 10 * u), (23 * u, 22 * u)], fill=255, width=width, joint="curve")
    pen.line([(12 * u, 18 * u), (20 * u, 18 * u)], fill=255, width=width)
    icon = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    body = Image.new("L", (s, s), 0)
    ImageDraw.Draw(body).rounded_rectangle([1 * u, 1 * u, 31 * u, 31 * u], radius=8 * u, fill=255)
    icon.paste(Image.new("RGBA", (s, s), BACKGROUND + (255,)), mask=body)
    icon.paste(gradient, mask=shape)
    nodes = ImageDraw.Draw(icon)
    for (cx, cy), color in (((9, 22), CYAN), ((16, 10), TEAL), ((23, 22), VIOLET)):
        r = 2.4 * u
        nodes.ellipse([cx * u - r, cy * u - r, cx * u + r, cy * u + r], fill=color + (255,))
    return icon.resize((size, size), Image.Resampling.LANCZOS)


def main() -> None:
    here = Path(__file__).resolve().parent
    sizes = [16, 24, 32, 48, 64, 128, 256]
    images = [draw(size) for size in sizes]
    images[-1].save(here / "automatrpa.ico", sizes=[(n, n) for n in sizes], append_images=images[:-1])
    draw(256).save(here / "automatrpa-256.png")


if __name__ == "__main__":
    main()
