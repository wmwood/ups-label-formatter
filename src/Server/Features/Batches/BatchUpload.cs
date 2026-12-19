using System.Buffers;
using Hangfire;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using Server.Contracts;
using Server.Features.Sources;

namespace Server.Features.Batches;

internal static class BatchUpload
{
    // Leave room for bounded multipart headers and boundary delimiters.
    public const long TransportLimit = BatchContract.MaxTotalFileBytes + 1024 * 1024;
    private static readonly Diagnostic InvalidForm = new(
        "invalid_multipart", "Choose files and send them as a multipart upload.");
    private static readonly Diagnostic UploadCapacity = new(
        "worker_capacity", "The service is busy. Try again later or clear an earlier batch.");

    public static async Task<IResult> StartAsync(HttpContext context, BatchStore store, IBackgroundJobClient jobs)
    {
        var request = context.Request;
        if (request.ContentLength > TransportLimit)
        {
            return Problem(new Diagnostic("upload_limit", "Choose a selection of at most 100 MiB."), 413);
        }

        var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false })
        {
            limit.MaxRequestBodySize = TransportLimit;
        }

        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType) ||
            !contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) ||
            HeaderUtilities.RemoveQuotes(contentType.Boundary).Value is not { Length: > 0 and <= 70 } boundary)
        {
            return Problem(InvalidForm, 400);
        }

        if (!store.TryReserve())
        {
            return Problem(UploadCapacity, 503);
        }

        var inputs = new List<BatchInput>();
        var lengths = new List<long>();
        var reserved = true;
        try
        {
            var token = context.RequestAborted;
            var reader = new MultipartReader(boundary, request.Body)
            {
                HeadersCountLimit = 8,
                HeadersLengthLimit = 16 * 1024
            };
            long remaining = BatchContract.MaxTotalFileBytes;
            while (await reader.ReadNextSectionAsync(token) is { } part)
            {
                if (!ContentDispositionHeaderValue.TryParse(part.ContentDisposition, out var disposition) ||
                    !disposition.IsFileDisposition() ||
                    !HeaderUtilities.RemoveQuotes(disposition.Name).Equals(BatchContract.FileField, StringComparison.Ordinal))
                {
                    return Problem(InvalidForm, 400);
                }

                if (inputs.Count == BatchContract.MaxFiles)
                {
                    return SelectionProblem(SourceLimits.ValidateSelection(new long[BatchContract.MaxFiles + 1])!);
                }

                var (input, length) = await ReadInputAsync(part.Body, remaining, token);
                inputs.Add(input);
                lengths.Add(length);
                if (length > remaining)
                {
                    return SelectionProblem(SourceLimits.ValidateSelection(lengths)!);
                }

                remaining -= length;
            }

            if (SourceLimits.ValidateSelection(lengths) is { } diagnostic)
            {
                return SelectionProblem(diagnostic);
            }

            token.ThrowIfCancellationRequested();
            var reference = store.Add(inputs);
            reserved = false;
            try
            {
                var jobId = jobs.Enqueue<BatchProcessor>(job => job.RunAsync(reference.BatchId, CancellationToken.None));
                if (jobId is null)
                {
                    store.RemoveUnscheduled(reference.BatchId);
                    return Problem(UploadCapacity, 503);
                }
            }
            catch (Exception)
            {
                store.RemoveUnscheduled(reference.BatchId);
                return Problem(UploadCapacity, 503);
            }

            return TypedResults.Accepted(uri: (string?)null, value: reference);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == 413)
        {
            return Problem(new Diagnostic("upload_limit", "Choose a selection of at most 100 MiB."), 413);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException &&
            !context.RequestAborted.IsCancellationRequested)
        {
            return Problem(InvalidForm, 400);
        }
        finally
        {
            if (reserved)
            {
                foreach (var input in inputs)
                {
                    input.TakeContent()?.Dispose();
                }

                store.ReleaseReservation();
            }
        }
    }

    private static async Task<(BatchInput Input, long Count)> ReadInputAsync(
        Stream body, long remaining, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        MemoryStream? content = new();
        long length = 0;
        try
        {
            while (length <= remaining)
            {
                var capacity = (int)Math.Min(buffer.Length, remaining - length + 1);
                var count = await body.ReadAsync(buffer.AsMemory(0, capacity), token);
                if (count == 0)
                {
                    break;
                }

                length += count;
                if (length > BatchContract.MaxFileBytes || length > remaining)
                {
                    content?.Dispose();
                    content = null;
                }

                content?.Write(buffer, 0, count);
            }

            var diagnostic = SourceLimits.ValidateFileLength(length);
            if (diagnostic is null && content is not null)
            {
                content.Position = 0;
                var input = new BatchInput(content, null);
                content = null;
                return (input, length);
            }

            return (new BatchInput(null, diagnostic), length);
        }
        finally
        {
            content?.Dispose();
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static IResult SelectionProblem(Diagnostic diagnostic) =>
        Problem(diagnostic, diagnostic.Code is "total_bytes_limit" ? 413 : 400);

    internal static IResult Problem(Diagnostic diagnostic, int status) =>
        TypedResults.Json(diagnostic, statusCode: status);
}
