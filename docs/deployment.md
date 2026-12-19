# Linux container and Dokploy

## Build and smoke-test locally

Run these commands from the repository root with the Linux Docker engine active.
The Dockerfile builds Angular with Node 26.7.0 and npm 12.0.2, publishes .NET with
SDK 10.0.405, and copies both outputs into ASP.NET Core 10.0.16. The tested target
is Linux x64. The single runtime process runs as the unprivileged image user and
listens on HTTP 8080.

```powershell
rtk proxy docker build --platform linux/amd64 --tag ups-label-formatter:local .
$container = rtk proxy docker create --publish 127.0.0.1::8080 ups-label-formatter:local
rtk proxy docker start $container
$binding = rtk proxy docker port $container 8080/tcp
rtk proxy pwsh -NoProfile -File ./eng/container/smoke.ps1 -BaseUri "http://$binding/" -RestartContainer $container
rtk proxy docker stop $container
```

The smoke script accepts the running container's loopback URL. It checks health
and the Angular bundle, then submits a synthetic PNG and PDF. It fetches both
JPEGs and compares their content with the named, ordered ZIP entries. It also
verifies that clear removes access. The optional `-RestartContainer` argument
checks the exact loopback port binding before restarting that container and
verifying that a previously completed batch is gone. Use a dedicated test
container for this mode because restart discards its in-memory data.

The image builds without `sample-files/`, the test corpus, or generated build
output in the context. The smoke command reads only committed synthetic fixtures
from the checkout.

## Dokploy configuration

Create an Application backed by the GitHub repository. Select the branch or
commit intended for deployment and set the build type to **Dockerfile**. Use
`Dockerfile` as the Dockerfile path, `.` as the context, and leave the build
stage blank to use the final stage. Use a Linux x64 build and runtime.
[Dokploy build type](https://docs.dokploy.com/docs/core/applications/build-type)

Use a single replica with no database or persistent volume. In a Dokploy
domain route, serve the app at `/`, set container port `8080`, and enable HTTPS.
Check health from the trusted network with `GET /health` through that HTTPS
route. The expected response is HTTP 200 with `{"status":"ok"}`. Leave direct host port
publishing disabled. Restrict access to trusted users before forwarding any
traffic, such as through a private network or an authenticated reverse proxy.
The app's per-batch access header isolates results within the service. The
ingress access restriction protects the application as a whole.
[Dokploy domain routing](https://docs.dokploy.com/docs/core/domains)

Set any ingress upload body limit to at least **101 MiB** (105906176 bytes) so
the service can accept up to 100 MiB of file data with multipart overhead. The
service accepts up to 20 files per selection, skips files above 20 MiB, and
inspects up to 50 pages per batch. Keep the same origin for UI and API. Disable
body logging and avoid logging access headers, query strings, and batch paths at
the proxy. Forward application response status and cache-control headers.

The worker runs up to two jobs at once. The service can hold four batches, each
with up to 500 results and 96 MiB of encoded JPEG data. Source bytes and native
decoding use memory while work runs. Start with two CPUs and 2 GiB of memory for
personal use and measure under representative loads. These are initial settings,
not load-tested capacity. Scale vertically to preserve the single instance's
volatile state.

Completed results expire after 30 minutes or disappear earlier when cleared or
replaced. A restart or deploy also discards all queued work and results. Keep the
health endpoint reachable through the private ingress for post-deploy checks.

## Troubleshooting

- If the UI shell loads without its script, verify the final Docker stage and
  route the whole app from `/`.
- If health is unreachable, check the route's container port and the container
  status with `rtk proxy docker ps`. Use `rtk proxy docker logs $container`
  with the specific container ID for startup diagnostics.
- If upload is rejected before the app reports file-level results, inspect the
  ingress body limit and compare it with the app limits above.
- If processing fails only in the image, rerun the loopback smoke check on
  Linux x64 with the committed image stages. The synthetic PDF exercises PDFium
  and the PNG exercises SkiaSharp in the deployed runtime.
