using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FakeDiscountDetector.Core.Entities;
using FakeDiscountDetector.Core.Interfaces;
using Microsoft.Extensions.Configuration;

namespace FakeDiscountDetector.Infrastructure.AI
{
    public class GeminiFallbackService : IProductClassifier
    {
        private readonly string _apiKey;
        private readonly HttpClient _httpClient;
        private readonly string _apiUrl;

        // Sentinel returned whenever Gemini could not produce a usable category.
        public const string Unknown = "Unknown";

        private static readonly string[] Categories = ProductCategories.All;

        public GeminiFallbackService(IConfiguration configuration, HttpClient httpClient)
        {
            _apiKey = configuration["Gemini:ApiKey"] ?? string.Empty;
            var model = configuration["Gemini:Model"] ?? "gemini-2.5-flash";
            _apiUrl = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent";
            _httpClient = httpClient;
        }

        public async Task<string> PredictCategoryAsync(Product product)
        {
            if (string.IsNullOrEmpty(_apiKey)) return Unknown;

            var prompt = $"Classify the following product into a single category. Return ONLY the category name from the following list: {string.Join(", ", Categories)}.\n\n" +
                         $"Product: {product.Name}\n" +
                         $"Store: {product.StoreName}\n" +
                         $"Price: {product.PriceHistory.OrderByDescending(p => p.Timestamp).FirstOrDefault()?.Price}";

            var requestBody = new
            {
                contents = new[]
                {
                    new
                    {
                        parts = new[]
                        {
                            new { text = prompt }
                        }
                    }
                },
                generationConfig = new
                {
                    temperature = 0.1,
                    maxOutputTokens = 50,
                    // 2.5 models "think" by default and that counts against maxOutputTokens
                    thinkingConfig = new { thinkingBudget = 0 }
                }
            };

            var json = JsonSerializer.Serialize(requestBody);
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            try
            {
                // Send the key in a header rather than the URL so it doesn't end up in logs.
                using var request = new HttpRequestMessage(HttpMethod.Post, _apiUrl) { Content = content };
                request.Headers.Add("x-goog-api-key", _apiKey);
                var response = await _httpClient.SendAsync(request);

                var responseString = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    Console.WriteLine($"Gemini API Error: {response.StatusCode}");
                    Console.WriteLine($"Response: {responseString}");
                    return Unknown;
                }

                using var doc = JsonDocument.Parse(responseString);

                // Navigate the JSON response si candidates[0].content.parts[0].text
                var text = doc.RootElement
                    .GetProperty("candidates")[0]
                    .GetProperty("content")
                    .GetProperty("parts")[0]
                    .GetProperty("text")
                    .GetString();

                // Only accept answers that are exactly one of our categories (case-insensitive).
                var answer = text?.Trim().Trim('.', '"', '*') ?? string.Empty;
                return Categories.FirstOrDefault(c => c.Equals(answer, StringComparison.OrdinalIgnoreCase)) ?? Unknown;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Gemini Error: {ex.Message}");
                return Unknown;
            }
        }

        public async Task<(string Category, float Confidence)> PredictCategoryWithConfidenceAsync(Product product)
        {
            var category = await PredictCategoryAsync(product);

            return (category, category != Unknown ? 1.0f : 0.0f);
        }
    }
}
