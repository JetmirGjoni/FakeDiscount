using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FakeDiscountDetector.Core.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FakeDiscountDetector.Worker
{
    public class ProductMatchingWorker : BackgroundService
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<ProductMatchingWorker> _logger;

        public ProductMatchingWorker(IServiceProvider serviceProvider, ILogger<ProductMatchingWorker> logger)
        {
            _serviceProvider = serviceProvider;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogInformation("ProductMatchingWorker running at: {time}", DateTimeOffset.Now);

                using (var scope = _serviceProvider.CreateScope())
                {
                    var repository = scope.ServiceProvider.GetRequiredService<IProductRepository>();
                    var matcher = scope.ServiceProvider.GetRequiredService<IProductMatcher>();

                    var ungroupedProducts = await repository.GetUngroupedProductsAsync();
                    var allProducts = await repository.GetAllProductsAsync();

                    // group id -> stores already in it, so a group holds at most one listing per store
                    var groups = allProducts
                        .Where(p => p.GroupId != null)
                        .GroupBy(p => p.GroupId!.Value)
                        .ToDictionary(g => g.Key, g => g.ToList());

                    int matched = 0;
                    foreach (var product in ungroupedProducts)
                    {
                        if (stoppingToken.IsCancellationRequested) break;

                        Guid? matchGroup = null;
                        foreach (var (groupId, members) in groups)
                        {
                            if (members.Any(m => m.StoreName == product.StoreName)) continue;
                            if (members.Any(m => matcher.AreMatch(product, m)))
                            {
                                matchGroup = groupId;
                                break;
                            }
                        }

                        if (matchGroup != null)
                        {
                            product.GroupId = matchGroup;
                            matched++;
                        }
                        else
                        {
                            product.GroupId = Guid.NewGuid();
                        }

                        if (!groups.TryGetValue(product.GroupId.Value, out var list))
                            groups[product.GroupId.Value] = list = new List<FakeDiscountDetector.Core.Entities.Product>();
                        list.Add(product);

                        await repository.UpdateProductAsync(product);
                    }

                    _logger.LogInformation("ProductMatchingWorker: grouped {Count} products, {Matched} matched across stores.",
                        ungroupedProducts.Count, matched);
                }

                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken); // Run every 5 minutes
            }
        }
    }
}
