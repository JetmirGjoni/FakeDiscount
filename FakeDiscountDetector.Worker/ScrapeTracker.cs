using System.Collections.Concurrent;

namespace FakeDiscountDetector.Worker
{
    /// <summary>
    /// Counts the scraping tasks each store still has waiting or running, so the scheduler never
    /// queues a store again while its last round is unfinished. Without this the queue grows
    /// without limit whenever a round takes longer than the interval. Assumes one Worker process.
    /// </summary>
    public sealed class ScrapeTracker
    {
        private readonly ConcurrentDictionary<string, int> _outstanding = new(StringComparer.OrdinalIgnoreCase);

        public void Queued(string store) => _outstanding.AddOrUpdate(store, 1, (_, n) => n + 1);

        public void Done(string store) => _outstanding.AddOrUpdate(store, 0, (_, n) => Math.Max(0, n - 1));

        public int Outstanding(string store) => _outstanding.TryGetValue(store, out var n) ? n : 0;

        public bool AnyOutstanding => _outstanding.Values.Any(n => n > 0);

        public int TotalOutstanding => _outstanding.Values.Sum();
    }
}
