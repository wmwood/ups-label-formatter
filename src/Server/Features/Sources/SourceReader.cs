using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Server.Contracts;
using SkiaSharp;

namespace Server.Features.Sources;

public sealed class SourceReader : ISourceReader
{
    private static readonly SemaphoreSlim ActiveReaders = new(2);

    public async IAsyncEnumerable<SourceOutcome> ReadAsync(
        Stream source,
        int fileNumber,
        int remainingPages,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fileNumber);
        ArgumentOutOfRangeException.ThrowIfNegative(remainingPages);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(remainingPages, BatchContract.MaxPages);

        await ActiveReaders.WaitAsync(cancellationToken);
        try
        {
            var (bytes, error) = await ReadInputAsync(source, cancellationToken);
            if (error is not null)
            {
                yield return FileError(error);
                yield break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var format = ImageFormat(bytes.Span);
            if (format is null && IsPdf(bytes.Span))
            {
                foreach (var outcome in PdfSource.Read(bytes, fileNumber, remainingPages, cancellationToken))
                {
                    yield return outcome;
                }
            }
            else
            {
                yield return ReadImage(bytes, format, fileNumber, remainingPages, cancellationToken);
            }
        }
        finally
        {
            ActiveReaders.Release();
        }
    }

    private static async Task<(ReadOnlyMemory<byte> Bytes, Diagnostic? Error)> ReadInputAsync(
        Stream source, CancellationToken cancellationToken)
    {
        try
        {
            int limit = (int)BatchContract.MaxFileBytes;
            // The borrowed stream may describe a slice or may be non-seekable.
            int capacity = 0;
            if (source.CanSeek)
            {
                long remaining = source.Length - source.Position;
                if (SourceLimits.ValidateFileLength(remaining) is { } error)
                {
                    return (default, error);
                }

                capacity = (int)remaining;
            }

            using var content = new MemoryStream(capacity);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                while (true)
                {
                    // Read at most one byte past the limit so the stream cannot force expansion.
                    int left = limit - (int)content.Length;
                    int count = await source.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, left + 1)),
                        cancellationToken);
                    if (count == 0)
                    {
                        return (content.GetBuffer().AsMemory(0, (int)content.Length),
                            SourceLimits.ValidateFileLength(content.Length));
                    }

                    if (count > left)
                    {
                        return (default, SourceLimits.ValidateFileLength(BatchContract.MaxFileBytes + 1));
                    }

                    int required = (int)content.Length + count;
                    if (required > content.Capacity)
                    {
                        content.Capacity = Math.Min(limit, Math.Max(required, content.Capacity * 2));
                    }

                    content.Write(buffer, 0, count);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }
        catch (IOException)
        {
            return (default, new Diagnostic("source_read_failed", "The file could not be read. Upload it again."));
        }
        catch (OutOfMemoryException)
        {
            return (default, SourceLimits.AllocationFailed);
        }
    }

    private static bool IsPdf(ReadOnlySpan<byte> bytes) => bytes[..Math.Min(1024, bytes.Length)].IndexOf("%PDF-"u8) >= 0;

    private static SourceOutcome ReadImage(
        ReadOnlyMemory<byte> bytes, SKEncodedImageFormat? format, int fileNumber, int remainingPages,
        CancellationToken cancellationToken)
    {
        if (format is null)
        {
            return FileError(new Diagnostic("unsupported_format", "Upload a PDF, PNG, JPEG, or static GIF."));
        }

        try
        {
            MemoryMarshal.TryGetArray(bytes, out ArraySegment<byte> input);
            using var stream = new MemoryStream(input.Array!, input.Offset, input.Count, writable: false);
            using var codec = SKCodec.Create(stream);
            if (codec is null || codec.EncodedFormat != format)
            {
                return FileError(CorruptImage);
            }

            int width = codec.Info.Width;
            int height = codec.Info.Height;
            if (!SourceLimits.IsSupportedSize(width, height))
            {
                return FileError(SourceLimits.UnsafeDimensions);
            }

            if (codec.FrameCount > 1)
            {
                return FileError(format == SKEncodedImageFormat.Gif
                    ? new Diagnostic("animated_gif", "Animated GIFs are unsupported. Upload a single frame.")
                    : new Diagnostic("animated_image", "Upload a still image instead of an animation."));
            }

            if (remainingPages == 0)
            {
                return new SourceOutcome(1, false, null, PageLimit(1, 1));
            }

            cancellationToken.ThrowIfCancellationRequested();
            using var decoded = new SKBitmap();
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            if (!decoded.TryAllocPixels(info))
            {
                return PageError(1, SourceLimits.AllocationFailed);
            }

            if (codec.GetPixels(info, decoded.GetPixels(), decoded.RowBytes, SKCodecOptions.Default) != SKCodecResult.Success)
            {
                return PageError(1, CorruptImage);
            }

            return NormalizeImage(decoded, codec.EncodedOrigin, fileNumber, cancellationToken);
        }
        catch (OutOfMemoryException)
        {
            return PageError(1, SourceLimits.AllocationFailed);
        }
    }

    private static SKEncodedImageFormat? ImageFormat(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(PngSignature))
        {
            return SKEncodedImageFormat.Png;
        }

        if (bytes.StartsWith(JpegSignature))
        {
            return SKEncodedImageFormat.Jpeg;
        }

        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8))
        {
            return SKEncodedImageFormat.Gif;
        }

        return null;
    }

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
    private static ReadOnlySpan<byte> JpegSignature => [0xff, 0xd8, 0xff];

    private static SourceOutcome NormalizeImage(
        SKBitmap decoded, SKEncodedOrigin origin, int fileNumber, CancellationToken cancellationToken)
    {
        int width = decoded.Width;
        int height = decoded.Height;
        bool swapAxes = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var info = new SKImageInfo(swapAxes ? height : width, swapAxes ? width : height,
            SKColorType.Bgra8888, SKAlphaType.Opaque);
        SKBitmap? normalized = new SKBitmap();
        try
        {
            if (!normalized.TryAllocPixels(info))
            {
                return PageError(1, SourceLimits.AllocationFailed);
            }

            using (var canvas = new SKCanvas(normalized))
            {
                canvas.Clear(SKColors.White);
                canvas.SetMatrix(Orientation(origin, width, height));
                canvas.DrawBitmap(decoded, 0, 0);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var page = new PageRaster(fileNumber, 1, normalized, new PixelSize(info.Width, info.Height));
            normalized = null;
            return new SourceOutcome(1, true, page, null);
        }
        finally
        {
            normalized?.Dispose();
        }
    }

    private static SKMatrix Orientation(SKEncodedOrigin origin, int width, int height) => origin switch
    {
        SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, width, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, width, 0, -1, height, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, height, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightTop => new SKMatrix(0, -1, height, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, height, -1, 0, width, 0, 0, 1),
        SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, width, 0, 0, 1),
        _ => SKMatrix.Identity
    };

    private static Diagnostic CorruptImage { get; } =
        new("corrupt_image", "The image could not be decoded. Export or save it again.");

    internal static SourceOutcome FileError(Diagnostic diagnostic) => new(null, false, null, diagnostic);
    internal static SourceOutcome PageError(int number, Diagnostic diagnostic) => new(number, true, null, diagnostic);

    internal static Diagnostic PageLimit(int first, int last) =>
        new("page_limit", first == last
            ? $"Page {first} was skipped because the batch reached 50 pages."
            : $"Pages {first} through {last} were skipped because the batch reached 50 pages.");
}
