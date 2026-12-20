using System.Net.Http;
using System.Text;
using System.Text.Json;
using FakeDiscountDetector.Core.Entities;
using FakeDiscountDetector.Core.Interfaces;
using FakeDiscountDetector.Infrastructure.Data;
using FakeDiscountDetector.Infrastructure.Matching;
using Microsoft.Extensions.Configuration;

namespace FakeDiscountDetector.Infrastructure.AI
{
    /// <summary>
    /// Asks Gemini whether two listings are the same product, for the pairs the matcher is unsure
    /// about. Each answer is stored, so a pair of names is only ever asked about once.
    /// </summary>
    public sealed class GeminiMatchJudge : IProductMatchJudge
    {
        private readonly AppDbContext _db;
        private readonly HttpClient _http;
        private readonly string _apiKey;
        private readonly string _apiUrl;
        private readonly MatchingOptions _options;

        public GeminiMatchJudge(AppDbContext db, HttpClient http, IConfiguration configuration, MatchingOptions options)
        {
            _db = db;
            _http = http;
            _options = options;
            _apiKey = configuration["Gemini:ApiKey"] ?? string.Empty;
            var model = configuration["Gemini:Model"] ?? "gemini-3.5-flash-lite";
            _apiUrl = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent";
        }

        public bool IsAvailable => !string.IsNullOrEmpty(_apiKey);

        public async Task<bool?> AreSameProductAsync(Product a, Product b, CancellationToken cancellationToken = default)
        {
            var key = PairKey(a.Name, b.Name);
            var cached = await _db.MatchJudgements.FindAsync(new object[] { key }, cancellationToken);
            if (cached != null) return cached.IsMatch;

            if (string.IsNullOrEmpty(_apiKey)) return null;
            if (!GeminiBudget.TryConsume()) return null; // daily cap reached: treated like a failing call

            var answer = await AskAsync(a.Name, b.Name, cancellationToken);
            if (answer == null) return null;

            _db.MatchJudgements.Add(new MatchJudgement { PairKey = key, IsMatch = answer.Value, CreatedAt = DateTime.UtcNow });
            await _db.SaveChangesAsync(cancellationToken);
            return answer;
        }

        /// <summary>Same key whichever order the names come in, and whatever their case or spacing.</summary>
        public static string PairKey(string nameA, string nameB)
        {
            static string Clean(string s) => string.Join(' ', s.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            var x = Clean(nameA);
            var y = Clean(nameB);
            return string.CompareOrdinal(x, y) <= 0 ? $"{x}\n{y}" : $"{y}\n{x}";
        }

        private async Task<bool?> AskAsync(string nameA, string nameB, CancellationToken cancellationToken)
        {
            var colourRule = _options.ColorMustMatch
                ? "the same colour when both listings state one"
                : "colour does not matter";
            var prompt =
                "Two online shops in Kosovo list these products. Names may be in English or Albanian " +
                "(\"me\" = with, \"i zi\"/\"e zezë\" = black, \"i bardhë\" = white).\n" +
                "Answer YES only if they are the same product a shopper could buy from either shop interchangeably: " +
                $"same brand, same model and generation, same storage and memory, same edition, and {colourRule}. " +
                "A device and an accessory for it are different products. A bundle and the bare product are different products. " +
                "Answer NO otherwise, or if you are not sure.\n" +
                $"Listing A: {nameA}\n" +
                $"Listing B: {nameB}\n" +
                "Reply with exactly one word: YES or NO.";

            var body = new
            {
                contents = new[] { new { parts = new[] { new { text = prompt } } } },
                generationConfig = new
                {
                    temperature = 0.0,
                    maxOutputTokens = 10
                }
            };

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, _apiUrl)
                {
                    Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
                };
                request.Headers.Add("x-goog-api-key", _apiKey);
                using var response = await _http.SendAsync(request, cancellationToken);
                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    Console.WriteLine($"Gemini match judge error: {response.StatusCode}");
                    return null;
                }

                using var doc = JsonDocument.Parse(json);
                var text = doc.RootElement.GetProperty("candidates")[0]
                    .GetProperty("content").GetProperty("parts")[0]
                    .GetProperty("text").GetString()?.Trim().Trim('.', '*', '"').ToUpperInvariant();

                return text switch
                {
                    "YES" => true,
                    "NO" => false,
                    _ => null, // anything else is not an answer; ask again next run
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.WriteLine($"Gemini match judge error: {ex.Message}");
                return null;
            }
        }
    }
}
