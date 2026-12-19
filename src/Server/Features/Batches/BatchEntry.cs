using System.Security.Cryptography;
using System.Text;
using Server.Contracts;

namespace Server.Features.Batches;

internal sealed class BatchEntry(string id, string secret, IReadOnlyList<BatchInput> inputs)
{
    private readonly Lock gate = new();
    private readonly byte[] access = Encoding.ASCII.GetBytes(secret);
    private readonly FileOutcome[] files = inputs.Select((_, index) =>
        new FileOutcome(index + 1, BatchState.Queued, 0, [])).ToArray();
    private readonly List<StoredLabel> labels = [];
    private static readonly Diagnostic ResultLimit = new(
        "result_capacity", "This batch reached its result size limit. Upload fewer pages at a time.");
    private IReadOnlyList<BatchInput> pending = inputs;
    private BatchState state = BatchState.Queued;
    private Diagnostic? diagnostic;
    private DateTimeOffset? completed;
    private int storedBytes;

    public bool Allows(string token) =>
        token.Length == access.Length &&
        CryptographicOperations.FixedTimeEquals(access, Encoding.UTF8.GetBytes(token));

    public bool IsTerminal
    {
        get
        {
            lock (gate)
            {
                return completed.HasValue;
            }
        }
    }

    public bool IsQueued
    {
        get
        {
            lock (gate)
            {
                return state == BatchState.Queued;
            }
        }
    }

    public bool IsExpired(DateTimeOffset now)
    {
        lock (gate)
        {
            return completed is { } end && now - end >= BatchContract.ResultLifetime;
        }
    }

    public bool TryClaim(out IReadOnlyList<BatchInput> ownedInputs)
    {
        lock (gate)
        {
            if (state != BatchState.Queued)
            {
                ownedInputs = [];
                return false;
            }

            state = BatchState.Running;
            ownedInputs = pending;
            pending = [];
            return true;
        }
    }

    public void ReleasePendingInputs()
    {
        lock (gate)
        {
            foreach (var input in pending)
            {
                input.TakeContent()?.Dispose();
            }

            pending = [];
            labels.Clear();
            storedBytes = 0;
        }
    }

    public void Report(FileOutcome outcome)
    {
        lock (gate)
        {
            files[outcome.FileNumber - 1] = outcome;
        }
    }

    public Diagnostic? AddLabel(int file, int page, int number, FormattedLabel label)
    {
        const int maxResultBytes = 96 * 1024 * 1024;
        lock (gate)
        {
            if (label.Jpeg.Length > maxResultBytes - storedBytes || labels.Count >= 500)
            {
                return ResultLimit;
            }

            var result = new LabelResult(Guid.NewGuid().ToString("N"), file, page, number,
                label.FileName, label.LowResolution);
            labels.Add(new StoredLabel(result, label.Jpeg));
            storedBytes += label.Jpeg.Length;
            return null;
        }
    }

    public void Complete(DateTimeOffset now, Diagnostic? failure)
    {
        lock (gate)
        {
            diagnostic = failure;
            if (failure is not null)
            {
                for (var index = 0; index < files.Length; index++)
                {
                    if (files[index].State is BatchState.Queued or BatchState.Running)
                    {
                        var hasLabels = labels.Exists(label => label.Result.FileNumber == index + 1);
                        files[index] = files[index] with
                        {
                            State = hasLabels ? BatchState.Partial : BatchState.Failed,
                            Diagnostic = failure
                        };
                    }
                }
            }

            state = labels.Count == 0
                ? BatchState.Failed
                : files.All(file => file.State == BatchState.Completed) ? BatchState.Completed : BatchState.Partial;
            completed = now;
        }
    }

    public BatchSnapshot Snapshot()
    {
        lock (gate)
        {
            return new BatchSnapshot(id, state, [.. files], labels.Select(label => label.Result).ToArray(),
                completed.HasValue && labels.Count > 0, diagnostic);
        }
    }

    public StoredLabel? FindLabel(string labelId)
    {
        lock (gate)
        {
            return labels.Find(label => label.Result.LabelId == labelId);
        }
    }

    public IReadOnlyList<StoredLabel>? Archive()
    {
        lock (gate)
        {
            return completed.HasValue && labels.Count > 0 ? labels.ToArray() : null;
        }
    }
}
