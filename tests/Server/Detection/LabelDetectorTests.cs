using System.Text.Json;
using PDFiumCore;
using Server.Contracts;
using Server.Features.Detection;
using SkiaSharp;

namespace Server.Tests.Detection;

// PDFium initialization is process-wide. Keep fixture rendering separate from
// any source-reader tests that also use the native library.
[CollectionDefinition("Detection fixture rendering", DisableParallelization = true)]
public sealed class DetectionFixtureCollection;

[Collection("Detection fixture rendering")]
public sealed class LabelDetectorTests
{
    private static readonly string Fixtures = FindFixtures();
    private readonly LabelDetector detector = new();

    public static IEnumerable<object[]> FixturePages()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(Fixtures, "manifest.json")));
        foreach (var file in manifest.RootElement.GetProperty("files").EnumerateArray())
        {
            foreach (var page in file.GetProperty("pages").EnumerateArray())
            {
                yield return
                [
                    file.GetProperty("file").GetString()!,
                    page.GetProperty("pageNumber").GetInt32(),
                    page.GetRawText()
                ];
            }
        }
    }

    [Theory]
    [MemberData(nameof(FixturePages))]
    public void FindsReferenceBoundsOrientationAndDiagnostics(string name, int pageNumber, string expectation)
    {
        using var definition = JsonDocument.Parse(expectation);
        var fixture = definition.RootElement;
        var size = fixture.GetProperty("size").EnumerateArray().Select(x => x.GetInt32()).ToArray();
        var pdf = name.EndsWith(".pdf", StringComparison.Ordinal);
        var path = Path.Combine(Fixtures, "files", name);
        using var page = new PageRaster(1, pageNumber,
            pdf ? RenderPdf(path, pageNumber, size[0], size[1]) : SKBitmap.Decode(path),
            pdf ? null : new PixelSize(size[0], size[1]));

        var actual = detector.Detect(page, CancellationToken.None);
        Assert.Equal(fixture.GetProperty("diagnostics").EnumerateArray().Select(x => x.GetString()),
            actual.Diagnostics.Select(x => x.Code));
        var expected = fixture.GetProperty("labels").EnumerateArray().ToArray();
        Assert.Equal(expected.Length, actual.Candidates.Count);
        for (var index = 0; index < expected.Length; index++)
        {
            var item = expected[index];
            var b = item.GetProperty("bounds").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            var candidate = actual.Candidates[index];
            Assert.Equal(new PixelBounds(b[0], b[1], b[2], b[3]), candidate.Bounds);
            Assert.Equal(item.GetProperty("clockwiseCorrection").GetInt32(), (int)candidate.Correction);
            AssertLandmarks(page.Bitmap, candidate, item);
        }
    }

    [Fact]
    public void FindsTranslatedRightEdgeLabelWithoutIncludingOutsideMarks()
    {
        using var source = SKBitmap.Decode(Path.Combine(Fixtures, "files", "near-edge.png"));
        var sourceBounds = new SKRectI(1, 2, 713, 1042);
        using var label = new SKBitmap();
        Assert.True(source.ExtractSubset(label, sourceBounds));
        using var canvasBitmap = new SKBitmap(1000, 1460);
        using (var canvas = new SKCanvas(canvasBitmap))
        using (var pen = new SKPaint { Color = SKColors.Black })
        {
            canvas.Clear(SKColors.White);
            canvas.DrawRect(45, 65, 720, 11, pen);
            canvas.DrawBitmap(label, 288, 300);
        }

        using var page = new PageRaster(1, 1, canvasBitmap.Copy(), new PixelSize(1000, 1460));
        var result = detector.Detect(page, CancellationToken.None);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(new LabelCandidate(new PixelBounds(288, 300, 1000, 1340), QuarterTurn.None),
            Assert.Single(result.Candidates));
    }

    [Theory]
    [InlineData(0, 900, false)]
    [InlineData(0, 904, false)]
    [InlineData(166, 1076, false)]
    [InlineData(0, 900, true)]
    [InlineData(0, 904, true)]
    [InlineData(166, 1076, true)]
    public void RejectsAClipThroughAnInteriorRule(int top, int bottom, bool rotate)
    {
        using var page = NearEdgeSubset(top, bottom, rotate);
        var result = detector.Detect(page, CancellationToken.None);
        Assert.Empty(result.Candidates);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code is "labelClipped" or "labelAmbiguous");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreservesACompleteLabelTouchingOppositeEdges(bool rotate)
    {
        using var page = NearEdgeSubset(2, 1042, rotate);
        var result = detector.Detect(page, CancellationToken.None);
        Assert.Empty(result.Diagnostics);
        var expected = rotate
            ? new LabelCandidate(new PixelBounds(0, 1, 1040, 713), QuarterTurn.Clockwise270)
            : new LabelCandidate(new PixelBounds(1, 0, 713, 1040), QuarterTurn.None);
        Assert.Equal(expected, Assert.Single(result.Candidates));
    }

    private static PageRaster NearEdgeSubset(int top, int bottom, bool rotate)
    {
        using var source = SKBitmap.Decode(Path.Combine(Fixtures, "files", "near-edge.png"));
        using var subset = new SKBitmap();
        Assert.True(source.ExtractSubset(subset, new SKRectI(0, top, source.Width, bottom)));
        if (!rotate)
        {
            return new PageRaster(1, 1, subset.Copy(), new PixelSize(subset.Width, subset.Height));
        }

        var bitmap = new SKBitmap(subset.Height, subset.Width);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Translate(bitmap.Width, 0);
            canvas.RotateDegrees(90);
            canvas.DrawBitmap(subset, 0, 0);
        }

        return new PageRaster(1, 1, bitmap, new PixelSize(bitmap.Width, bitmap.Height));
    }

    [Fact]
    public void HonorsCancellationBeforeReadingTheRaster()
    {
        using var page = new PageRaster(1, 1, new SKBitmap(10, 10), new PixelSize(10, 10));
        Assert.Throws<OperationCanceledException>(() => detector.Detect(page, new CancellationToken(true)));
    }

    private static void AssertLandmarks(SKBitmap bitmap, LabelCandidate candidate, JsonElement expected)
    {
        var bounds = candidate.Bounds;
        foreach (var mark in expected.GetProperty("landmarks").EnumerateArray())
        {
            var rect = mark.GetProperty("bounds").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            var x = (rect[0] + rect[2]) / 2;
            var y = (rect[1] + rect[3]) / 2;
            var (sourceX, sourceY) = candidate.Correction switch
            {
                QuarterTurn.Clockwise90 => (y, bounds.Height - 1 - x),
                QuarterTurn.Clockwise180 => (bounds.Width - 1 - x, bounds.Height - 1 - y),
                QuarterTurn.Clockwise270 => (bounds.Width - 1 - y, x),
                _ => (x, y)
            };
            var color = bitmap.GetPixel(bounds.Left + sourceX, bounds.Top + sourceY);
            var rgb = mark.GetProperty("rgb").EnumerateArray().Select(channel => channel.GetInt32()).ToArray();
            Assert.InRange(Math.Abs(color.Red - rgb[0]), 0, 30);
            Assert.InRange(Math.Abs(color.Green - rgb[1]), 0, 30);
            Assert.InRange(Math.Abs(color.Blue - rgb[2]), 0, 30);
        }
    }

    private static SKBitmap RenderPdf(string path, int pageNumber, int width, int height)
    {
        fpdfview.FPDF_InitLibrary();
        try
        {
            var document = fpdfview.FPDF_LoadDocument(path, "");
            try
            {
                var source = fpdfview.FPDF_LoadPage(document, pageNumber - 1);
                try
                {
                    return RenderPage(source, width, height);
                }
                finally
                {
                    fpdfview.FPDF_ClosePage(source);
                }
            }
            finally
            {
                fpdfview.FPDF_CloseDocument(document);
            }
        }
        finally
        {
            fpdfview.FPDF_DestroyLibrary();
        }
    }

    private static SKBitmap RenderPage(FpdfPageT source, int width, int height)
    {
        var raster = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        try
        {
            raster.Erase(SKColors.White);
            // PDFium format 3 stores B, G, R and an unused byte.
            var target = fpdfview.FPDFBitmapCreateEx(width, height, 3, raster.GetPixels(), raster.RowBytes);
            try
            {
                fpdfview.FPDF_RenderPageBitmap(target, source, 0, 0, width, height, 0, 0);
            }
            finally
            {
                fpdfview.FPDFBitmapDestroy(target);
            }

            return raster;
        }
        catch
        {
            raster.Dispose();
            throw;
        }
    }

    private static string FindFixtures()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "tests", "Fixtures");
            if (File.Exists(Path.Combine(path, "manifest.json")))
            {
                return path;
            }
        }

        throw new DirectoryNotFoundException("Could not locate the repository's synthetic fixture manifest.");
    }
}
