using FakeDiscountDetector.Core.Interfaces;
using FakeDiscountDetector.Core.Entities;
using FakeDiscountDetector.Infrastructure.Data;
using FakeDiscountDetector.Infrastructure.Services;
using FakeDiscountDetector.Infrastructure.AI;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);


builder.Services.AddControllersWithViews();

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("DefaultConnection") ?? "Data Source=fakediscount.db"));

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

// Ensure DB is created
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    db.EnsureMatchingTables();
    db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");


    // trajnimi modelit 
    var trainingService = scope.ServiceProvider.GetRequiredService<ITrainingService>() as MLTrainingService;
    var csvPath = MLTrainingService.DefaultCsvPath;
    // Retrain only when the training data changed since the model was last written.
    if (trainingService != null && File.Exists(csvPath) &&
        (!File.Exists(trainingService.ModelPath) ||
         File.GetLastWriteTimeUtc(csvPath) > File.GetLastWriteTimeUtc(trainingService.ModelPath)))
    {
        var entries = await trainingService.LoadFromCsvAsync(csvPath);
        if (entries.Any())
        {
            Console.WriteLine($"Loading {entries.Count()} training examples from CSV...");
            // Convert ProductEntry to Product for training
            var products = entries.Select(e => new Product
            {
                Name = e.Name,
                StoreName = e.StoreName,
                Category = e.Category,
                PriceHistory = new List<PriceRecord>
                {
                    new PriceRecord { Price = (decimal)e.Price, Timestamp = DateTime.Now }
                }
            });
            await trainingService.TrainModelAsync(products);
            Console.WriteLine("ML model trained successfully!");
        }
    }
}

app.Run();
