using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using FakeDiscountDetector.Core.Entities;
using FakeDiscountDetector.Core.Interfaces;
using FakeDiscountDetector.Infrastructure.Data;
using FakeDiscountDetector.Infrastructure.Matching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace FakeDiscountDetector.Infrastructure.AI
{
    /// <summary>
    /// Embeds standardised product names with Gemini and keeps every vector in the database, so
    /// each distinct name is sent to the API once. Without an API key it embeds nothing.
    /// </summary>
    public sealed class GeminiEmbeddingService : ITextEmbeddingService
    {
        private const int BatchSize = 100; // batchEmbedContents accepts up to 100 texts per call
        private const int MaxRateLimitWaitsPerBatch = 3;

        private readonly AppDbContext _db;
        private readonly HttpClient _http;
        private readonly string _apiKey;
        private readonly MatchingOptions _options;

        public GeminiEmbeddingService(AppDbContext db, HttpClient http, IConfiguration configuration, MatchingOptions options)
        {
            _db = db;
            _http = http;
            _apiKey = configuration["Gemini:ApiKey"] ?? string.Empty;
            _options = options;
        }

        private string ModelTag => $"{_options.EmbeddingModel}/{_options.EmbeddingDimensions}";

        public async Task<IReadOnlyDictionary<string, float[]>> GetEmbeddingsAsync(IReadOnlyCollection<string> texts, CancellationToken cancellationToken = default)
        {
            var wanted = texts.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().ToList();
            var result = new Dictionary<string, float[]>();
            if (wanted.Count == 0) return result;

            var cached = await _db.NameEmbeddings.AsNoTracking()
                .Where(e => e.Model == ModelTag)
                .ToListAsync(cancellationToken);
            var wantedSet = wanted.ToHashSet();
            foreach (var e in cached.Where(e => wantedSet.Contains(e.Text)))
                result[e.Text] = FromBytes(e.Vector);

            if (string.IsNullOrEmpty(_apiKey)) return result;

            var missing = wanted.Where(t => !result.ContainsKey(t)).ToList();
            foreach (var batch in missing.Chunk(BatchSize))
            {
                if (cancellationToken.IsCancellationRequested) break;

                float[][]? vectors = null;
                for (int attempt = 0; attempt <= MaxRateLimitWaitsPerBatch; attempt++)
                {
                    var (v, rateLimited) = await EmbedBatchAsync(batch, cancellationToken);
                    vectors = v;
                    if (!rateLimited) break;
                    // The free tier allows about 100 texts a minute: wait it out rather than
                    // leave names unembedded, since grouped products are never revisited.
                    Console.WriteLine($"Gemini embedding rate limit: waiting a minute ({result.Count}/{wanted.Count} names embedded).");
                    await Task.Delay(TimeSpan.FromSeconds(61), cancellationToken);
                }
                if (vectors == null) break; // failing: try the rest next run

                for (int i = 0; i < batch.Length; i++)
                {
                    result[batch[i]] = vectors[i];
                    var bytes = ToBytes(vectors[i]);
                    var row = await _db.NameEmbeddings.FindAsync(new object[] { batch[i] }, cancellationToken);
                    if (row == null) _db.NameEmbeddings.Add(new NameEmbedding { Text = batch[i], Model = ModelTag, Vector = bytes });
                    else { row.Model = ModelTag; row.Vector = bytes; }
                }
                await _db.SaveChangesAsync(cancellationToken);
            }

            return result;
        }

        private async Task<(float[][]? Vectors, bool RateLimited)> EmbedBatchAsync(string[] texts, CancellationToken cancellationToken)
        {
            if (!GeminiBudget.TryConsume()) return (null, false); // daily cap reached: try again tomorrow
            var model = _options.EmbeddingModel;
            var url = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:batchEmbedContents";
            var body = new
            {
                requests = texts.Select(t => new
                {
                    model = $"models/{model}",
                    content = new { parts = new[] { new { text = t } } },
                    taskType = "SEMANTIC_SIMILARITY",
                    outputDimensionality = _options.EmbeddingDimensions,
                })
            };

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
                };
                request.Headers.Add("x-goog-api-key", _apiKey);
                using var response = await _http.SendAsync(request, cancellationToken);
                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                    return (null, true);
                if (!response.IsSuccessStatusCode)
                {
                    Console.WriteLine($"Gemini embedding error: {response.StatusCode} {Truncate(json)}");
                    return (null, false);
                }

                using var doc = JsonDocument.Parse(json);
                var embeddings = doc.RootElement.GetProperty("embeddings");
                if (embeddings.GetArrayLength() != texts.Length) return (null, false);
                return (embeddings.EnumerateArray()
                    .Select(e => e.GetProperty("values").EnumerateArray().Select(v => v.GetSingle()).ToArray())
                    .ToArray(), false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.WriteLine($"Gemini embedding error: {ex.Message}");
                return (null, false);
            }
        }

        private static byte[] ToBytes(float[] v) => MemoryMarshal.AsBytes(v.AsSpan()).ToArray();
        private static float[] FromBytes(byte[] b) => MemoryMarshal.Cast<byte, float>(b).ToArray();
        private static string Truncate(string s) => s.Length > 300 ? s[..300] + "..." : s;
    }
}
