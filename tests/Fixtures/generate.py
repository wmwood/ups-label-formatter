"""Generate a fixed corpus of synthetic layouts or size/page boundary inputs."""

import argparse
import hashlib
import json
from dataclasses import dataclass
from itertools import cycle
from pathlib import Path

from barcode import Code128
from PIL import Image, ImageDraw, ImageFont
from reportlab.lib.utils import ImageReader
from reportlab.pdfgen import canvas

ROOT = Path(__file__).resolve().parent
LETTER = (2550, 3300)
WHITE = (255, 255, 255)
BLACK = (12, 12, 12)
TRANSPARENT = (255, 0, 255)


@dataclass(frozen=True)
class Label:
    tag: str
    size: tuple[int, int]
    at: tuple[int, int]
    clockwise: int = 0
    alternate: bool = False

    @property
    def payload(self):
        return f"SYNTH-{self.tag}"


def pixels(relative, size):
    return tuple(round(value * dimension) for value, dimension in zip(relative, cycle(size)))


def box(draw, bounds, fill):
    left, top, right, bottom = bounds
    draw.rectangle((left, top, right - 1, bottom - 1), fill=fill)


def label_image(label):
    width, height = label.size
    stage = Image.new("RGB", label.size, WHITE)
    draw = ImageDraw.Draw(stage)
    stroke = max(2, round(width * 0.009))
    draw.rectangle((0, 0, width - 1, height - 1), outline=BLACK, width=stroke)

    bands = (0.167, 0.367, 0.658, 0.878) if label.alternate else (0.158, 0.385, 0.665, 0.864)
    for y in bands:
        draw.line((0, round(y * height), width - 1, round(y * height)), BLACK, stroke)
    divider = 0.625 if label.alternate else 0.575
    draw.line((*pixels((divider, bands[1]), label.size), *pixels((divider, bands[2]), label.size)), BLACK, stroke)

    def text(value, x, y, em):
        draw.text(
            pixels((x, y), label.size), value, fill=BLACK,
            font=ImageFont.load_default(size=max(8, round(width * em))), anchor="lt",
        )

    text("TEST LABEL", 0.07, 0.045, 0.075)
    text("NOT FOR SHIPMENT", 0.07, 0.113, 0.029)
    text("SYNTHETIC ORIGIN", 0.07, 0.190, 0.028)
    text("TEST DESTINATION", 0.07, 0.275, 0.055)
    text("EXAMPLE ROOM 00", 0.07, 0.332, 0.038)
    text("TST 000", 0.09, 0.415, 0.080)
    text("TRAINING ONLY", 0.09, 0.497, 0.037)
    text("DEMO SERVICE", 0.09, 0.584, 0.042)
    text(label.payload, 0.12, 0.822, 0.035)
    text("SYNTHETIC ARTIFACT", 0.13, 0.903, 0.042)

    draw_matrix(draw, label.size)
    bars = Code128(label.payload).build()[0]
    module = int(width * 0.77) // len(bars)
    if module < 1:
        raise ValueError("label is too narrow to represent a test barcode")
    barcode_width = module * len(bars)
    left = (width - barcode_width) // 2
    top, bottom = round(height * 0.702), round(height * 0.801)
    for index, bar in enumerate(bars):
        if bar == "1":
            x = left + module * index
            box(draw, (x, top, x + module, bottom), BLACK)

    landmarks = [
        {"name": name, "bounds": pixels(bounds, label.size), "rgb": rgb}
        for name, bounds, rgb in (
            ("topLeft", (0.025, 0.025, 0.060, 0.055), (30, 80, 176)),
            ("topRight", (0.939, 0.027, 0.975, 0.057), (155, 33, 68)),
            ("bottomLeft", (0.025, 0.936, 0.058, 0.968), (39, 111, 62)),
            ("bottomRight", (0.933, 0.933, 0.971, 0.968), (99, 44, 144)),
        )
    ]
    for mark in landmarks:
        box(draw, mark["bounds"], tuple(mark["rgb"]))
    evidence = {
        "uprightSize": label.size,
        "landmarks": landmarks,
        "barcode": {
            "format": "Code128",
            "value": label.payload,
            "uprightBounds": (left, top, left + barcode_width, bottom),
        },
    }
    return stage, evidence


def draw_matrix(draw, size):
    """Draw a routing-style region with a synthetic, non-encoded finder pattern."""
    width, _ = size
    step = max(2, round(width * 0.015))
    start_x, start_y = pixels((0.650, 0.432), size)
    for row in range(14):
        for col in range(16):
            if ((row - 6.5) ** 2 + (col - 7.5) ** 2 > 20
                    and (257 * row + 91 * col + 19 * row * col) % 11 < 5):
                x, y = start_x + col * step, start_y + row * step
                box(draw, (x, y, x + step, y + step), BLACK)
    cx = start_x + 8 * step
    cy = start_y + 7 * step
    for radius, color in ((3.9, BLACK), (3.1, WHITE), (2.4, BLACK), (1.6, WHITE), (0.85, BLACK)):
        radius = round(radius * step)
        draw.ellipse((cx - radius, cy - radius, cx + radius, cy + radius), fill=color)


def draw_label(image, label):
    upright, evidence = label_image(label)
    rotated = upright.rotate(-label.clockwise, expand=True)
    image.paste(rotated, label.at)
    left, top = label.at
    right, bottom = left + rotated.width, top + rotated.height
    return {
        "bounds": (left, top, right, bottom),
        "clockwiseCorrection": -label.clockwise % 360,
        "lowResolution": upright.width < 1124 and upright.height < 1724,
        **evidence,
    }


def page(size, labels=(), *, diagnostics=(), distractors=(), rejected=(), background=WHITE):
    image = Image.new("RGB", size, background)
    draw = ImageDraw.Draw(image)
    for rect, kind in distractors:
        left, top, right, bottom = rect
        if kind == "genericBox":
            draw.rectangle((left, top, right - 1, bottom - 1), outline=BLACK, width=5)
            draw.line((left, (top + bottom) // 2, right - 1, (top + bottom) // 2), BLACK, 3)
        else:
            draw.text((left + 6, top + 5), kind, fill=BLACK, anchor="lt",
                      font=ImageFont.load_default(size=min(40, bottom - top - 10)))
    rejected_regions = []
    for label, reason in rejected:
        rendered = draw_label(image, label)
        left, top, right, bottom = rendered["bounds"]
        rejected_regions.append({
            "visibleBounds": (max(left, 0), max(top, 0), min(right, size[0]), min(bottom, size[1])),
            "reason": reason,
        })
    order = sorted(labels, key=lambda label: (label.at[1], label.at[0]))
    return image, {
        "size": size,
        "labels": [{"labelNumber": index, **draw_label(image, label)}
                   for index, label in enumerate(order, 1)],
        "diagnostics": list(diagnostics),
        "distractors": [{"bounds": rect, "kind": kind} for rect, kind in distractors],
        "rejectedRegions": rejected_regions,
    }


def raster(output, name, image, expectation, *, transparent=False):
    if name.endswith(".jpg"):
        image.save(output / name, quality=95, subsampling=0, optimize=False)
        kind = "jpeg"
    elif name.endswith(".gif"):
        palette = image.quantize(colors=64)
        options = {"transparency": palette.getpixel((image.width - 1, image.height - 1))} if transparent else {}
        palette.save(output / name, **options)
        kind = "gif"
    else:
        image.save(output / name, compress_level=8)
        kind = "png"
    return entry(name, kind, [expectation])


def letter_pdf(path, images, password=None):
    pdf = canvas.Canvas(str(path), pagesize=(612, 792), invariant=1, pageCompression=1, encrypt=password)
    pdf.setTitle("Synthetic fixture document")
    for image in images:
        if image is not None:
            pdf.drawImage(ImageReader(image), 0, 0, width=612, height=792)
        pdf.showPage()
    pdf.save()


def entry(name, kind, pages=(), diagnostic=None):
    return {
        "file": name,
        "format": kind,
        "fileDiagnostic": diagnostic,
        "pages": [{"pageNumber": number, **details} for number, details in enumerate(pages, 1)],
    }


def standard_corpus(root, *, offset=0):
    """Write deterministic fixtures. Offset is solely for testing expectation translation."""
    output = root / "files"
    output.mkdir(parents=True, exist_ok=True)
    files = []
    files.append(raster(output, "near-edge.png", *page(
        (728, 1076), (Label("PNG", (712, 1040), (1 + offset, 2)),),
    )))
    files.append(raster(output, "white-strip.jpg", *page(
        (1370, 1690), (Label("JPG", (1140, 1620), (140, 27), alternate=True),),
    )))
    files.append(raster(output, "transparent-edge.gif", *page(
        (600, 830), (Label("GIF", (520, 798), (0, 0)),), background=TRANSPARENT,
    ), transparent=True))
    files.append(raster(output, "rotated-small.png", *page(
        (550, 520), (Label("SMALL", (270, 425), (44, 107), 270, alternate=True),),
    )))
    files.append(raster(output, "three-labels.png", *page(
        (1750, 1810),
        (Label("LOWER", (500, 760), (98, 998)),
         Label("RIGHT", (505, 810), (939, 88), 180, alternate=True),
         Label("LEFT", (450, 690), (61, 88))),
    )))
    files.append(raster(output, "one-clipped-one-complete.png", *page(
        (1600, 1100), (Label("GOOD", (538, 811), (932, 115)),),
        diagnostics=("labelClipped",),
        rejected=((Label("CUT", (480, 770), (-64, 64)), "labelClipped"),),
    )))
    files.append(raster(output, "overlap.png", *page(
        (1230, 1060), diagnostics=("labelAmbiguous",),
        rejected=((Label("OVRA", (590, 890), (91, 60)), "labelAmbiguous"),
                  (Label("OVRB", (580, 860), (470, 117)), "labelAmbiguous")),
    )))
    files.append(raster(output, "unrelated.png", *page(
        (1140, 1140), diagnostics=("noLabel",),
        distractors=(((26, 38, 850, 94), "Unrelated document"), ((135, 229, 735, 1034), "genericBox")),
    )))
    files.append(raster(output, "blank.png", *page((650, 730), diagnostics=("noLabel",))))
    files.append(raster(output, "padded.png", *page(
        (2230, 2030), (Label("PAD", (844, 1263), (830, 371), 180),),
    )))
    sideways = page(
        LETTER, (Label("PDF", (1140, 1670), (413, 1080), 90),),
        distractors=(((195, 212, 1500, 280), "Synthetic return instructions"),
                     ((533, 2957, 1945, 3027), "Fixture footer outside label")),
    )
    blank = page(LETTER, diagnostics=("noLabel",))
    last = page(LETTER, (Label("PAGEC", (1104, 1620), (156, 1425), 180, alternate=True),))
    for _, details in (sideways, last):
        for label in details["labels"]:
            label["lowResolution"] = False
    letter_pdf(output / "sideways-letter.pdf", [sideways[0]])
    files.append(entry("sideways-letter.pdf", "pdf", [sideways[1]]))
    letter_pdf(output / "mixed-pages.pdf", [sideways[0], None, last[0]])
    files.append(entry("mixed-pages.pdf", "pdf", [sideways[1], blank[1], last[1]]))
    letter_pdf(output / "password-required.pdf", [None], password="fixture-only")
    files.append(entry("password-required.pdf", "pdf", diagnostic="encryptedPdf"))

    first, _ = page((480, 660), (Label("ANIMA", (432, 635), (8, 9)),))
    second, _ = page((480, 660), (Label("ANIMB", (432, 635), (34, 17)),))
    frames = [item.quantize(colors=64) for item in (first, second)]
    frames[0].save(output / "animated.gif", save_all=True, append_images=frames[1:], duration=100, loop=0)
    files.append(entry("animated.gif", "gif", diagnostic="animatedGif"))
    for name, data, kind, reason in (
        ("corrupt.pdf", b"%PDF-1.7\nsynthetic invalid PDF body\n", "pdf", "unreadablePdf"),
        ("corrupt.png", b"\x89PNG\r\n\x1a\nsynthetic invalid PNG body\n", "png", "unreadableImage"),
        ("unsupported.png", b"synthetic unsupported payload\n", "unsupported", "unsupportedFile"),
        ("empty.jpg", b"", "empty", "emptyFile"),
    ):
        (output / name).write_bytes(data)
        files.append(entry(name, kind, diagnostic=reason))
    # File ordinals refer to the complete corpus in manifest order.
    for number, item in enumerate(files, 1):
        item["fileNumber"] = number
        item["sha256"] = hashlib.sha256((output / item["file"]).read_bytes()).hexdigest()
    manifest = {"schemaVersion": 1, "pdfReferenceDpi": 300, "files": files}
    (root / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8", newline="\n")


def sized_jpeg(path, source, size):
    """Use legal JPEG comment segments to attain an exact length."""
    extra = size - len(source)
    if extra < 0 or 0 < extra < 4:
        raise ValueError(f"size must equal {len(source)} or be at least {len(source) + 4}")
    with path.open("wb") as stream:
        stream.write(source[:2])
        while extra:
            length = min(extra, 65537)
            if 0 < extra - length < 4:
                length -= 4 - (extra - length)
            stream.write(b"\xff\xfe" + (length - 2).to_bytes(2, "big"))
            stream.write(b"\0" * (length - 4))
            extra -= length
        stream.write(source[2:])


def limit_corpus(output, count, pages, sizes):
    if not 0 <= count <= 21 or not 0 <= pages <= 51 or len(sizes) > 21:
        raise ValueError("generate at most 21 files of each kind or 51 PDF pages")
    if any(size <= 0 or size > 20 * 1024**2 + 1 for size in sizes):
        raise ValueError("each sized fixture must be between one byte and 20 MiB plus one byte")
    output.mkdir(parents=True, exist_ok=True)
    source = (ROOT / "files/white-strip.jpg").read_bytes()
    for index in range(1, count + 1):
        (output / f"count-{index:02}.jpg").write_bytes(source)
    if pages:
        letter_pdf(output / f"pages-{pages:02}.pdf", [None] * pages)
    for index, size in enumerate(sizes, 1):
        sized_jpeg(output / f"sized-{index:02}.jpg", source, size)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True, help="destination directory")
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("standard", help="write the standard manifest and synthetic files")
    limits = commands.add_parser("limits", help="write on-demand boundary-case files")
    limits.add_argument("--count", type=int, default=0)
    limits.add_argument("--pages", type=int, default=0)
    limits.add_argument("--bytes", type=int, nargs="*", default=[])
    args = parser.parse_args()
    if args.command == "standard":
        standard_corpus(args.output)
    else:
        limit_corpus(args.output, args.count, args.pages, args.bytes)


if __name__ == "__main__":
    main()
