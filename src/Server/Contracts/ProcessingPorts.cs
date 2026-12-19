using SkiaSharp;

namespace Server.Contracts;

public readonly record struct PixelSize(int Width, int Height);

// Right and bottom are exclusive. Coordinates refer to the normalized full raster.
public readonly record struct PixelBounds(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

public enum QuarterTurn
{
    None = 0,
    Clockwise90 = 90,
    Clockwise180 = 180,
    Clockwise270 = 270
}

// The consumer owns the bitmap and disposes the page after detection and formatting.
// OriginalRasterSize is in the normalized orientation and is absent for a PDF page.
public sealed record PageRaster(
    int FileNumber,
    int PageNumber,
    SKBitmap Bitmap,
    PixelSize? OriginalRasterSize) : IDisposable
{
    public void Dispose() => Bitmap.Dispose();
}

// File-level diagnostics have no page number. Invalid or overflowing input can have no raster.
// ConsumesPageBudget is true for inspected pages, even if decoding fails.
public sealed record SourceOutcome(
    int? PageNumber,
    bool ConsumesPageBudget,
    PageRaster? Raster,
    Diagnostic? Diagnostic);

public interface ISourceReader
{
    // Inputs have passed selection checks. The reader borrows the stream for this enumeration.
    IAsyncEnumerable<SourceOutcome> ReadAsync(
        Stream source,
        int fileNumber,
        int remainingPages,
        CancellationToken cancellationToken);
}

public sealed record LabelCandidate(PixelBounds Bounds, QuarterTurn Correction);

public sealed record DetectionOutcome(
    IReadOnlyList<LabelCandidate> Candidates,
    IReadOnlyList<Diagnostic> Diagnostics);

public interface ILabelDetector
{
    // Return complete candidates ordered by their source-page positions.
    DetectionOutcome Detect(PageRaster page, CancellationToken cancellationToken);
}

public sealed record FormattedLabel(
    byte[] Jpeg,
    string FileName,
    int HorizontalDpi,
    int VerticalDpi,
    bool LowResolution);

public interface ILabelFormatter
{
    FormattedLabel Format(
        PageRaster page,
        LabelCandidate candidate,
        int labelNumber,
        CancellationToken cancellationToken);
}
