namespace FakeDiscountDetector.Infrastructure
{
    /// <summary>AppSettings keys the Worker writes and the Web app's /health endpoint reads.</summary>
    public static class HealthKeys
    {
        /// <summary>Written by the Worker every few minutes while it is running.</summary>
        public const string WorkerHeartbeat = "Health:WorkerHeartbeat";

        /// <summary>When the last daily maintenance (backup, checkpoint, retrain) ran.</summary>
        public const string LastMaintenance = "Health:LastMaintenance";

        /// <summary>Prefix of the per-store "last scrape that returned products" timestamps.</summary>
        public const string LastScrapeOkPrefix = "Health:LastScrapeOk:";

        public static string LastScrapeOk(string store) => LastScrapeOkPrefix + store;
    }
}
