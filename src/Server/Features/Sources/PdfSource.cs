using System.Runtime.InteropServices;
using PDFiumCore;
using Server.Contracts;
using SkiaSharp;

namespace Server.Features.Sources;

internal static class PdfSource
{
    // PDFium documents are independent, but its library calls must be serialized process-wide.
    private static readonly object Pdfium = new();
    private static bool initialized;
    private const int PdfPointsPerInch = 72;
    private const int RenderDpi = 300;
    private const int Bgrx = 3;
    private const int LimitImageCache = 0x200;
    private const int PrintRendering = 0x800;
    private const ulong PasswordError = 4;
    private const ulong SecurityError = 5;

    private static Diagnostic UnreadablePdf { get; } =
        new("unreadable_pdf", "This PDF could not be read. Export or save it again.");

    private static Diagnostic EncryptedPdf { get; } =
        new("encrypted_pdf", "This PDF is encrypted. Upload an unencrypted copy you can access.");

    internal static IEnumerable<SourceOutcome> Read(
        ReadOnlyMemory<byte> bytes, int fileNumber, int remainingPages, CancellationToken cancellationToken)
    {
        if (!MemoryMarshal.TryGetArray(bytes, out ArraySegment<byte> input))
        {
            throw new ArgumentException("PDF input must be array-backed.", nameof(bytes));
        }

        // PDFium may reference the original input until FPDF_CloseDocument.
        var pin = GCHandle.Alloc(input.Array!, GCHandleType.Pinned);
        FpdfDocumentT? document = null;
        try
        {
            Diagnostic? error = null;
            int pageCount = 0;
            lock (Pdfium)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!initialized)
                {
                    fpdfview.FPDF_InitLibrary();
                    initialized = true;
                }

                document = fpdfview.FPDF_LoadMemDocument(
                    IntPtr.Add(pin.AddrOfPinnedObject(), input.Offset), input.Count, null);
                if (document is null)
                {
                    var result = fpdfview.FPDF_GetLastError();
                    error = result is PasswordError or SecurityError ? EncryptedPdf : UnreadablePdf;
                }
                else if (fpdfview.FPDF_GetSecurityHandlerRevision(document) >= 0)
                {
                    error = EncryptedPdf;
                }
                else
                {
                    pageCount = fpdfview.FPDF_GetPageCount(document);
                    if (pageCount <= 0)
                    {
                        error = UnreadablePdf;
                    }
                }
            }

            if (error is not null)
            {
                yield return SourceReader.FileError(error);
                yield break;
            }

            int eligible = Math.Min(pageCount, remainingPages);
            for (int index = 0; index < eligible; index++)
            {
                yield return Render(document!, fileNumber, index, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (eligible < pageCount)
            {
                yield return SourceReader.FileError(SourceReader.PageLimit(eligible + 1, pageCount));
            }
        }
        finally
        {
            try
            {
                if (document is not null)
                {
                    lock (Pdfium)
                    {
                        fpdfview.FPDF_CloseDocument(document);
                    }
                }
            }
            finally
            {
                pin.Free();
            }
        }
    }

    private static PixelSize? RenderSize(double widthPoints, double heightPoints)
    {
        // Keep at least one pixel per point and reject invalid or extreme page boxes.
        if (!SourceLimits.IsSupportedSize(widthPoints, heightPoints))
        {
            return null;
        }

        double width = Math.Ceiling(widthPoints * RenderDpi / PdfPointsPerInch);
        double height = Math.Ceiling(heightPoints * RenderDpi / PdfPointsPerInch);
        if (SourceLimits.IsSupportedSize(width, height))
        {
            return new PixelSize((int)width, (int)height);
        }

        // Render the whole page directly into a bounded bitmap. Round down so
        // neither the longest side nor the total pixel count exceeds its cap.
        double scale = Math.Min(SourceLimits.MaxDimension / Math.Max(widthPoints, heightPoints),
            Math.Sqrt(SourceLimits.MaxPixels / (widthPoints * heightPoints)));
        width = Math.Floor(widthPoints * scale);
        height = Math.Floor(heightPoints * scale);
        // A reduced page must still be wide and tall enough for a detectable outline.
        return width >= 64 && height >= 64 && SourceLimits.IsSupportedSize(width, height)
            ? new PixelSize((int)width, (int)height)
            : null;
    }

    private static SourceOutcome Render(
        FpdfDocumentT document, int fileNumber, int index, CancellationToken cancellationToken)
    {
        int number = index + 1;
        SKBitmap? result = null;
        try
        {
            lock (Pdfium)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = fpdfview.FPDF_LoadPage(document, index);
                if (page is null)
                {
                    return SourceReader.PageError(number, UnreadablePdf);
                }

                try
                {
                    // PDFium incorporates the page's display rotation and crop box into its size.
                    if (RenderSize(fpdfview.FPDF_GetPageWidth(page), fpdfview.FPDF_GetPageHeight(page)) is not { } size)
                    {
                        return SourceReader.PageError(number, SourceLimits.UnsafeDimensions);
                    }

                    if (!PdfPageBudget.CanRender(page, cancellationToken))
                    {
                        return SourceReader.PageError(number, PdfPageBudget.Exceeded);
                    }

                    var info = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
                    result = new SKBitmap();
                    if (!result.TryAllocPixels(info))
                    {
                        return SourceReader.PageError(number, SourceLimits.AllocationFailed);
                    }

                    // Give PDFium the existing Skia buffer so a second full raster isn't required.
                    var bitmap = fpdfview.FPDFBitmapCreateEx(
                        info.Width, info.Height, Bgrx, result.GetPixels(), result.RowBytes);
                    if (bitmap is null)
                    {
                        return SourceReader.PageError(number, SourceLimits.AllocationFailed);
                    }

                    try
                    {
                        fpdfview.FPDFBitmapFillRect(bitmap, 0, 0, info.Width, info.Height, 0xffffffff);
                        fpdfview.FPDF_RenderPageBitmap(
                            bitmap, page, 0, 0, info.Width, info.Height, 0, LimitImageCache | PrintRendering);
                    }
                    finally
                    {
                        fpdfview.FPDFBitmapDestroy(bitmap);
                    }
                }
                finally
                {
                    fpdfview.FPDF_ClosePage(page);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var raster = new PageRaster(fileNumber, number, result, null);
            result = null;
            return new SourceOutcome(number, true, raster, null);
        }
        catch (OutOfMemoryException)
        {
            return SourceReader.PageError(number, SourceLimits.AllocationFailed);
        }
        finally
        {
            result?.Dispose();
        }
    }
}
