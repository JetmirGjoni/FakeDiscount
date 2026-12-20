using System.Globalization;
using FakeDiscountDetector.Core.Interfaces;
using FakeDiscountDetector.Infrastructure;
using FakeDiscountDetector.Infrastructure.Data;
using FakeDiscountDetector.Infrastructure.Services;
using FakeDiscountDetector.Infrastructure.AI;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Under systemd: start-up/stop notifications (Type=notify) and journald-friendly logs. No-op otherwise.
builder.Host.UseSystemd();
AppPaths.Configure(builder.Configuration);
GeminiBudget.MaxRequestsPerDay = builder.Configuration.GetValue("Gemini:MaxRequestsPerDay", 5000);

// Behind nginx/Caddy on the VM: trust the proxy's X-Forwarded-* headers (from the local machine only).
builder.Services.Configure<ForwardedHeadersOptions>(o =>
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);

builder.Services.AddControllersWithViews();

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("DefaultConnection")
                      ?? $"Data Source={Path.Combine(AppPaths.DataDir, "fakediscount.db")}"));

builder.Services.AddScoped<IProductRepository, ProductRepository>();
builder.Services.AddScoped<IDiscountAnalyzer, DiscountAnalyzer>();
builder.Services.AddScoped<IPricePredictor, SimplePricePredictor>();
builder.Services.AddSingleton(FakeDiscountDetector.Infrastructure.Matching.MatchingOptions.From(builder.Configuration));
builder.Services.AddSingleton<IProductMatcher, FakeDiscountDetector.Infrastructure.Matching.ProductMatcher>();
builder.Services.AddScoped<ITextEmbeddingService, GeminiEmbeddingService>();
builder.Services.AddScoped<IProductMatchJudge, GeminiMatchJudge>();


builder.Services.AddHttpClient();
builder.Services.AddScoped<MLProductClassifier>();
builder.Services.AddScoped<GeminiFallbackService>();
builder.Services.AddScoped<ITrainingService, MLTrainingService>();
builder.Services.AddScoped<IProductClassifier, HybridClassifier>();

var app = builder.Build();

app.UseForwardedHeaders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

// app.UseHttpsRedirection();
app.UseStaticFiles();

app.UseRouting();

app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

// Liveness for monitoring (uptime checks, the VM's own scripts): 200 when the database answers
// and the Worker wrote a heartbeat recently, 503 otherwise. Also lists each store's last good scrape.
app.MapGet("/health", async (AppDbContext db, IConfiguration config) =>
{
    var maxHeartbeatAge = TimeSpan.FromMinutes(config.GetValue("Health:MaxHeartbeatMinutes", 15.0));
    var staleAfter = TimeSpan.FromHours(config.GetValue("Maintenance:StaleStoreHours", 24.0));
    var now = DateTime.UtcNow;
    static DateTime? Parse(string? v) =>
        DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : null;

    try
    {
        var settings = await db.AppSettings.AsNoTracking()
            .Where(s => s.Key.StartsWith("Health:"))
            .ToDictionaryAsync(s => s.Key, s => s.Value);

        var heartbeat = Parse(settings.GetValueOrDefault(HealthKeys.WorkerHeartbeat));
        var workerOk = heartbeat != null && now - heartbeat.Value < maxHeartbeatAge;
        var stores = settings
            .Where(kv => kv.Key.StartsWith(HealthKeys.LastScrapeOkPrefix))
            .Select(kv => new
            {
                store = kv.Key[HealthKeys.LastScrapeOkPrefix.Length..],
                lastScrapeOk = Parse(kv.Value),
                stale = Parse(kv.Value) is not DateTime t || now - t > staleAfter,
            })
            .OrderBy(s => s.store)
            .ToList();

        var body = new
        {
            status = workerOk ? "ok" : "worker-down",
            workerHeartbeat = heartbeat,
            lastMaintenance = Parse(settings.GetValueOrDefault(HealthKeys.LastMaintenance)),
            products = await db.Products.CountAsync(),
            stores,
        };
        return Results.Json(body, statusCode: workerOk ? 200 : 503);
    }
    catch (Exception ex)
    {
        return Results.Json(new { status = "db-error", error = ex.Message }, statusCode: 503);
    }
});

// Ensure DB is created
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    db.EnsureMatchingTables();
    db.ConfigureSqlite();

    // Train the category model when the training data changed since it was last written.
    // (The Worker also does this daily, so a long-running VM keeps the model current.)
    if (scope.ServiceProvider.GetRequiredService<ITrainingService>() is MLTrainingService trainingService
        && trainingService.NeedsRetraining())
    {
        var count = await trainingService.RetrainFromCsvAsync();
        if (count > 0) Console.WriteLine($"ML model trained on {count} examples -> {trainingService.ModelPath}");
    }
}

app.Run();
