using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Hangfire;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Server.Contracts;
using Server.Features.Batches;
using SkiaSharp;

namespace Server.Tests.Batches;

public sealed class BatchApiTests
{
    private const string PrivateName = "synthetic-name-to-omit.png";
    private static readonly byte[] Unknown = [34, 56, 78];

    [Theory]
    [InlineData(90, true)]
    [InlineData(-90, true)]
    [InlineData(-90, false)]
    public async Task ProcessesSidewaysLabelWithServiceBandOnLargeSquarePdf(int rotation, bool divided)
    {
        using var bytes = new MemoryStream();
        using (var pdf = SKDocument.CreatePdf(bytes))
        using (var ink = new SKPaint { Color = SKColors.Black })
        {
            var canvas = pdf.BeginPage(1500, 1500);
            canvas.Translate(750, 750);
            canvas.RotateDegrees(rotation);
            canvas.Translate(-400, -600);
            ink.Style = SKPaintStyle.Stroke;
            ink.StrokeWidth = 6;
            canvas.DrawRect(3, 3, 794, 1194, ink);
            ink.Style = SKPaintStyle.Fill;
            foreach (var y in new[] { 420, 640, 760, 1000 })
            {
                canvas.DrawRect(0, y, 800, 6, ink);
            }

            if (divided)
            {
                canvas.DrawRect(240, 420, 6, 220, ink);
            }

            for (int x = 100; x < 700; x += 12)
            {
                canvas.DrawRect(x, 790, 6, 180, ink);
            }

            pdf.EndPage();
            pdf.Close();
        }

        using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        var batch = await Start(client, bytes.ToArray());
        var result = await Finish(client, batch);
        if (!divided)
        {
            Assert.Empty(result.Labels);
            var page = Assert.Single(Assert.Single(result.Files).Pages);
            Assert.Equal("labelAmbiguous", Assert.Single(page.Diagnostics).Code);
            return;
        }

        Assert.Equal(BatchState.Completed, result.State);
        var label = Assert.Single(result.Labels);
        using var response = await Send(client, batch, HttpMethod.Get, "/labels/" + label.LabelId);
        using var jpeg = SKBitmap.Decode(await response.Content.ReadAsByteArrayAsync());
        Assert.Equal((1200, 1800), (jpeg.Width, jpeg.Height));
        // The routing divider belongs on the left, above the service band.
        Assert.True(jpeg.GetPixel(380, 800).Red < 80);
        Assert.True(jpeg.GetPixel(820, 800).Red > 200);
    }

    [Fact]
    public async Task DownloadsOrderedSuccessesWithExactArchiveBytesAndPrivateAccess()
    {
        var logs = new CapturedLogs();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(
            builder => builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = factory.CreateClient();
        var first = await Start(client, Fixture("near-edge.png"), Fixture("animated.gif"), Fixture("mixed-pages.pdf"));
        var other = await Start(client, Unknown);
        var result = await Finish(client, first);
        var empty = await Finish(client, other);

        Assert.Equal(BatchState.Partial, result.State);
        Assert.Equal(BatchState.Failed, empty.State);
        Assert.False(empty.ArchiveAvailable);
        Assert.Equal("animated_gif", result.Files[1].Diagnostic?.Code);
        Assert.Equal([1, 2, 3], result.Files.Select(file => file.FileNumber));
        Assert.Equal([1, 2, 3], result.Files[2].Pages.Select(page => page.PageNumber));
        Assert.Equal(["file-01-page-01-label-01.jpg", "file-03-page-01-label-01.jpg",
            "file-03-page-03-label-01.jpg"], result.Labels.Select(label => label.FileName));

        var expected = new List<byte[]>();
        foreach (var label in result.Labels)
        {
            using var jpeg = await Send(client, first, HttpMethod.Get, "/labels/" + label.LabelId);
            Assert.Equal(HttpStatusCode.OK, jpeg.StatusCode);
            Assert.Equal("image/jpeg", jpeg.Content.Headers.ContentType?.MediaType);
            Assert.Equal(label.FileName, jpeg.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
            Assert.True(jpeg.Headers.CacheControl?.NoStore);
            expected.Add(await jpeg.Content.ReadAsByteArrayAsync());
        }

        using var zip = await Send(client, first, HttpMethod.Get, "/archive");
        Assert.Equal(HttpStatusCode.OK, zip.StatusCode);
        Assert.True(zip.Headers.CacheControl?.NoStore);
        using var archiveContent = await zip.Content.ReadAsStreamAsync();
        using var archive = new ZipArchive(archiveContent, ZipArchiveMode.Read);
        Assert.Equal(result.Labels.Select(label => label.FileName), archive.Entries.Select(entry => entry.FullName));
        for (var index = 0; index < expected.Count; index++)
        {
            using var stream = archive.Entries[index].Open();
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes);
            Assert.Equal(expected[index], bytes.ToArray());
        }

        await ExpectStatus(client, first with { AccessToken = other.AccessToken }, HttpMethod.Get, "", 404);
        await ExpectStatus(client, first with { AccessToken = "" }, HttpMethod.Get, "/archive", 404);
        await ExpectStatus(client, first with { AccessToken = other.AccessToken }, HttpMethod.Get,
            "/labels/" + result.Labels[0].LabelId, 404);
        await ExpectStatus(client, other, HttpMethod.Get, "/archive", 404);
        await ExpectStatus(client, first, HttpMethod.Delete, "", 204);
        await ExpectStatus(client, first, HttpMethod.Get, "/labels/" + result.Labels[0].LabelId, 404);
        using var list = await client.GetAsync(BatchContract.Route);
        Assert.False(list.IsSuccessStatusCode);
        Assert.True(logs.Messages.All(message => !message.Contains(PrivateName, StringComparison.Ordinal) &&
            !message.Contains(first.AccessToken, StringComparison.Ordinal) &&
            !message.Contains(other.AccessToken, StringComparison.Ordinal)), "Private upload data reached logs.");
    }

    [Fact]
    public async Task ExpiresAtThirtyMinutesFromCompletionAndRestartLosesResults()
    {
        var clock = new TestClock();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock))));
        using var client = factory.CreateClient();
        var reference = await Start(client, Fixture("near-edge.png"));
        var result = await Finish(client, reference);
        var label = Assert.Single(result.Labels);
        clock.Advance(BatchContract.ResultLifetime - TimeSpan.FromTicks(1));
        await ExpectStatus(client, reference, HttpMethod.Get, "/labels/" + label.LabelId, 200);
        using (var restarted = new WebApplicationFactory<Program>())
        using (var replacement = restarted.CreateClient())
        {
            await ExpectStatus(replacement, reference, HttpMethod.Get, "", 404);
            await ExpectStatus(replacement, reference, HttpMethod.Get, "/archive", 404);
        }

        clock.Advance(TimeSpan.FromTicks(1));
        await ExpectStatus(client, reference, HttpMethod.Get, "/labels/" + label.LabelId, 404);
        await ExpectStatus(client, reference, HttpMethod.Get, "/archive", 404);
        await ExpectStatus(client, reference, HttpMethod.Delete, "", 404);
    }

    [Fact]
    public async Task BusyBatchRejectsClearAndDuplicateJobsDoNotReprocessSources()
    {
        var reader = new SlowFailingReader();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.Replace(ServiceDescriptor.Singleton<ISourceReader>(reader))));
        using var client = factory.CreateClient();
        var reference = await Start(client, Unknown);
        try
        {
            await reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var response = await Send(client, reference, HttpMethod.Get);
            var snapshot = await response.Content.ReadFromJsonAsync<BatchSnapshot>();
            Assert.Equal(BatchState.Running, snapshot!.State);
            Assert.Equal(BatchState.Running, Assert.Single(snapshot.Files).State);
            await ExpectStatus(client, reference, HttpMethod.Delete, "", 409);
            await ExpectStatus(client, reference, HttpMethod.Get, "/archive", 409);

            var clientJobs = factory.Services.GetRequiredService<IBackgroundJobClient>();
            var duplicate = clientJobs.Enqueue<BatchProcessor>(
                worker => worker.RunAsync(reference.BatchId, CancellationToken.None));
            var storage = factory.Services.GetRequiredService<JobStorage>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (storage.GetMonitoringApi().JobDetails(duplicate)?.History.FirstOrDefault()?.StateName != "Succeeded")
            {
                await Task.Delay(20, timeout.Token);
            }
        }
        finally
        {
            reader.Release.TrySetResult();
        }

        var result = await Finish(client, reference);
        Assert.Equal(BatchState.Failed, result.State);
        Assert.Equal("file_processing_failed", Assert.Single(result.Files).Diagnostic?.Code);
        Assert.Equal(1, reader.Calls);
        Assert.False(reader.BorrowedSource!.CanRead);
    }

    [Fact]
    public async Task CountLimitsAreInclusiveAndRejectionsDoNotConsumeCapacity()
    {
        using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        for (var index = 0; index < BatchStore.Capacity + 1; index++)
        {
            using var rejected = await Upload(client, Enumerable.Repeat(Unknown, 21).ToArray());
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.True(rejected.Headers.CacheControl?.NoStore);
            Assert.Equal("file_count_limit", (await rejected.Content.ReadFromJsonAsync<Diagnostic>())?.Code);
        }

        var batch = await Start(client, Enumerable.Repeat(Unknown, 20).ToArray());
        Assert.Equal(20, (await Finish(client, batch)).Files.Count);
    }

    [Fact]
    public async Task ByteBoundariesRetainFilePositionsAndRejectOversizedSelections()
    {
        using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        var exact = new byte[BatchContract.MaxFileBytes];
        var over = new byte[BatchContract.MaxFileBytes + 1];
        using (var rejected = await Upload(client, [exact, exact, exact, exact, over]))
        {
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, rejected.StatusCode);
            Assert.Equal("total_bytes_limit", (await rejected.Content.ReadFromJsonAsync<Diagnostic>())?.Code);
        }

        var inclusive = await Start(client, exact, exact, exact, exact, exact);
        var full = await Finish(client, inclusive);
        Assert.All(full.Files, file => Assert.Equal("unsupported_format", file.Diagnostic?.Code));
        await ExpectStatus(client, inclusive, HttpMethod.Delete, "", 204);

        var skipped = await Start(client, over, Fixture("near-edge.png"));
        var partial = await Finish(client, skipped);
        Assert.Equal("file_bytes_limit", partial.Files[0].Diagnostic?.Code);
        Assert.Equal("file-02-page-01-label-01.jpg", Assert.Single(partial.Labels).FileName);
    }

    [Fact]
    public async Task AllocatesPagesAcrossFilesAndKeepsEarlierSuccesses()
    {
        using var pdfBytes = new MemoryStream();
        using (var pdf = SKDocument.CreatePdf(pdfBytes))
        {
            for (var page = 0; page < 50; page++)
            {
                pdf.BeginPage(72, 72).Clear(SKColors.White);
                pdf.EndPage();
            }

            pdf.Close();
        }

        using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        var batch = await Start(client, Fixture("near-edge.png"), pdfBytes.ToArray(), Fixture("white-strip.jpg"));
        var result = await Finish(client, batch);
        Assert.Equal(BatchState.Partial, result.State);
        Assert.Equal([1, 49, 0], result.Files.Select(file => file.PagesProcessed));
        Assert.Equal("page_limit", result.Files[1].Diagnostic?.Code);
        Assert.Equal(Enumerable.Range(1, 49), result.Files[1].Pages.Select(page => page.PageNumber));
        Assert.Equal("page_limit", Assert.Single(Assert.Single(result.Files[2].Pages).Diagnostics).Code);
        Assert.Equal("file-01-page-01-label-01.jpg", Assert.Single(result.Labels).FileName);
    }

    private static async Task<HttpResponseMessage> Upload(HttpClient client, byte[][] files)
    {
        using var form = new MultipartFormDataContent();
        foreach (var file in files)
        {
            form.Add(new ByteArrayContent(file), BatchContract.FileField, PrivateName);
        }

        return await client.PostAsync(BatchContract.Route, form);
    }

    private static async Task<BatchReference> Start(HttpClient client, params byte[][] files)
    {
        using var response = await Upload(client, files);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return (await response.Content.ReadFromJsonAsync<BatchReference>())!;
    }

    private static async Task<BatchSnapshot> Finish(HttpClient client, BatchReference batch)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        while (true)
        {
            using var response = await Send(client, batch, HttpMethod.Get);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var result = (await response.Content.ReadFromJsonAsync<BatchSnapshot>(timeout.Token))!;
            if (result.State is not (BatchState.Queued or BatchState.Running))
            {
                return result;
            }

            await Task.Delay(25, timeout.Token);
        }
    }

    private static async Task<HttpResponseMessage> Send(
        HttpClient client, BatchReference batch, HttpMethod method, string suffix = "")
    {
        using var request = new HttpRequestMessage(method, BatchContract.Route + "/" + batch.BatchId + suffix);
        if (batch.AccessToken.Length > 0)
        {
            request.Headers.Add(BatchContract.AccessHeader, batch.AccessToken);
        }

        return await client.SendAsync(request);
    }

    private static async Task ExpectStatus(
        HttpClient client, BatchReference batch, HttpMethod method, string suffix, int status)
    {
        using var response = await Send(client, batch, method, suffix);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    private static byte[] Fixture(string name)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null;
             directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "tests", "Fixtures", "files", name);
            if (File.Exists(path))
            {
                return File.ReadAllBytes(path);
            }
        }

        throw new DirectoryNotFoundException("The synthetic fixture directory was not found.");
    }

    private sealed class TestClock : TimeProvider
    {
        private long time = DateTimeOffset.UnixEpoch.Ticks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref time), TimeSpan.Zero);

        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref time, elapsed.Ticks);
    }

    private sealed class SlowFailingReader : ISourceReader
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public Stream? BorrowedSource { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<SourceOutcome> ReadAsync(
            Stream source, int fileNumber, int remainingPages, [EnumeratorCancellation] CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            BorrowedSource = source;
            Started.TrySetResult();
            await Release.Task.WaitAsync(token);
            yield return ReadOutcome();
        }

        private static SourceOutcome ReadOutcome() => throw new InvalidDataException("Synthetic decoder failure.");
    }

    private sealed class CapturedLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Sink(Messages);

        public void Dispose()
        {
        }

        private sealed class Sink(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                messages.Enqueue(formatter(state, exception));
            }
        }
    }
}
