using System.Globalization;
using FakeDiscountDetector.Core.Interfaces;
using FakeDiscountDetector.Infrastructure;
using FakeDiscountDetector.Infrastructure.AI;
using FakeDiscountDetector.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace FakeDiscountDetector.Worker
{
    /// <summary>
    /// Keeps the Worker healthy over months of running:
    /// every 5 minutes it writes a heartbeat (read by the web app's /health endpoint);
    /// once a day it backs up the database, truncates the WAL, retrains the category model when
    /// new training examples arrived, and warns about stores that have stopped returning products.
    /// </summary>
    public class MaintenanceWorker(
        ILogger<MaintenanceWorker> logger,
        IServiceProvider serviceProvider,
        IConfiguration configuration) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var dailyEvery = TimeSpan.FromHours(configuration.GetValue("Maintenance:IntervalHours", 24.0));

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = serviceProvider.CreateScope();
                    var repository = scope.ServiceProvider.GetRequiredService<IProductRepository>();
                    await repository.SetSettingAsync(HealthKeys.WorkerHeartbeat, DateTime.UtcNow.ToString("O"));

                    var last = ParseTime(await repository.GetSettingAsync(HealthKeys.LastMaintenance));
                    if (last == null || DateTime.UtcNow - last.Value >= dailyEvery)
                    {
                        await RunDailyAsync(scope.ServiceProvider, stoppingToken);
                        await repository.SetSettingAsync(HealthKeys.LastMaintenance, DateTime.UtcNow.ToString("O"));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Maintenance run failed");
                }

                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
            }
        }

        private async Task RunDailyAsync(IServiceProvider services, CancellationToken ct)
        {
            var db = services.GetRequiredService<AppDbContext>();

            // 1. Backup (a compacted copy), keeping the newest few.
            var keep = configuration.GetValue("Maintenance:BackupsToKeep", 7);
            if (keep > 0)
            {
                Directory.CreateDirectory(AppPaths.BackupDir);
                var target = Path.Combine(AppPaths.BackupDir, $"fakediscount-{DateTime.UtcNow:yyyyMMdd-HHmm}.db");
                db.BackupTo(target);
                logger.LogInformation("Database backed up to {Path} ({Size:N0} bytes).", target, new FileInfo(target).Length);

                foreach (var old in new DirectoryInfo(AppPaths.BackupDir).GetFiles("fakediscount-*.db")
                             .OrderByDescending(f => f.Name).Skip(keep))
                {
                    old.Delete();
                    logger.LogInformation("Deleted old backup {Name}.", old.Name);
                }
            }

            // 2. Fold the WAL into the database and refresh statistics.
            db.RunMaintenance();

            // 3. Retrain the category model if Gemini added training examples since the last one.
            var training = services.GetRequiredService<ITrainingService>() as MLTrainingService;
            if (training != null && training.NeedsRetraining())
            {
                logger.LogInformation("Training data changed: retraining the category model...");
                var count = await Task.Run(training.RetrainFromCsvAsync, ct);
                logger.LogInformation("Category model retrained on {Count} examples and saved to {Path}.", count, training.ModelPath);
            }

            // 4. Warn about stores that have stopped returning products (site redesign, block, ...).
            var staleAfter = TimeSpan.FromHours(configuration.GetValue("Maintenance:StaleStoreHours", 24.0));
            var lastOk = await db.AppSettings.AsNoTracking()
                .Where(s => s.Key.StartsWith(HealthKeys.LastScrapeOkPrefix))
                .ToListAsync(ct);
            foreach (var s in lastOk)
            {
                var when = ParseTime(s.Value);
                if (when != null && DateTime.UtcNow - when.Value > staleAfter)
                    logger.LogWarning("Store {Store} has returned no products since {When:u}. Its scraper may need fixing.",
                        s.Key[HealthKeys.LastScrapeOkPrefix.Length..], when.Value);
            }
        }

        private static DateTime? ParseTime(string? value) =>
            DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : null;
    }
}
