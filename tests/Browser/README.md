# Browser tests

From the repository root, run the browser suite with PowerShell 7, the pinned .NET
SDK and Node/npm versions in the root README.

```powershell
rtk proxy pwsh -NoProfile -File ./eng/check.ps1 -Suite browser
```

The suite restores locked .NET and npm dependencies, builds the server and Angular
app, installs the locked Playwright Chromium headless shell and runs the browser
tests. Linux hosts also need the [Chromium system dependencies](https://playwright.dev/docs/browsers#install-system-dependencies).
Each case starts an isolated loopback Kestrel host with a real in-memory Hangfire
worker. Tests stop the host and browser after use. No running server is required.
Chromium is cached under `tests/Browser/.browsers` unless
`PLAYWRIGHT_BROWSERS_PATH` is set.

Only committed synthetic files are used. The fixture manifest drives expected
ordinals, orientation, visual landmarks and barcodes. Downloads are read from the
browser and cross-checked against the ZIP and independent JPEG and Code128
decoders. The server suite covers the injected-clock expiry boundary and upload
byte and page ceilings.

For a visual review, set `UPS_BROWSER_EVIDENCE_DIR` to a dedicated output directory
outside the checkout before running the suite. It saves three synthetic preview
cards and a mixed batch status capture. Inspect the near-edge PNG, extra-strip
JPEG and sideways PDF previews for upright content, complete borders and even
white padding, then check that the mixed outcome shows successes and failures.
Browser traces and automatic screenshots are disabled so that evidence contains
only those explicit views.
