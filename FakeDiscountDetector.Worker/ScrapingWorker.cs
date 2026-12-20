using System;
using System.Threading;
using System.Threading.Tasks;
using FakeDiscountDetector.Core.Configurations;
using FakeDiscountDetector.Core.Interfaces;
using FakeDiscountDetector.Infrastructure;
using FakeDiscountDetector.Infrastructure.Data;
using FakeDiscountDetector.Infrastructure.Scraping;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FakeDiscountDetector.Worker
{
    using FakeDiscountDetector.Infrastructure.Messaging;

    public partial class ScrapingWorker(
        ILogger<ScrapingWorker> logger,
        IServiceProvider serviceProvider,
        IMessageQueueService queueService,
        ScrapeTracker tracker,
        IConfiguration configuration) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            logger.LogInformation("ScrapingWorker: Waiting for tasks...");

            // Yield first so host startup (and the other hosted services) isn't blocked,
            // then await the consumer so its failures are observed instead of being lost.
            await Task.Yield();
            try
            {
                logger.LogInformation("Preparing the browser (downloads Chrome on first run)...");
                await GenericConfigurableScraper.PrepareBrowserAsync();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not prepare the browser; each task will retry. On ARM Linux set Scraping:ChromiumPath.");
            }

            await queueService.ConsumeScrapingTasksAsync(async (config) =>
            {
                logger.LogInformation("Received task for {Store} ({Url})", config.Name, config.TargetUrl ?? config.BaseUrl);
                try
                {
                    await ProcessScrapingTask(config, stoppingToken);
                }
                finally
                {
                    tracker.Done(config.Name);
                }
            }, stoppingToken);
        }

        private async Task ProcessScrapingTask(ScraperConfig config, CancellationToken stoppingToken)
        {
            // A hard limit per task: when it runs out the browser is killed, which unblocks any
            // Puppeteer call that would otherwise hang and stall every task queued behind it.
            var timeout = TimeSpan.FromMinutes(configuration.GetValue("Scraping:TaskTimeoutMinutes", 30.0));
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeoutCts.CancelAfter(timeout);
            var ct = timeoutCts.Token;

            using (var scope = serviceProvider.CreateScope())
            {
                var repository = scope.ServiceProvider.GetRequiredService<IProductRepository>();
                var analyzer = scope.ServiceProvider.GetRequiredService<IDiscountAnalyzer>();
                var classifier = scope.ServiceProvider.GetRequiredService<IProductClassifier>();
                var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                // Instantiate the scraper dynamically
                var scraper = new GenericConfigurableScraper(config);

                try
                {
                    // Crawling Logic: If CategorySelector is present and TargetUrl is null, we discover
                    if (!string.IsNullOrEmpty(config.CategorySelector) && string.IsNullOrEmpty(config.TargetUrl))
                    {
                        logger.LogInformation("[{Store}] Discovery mode: Finding categories...", config.Name);
                        var categories = await scraper.DiscoverCategoriesAsync(ct);
                        foreach (var categoryUrl in categories)
                        {
                            // Clone so every config field (including ones added later) reaches the sub-task.
                            var subTaskConfig = config.Clone();
                            subTaskConfig.TargetUrl = categoryUrl;
                            subTaskConfig.CategorySelector = null; // Important: prevent infinite loop
                            tracker.Queued(config.Name);
                            await queueService.PublishScrapingTaskAsync(subTaskConfig);
                        }
                        logger.LogInformation("[{Store}] Discovery complete. Published {Count} sub-tasks.", config.Name, categories.Count);
                        if (categories.Count == 0)
                            logger.LogWarning("[{Store}] Discovery found no categories: the site may have changed.", config.Name);
                        return;
                    }

                    LogStartingScraping(logger, config.Name);
                    var products = await scraper.ScrapeAsync(ct);
                    LogScrapedProducts(logger, products.Count, config.Name);
                    if (timeoutCts.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
                        logger.LogWarning("[{Store}] Task hit its {Minutes}-minute limit; saving the {Count} products scraped so far.",
                            config.Name, timeout.TotalMinutes, products.Count);
                    else if (stoppingToken.IsCancellationRequested)
                        return; // shutting down

                    for (int i = 0; i < products.Count; i++)
                    {
                        var product = products[i];
                        logger.LogDebug("Processing product {Index}/{Total}: {Name}", i + 1, products.Count, product.Name);
                        try
                        {

                            var existingProduct = await repository.GetProductByUrlAsync(product.Url);
                            if (existingProduct == null)
                            {
                                logger.LogDebug("Product not found in DB. Predicting category...");
                                product.Category = await classifier.PredictCategoryAsync(product);

                                logger.LogDebug("Adding new product to DB...");
                                await repository.AddProductAsync(product);
                                LogAddedNewProduct(logger, product.Name, product.Category);
                            }
                            else
                            {
                                logger.LogDebug("Product exists (ID: {Id}). Processing price history...", existingProduct.Id);

                                bool changed = false;

                                // Check for reclassification need
                                if (string.IsNullOrEmpty(existingProduct.Category) || existingProduct.Category == "Uncategorized")
                                {
                                    logger.LogInformation("Product category is '{Category}'. Re-classifying...", existingProduct.Category ?? "null");
                                    existingProduct.Category = await classifier.PredictCategoryAsync(product);
                                    changed = true;
                                    logger.LogInformation("Product updated with new category: {Category}", existingProduct.Category);
                                }

                                // Stores move and rename their images, so the link saved when the product was
                                // first seen goes stale. Keep the one from the latest scrape.
                                if (IsUsableImageUrl(product.ImageUrl) && product.ImageUrl != existingProduct.ImageUrl)
                                {
                                    existingProduct.ImageUrl = product.ImageUrl;
                                    changed = true;
                                }

                                if (changed) await repository.UpdateProductAsync(existingProduct);

                                var latestPrice = product.PriceHistory.FirstOrDefault();
                                var previous = existingProduct.PriceHistory.OrderByDescending(p => p.Timestamp).FirstOrDefault();
                                // Scrapes run every 3h; only store an unchanged price once a day so history doesn't balloon.
                                bool unchanged = previous != null && latestPrice != null
                                    && previous.Price == latestPrice.Price
                                    && previous.OriginalPrice == latestPrice.OriginalPrice
                                    && latestPrice.Timestamp - previous.Timestamp < TimeSpan.FromHours(24);
                                if (unchanged)
                                {
                                    logger.LogDebug("Price unchanged for {Name}; skipping record.", product.Name);
                                }
                                else if (latestPrice != null)
                                {
                                    latestPrice.ProductId = existingProduct.Id;

                                    logger.LogDebug("Adding price record to DB...");
                                    await repository.AddPriceRecordAsync(latestPrice);
                                    logger.LogDebug("Price record added.");

                                    var isFake = analyzer.IsFakeDiscount(existingProduct, latestPrice.Price, latestPrice.OriginalPrice);
                                    if (isFake)
                                    {
                                        LogPotentialFakeDiscount(logger, product.Name, latestPrice.Price, latestPrice.OriginalPrice);
                                    }
                                    else
                                    {
                                        LogPriceUpdate(logger, product.Name, latestPrice.Price);
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            // One bad product must not abort the rest of the store's batch.
                            logger.LogError(ex, "Failed to save product {Name} ({Url})", product.Name, product.Url);
                            dbContext.ChangeTracker.Clear();
                        }
                        logger.LogDebug("Finished processing product {Index}", i + 1);
                    }

                    if (products.Count > 0)
                        await repository.SetSettingAsync(HealthKeys.LastScrapeOk(config.Name), DateTime.UtcNow.ToString("O"));
                    logger.LogInformation("[{Store}] Scraping task completely finished.", config.Name);
                }
                catch (Exception ex) when (stoppingToken.IsCancellationRequested)
                {
                    logger.LogInformation("[{Store}] Task stopped for shutdown ({Error}).", config.Name, ex.GetType().Name);
                }
                catch (Exception ex) when (timeoutCts.IsCancellationRequested)
                {
                    logger.LogWarning("[{Store}] Task hit its {Minutes}-minute limit and was stopped ({Error}).",
                        config.Name, timeout.TotalMinutes, ex.GetType().Name);
                }
                catch (Exception ex)
                {
                    LogErrorScraping(logger, config.Name, ex);
                }
            }
        }

        /// <summary>A real image link: not empty, not an inline placeholder, not a brand-logo swatch.</summary>
        internal static bool IsUsableImageUrl(string? url) =>
            !string.IsNullOrWhiteSpace(url)
            && url.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            && !url.Contains("/feature_variant/", StringComparison.OrdinalIgnoreCase);

        [LoggerMessage(Level = LogLevel.Information, Message = "Worker running at: {time}")]
        static partial void LogWorkerRunning(ILogger logger, DateTimeOffset time);

        [LoggerMessage(Level = LogLevel.Information, Message = "Starting scraping with {ScraperName}...")]
        static partial void LogStartingScraping(ILogger logger, string scraperName);

        [LoggerMessage(Level = LogLevel.Information, Message = "{ScraperName} scraped {Count} products.")]
        static partial void LogScrapedProducts(ILogger logger, int count, string scraperName);

        [LoggerMessage(Level = LogLevel.Debug, Message = "Added new product: {Name} [{Category}]")]
        static partial void LogAddedNewProduct(ILogger logger, string name, string category);

        [LoggerMessage(Level = LogLevel.Warning, Message = "POTENTIAL FAKE DISCOUNT DETECTED: {Name}. Price: {Price}, Claimed Original: {OriginalPrice}")]
        static partial void LogPotentialFakeDiscount(ILogger logger, string name, decimal price, decimal? originalPrice);

        [LoggerMessage(Level = LogLevel.Debug, Message = "Updated price for {Name}. New Price: {Price}")]
        static partial void LogPriceUpdate(ILogger logger, string name, decimal price);

        [LoggerMessage(Level = LogLevel.Error, Message = "Error during scraping cycle for {ScraperName}.")]
        static partial void LogErrorScraping(ILogger logger, string scraperName, Exception ex);
    }
}
