using System.Reflection;
using System.Runtime.InteropServices;
using PDFiumCore;
using SkiaSharp;

namespace Server.Tests;

public class NativeImagingTests
{
    [Fact]
    public void LoadsPdfiumRenderer()
    {
        var library = NativeLibrary.Load(
            "pdfium",
            typeof(fpdfview).Assembly,
            DllImportSearchPath.SafeDirectories);
        try
        {
            Assert.NotEqual(IntPtr.Zero, NativeLibrary.GetExport(library, "FPDF_RenderPageBitmap"));
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    [Fact]
    public void EncodesAndDecodesWithSkia()
    {
        using var source = new SKBitmap(24, 36);
        source.Erase(SKColors.White);
        using var jpeg = source.Encode(SKEncodedImageFormat.Jpeg, 95);
        using var decoded = SKBitmap.Decode(jpeg);

        Assert.Equal((24, 36), (decoded.Width, decoded.Height));
    }
}
