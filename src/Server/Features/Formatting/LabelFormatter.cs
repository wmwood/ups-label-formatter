using System.Buffers.Binary;
using Server.Contracts;
using SkiaSharp;

namespace Server.Features.Formatting;

public sealed class LabelFormatter : ILabelFormatter
{
    private const int CanvasWidth = 1200;
    private const int CanvasHeight = 1800;
    private const int Padding = 38;
    private const ushort PrintDpi = 300;

    public FormattedLabel Format(
        PageRaster page,
        LabelCandidate candidate,
        int labelNumber,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThan(page.FileNumber, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(page.PageNumber, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(labelNumber, 1);

        var bounds = candidate.Bounds;
        if (bounds.Left < 0 || bounds.Top < 0 ||
            bounds.Right > page.Bitmap.Width || bounds.Bottom > page.Bitmap.Height ||
            bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top)
        {
            throw new ArgumentOutOfRangeException(nameof(candidate), "The label must fit within the source raster.");
        }

        var swapsAxes = candidate.Correction switch
        {
            QuarterTurn.None or QuarterTurn.Clockwise180 => false,
            QuarterTurn.Clockwise90 or QuarterTurn.Clockwise270 => true,
            _ => throw new ArgumentOutOfRangeException(nameof(candidate), "The correction must be a quarter turn.")
        };
        var uprightWidth = swapsAxes ? bounds.Height : bounds.Width;
        var uprightHeight = swapsAxes ? bounds.Width : bounds.Height;
        var scale = Math.Min(
            (double)(CanvasWidth - 2 * Padding) / uprightWidth,
            (double)(CanvasHeight - 2 * Padding) / uprightHeight);

        // Scale the label's original sample detail along the source axes before rotation.
        var lowResolution = page.OriginalRasterSize is { } original &&
            scale > Math.Min((double)original.Width / page.Bitmap.Width, (double)original.Height / page.Bitmap.Height);

        using var crop = new SKBitmap();
        if (!page.Bitmap.ExtractSubset(crop, new SKRectI(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom)))
        {
            throw new InvalidOperationException("The label crop could not be read.");
        }

        using var print = new SKBitmap(CanvasWidth, CanvasHeight, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(print))
        {
            canvas.Clear(SKColors.White);
            canvas.Translate(CanvasWidth / 2f, CanvasHeight / 2f);
            canvas.Scale((float)scale);
            canvas.RotateDegrees((int)candidate.Correction);
            using var cropImage = SKImage.FromPixels(crop.Info, crop.GetPixels(), crop.RowBytes);
            canvas.DrawImage(cropImage, -crop.Width / 2f, -crop.Height / 2f, new SKSamplingOptions(SKFilterMode.Linear));
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var pixels = print.PeekPixels();
        var options = new SKJpegEncoderOptions(95, SKJpegEncoderDownsample.Downsample444, SKJpegEncoderAlphaOption.Ignore);
        using var encoded = pixels.Encode(options) ?? throw new InvalidOperationException("The label could not be encoded.");
        cancellationToken.ThrowIfCancellationRequested();
        var jpeg = encoded.ToArray();
        SetPrintDensity(jpeg);
        var fileName = FormattableString.Invariant($"file-{page.FileNumber:D2}-page-{page.PageNumber:D2}-label-{labelNumber:D2}.jpg");
        return new FormattedLabel(jpeg, fileName, PrintDpi, PrintDpi, lowResolution);
    }

    private static void SetPrintDensity(Span<byte> jpeg)
    {
        // The JFIF APP0 marker follows SOI. See Ecma TR/98, section 10.
        ReadOnlySpan<byte> jfifPrefix = [0xff, 0xd8, 0xff, 0xe0];
        if (jpeg.Length < 20 || !jpeg.StartsWith(jfifPrefix) ||
            BinaryPrimitives.ReadUInt16BigEndian(jpeg[4..]) < 16 ||
            !jpeg.Slice(6, 5).SequenceEqual("JFIF\0"u8))
        {
            throw new InvalidOperationException("The JPEG encoder did not emit a JFIF density segment.");
        }

        jpeg[13] = 1; // Dots per inch.
        BinaryPrimitives.WriteUInt16BigEndian(jpeg[14..], PrintDpi);
        BinaryPrimitives.WriteUInt16BigEndian(jpeg[16..], PrintDpi);
    }
}
