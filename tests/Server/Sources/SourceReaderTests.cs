using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Server.Contracts;
using Server.Features.Sources;
using SkiaSharp;

namespace Server.Tests.Sources;

public class SourceReaderTests
{
    private readonly SourceReader reader = new();

    [Theory]
    [InlineData(19, null)]
    [InlineData(20, null)]
    [InlineData(21, "file_count_limit")]
    public void SelectionCountIsInclusive(int count, string? code) =>
        Assert.Equal(code, SourceLimits.ValidateSelection(Enumerable.Repeat(1L, count).ToArray())?.Code);

    [Theory]
    [InlineData(-1, null)]
    [InlineData(0, null)]
    [InlineData(1, "total_bytes_limit")]
    public void SelectionTotalIsInclusive(int difference, string? code)
    {
        long size = BatchContract.MaxFileBytes;
        Assert.Equal(code, SourceLimits.ValidateSelection([size, size, size, size, size + difference])?.Code);
        Assert.Equal("total_bytes_limit", SourceLimits.ValidateSelection([size, long.MaxValue])?.Code);
    }

    [Theory]
    [InlineData(-1, null)]
    [InlineData(0, null)]
    [InlineData(1, "file_bytes_limit")]
    public void IndividualSizeIsInclusive(int difference, string? code) =>
        Assert.Equal(code, SourceLimits.ValidateFileLength(BatchContract.MaxFileBytes + difference)?.Code);

    [Theory]
    [InlineData("near-edge.png", null, true)]
    [InlineData("white-strip.jpg", null, true)]
    [InlineData("transparent-edge.gif", null, true)]
    [InlineData("animated.gif", "animated_gif", false)]
    [InlineData("password-required.pdf", "encrypted_pdf", false)]
    [InlineData("corrupt.pdf", "unreadable_pdf", false)]
    [InlineData("corrupt.png", "corrupt_image", false)]
    [InlineData("unsupported.png", "unsupported_format", false)]
    [InlineData("empty.jpg", "empty_file", false)]
    public async Task IdentifiesContentAndSeparatesPreInspectionFailures(
        string file, string? code, bool consumesBudget)
    {
        using var source = OpenFixture(file);
        var outcome = Assert.Single(await DrainAsync(source, 8, 1));
        Assert.Equal(code, outcome.Diagnostic?.Code);
        Assert.Equal(consumesBudget, outcome.ConsumesPageBudget);
        Assert.Equal(consumesBudget ? 1 : (int?)null, outcome.PageNumber);
    }

    [Fact]
    public async Task MakesTransparentGifBackgroundWhite()
    {
        using var source = OpenFixture("transparent-edge.gif");
        await using var outcomes = reader.ReadAsync(source, 2, 1, default).GetAsyncEnumerator();
        Assert.True(await outcomes.MoveNextAsync());
        using var page = Assert.IsType<PageRaster>(outcomes.Current.Raster);
        Assert.Equal(SKColors.White, page.Bitmap.GetPixel(599, 829));
        Assert.Equal(new PixelSize(page.Bitmap.Width, page.Bitmap.Height), page.OriginalRasterSize);
        Assert.Equal(SKAlphaType.Opaque, page.Bitmap.AlphaType);
    }

    [Fact]
    public async Task NormalizesJpegExifRotation()
    {
        using var bitmap = new SKBitmap(36, 24);
        bitmap.Erase(SKColors.Red);
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint { Color = SKColors.Blue })
        {
            canvas.DrawRect(18, 0, 18, 24, paint);
        }

        using var jpeg = bitmap.Encode(SKEncodedImageFormat.Jpeg, 100);
        ReadOnlyMemory<byte> bytes = jpeg.ToArray();
        // APP1 EXIF segment with one little-endian TIFF entry: orientation 6 (90° clockwise).
        byte[] orientation =
        [
            0xff, 0xe1, 0, 34, 0x45, 0x78, 0x69, 0x66, 0, 0,
            0x49, 0x49, 0x2a, 0, 8, 0, 0, 0, 1, 0,
            0x12, 1, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0
        ];
        using var source = new MemoryStream();
        source.Write(bytes.Span[..2]);
        source.Write(orientation);
        source.Write(bytes.Span[2..]);
        source.Position = 0;
        await using var outcomes = reader.ReadAsync(source, 1, 1, default).GetAsyncEnumerator();
        Assert.True(await outcomes.MoveNextAsync());
        using var page = Assert.IsType<PageRaster>(outcomes.Current.Raster);
        Assert.Equal(new PixelSize(24, 36), page.OriginalRasterSize);
        Assert.True(page.Bitmap.GetPixel(12, 5).Red > 220);
        Assert.True(page.Bitmap.GetPixel(12, 30).Blue > 220);
    }

    [Theory]
    [InlineData(49)]
    [InlineData(50)]
    [InlineData(51)]
    public async Task AllocatesPdfBudgetAtBatchBoundary(int count)
    {
        using var source = CreatePdf(count);
        var outcomes = await DrainAsync(source, 1, 50);

        Assert.Equal(Enumerable.Range(1, Math.Min(count, 50)), outcomes.Where(x => x.ConsumesPageBudget)
            .Select(x => x.PageNumber!.Value));
        Assert.All(outcomes.Where(x => x.ConsumesPageBudget), x => Assert.Null(x.Diagnostic));
        if (count > 50)
        {
            var overflow = Assert.Single(outcomes, x => !x.ConsumesPageBudget);
            Assert.Equal("page_limit", overflow.Diagnostic?.Code);
            Assert.Contains("Page 51", overflow.Diagnostic!.Message);
        }
        else
        {
            Assert.Equal(count, outcomes.Count);
        }
    }

    [Fact]
    public async Task KeepsOrderAcrossRejectedFilesAndPages()
    {
        using var image = OpenFixture("near-edge.png");
        using var rejected = OpenFixture("animated.gif");
        using var pdf = OpenFixture("mixed-pages.pdf");
        using var still = OpenFixture("white-strip.jpg");
        int remaining = 3;
        var seen = new List<(int File, int? Page, string? Code)>();
        Stream[] inputs = [image, rejected, pdf, still];
        for (int index = 0; index < inputs.Length; index++)
        {
            var outcomes = await DrainAsync(inputs[index], index + 1, remaining);
            remaining -= outcomes.Count(x => x.ConsumesPageBudget);
            seen.AddRange(outcomes.Select(x => (index + 1, x.PageNumber, x.Diagnostic?.Code)));
        }

        Assert.Equal(
            [(1, 1, null), (2, null, "animated_gif"), (3, 1, null), (3, 2, null), (3, null, "page_limit"),
                (4, 1, "page_limit")],
            seen);
    }

    [Fact]
    public async Task RendersRotatedPdfAtPrintResolutionOnWhite()
    {
        using var source = CreateRotatedPdf();
        await using var outcomes = reader.ReadAsync(source, 3, 1, default).GetAsyncEnumerator();
        Assert.True(await outcomes.MoveNextAsync());
        using var page = Assert.IsType<PageRaster>(outcomes.Current.Raster);
        Assert.Equal((300, 600), (page.Bitmap.Width, page.Bitmap.Height));
        Assert.Null(page.OriginalRasterSize);
        Assert.Equal(SKColors.Red, page.Bitmap.GetPixel(45, 45));
        Assert.Equal(SKColors.White, page.Bitmap.GetPixel(270, 570));
    }

    [Theory]
    [InlineData(612, 792, 2550, 3300)]
    [InlineData(1500, 1500, 4000, 4000)]
    [InlineData(1800, 720, 6000, 2400)]
    [InlineData(720, 1800, 2400, 6000)]
    [InlineData(1200, 1000, 4381, 3651)]
    public async Task FitsPdfWithinBothRasterLimits(int width, int height, int expectedWidth, int expectedHeight)
    {
        using var source = CreatePdf(1, width, height);
        await using var outcomes = reader.ReadAsync(source, 1, 1, default).GetAsyncEnumerator();
        Assert.True(await outcomes.MoveNextAsync());
        using var page = Assert.IsType<PageRaster>(outcomes.Current.Raster);
        Assert.Equal((expectedWidth, expectedHeight), (page.Bitmap.Width, page.Bitmap.Height));
        Assert.Null(page.OriginalRasterSize);
    }

    [Fact]
    public async Task RejectsUnsafeImageDimensions()
    {
        using var largeImage = new SKBitmap(6001, 1);
        using var png = largeImage.Encode(SKEncodedImageFormat.Png, 100);
        using var image = new MemoryStream(png.ToArray());
        var invalidImage = Assert.Single(await DrainAsync(image, 1, 1));
        Assert.Equal("unsafe_dimensions", invalidImage.Diagnostic?.Code);
        Assert.False(invalidImage.ConsumesPageBudget);
    }

    [Theory]
    [InlineData(2000, 4)]
    [InlineData(6001, 720)]
    [InlineData(4001, 4001)]
    public async Task RejectsUnsafeDimensionsAndContinuesAfterBadPdfPage(int width, int height)
    {
        using var pdf = CreatePdf(2, width, height);
        var outcomes = await DrainAsync(pdf, 2, 2);
        Assert.Equal("unsafe_dimensions", outcomes[0].Diagnostic?.Code);
        Assert.True(outcomes[0].ConsumesPageBudget);
        Assert.Equal(2, outcomes[1].PageNumber);
        Assert.Null(outcomes[1].Diagnostic);
    }

    [Fact]
    public async Task RejectsLargeEmbeddedPdfRasterBeforeRendering()
    {
        using var image = new SKBitmap(10_001, 2);
        using var source = new MemoryStream();
        using (var document = SKDocument.CreatePdf(source))
        {
            var canvas = document.BeginPage(72, 72);
            canvas.DrawBitmap(image, new SKRect(0, 0, 72, 72));
            document.EndPage();
            document.Close();
        }

        source.Position = 0;
        var outcome = Assert.Single(await DrainAsync(source, 1, 1));
        Assert.True(outcome.ConsumesPageBudget);
        Assert.Equal("unsafe_pdf_complexity", outcome.Diagnostic?.Code);
    }


    [Fact]
    public async Task StopsNonSeekableInputAtOneBytePastItsLimit()
    {
        using var stream = new LargeInput();
        var outcome = Assert.Single(await DrainAsync(stream, 1, 1));
        Assert.Equal("file_bytes_limit", outcome.Diagnostic?.Code);
        Assert.Equal(BatchContract.MaxFileBytes + 1, stream.BytesRead);
        Assert.False(outcome.ConsumesPageBudget);
        Assert.True(stream.CanRead);
    }

    [Fact]
    public async Task CancelingAndDisposingEarlyLeavesStreamOpenAndFreesReaderSlot()
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            using var source = CreatePdf(3);
            using var token = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using (var outcomes = reader.ReadAsync(source, 1, 3, token.Token).GetAsyncEnumerator())
            {
                Assert.True(await outcomes.MoveNextAsync());
                var page = Assert.IsType<PageRaster>(outcomes.Current.Raster);
                page.Dispose();
                Assert.Equal(IntPtr.Zero, page.Bitmap.Handle);
                token.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await outcomes.MoveNextAsync());
            }

            Assert.True(source.CanRead);
        }
    }

    [Fact]
    public async Task MultipleReadersCanRenderIndependentDocuments()
    {
        using var token = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var runs = Enumerable.Range(1, 4).Select(number => Task.Run(async () =>
        {
            using var source = CreatePdf(2);
            int seen = 0;
            await foreach (var outcome in reader.ReadAsync(source, number, 2, token.Token))
            {
                using var page = Assert.IsType<PageRaster>(outcome.Raster);
                Assert.Equal(number, page.FileNumber);
                Assert.Equal(++seen, page.PageNumber);
                await Task.Yield();
            }

            return seen;
        }, token.Token));
        Assert.All(await Task.WhenAll(runs), count => Assert.Equal(2, count));
    }

    [Fact]
    public void RegistersTheSharedReaderPort()
    {
        using var services = new ServiceCollection().AddSourceDecoding().BuildServiceProvider();
        Assert.IsType<SourceReader>(services.GetRequiredService<ISourceReader>());
    }

    private async Task<List<SourceOutcome>> DrainAsync(Stream source, int file, int remaining)
    {
        var outcomes = new List<SourceOutcome>();
        await foreach (var outcome in reader.ReadAsync(source, file, remaining, default))
        {
            using var page = outcome.Raster;
            if (page is not null)
            {
                Assert.Equal(file, page.FileNumber);
                Assert.Equal(outcome.PageNumber, page.PageNumber);
            }

            outcomes.Add(outcome with { Raster = null });
        }

        return outcomes;
    }

    private static FileStream OpenFixture(string file)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null;
             directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "tests", "Fixtures", "files", file);
            if (File.Exists(path))
            {
                return File.OpenRead(path);
            }
        }

        throw new FileNotFoundException($"Missing synthetic fixture {file}.");
    }

    private static MemoryStream CreatePdf(int pages, int firstWidth = 4, int firstHeight = 4)
    {
        var stream = new MemoryStream();
        using (var document = SKDocument.CreatePdf(stream))
        {
            for (int index = 0; index < pages; index++)
            {
                var canvas = document.BeginPage(index == 0 ? firstWidth : 4, index == 0 ? firstHeight : 4);
                canvas.Clear(SKColors.White);
                document.EndPage();
            }

            document.Close();
        }

        stream.Position = 0;
        return stream;
    }

    private static MemoryStream CreateRotatedPdf()
    {
        var contents = "1 0 0 rg\n0 0 36 36 re f\n";
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Count 1 /Kids [3 0 R] >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 144 72] /Rotate 90 /Contents 4 0 R >>",
            $"<< /Length {contents.Length} >>\nstream\n{contents}endstream"
        ];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (int index = 0; index < objects.Length; index++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{index + 1} 0 obj\n{objects[index]}\nendobj\n");
        }

        int xref = pdf.Length;
        pdf.Append("xref\n0 5\n0000000000 65535 f \n");
        foreach (int offset in offsets)
        {
            pdf.Append($"{offset:0000000000} 00000 n \n");
        }

        pdf.Append($"trailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return new MemoryStream(Encoding.ASCII.GetBytes(pdf.ToString()));
    }

    private sealed class LargeInput : Stream
    {
        public long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            buffer.AsSpan(offset, count).Clear();
            BytesRead += count;
            return count;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
    }
}
