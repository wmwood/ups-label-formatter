using System.Buffers.Binary;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Server.Contracts;
using Server.Features.Formatting;
using SkiaSharp;
using ZXing;
using ZXing.Common;

namespace Server.Tests.Formatting;

public class LabelFormatterTests
{
    private readonly ILabelFormatter _formatter = new LabelFormatter();

    [Theory]
    [InlineData("near-edge.png", 1, false)]
    [InlineData("white-strip.jpg", 1, false)]
    [InlineData("transparent-edge.gif", 1, false)]
    [InlineData("rotated-small.png", 1, false)]
    [InlineData("rotated-small.png", 1, true)]
    [InlineData("three-labels.png", 2, false)]
    [InlineData("three-labels.png", 3, false)]
    public void EmitsPrintGeometryAndPreservesUprightLandmarksAndBarcode(string fileName, int labelNumber, bool turnSourceHalfway)
    {
        var fixtures = FindFixtures();
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixtures, "manifest.json")));
        var file = manifest.RootElement.GetProperty("files").EnumerateArray()
            .Single(item => item.GetProperty("file").GetString() == fileName);
        var label = file.GetProperty("pages")[0].GetProperty("labels")[labelNumber - 1];
        using var source = SKBitmap.Decode(Path.Combine(fixtures, "files", fileName));

        var bound = ReadBounds(label.GetProperty("bounds"));
        var correction = (QuarterTurn)label.GetProperty("clockwiseCorrection").GetInt32();
        using var transformed = turnSourceHalfway ? RotateHalfway(source) : null;
        if (turnSourceHalfway)
        {
            bound = new PixelBounds(
                source.Width - bound.Right, source.Height - bound.Bottom,
                source.Width - bound.Left, source.Height - bound.Top);
            correction = QuarterTurn.Clockwise270;
        }

        var fileNumber = file.GetProperty("fileNumber").GetInt32();
        var page = new PageRaster(fileNumber, 2, transformed ?? source, new PixelSize(source.Width, source.Height));
        var output = _formatter.Format(page, new LabelCandidate(bound, correction), labelNumber, CancellationToken.None);

        Assert.Equal($"file-{fileNumber:D2}-page-02-label-{labelNumber:D2}.jpg", output.FileName);
        Assert.Equal(label.GetProperty("lowResolution").GetBoolean(), output.LowResolution);
        Assert.Equal((300, 300), (output.HorizontalDpi, output.VerticalDpi));
        Assert.Equal(new byte[] { 0xff, 0xd8, 0xff, 0xe0 }, output.Jpeg[..4]);
        Assert.Equal("JFIF\0"u8.ToArray(), output.Jpeg[6..11]);
        Assert.Equal(1, output.Jpeg[13]);
        Assert.Equal(300, BinaryPrimitives.ReadUInt16BigEndian(output.Jpeg.AsSpan(14)));
        Assert.Equal(300, BinaryPrimitives.ReadUInt16BigEndian(output.Jpeg.AsSpan(16)));

        using var jpeg = SKBitmap.Decode(output.Jpeg);
        Assert.Equal((1200, 1800), (jpeg.Width, jpeg.Height));
        var upright = label.GetProperty("uprightSize");
        var width = upright[0].GetInt32();
        var height = upright[1].GetInt32();
        var ratio = Math.Min(1124d / width, 1724d / height);
        var left = (1200 - width * ratio) / 2;
        var top = (1800 - height * ratio) / 2;
        var right = 1200 - left;
        var bottom = 1800 - top;

        var pixels = jpeg.Pixels;
        AssertBorder(Enumerable.Range(0, jpeg.Width).Select(x => pixels[900 * jpeg.Width + x]), left, right);
        AssertBorder(Enumerable.Range(0, jpeg.Height).Select(y => pixels[y * jpeg.Width + 600]), top, bottom);

        for (var y = 0; y < jpeg.Height; y += 7)
        {
            for (var x = 0; x < jpeg.Width; x += 7)
            {
                // Allow the JPEG block at the crop edge a small luminance tolerance.
                if (x < left - 4 || x >= right + 4 || y < top - 4 || y >= bottom + 4)
                {
                    Assert.True(IsWhite(pixels[y * jpeg.Width + x]), $"Unexpected pixel outside the label at ({x}, {y}).");
                }
            }
        }

        foreach (var landmark in label.GetProperty("landmarks").EnumerateArray())
        {
            var region = ReadBounds(landmark.GetProperty("bounds"));
            var expected = landmark.GetProperty("rgb");
            var x = (int)(left + (region.Left + region.Right) * 0.5 * ratio);
            var y = (int)(top + (region.Top + region.Bottom) * 0.5 * ratio);
            var color = pixels[y * jpeg.Width + x];
            Assert.InRange(Math.Abs(color.Red - expected[0].GetInt32()), 0, 32);
            Assert.InRange(Math.Abs(color.Green - expected[1].GetInt32()), 0, 32);
            Assert.InRange(Math.Abs(color.Blue - expected[2].GetInt32()), 0, 32);
        }

        var barcode = label.GetProperty("barcode");
        var stripe = ReadBounds(barcode.GetProperty("uprightBounds"));
        var center = (int)(top + (stripe.Top + stripe.Bottom) * 0.5 * ratio);
        var scanRows = pixels.AsSpan((center - 8) * jpeg.Width, jpeg.Width * 16);
        var gray = new byte[scanRows.Length];
        for (var i = 0; i < scanRows.Length; i++)
        {
            gray[i] = scanRows[i].Green;
        }

        var reader = new BarcodeReaderGeneric
        {
            Options = new DecodingOptions { PossibleFormats = [BarcodeFormat.CODE_128], TryHarder = true }
        };
        var decoded = reader.Decode(gray, jpeg.Width, 16, RGBLuminanceSource.BitmapFormat.Gray8);
        Assert.NotNull(decoded);
        Assert.Equal(barcode.GetProperty("value").GetString(), decoded.Text);
    }

    [Theory]
    [InlineData(1124, 1724, false)]
    [InlineData(1123, 1724, true)]
    [InlineData(1124, 1723, true)]
    [InlineData(2248, 3448, false)]
    [InlineData(null, null, false)]
    public void WarnsOnlyWhenOutputExceedsOriginalRasterDetail(int? width, int? height, bool lowResolution)
    {
        using var bitmap = new SKBitmap(562, 862);
        bitmap.Erase(SKColors.White);
        var original = width is { } w && height is { } h ? new PixelSize(w, h) : (PixelSize?)null;
        using var page = new PageRaster(1, 1, bitmap, original);
        var label = _formatter.Format(page, new LabelCandidate(new PixelBounds(0, 0, 562, 862), QuarterTurn.None), 1, CancellationToken.None);
        Assert.Equal(lowResolution, label.LowResolution);
    }

    [Fact]
    public void RegistersFormatterAndKeepsNamesUniqueAcrossOrdinals()
    {
        using var services = new ServiceCollection().AddLabelFormatting().BuildServiceProvider();
        var formatter = services.GetRequiredService<ILabelFormatter>();
        using var bitmap = new SKBitmap(10, 10);
        bitmap.Erase(SKColors.White);
        var candidate = new LabelCandidate(new PixelBounds(0, 0, 10, 10), QuarterTurn.None);
        var names = new[]
        {
            formatter.Format(new PageRaster(1, 1, bitmap, null), candidate, 1, CancellationToken.None).FileName,
            formatter.Format(new PageRaster(2, 1, bitmap, null), candidate, 1, CancellationToken.None).FileName,
            formatter.Format(new PageRaster(1, 2, bitmap, null), candidate, 1, CancellationToken.None).FileName,
            formatter.Format(new PageRaster(1, 1, bitmap, null), candidate, 101, CancellationToken.None).FileName
        };
        Assert.Equal(
            ["file-01-page-01-label-01.jpg", "file-02-page-01-label-01.jpg", "file-01-page-02-label-01.jpg", "file-01-page-01-label-101.jpg"],
            names);
    }

    [Fact]
    public void RejectsInvalidBoundsAndHonorsCancellation()
    {
        using var page = new PageRaster(1, 1, new SKBitmap(10, 10), null);
        var valid = new LabelCandidate(new PixelBounds(0, 0, 10, 10), QuarterTurn.None);
        var outsidePage = valid with { Bounds = new PixelBounds(1, 1, 11, 11) };
        Assert.Throws<ArgumentOutOfRangeException>(() => _formatter.Format(page, outsidePage, 1, CancellationToken.None));
        Assert.Throws<OperationCanceledException>(() => _formatter.Format(page, valid, 1, new CancellationToken(true)));
    }

    private static void AssertBorder(IEnumerable<SKColor> line, double start, double end)
    {
        var shades = line.ToArray();
        var first = Array.FindIndex(shades, IsDark);
        var last = Array.FindLastIndex(shades, IsDark);
        Assert.InRange(first, (int)Math.Floor(start), (int)Math.Ceiling(start) + 1);
        Assert.InRange(last + 1, (int)Math.Floor(end) - 1, (int)Math.Ceiling(end));
    }

    private static bool IsDark(SKColor color) => color.Red < 110 && color.Green < 110 && color.Blue < 110;

    private static bool IsWhite(SKColor color) => color.Red >= 245 && color.Green >= 245 && color.Blue >= 245;

    private static PixelBounds ReadBounds(JsonElement element) =>
        new(element[0].GetInt32(), element[1].GetInt32(), element[2].GetInt32(), element[3].GetInt32());

    private static SKBitmap RotateHalfway(SKBitmap source)
    {
        var rotated = new SKBitmap(source.Info);
        using var canvas = new SKCanvas(rotated);
        canvas.RotateDegrees(180, source.Width / 2f, source.Height / 2f);
        canvas.DrawBitmap(source, 0, 0);
        return rotated;
    }

    private static string FindFixtures()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var fixtures = Path.Combine(directory.FullName, "tests", "Fixtures");
            if (File.Exists(Path.Combine(fixtures, "manifest.json")))
            {
                return fixtures;
            }
        }

        throw new DirectoryNotFoundException("The synthetic fixture manifest is required.");
    }
}
