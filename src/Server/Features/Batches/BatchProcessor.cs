using Hangfire;
using Server.Contracts;

namespace Server.Features.Batches;

internal sealed class BatchProcessor(
    BatchStore store,
    ISourceReader reader,
    ILabelDetector detector,
    ILabelFormatter formatter,
    TimeProvider clock)
{
    private static readonly Diagnostic Interrupted = new(
        "batch_interrupted", "Processing stopped before the batch finished. Upload the files again.");
    private static readonly Diagnostic FileFailure = new(
        "file_processing_failed", "This file could not be processed. Try a smaller or clearer copy.");
    private static readonly Diagnostic PageFailure = new(
        "page_processing_failed", "This page could not be formatted. Try a smaller or clearer copy.");

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task RunAsync(string batchId, CancellationToken token)
    {
        var batch = store.Claim(batchId, out var inputs);
        if (batch is null)
        {
            return;
        }

        var budget = new PageBudget();
        Diagnostic? failure = null;
        try
        {
            for (var index = 0; index < inputs.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var input = inputs[index];
                using var source = input.TakeContent();
                if (source is not null)
                {
                    await ProcessFileAsync(batch, index + 1, source, budget, token);
                }
                else
                {
                    batch.Report(new FileOutcome(index + 1, BatchState.Failed, 0, [], input.Diagnostic));
                }
            }
        }
        catch (Exception)
        {
            // Do not let raw decoder or job failure details reach Hangfire logs.
            failure = Interrupted;
        }
        finally
        {
            foreach (var item in inputs)
            {
                item.TakeContent()?.Dispose();
            }

            batch.Complete(clock.GetUtcNow(), failure);
        }
    }

    private async Task ProcessFileAsync(BatchEntry batch, int ordinal, Stream source, PageBudget budget,
        CancellationToken token)
    {
        var pages = new List<PageOutcome>();
        var inspected = 0;
        var successes = 0;
        Diagnostic? fileDiagnostic = null;
        batch.Report(new FileOutcome(ordinal, BatchState.Running, inspected, []));
        try
        {
            await foreach (var outcome in reader.ReadAsync(source, ordinal, budget.Remaining, token))
            {
                using var raster = outcome.Raster;
                if (outcome.ConsumesPageBudget)
                {
                    budget.Remaining--;
                    inspected++;
                }

                if (outcome.PageNumber is { } page)
                {
                    var diagnostics = new List<Diagnostic>();
                    if (outcome.Diagnostic is { } issue)
                    {
                        diagnostics.Add(issue);
                    }

                    if (raster is not null)
                    {
                        successes += ProcessPage(batch, ordinal, page, raster, diagnostics, token);
                    }

                    pages.Add(new PageOutcome(page, diagnostics.ToArray()));
                }
                else
                {
                    fileDiagnostic = outcome.Diagnostic;
                }

                batch.Report(new FileOutcome(ordinal, BatchState.Running, inspected, pages.ToArray(), fileDiagnostic));
            }
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            fileDiagnostic = FileFailure;
        }

        var state = successes == 0
            ? BatchState.Failed
            : fileDiagnostic is not null || pages.Exists(page => page.Diagnostics.Count > 0)
                ? BatchState.Partial
                : BatchState.Completed;
        batch.Report(new FileOutcome(ordinal, state, inspected, pages.ToArray(), fileDiagnostic));
    }

    private int ProcessPage(BatchEntry batch, int file, int page, PageRaster raster,
        List<Diagnostic> diagnostics, CancellationToken token)
    {
        var successes = 0;
        try
        {
            var detection = detector.Detect(raster, token);
            diagnostics.AddRange(detection.Diagnostics);
            for (var index = 0; index < detection.Candidates.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var formatted = formatter.Format(raster, detection.Candidates[index], index + 1, token);
                    var limit = batch.AddLabel(file, page, index + 1, formatted);
                    if (limit is not null)
                    {
                        diagnostics.Add(limit);
                        break;
                    }

                    successes++;
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    if (!diagnostics.Contains(PageFailure))
                    {
                        diagnostics.Add(PageFailure);
                    }
                }
            }
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            diagnostics.Add(PageFailure);
        }

        return successes;
    }

    private sealed class PageBudget
    {
        public int Remaining { get; set; } = BatchContract.MaxPages;
    }
}
