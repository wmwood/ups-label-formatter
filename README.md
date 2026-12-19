# UPS Label Formatter

Upload boxed UPS shipping labels as PDF, PNG, JPEG, or static GIF. Review the
upright crops and download individual 1200 × 1800, 300 dpi JPEGs or a ZIP.
The app serves Angular, the ASP.NET Core API, and the Hangfire worker from a
single Linux container. Batch data is volatile.

## Tools

- .NET SDK 10.0.405, selected by `global.json`
- Node.js 26.7.0 and npm 12.0.2, pinned in `src/Web/package.json`
- PowerShell 7.7.0 for the commands below. The examples use the optional `rtk proxy` wrapper.
- Docker with a Linux engine for the container checks, verified with 29.10.1
- Playwright 1.66.1 and Chrome Headless Shell 161.0.8219.4 for the browser suite.
  The runner installs the locked browser. See the
  [browser prerequisites](tests/Browser/README.md).

NuGet and npm restore from committed lock files. Angular 22 uses the workspace
CLI, compiler, and builder. See the [Angular compatibility table](https://angular.dev/reference/versions).

## Local setup and checks

From the checkout root, restore and build the combined application assets.

```powershell
rtk proxy dotnet restore --locked-mode
rtk proxy dotnet build --no-restore
Push-Location src/Web
rtk proxy npm ci
rtk proxy npm run build
Pop-Location
$webRoot = (Resolve-Path src/Web/dist/web/browser).Path
rtk proxy dotnet run --project src/Server --no-launch-profile -- --urls http://127.0.0.1:5080 --webroot $webRoot
```

Open `http://127.0.0.1:5080/`. The same host serves the UI and API, with GET
`/health` returning `{"status":"ok"}`.

```powershell
rtk proxy pwsh -NoProfile -File ./eng/check.ps1 -Suite scaffold
rtk proxy pwsh -NoProfile -File ./eng/check.ps1 -Suite server
rtk proxy pwsh -NoProfile -File ./eng/check.ps1 -Suite web
rtk proxy pwsh -NoProfile -File ./eng/check.ps1 -Suite browser
```

The scaffold suite checks exclusions and formatting, builds both stacks, and
tests health and the served shell. The server suite runs .NET unit and API/worker
integration tests. The web suite runs Angular/Vitest tests. The browser suite
runs Chromium against the real app and worker. All use synthetic data. Apply
formatting with `rtk proxy dotnet format` at the root and
`rtk proxy npm run format` in `src/Web`. See the
[container build, smoke, and deployment guide](docs/deployment.md) for the
separate Linux runtime check.

## Batch contract

[OpenAPI description](src/Server/Contracts/batches.openapi.json) · [Server types](src/Server/Contracts/BatchContract.cs) · [Angular client](src/Web/src/app/batches/batch-api.ts)

Submit an ordered multipart request to `POST /api/batches` using one `files` part per input. An accepted request returns HTTP 202 and a reference such as `{"batchId":"synthetic-batch","accessToken":"synthetic-secret"}`. Use the reference in the path and send the secret in the `X-Batch-Access` header. Use `Cache-Control: no-store` on batch responses and keep sensitive values out of paths and logs.

A partial terminal batch can have this shape.

```json
{
  "batchId": "synthetic-batch",
  "state": "Partial",
  "files": [
    {
      "fileNumber": 1,
      "state": "Completed",
      "pagesProcessed": 1,
      "pages": [{ "pageNumber": 1, "diagnostics": [] }]
    },
    {
      "fileNumber": 2,
      "state": "Failed",
      "pagesProcessed": 0,
      "pages": [],
      "diagnostic": {
        "code": "unsupported_format",
        "message": "Upload a PDF, PNG, JPEG, or static GIF."
      }
    }
  ],
  "labels": [
    {
      "labelId": "synthetic-label",
      "fileNumber": 1,
      "pageNumber": 1,
      "labelNumber": 1,
      "fileName": "file-01-page-01-label-01.jpg",
      "lowResolution": false
    }
  ],
  "archiveAvailable": true
}
```

Ordinals are one-based and stable across skips. Diagnostics are actionable and may describe the batch, a file or a page. Keep messages free of file names and upload content. Treat HTTP 404 as unavailable and retry network or server availability failures through the client. A whole-selection error prevents scheduling. File and page errors preserve independent successes. Label downloads return JPEG bytes, and the archive exists only for a terminal batch with successes.

## Processing and dependencies

Place production use cases under `src/Server/Features`. The batch slice wires source, detection and formatting implementations through feature-local service registrations in the composition root. [Processing ports](src/Server/Contracts/ProcessingPorts.cs)

`ISourceReader` streams outcomes in original order after selection validation. It borrows each input stream and transfers ownership of each page raster to its caller. Decoder output uses a normalized, upright source coordinate system after EXIF/PDF page rotation with transparency composited on white. Detection reports full-raster half-open bounds, quarter-turn corrections and diagnostics. Formatting receives the full raster and a candidate. The upload component under `src/Web/src/app/upload` is the entry point for the web slice.

| Package | Use | License |
| --- | --- | --- |
| PDFiumCore and bundled native PDFium | Digital PDF page rendering with a native asset for Linux x64 | Apache-2.0 package metadata, with bundled PDFium and third-party notices |
| SkiaSharp and SkiaSharp.NativeAssets.Linux.NoDependencies | Raster decoding, pixel operations and JPEG output on Windows or Linux | MIT with bundled notices |
| ZXing.Net | Managed barcode verification in tests | Apache-2.0 |
| Hangfire.AspNetCore and Hangfire.InMemory | ASP.NET Core integration and volatile job storage | LGPL-3.0-or-later or commercial |
| Newtonsoft.Json | Hangfire transitive dependency pinned to 13.0.4 | MIT |

Use a glibc-based Linux x64 image with the .NET 10 runtime so PDFium and SkiaSharp load their packaged native binaries. The server native smoke tests load the PDFium rendering entry point and encode/decode a JPEG with SkiaSharp. The container smoke check verifies real PDF and raster uploads through JPEG and ZIP downloads.
