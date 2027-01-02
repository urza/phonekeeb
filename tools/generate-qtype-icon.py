# Packs qtype/src/QType.App/Assets/qtype.ico from the transparent master
# cutout in qtype/src/QType.App/Assets/qtype.png. Run from the repo root:
#   python3 tools/generate-qtype-icon.py
#
# Windows ICO compatibility note:
# Frames under 256x256 are written as uncompressed 32-bit BGRA DIBs
# (BITMAPINFOHEADER + bottom-up XOR pixels + 1-bit AND mask) rather than
# PNG streams so legacy Win32 LoadIcon, System.Drawing.Icon, and Explorer
# all decode every size without skipping frames; 256x256 uses PNG per the
# Windows Vista+ icon specification.

import io
import struct
from pathlib import Path
from PIL import Image, ImageFilter

ICON_SIZES = (16, 20, 24, 32, 40, 48, 64, 128, 256)


def tight_crop(im: Image.Image) -> Image.Image:
    alpha = im.getchannel("A")
    bbox = alpha.point(lambda a: 255 if a > 8 else 0).getbbox()
    return im.crop(bbox) if bbox else im


def compose_frame(cropped: Image.Image, size: int) -> Image.Image:
    cw, ch = cropped.size
    ss = max(size * 4, 256)
    canvas = Image.new("RGBA", (ss, ss), (0, 0, 0, 0))

    # Small taskbar/tray/details-view sizes get tighter framing so the flat
    # obsidian tile, cyan rim, and white Q maximize usable pixels at 16-32px.
    if size <= 20:
        fill = 0.98
    elif size <= 24:
        fill = 0.96
    elif size <= 32:
        fill = 0.94
    else:
        fill = 0.92

    scale = (ss * fill) / max(cw, ch)
    tw = max(1, int(round(cw * scale)))
    th = max(1, int(round(ch * scale)))
    key_img = cropped.resize((tw, th), Image.Resampling.LANCZOS)

    ox = (ss - tw) // 2
    oy = (ss - th) // 2
    canvas.paste(key_img, (ox, oy), key_img)

    out = canvas.resize((size, size), Image.Resampling.LANCZOS)
    if size <= 32:
        # Sharpen RGB channels only so the outer alpha silhouette stays smooth.
        r, g, b, a = out.split()
        rgb_out = Image.merge("RGB", (r, g, b)).filter(
            ImageFilter.UnsharpMask(
                radius=0.7,
                percent=60 if size <= 20 else 40,
                threshold=2,
            )
        )
        r2, g2, b2 = rgb_out.split()
        out = Image.merge("RGBA", (r2, g2, b2, a))
    return out


def encode_dib_32(im: Image.Image) -> bytes:
    w, h = im.size
    pixels = im.load()
    xor_buf = bytearray(w * h * 4)
    row_stride = ((w + 31) // 32) * 4
    and_buf = bytearray(row_stride * h)

    # DIB rows are stored bottom-up.
    out_idx = 0
    for y_dib in range(h):
        y_src = h - 1 - y_dib
        and_row_base = y_dib * row_stride
        for x in range(w):
            r, g, b, a = pixels[x, y_src]
            xor_buf[out_idx] = b
            xor_buf[out_idx + 1] = g
            xor_buf[out_idx + 2] = r
            xor_buf[out_idx + 3] = a
            out_idx += 4
            if a == 0:
                and_buf[and_row_base + (x >> 3)] |= 0x80 >> (x & 7)

    bih = struct.pack(
        "<IiiHHIIiiII",
        40,
        w,
        h * 2,  # Combined height of XOR bitmap + 1-bit AND mask per ICO spec
        1,
        32,
        0,
        len(xor_buf) + len(and_buf),
        0,
        0,
        0,
        0,
    )
    return bih + bytes(xor_buf) + bytes(and_buf)


def build_ico(master_path: Path, ico_path: Path) -> None:
    master = Image.open(master_path).convert("RGBA")
    cropped = tight_crop(master)

    entries = []
    for sz in ICON_SIZES:
        frame = compose_frame(cropped, sz)
        if sz == 256:
            buf = io.BytesIO()
            frame.save(buf, format="PNG", optimize=True)
            payload = buf.getvalue()
        else:
            payload = encode_dib_32(frame)
        entries.append((sz, payload))

    header = struct.pack("<HHH", 0, 1, len(entries))
    offset = 6 + 16 * len(entries)
    directory = bytearray()
    blobs = bytearray()
    for sz, payload in entries:
        dim = 0 if sz == 256 else sz
        directory += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(payload), offset)
        blobs += payload
        offset += len(payload)

    ico_path.write_bytes(header + bytes(directory) + bytes(blobs))


if __name__ == "__main__":
    assets_dir = (
        Path(__file__).resolve().parent.parent
        / "qtype"
        / "src"
        / "QType.App"
        / "Assets"
    )
    master_png = assets_dir / "qtype.png"
    out_ico = assets_dir / "qtype.ico"
    build_ico(master_png, out_ico)
    print(f"wrote {out_ico.relative_to(assets_dir.parents[3])} ({out_ico.stat().st_size} bytes, sizes={list(ICON_SIZES)})")
