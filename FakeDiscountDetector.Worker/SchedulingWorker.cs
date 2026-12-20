using System.Diagnostics;
using System.Text.Json;
using FakeDiscountDetector.Core.Configurations;
using FakeDiscountDetector.Core.Interfaces;
using FakeDiscountDetector.Infrastructure;

namespace FakeDiscountDetector.Worker
{
    /// <summary>
    /// Queues every store, waits for the round to finish, then waits Scraping:IntervalHours before
    /// the next round. The interval is measured from the end of a round, not the start, so a long
    /// round can never pile up a backlog. A store whose tasks are somehow still outstanding is skipped.
    /// </summary>
    public class SchedulingWorker(
        ILogger<SchedulingWorker> logger,
        IMessageQueueService queueService,
        ScrapeTracker tracker,
        IConfiguration configuration) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var interval = TimeSpan.FromHours(configuration.GetValue("Scraping:IntervalHours", 3.0));
            var maxRound = TimeSpan.FromHours(configuration.GetValue("Scraping:MaxRoundHours", 24.0));

            while (!stoppingToken.IsCancellationRequested)
            {
                var round = Stopwatch.StartNew();
                var queued = await QueueRoundAsync(stoppingToken);

                if (queued > 0)
                {
                    // Wait for every task of this round (including discovered category sub-tasks).
                    while (tracker.AnyOutstanding && round.Elapsed < maxRound)
                        await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);

                    if (tracker.AnyOutstanding)
                        logger.LogWarning("Scraping round still has {Count} tasks after {Hours:F1} h; starting the interval anyway (busy stores will be skipped).",
                            tracker.TotalOutstanding, round.Elapsed.TotalHours);
                    else
                        logger.LogInformation("Scraping round finished in {Duration}.", round.Elapsed.ToString(@"hh\:mm\:ss"));
                }

                logger.LogInformation("Next scraping round in {Hours} h.", interval.TotalHours);
                await Task.Delay(interval, stoppingToken);
            }
        }

        private async Task<int> QueueRoundAsync(CancellationToken stoppingToken)
        {
            // A scrapers_test.json next to the store list overrides it (handy for one-store runs).
            var path = Path.Combine(Path.GetDirectoryName(AppPaths.ScrapersFile)!, "scrapers_test.json");
            if (!File.Exists(path)) path = AppPaths.ScrapersFile;

            if (!File.Exists(path))
            {
                logger.LogError("Store list not found at {Path}. Set Paths:ScrapersFile.", path);
                return 0;
            }

            List<ScraperConfig>? configs;
            try
            {
                configs = JsonSerializer.Deserialize<List<ScraperConfig>>(await File.ReadAllTextAsync(path, stoppingToken));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not read store list {Path}", path);
                return 0;
            }

            int queued = 0;
            logger.LogInformation("Starting scraping round from {Path}.", path);
            foreach (var config in configs ?? new())
            {
                var outstanding = tracker.Outstanding(config.Name);
                if (outstanding > 0)
                {
                    logger.LogWarning("Skipping {Store}: {Count} tasks from its last round are still outstanding.", config.Name, outstanding);
                    continue;
                }

                tracker.Queued(config.Name);
                await queueService.PublishScrapingTaskAsync(config);
                queued++;
            }
            return queued;
        }
    }
}
