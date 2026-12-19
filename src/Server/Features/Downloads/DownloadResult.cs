using System.Buffers;
using System.IO.Pipelines;
using System.IO.Compression;
using Microsoft.Net.Http.Headers;
using Server.Contracts;
using Server.Features.Batches;

namespace Server.Features.Downloads;

internal sealed class DownloadSlots
{
    private readonly SemaphoreSlim active = new(4, 4);

    public bool TryAcquire() => active.Wait(0);

    public void Release() => active.Release();
}

internal sealed class DownloadResult(DownloadSlots slots, Func<IResult> create) : IResult
{
    private static readonly Diagnostic Busy = new(
        "download_capacity", "The service is handling other downloads. Try again shortly.");

    public static IResult Label(DownloadSlots slots, Func<StoredLabel?> find) =>
        new DownloadResult(slots, () => find() is { } label
            ? TypedResults.File(label.Bytes, "image/jpeg", label.Result.FileName)
            : TypedResults.NotFound());

    public static IResult Archive(DownloadSlots slots, Func<BatchEntry?> find, Diagnostic busy) =>
        new DownloadResult(slots, () =>
        {
            var batch = find();
            if (batch is null)
            {
                return TypedResults.NotFound();
            }

            if (!batch.IsTerminal)
            {
                return BatchUpload.Problem(busy, 409);
            }

            return batch.Archive() is { } labels ? new ZipResult(labels) : TypedResults.NotFound();
        });

    public async Task ExecuteAsync(HttpContext context)
    {
        if (!slots.TryAcquire())
        {
            await BatchUpload.Problem(Busy, 503).ExecuteAsync(context);
            return;
        }

        try
        {
            await create().ExecuteAsync(context);
        }
        finally
        {
            slots.Release();
        }
    }

    private sealed class ZipResult(IReadOnlyList<StoredLabel> labels) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            var token = context.RequestAborted;
            context.Response.ContentType = "application/zip";
            var disposition = new ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName("ups-labels.zip");
            context.Response.Headers.ContentDisposition = disposition.ToString();
            using var output = new ZipResponseStream(context.Response.BodyWriter);
            await using (var archive = await ZipArchive.CreateAsync(
                output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, token))
            {
                foreach (var label in labels)
                {
                    var entry = archive.CreateEntry(label.Result.FileName, CompressionLevel.NoCompression);
                    await using var stream = await entry.OpenAsync(token);
                    await stream.WriteAsync(label.Bytes, token);
                }
            }

            await output.FlushAsync(token);
        }
    }

    // ZIP entry disposal writes small descriptors synchronously. Stage those bytes in
    // the response pipe without performing synchronous I/O on the HTTP stream.
    private sealed class ZipResponseStream(PipeWriter body) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override async Task FlushAsync(CancellationToken cancellationToken) =>
            await body.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer) => body.Write(buffer);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken) =>
            await body.WriteAsync(buffer, cancellationToken);
    }
}
