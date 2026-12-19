using Server.Contracts;
using Server.Features.Downloads;

namespace Server.Features.Batches;

public static class BatchEndpoints
{
    private static readonly Diagnostic Busy = new(
        "batch_busy", "Wait until this batch finishes.");

    public static IServiceCollection AddPrivateBatches(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<BatchStore>();
        services.AddSingleton<DownloadSlots>();
        services.AddTransient<BatchProcessor>();
        services.AddHostedService<BatchExpiry>();
        return services;
    }

    public static void MapPrivateBatches(this WebApplication app)
    {
        var batch = app.MapGroup(BatchContract.Route);
        batch.AddEndpointFilter(async (invocation, next) =>
        {
            invocation.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(invocation);
        });
        batch.MapPost("", BatchUpload.StartAsync);
        batch.MapGet("/{batchId}", (HttpContext context, string batchId, BatchStore store) =>
            Find(context, batchId, store) is { } entry
                ? (IResult)TypedResults.Ok(entry.Snapshot())
                : TypedResults.NotFound());
        batch.MapDelete("/{batchId}", (HttpContext context, string batchId, BatchStore store) =>
            store.Clear(batchId, Access(context)) switch
            {
                ClearResult.Cleared => (IResult)TypedResults.NoContent(),
                ClearResult.Busy => BatchUpload.Problem(Busy, 409),
                _ => TypedResults.NotFound()
            });
        batch.MapGet("/{batchId}/labels/{labelId}", (
            HttpContext context, string batchId, string labelId, BatchStore store, DownloadSlots slots) =>
            DownloadResult.Label(slots, () => Find(context, batchId, store)?.FindLabel(labelId)));
        batch.MapGet("/{batchId}/archive", (HttpContext context, string batchId, BatchStore store, DownloadSlots slots) =>
            DownloadResult.Archive(slots, () => Find(context, batchId, store), Busy));
    }

    private static BatchEntry? Find(HttpContext context, string id, BatchStore store) =>
        store.Find(id, Access(context));

    private static string Access(HttpContext context) =>
        context.Request.Headers.TryGetValue(BatchContract.AccessHeader, out var values) && values.Count == 1
            ? values[0] ?? string.Empty
            : string.Empty;
}
