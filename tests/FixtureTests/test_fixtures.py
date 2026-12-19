"""Validate the checked-in reference corpus without invoking the detector."""

import hashlib
import json
import math
import sys
import tempfile
import unittest
from contextlib import closing
from pathlib import Path

import pypdfium2
import zxingcpp
from PIL import Image, UnidentifiedImageError

FIXTURES = Path(__file__).resolve().parents[1] / "Fixtures"
sys.path.insert(0, str(FIXTURES))
from generate import limit_corpus, standard_corpus


def manifest(root=FIXTURES):
    return json.loads((root / "manifest.json").read_text(encoding="utf-8"))


def render_page(document, number):
    # PDFium rounds the canvas up; avoid a floating-point overshoot at 3300 px.
    scale = math.nextafter(300 / 72, 0)
    with closing(document[number - 1]) as page, closing(page.render(scale=scale)) as bitmap:
        return bitmap.to_pil().convert("RGB")


class FixtureTests(unittest.TestCase):
    def check_labels(self, image, page, tolerance):
        self.assertEqual(image.size, tuple(page["size"]))
        order = [(label["bounds"][1], label["bounds"][0]) for label in page["labels"]]
        self.assertEqual(order, sorted(order))
        for position, label in enumerate(page["labels"], 1):
            with self.subTest(page=page["pageNumber"], label=position):
                self.assertEqual(position, label["labelNumber"])
                left, top, right, bottom = label["bounds"]
                self.assertTrue(0 <= left < right <= image.width)
                self.assertTrue(0 <= top < bottom <= image.height)
                upright = image.crop((left, top, right, bottom)).rotate(
                    -label["clockwiseCorrection"], expand=True
                )
                self.assertEqual(upright.size, tuple(label["uprightSize"]))
                width, height = upright.size
                inset = max(2, round(width * 0.009)) // 2
                for x, y in (
                    (width // 2, inset), (width // 2, height - 1 - inset),
                    (inset, height // 2), (width - 1 - inset, height // 2),
                ):
                    self.assertLess(max(upright.getpixel((x, y))), 96, (x, y))
                for mark in label["landmarks"]:
                    x1, y1, x2, y2 = mark["bounds"]
                    pixel = upright.getpixel(((x1 + x2) // 2, (y1 + y2) // 2))
                    self.assertLessEqual(max(abs(a - b) for a, b in zip(pixel, mark["rgb"])), tolerance, mark["name"])
                codes = zxingcpp.read_barcodes(upright, formats=zxingcpp.BarcodeFormat.Code128)
                self.assertTrue(label["barcode"]["value"].startswith("SYNTH-"))
                self.assertEqual([label["barcode"]["value"]], [code.text for code in codes])

    def test_manifest_and_positive_reference(self):
        specification = manifest()
        self.assertEqual(specification["schemaVersion"], 1)
        self.assertEqual(specification["pdfReferenceDpi"], 300)
        files = specification["files"]
        expected_files = {
            "near-edge.png": [1], "white-strip.jpg": [1], "transparent-edge.gif": [1],
            "rotated-small.png": [1], "three-labels.png": [3], "padded.png": [1],
            "one-clipped-one-complete.png": [1], "overlap.png": [0], "blank.png": [0],
            "unrelated.png": [0], "sideways-letter.pdf": [1], "mixed-pages.pdf": [1, 0, 1],
            "password-required.pdf": [], "animated.gif": [], "corrupt.pdf": [],
            "corrupt.png": [], "empty.jpg": [], "unsupported.png": [],
        }
        self.assertEqual(
            {item["file"]: [len(page["labels"]) for page in item["pages"]] for item in files},
            expected_files,
        )
        self.assertEqual(
            {path.name for path in (FIXTURES / "files").iterdir()}, expected_files.keys()
        )
        for number, item in enumerate(files, 1):
            with self.subTest(file=item["file"]):
                path = FIXTURES / "files" / item["file"]
                self.assertEqual(item["fileNumber"], number)
                self.assertEqual(hashlib.sha256(path.read_bytes()).hexdigest(), item["sha256"])
                if not item["pages"]:
                    continue
                if item["format"] == "pdf":
                    with closing(pypdfium2.PdfDocument(path)) as pdf:
                        self.assertEqual(len(pdf), len(item["pages"]))
                        for page_number, page in enumerate(item["pages"], 1):
                            self.assertEqual(page["pageNumber"], page_number)
                            self.check_labels(render_page(pdf, page_number), page, tolerance=35)
                else:
                    with Image.open(path) as image:
                        self.assertEqual(image.format.lower(), item["format"])
                        self.assertEqual(getattr(image, "n_frames", 1), 1)
                        self.assertEqual(len(item["pages"]), 1)
                        if item["file"] == "transparent-edge.gif":
                            rgba = image.convert("RGBA")
                            self.assertEqual(rgba.getpixel((1, 1))[3], 255)
                            self.assertEqual(rgba.getpixel((599, 829))[3], 0)
                            flattened = Image.new("RGBA", image.size, "white")
                            flattened.alpha_composite(rgba)
                            raster = flattened.convert("RGB")
                        else:
                            raster = image.convert("RGB")
                        self.check_labels(raster, item["pages"][0], tolerance=40)

    def test_invalid_inputs_have_expected_properties(self):
        files = {item["file"]: item for item in manifest()["files"]}
        expected = {
            "password-required.pdf": "encryptedPdf", "animated.gif": "animatedGif",
            "corrupt.pdf": "unreadablePdf", "corrupt.png": "unreadableImage",
            "empty.jpg": "emptyFile", "unsupported.png": "unsupportedFile",
        }
        self.assertEqual({name: item["fileDiagnostic"] for name, item in files.items()
                          if item["fileDiagnostic"]}, expected)
        root = FIXTURES / "files"
        with Image.open(root / "animated.gif") as image:
            self.assertEqual(image.n_frames, 2)
        with self.assertRaises(OSError):
            Image.open(root / "corrupt.png")
        for name in ("unsupported.png", "empty.jpg"):
            with self.assertRaises(UnidentifiedImageError):
                Image.open(root / name)
        self.assertEqual((root / "empty.jpg").stat().st_size, 0)
        for name in ("corrupt.pdf", "password-required.pdf"):
            with self.assertRaises(pypdfium2.PdfiumError):
                pypdfium2.PdfDocument(root / name)
        with closing(pypdfium2.PdfDocument(root / "password-required.pdf", password="fixture-only")) as pdf:
            self.assertEqual(len(pdf), 1)
        self.assertEqual(files["overlap.png"]["pages"][0]["diagnostics"], ["labelAmbiguous"])
        self.assertEqual(files["one-clipped-one-complete.png"]["pages"][0]["diagnostics"], ["labelClipped"])
        self.assertEqual(files["mixed-pages.pdf"]["pages"][1]["diagnostics"], ["noLabel"])

    def test_expected_position_tracks_translation(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            standard_corpus(root, offset=5)
            page = manifest(root)["files"][0]["pages"][0]
            self.assertEqual(page["labels"][0]["bounds"], [6, 2, 718, 1042])
            with Image.open(root / "files/near-edge.png") as image:
                self.assertEqual(image.getpixel((5, 2)), (255, 255, 255))
                self.assertEqual(image.getpixel((6, 2)), (12, 12, 12))
                self.check_labels(image, page, tolerance=0)

    def test_generate_exact_same_files(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            standard_corpus(root)
            self.assertEqual(manifest(root), manifest())
            for item in manifest()["files"]:
                self.assertEqual(
                    (root / "files" / item["file"]).read_bytes(),
                    (FIXTURES / "files" / item["file"]).read_bytes(),
                )

    def test_boundary_generator(self):
        limit = 20 * 1024**2
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            for count, pages in ((19, 49), (20, 50), (21, 51)):
                output = root / str(count)
                limit_corpus(output, count, pages, [])
                self.assertEqual(len(list(output.glob("count-*.jpg"))), count)
                with closing(pypdfium2.PdfDocument(output / f"pages-{pages:02}.pdf")) as pdf:
                    self.assertEqual(len(pdf), pages)
            for final_size in (limit - 1, limit, limit + 1):
                output = root / str(final_size)
                limit_corpus(output, 0, 0, [limit] * 4 + [final_size])
                paths = list(output.glob("sized-*.jpg"))
                self.assertEqual(len(paths), 5)
                self.assertEqual(sum(path.stat().st_size for path in paths), 4 * limit + final_size)
                self.assertEqual((output / "sized-05.jpg").stat().st_size, final_size)
                with Image.open(output / "sized-05.jpg") as image:
                    self.assertEqual(image.size, (1370, 1690))
                    image.load()


if __name__ == "__main__":
    unittest.main()
