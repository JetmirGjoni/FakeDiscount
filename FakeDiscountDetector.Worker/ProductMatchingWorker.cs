using FakeDiscountDetector.Core.Entities;
using FakeDiscountDetector.Core.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FakeDiscountDetector.Worker
{
    /// <summary>
    /// Every 5 minutes, puts each ungrouped product into the group of the same product at other
    /// stores, or into a new group. A group holds at most one listing per store.
    /// </summary>
    public class ProductMatchingWorker : BackgroundService
    {
        /// <summary>
        /// Bump when the matching rules change: on the next run every product is regrouped, because
        /// the worker otherwise never revisits products it has already grouped.
        /// </summary>
        public const string MatcherVersion = "2";
        private const string MatcherVersionKey = "ProductMatcherVersion";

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
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "ProductMatchingWorker run failed");
                }

                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
            }
        }

        private async Task RunOnceAsync(CancellationToken ct)
        {
            using var scope = _serviceProvider.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IProductRepository>();
            var matcher = scope.ServiceProvider.GetRequiredService<IProductMatcher>();
            var embeddings = scope.ServiceProvider.GetRequiredService<ITextEmbeddingService>();
            var judge = scope.ServiceProvider.GetRequiredService<IProductMatchJudge>();
            var options = scope.ServiceProvider.GetRequiredService<FakeDiscountDetector.Infrastructure.Matching.MatchingOptions>();

            if (await repository.GetSettingAsync(MatcherVersionKey) != MatcherVersion)
            {
                _logger.LogInformation("Matching rules changed (version {Version}): regrouping every product.", MatcherVersion);
                await repository.ResetAllGroupsAsync();
                await repository.SetSettingAsync(MatcherVersionKey, MatcherVersion);
            }

            // Cheap check first: most runs have nothing to do, and loading every product is not free.
            if (!await repository.AnyUngroupedAsync()) return;

            var all = await repository.GetAllProductsForMatchingAsync();
            var ungrouped = all.Where(p => p.GroupId == null).ToList();
            if (ungrouped.Count == 0) return;

            // Only products with the same model/storage key can match, so groups are filed by key.
            var groups = new Dictionary<Guid, List<Product>>();
            var groupsByKey = new Dictionary<string, List<Guid>>();
            foreach (var p in all.Where(p => p.GroupId != null))
                AddToGroup(p, p.GroupId!.Value);

            // One embedding per distinct standardised name; cached in the database between runs.
            var texts = all.Select(matcher.GetEmbeddingText).Distinct().ToList();
            var vectors = await embeddings.GetEmbeddingsAsync(texts, ct);
            float[]? VectorOf(Product p) => vectors.TryGetValue(matcher.GetEmbeddingText(p), out var v) ? v : null;
            _logger.LogInformation("ProductMatchingWorker: {Count} ungrouped products, embeddings for {Embedded}/{Texts} names.",
                ungrouped.Count, vectors.Count, texts.Count);

            int matchedByRules = 0, matchedByJudge = 0, judgeCalls = 0, pending = 0, processed = 0;
            bool judgeWorking = judge.IsAvailable;
            foreach (var product in ungrouped)
            {
                if (ct.IsCancellationRequested) break;

                var key = matcher.GetMatchKey(product);
                var sure = new List<(Guid Group, double Score)>();
                var unsure = new List<(Guid Group, Product Member, double Score)>();

                if (groupsByKey.TryGetValue(key, out var candidates))
                {
                    foreach (var groupId in candidates)
                    {
                        var members = groups[groupId];
                        if (members.Any(m => m.StoreName == product.StoreName)) continue;

                        // The group's closest member speaks for it.
                        MatchResult best = default;
                        Product? bestMember = null;
                        foreach (var m in members)
                        {
                            var r = matcher.Evaluate(product, m, VectorOf(product), VectorOf(m));
                            if (r.Outcome > best.Outcome || (r.Outcome == best.Outcome && r.Score > best.Score))
                            {
                                best = r;
                                bestMember = m;
                            }
                        }

                        if (best.Outcome == MatchOutcome.Match) sure.Add((groupId, best.Score));
                        else if (best.Outcome == MatchOutcome.Uncertain) unsure.Add((groupId, bestMember!, best.Score));
                    }
                }

                Guid? chosen = sure.Count > 0 ? sure.MaxBy(s => s.Score).Group : null;
                if (chosen != null) matchedByRules++;

                if (chosen == null)
                {
                    var toAsk = unsure.OrderByDescending(u => u.Score).Take(options.JudgeCandidatesPerProduct).ToList();
                    int answered = 0;
                    foreach (var (groupId, member, _) in toAsk)
                    {
                        if (!judgeWorking || judgeCalls >= options.MaxJudgeCallsPerRun) break;
                        judgeCalls++;
                        var same = await judge.AreSameProductAsync(product, member, ct);
                        if (same == null) { judgeWorking = false; break; } // failing (rate limit?): stop for this run
                        answered++;
                        if (same == true)
                        {
                            chosen = groupId;
                            matchedByJudge++;
                            break;
                        }
                    }

                    // Close candidates the judge could not rule on this run (budget used up or calls
                    // failing): leave the product ungrouped so the next run can still put it with them.
                    // Without an API key at all there is no judge to wait for, so it gets its own group.
                    if (chosen == null && answered < toAsk.Count && judge.IsAvailable)
                    {
                        pending++;
                        continue;
                    }
                }

                var assigned = chosen ?? Guid.NewGuid();
                product.GroupId = assigned;
                AddToGroup(product, assigned);

                if (++processed % 200 == 0) await repository.SaveChangesAsync();
            }

            await repository.SaveChangesAsync();
            _logger.LogInformation(
                "ProductMatchingWorker: matched {Rules} by rules/meaning, {Judge} by Gemini ({Calls} checks), {Pending} waiting for a check.",
                matchedByRules, matchedByJudge, judgeCalls, pending);

            void AddToGroup(Product p, Guid groupId)
            {
                if (!groups.TryGetValue(groupId, out var list))
                {
                    groups[groupId] = list = new List<Product>();
                    var k = matcher.GetMatchKey(p);
                    if (!groupsByKey.TryGetValue(k, out var ids)) groupsByKey[k] = ids = new List<Guid>();
                    ids.Add(groupId);
                }
                list.Add(p);
            }
        }
    }
}
