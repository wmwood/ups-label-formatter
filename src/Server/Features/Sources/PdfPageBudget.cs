using PDFiumCore;
using Server.Contracts;

namespace Server.Features.Sources;

internal sealed class PdfPageBudget(CancellationToken cancellationToken)
{
    private const int ImageObject = 3;
    private const int FormObject = 5;
    private const int MaxDepth = 16;
    private const int MaxObjects = 20_000;
    private const int MaxImageAxis = 10_000;
    private const long MaxImagePixels = 36_000_000;
    private const long MaxPageImagePixels = 48_000_000;

    private int remainingObjects = MaxObjects;
    private long remainingImagePixels = MaxPageImagePixels;

    internal static Diagnostic Exceeded { get; } = new(
        "unsafe_pdf_complexity", "This PDF page is too complex to render safely. Export a smaller PDF page.");

    internal static bool CanRender(FpdfPageT page, CancellationToken cancellationToken)
    {
        int count = fpdf_edit.FPDFPageCountObjects(page);
        if (count is < 0 or > MaxObjects)
        {
            return false;
        }

        var budget = new PdfPageBudget(cancellationToken);
        for (int index = 0; index < count; index++)
        {
            if (!budget.Inspect(fpdf_edit.FPDFPageGetObject(page, index), 0))
            {
                return false;
            }
        }

        return true;
    }

    private bool Inspect(FpdfPageobjectT? item, int depth)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (item is null || --remainingObjects < 0 || depth > MaxDepth)
        {
            return false;
        }

        return fpdf_edit.FPDFPageObjGetType(item) switch
        {
            ImageObject => InspectImage(item),
            FormObject => InspectForm(item, depth),
            _ => true
        };
    }

    private bool InspectImage(FpdfPageobjectT item)
    {
        uint width = 0;
        uint height = 0;
        if (fpdf_edit.FPDFImageObjGetImagePixelSize(item, ref width, ref height) == 0 ||
            width is 0 or > MaxImageAxis || height is 0 or > MaxImageAxis)
        {
            return false;
        }

        long pixels = (long)width * height;
        if (pixels > MaxImagePixels || pixels > remainingImagePixels)
        {
            return false;
        }

        remainingImagePixels -= pixels;
        return true;
    }

    private bool InspectForm(FpdfPageobjectT form, int depth)
    {
        int count = fpdf_edit.FPDFFormObjCountObjects(form);
        if (count < 0 || count > remainingObjects)
        {
            return false;
        }

        for (int index = 0; index < count; index++)
        {
            if (!Inspect(fpdf_edit.FPDFFormObjGetObject(form, (ulong)index), depth + 1))
            {
                return false;
            }
        }

        return true;
    }
}
