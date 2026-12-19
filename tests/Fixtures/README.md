# Synthetic label fixtures

`files/` and `manifest.json` are bounded, generated test data. .NET and browser tests can read them directly from the repository. The generator reads no customer documents or images. The Code128 values have a `SYNTH-` prefix, and the routing-style dot pattern is decorative. The visible text describes training artifacts. These files have no carrier identifiers.

The near-edge PNG, JPEG with a white strip, and sideways US Letter PDF with unrelated header and footer text represent geometries from the approved specification. The generators choose their own positions, dimensions, colors, example text and codes. Additional cases vary padding, scale, orientation, separation and clipping. In particular, `one-clipped-one-complete.png` expects a result for the fully visible right-hand label and a diagnostic for the cropped left-hand one. `overlap.png` represents two intersecting label outlines with obscured regions. `unrelated.png` has a box and divider but lacks the label's code and content regions.

Labels use a closed dark outer border, spanning horizontal dividers, a partial vertical divider, routing-style dot and concentric-ring geometry, and a wide Code128 stripe near the bottom with clear space. The position of the vertical divider and band spacing vary between two drawings. Four colored corner marks are independent orientation probes for tests. Detection should use structure and recognize the full crop without relying on these test-only colors, exact fractions, or text contents.

## Manifest contract

- `files[]` and each `pages[]` and `labels[]` list are ordered. The one-based ordinals refer to the manifest collection as a batch. For a subset, compute the file ordinal from the upload order. The mixed PDF keeps page 2 as an intentional no-result gap. Rejected shapes do not count as accepted labels.
- `size` and `uprightSize` mean `[width,height]`. The reference origin is the top left, and rectangles are `[left,top,right,bottom]` with right and bottom exclusive. Reference PDF pixels are at 300 dpi. Map expected PDF coordinates proportionally if reading another resolution. All PDF pages are Letter.
- `bounds` is the entire accepted outer box in the unrotated source reference. `clockwiseCorrection` is the clockwise quarter turn to apply after cropping. Landmark and barcode rectangles are relative to the upright crop. Landmarks store a nominal RGB sample and lossy JPEG fixtures require a tolerance.
- `lowResolution` describes the output scaling warning for the complete crop from the original raster. PDF crops do not carry that warning. `distractors` and `rejectedRegions` are source-space annotations.
- `fileDiagnostic` and page `diagnostics` are fixture outcome categories with no English copy or API code requirement. File-only invalid cases have no pages, including animated GIF and encrypted PDF. The PDF fixture password is `fixture-only` for the test that demonstrates a real password requirement.
- `sha256` identifies each committed file. Tests may use these values for reproducibility rather than production validation.

## Regenerate and verify

With Python 3.14, run from the repository root in PowerShell.

```powershell
rtk proxy python -m venv tests/Fixtures/.venv
rtk proxy ./tests/Fixtures/.venv/Scripts/python.exe -m pip install -r tests/Fixtures/requirements.txt
rtk proxy ./tests/Fixtures/.venv/Scripts/python.exe tests/Fixtures/generate.py --output tests/Fixtures standard
rtk proxy ./tests/Fixtures/.venv/Scripts/python.exe -m unittest discover -s tests/FixtureTests -v
```

On Linux use `tests/Fixtures/.venv/bin/python`. The verifier works with committed files and fresh temporary copies. Python dependencies are limited to fixture generation and verification. Generation uses Pillow, ReportLab and python-barcode. The independent decoder uses [ZXing-C++](https://pypi.org/project/zxing-cpp/). The PDF checks render reference images with [pypdfium2](https://pypi.org/project/pypdfium2/).

Generate boundary inputs into a temporary directory so large files never enter the repository.

```powershell
rtk proxy ./tests/Fixtures/.venv/Scripts/python.exe tests/Fixtures/generate.py --output "$env:TEMP/ups-label-boundaries" limits --count 21 --pages 51 --bytes 20971519 20971520 20971521
```

Adjust `--count` for 19, 20 and 21 inputs, or `--pages` for 49, 50 and 51 pages. `--bytes` writes one valid synthetic JPEG per length. Each is padded with JPEG comment segments, so a file just under the limit can still be read. Five sizes of `20971520` produce exactly 100 MiB. Vary one byte in either direction, keeping the remaining files constant. Choose a fresh output path when listing exact file counts.
