using FakeDiscountDetector.Core.Interfaces;
using FakeDiscountDetector.Infrastructure;
using FakeDiscountDetector.Infrastructure.Data;
using FakeDiscountDetector.Infrastructure.Scraping;
using FakeDiscountDetector.Infrastructure.Services;
using FakeDiscountDetector.Infrastructure.AI;
using FakeDiscountDetector.Infrastructure.Messaging;
using FakeDiscountDetector.Worker;
using Microsoft.EntityFrameworkCore;

var host = Host.CreateDefaultBuilder(args)
    // Under systemd: start-up/stop notifications (Type=notify) and journald-friendly log lines.
    // Does nothing when run any other way.
    .UseSystemd()
    .ConfigureServices((hostContext, services) =>
    {
        var configuration = hostContext.Configuration;
        AppPaths.Configure(configuration);
        GeminiBudget.MaxRequestsPerDay = configuration.GetValue("Gemini:MaxRequestsPerDay", 5000);
        GenericConfigurableScraper.BrowserExecutablePath = configuration["Scraping:ChromiumPath"];
        GenericConfigurableScraper.BrowserDownloadDir = Path.Combine(AppPaths.DataDir, "chromium");
        GenericConfigurableScraper.LogBrowserConsole = configuration.GetValue("Scraping:LogBrowserConsole", false);

        var connectionString = configuration.GetConnectionString("DefaultConnection")
                               ?? $"Data Source={Path.Combine(AppPaths.DataDir, "fakediscount.db")}";

        services.AddDbContext<AppDbContext>(options =>
            options.UseSqlite(connectionString));

        if (args.Contains("--use-rabbitmq"))
        {
            Console.WriteLine("Running with RabbitMQ");
            services.AddSingleton<FakeDiscountDetector.Infrastructure.Messaging.RabbitMQService>();
            services.AddSingleton<IMessageQueueService>(sp => sp.GetRequiredService<FakeDiscountDetector.Infrastructure.Messaging.RabbitMQService>());
        }
        else
        {
            Console.WriteLine("Running in LOCAL MODE (In-Memory Queue)");
            services.AddSingleton<IMessageQueueService, InMemoryMessageQueueService>();
        }

        // A cancelled scrape gets up to 45 s to close its browser cleanly; wait for that on shutdown.
        services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(60));

        services.AddSingleton<ScrapeTracker>();
        services.AddScoped<IProductRepository, ProductRepository>();
        services.AddScoped<IDiscountAnalyzer, DiscountAnalyzer>();
        services.AddSingleton(FakeDiscountDetector.Infrastructure.Matching.MatchingOptions.From(configuration));
        services.AddSingleton<IProductMatcher, FakeDiscountDetector.Infrastructure.Matching.ProductMatcher>();
        services.AddScoped<ITextEmbeddingService, GeminiEmbeddingService>();
        services.AddScoped<IProductMatchJudge, GeminiMatchJudge>();

        // AI Services
        services.AddHttpClient();
        services.AddScoped<MLProductClassifier>();
        services.AddScoped<GeminiFallbackService>();
        services.AddScoped<ITrainingService, MLTrainingService>();
        services.AddScoped<IProductClassifier, HybridClassifier>();

        services.AddHostedService<ScrapingWorker>();
        services.AddHostedService<SchedulingWorker>();  // Publisher
        services.AddHostedService<ProductMatchingWorker>();
        services.AddHostedService<MaintenanceWorker>();
    })
    .Build();

// Ensure DB is created
using (var scope = host.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    db.EnsureMatchingTables();
    db.ConfigureSqlite();
}

await host.RunAsync();
