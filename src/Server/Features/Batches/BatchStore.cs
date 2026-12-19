using System.Security.Cryptography;
using Server.Contracts;

namespace Server.Features.Batches;

internal sealed class BatchStore(TimeProvider clock)
{
    internal const int Capacity = 4;
    private readonly SemaphoreSlim slots = new(Capacity, Capacity);
    private readonly Lock gate = new();
    private readonly Dictionary<string, BatchEntry> batches = new(StringComparer.Ordinal);

    public bool TryReserve()
    {
        Sweep();
        return slots.Wait(0);
    }

    public void ReleaseReservation() => slots.Release();

    public BatchReference Add(IReadOnlyList<BatchInput> inputs)
    {
        var id = Guid.NewGuid().ToString("N");
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var entry = new BatchEntry(id, secret, inputs);
        lock (gate)
        {
            batches.Add(id, entry);
        }

        return new BatchReference(id, secret);
    }

    public BatchEntry? Find(string id, string secret)
    {
        lock (gate)
        {
            if (!batches.TryGetValue(id, out var entry) || !entry.Allows(secret))
            {
                return null;
            }

            if (entry.IsExpired(clock.GetUtcNow()))
            {
                RemoveEntry(id);
                return null;
            }

            return entry;
        }
    }

    public BatchEntry? Claim(string id, out IReadOnlyList<BatchInput> inputs)
    {
        lock (gate)
        {
            if (batches.TryGetValue(id, out var entry) && entry.TryClaim(out inputs))
            {
                return entry;
            }

            inputs = [];
            return null;
        }
    }

    public ClearResult Clear(string id, string secret)
    {
        lock (gate)
        {
            var entry = Find(id, secret);
            if (entry is null)
            {
                return ClearResult.Unavailable;
            }

            if (!entry.IsTerminal)
            {
                return ClearResult.Busy;
            }

            RemoveEntry(id);
            return ClearResult.Cleared;
        }
    }

    public void RemoveUnscheduled(string id)
    {
        lock (gate)
        {
            if (batches.TryGetValue(id, out var entry) && entry.IsQueued)
            {
                RemoveEntry(id);
            }
        }
    }

    public void Sweep()
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            foreach (var id in batches.Where(pair => pair.Value.IsExpired(now)).Select(pair => pair.Key).ToArray())
            {
                RemoveEntry(id);
            }
        }
    }

    private void RemoveEntry(string id)
    {
        var entry = batches[id];
        batches.Remove(id);
        entry.ReleasePendingInputs();
        slots.Release();
    }
}

internal enum ClearResult
{
    Unavailable,
    Busy,
    Cleared
}

internal sealed class BatchInput(MemoryStream? content, Diagnostic? diagnostic)
{
    private MemoryStream? source = content;

    public Diagnostic? Diagnostic { get; } = diagnostic;

    public MemoryStream? TakeContent()
    {
        var owned = source;
        source = null;
        return owned;
    }
}
internal sealed record StoredLabel(LabelResult Result, byte[] Bytes);

internal sealed class BatchExpiry(BatchStore store, TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            store.Sweep();
        }
    }
}
