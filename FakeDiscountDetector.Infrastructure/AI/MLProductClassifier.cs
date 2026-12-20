using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FakeDiscountDetector.Core.Entities;
using FakeDiscountDetector.Core.Interfaces;
using Microsoft.ML;

namespace FakeDiscountDetector.Infrastructure.AI
{
    public class MLProductClassifier : IProductClassifier
    {
        // The loaded model is shared by every instance (one is created per scraping task) and
        // reloaded only when the file on disk changes, e.g. after the nightly retrain.
        private static readonly MLContext SharedContext = new(seed: 0);
        private static readonly object ModelLock = new();
        private static ITransformer? _sharedModel;
        private static string? _sharedModelPath;
        private static DateTime _sharedModelWriteTime;

        private PredictionEngine<ProductEntry, CategoryPrediction>? _predictionEngine;

        private void LoadModel()
        {
            if (_predictionEngine != null) return;

            var path = AppPaths.ModelFileToLoad;
            if (!File.Exists(path)) return;

            ITransformer model;
            lock (ModelLock)
            {
                var writeTime = File.GetLastWriteTimeUtc(path);
                if (_sharedModel == null || _sharedModelPath != path || _sharedModelWriteTime != writeTime)
                {
                    _sharedModel = SharedContext.Model.Load(path, out _);
                    _sharedModelPath = path;
                    _sharedModelWriteTime = writeTime;
                }
                model = _sharedModel;
            }
            // Prediction engines are not thread-safe, so each instance gets its own.
            _predictionEngine = SharedContext.Model.CreatePredictionEngine<ProductEntry, CategoryPrediction>(model);
        }

        public Task<string> PredictCategoryAsync(Product product)
        {
            LoadModel();
            if (_predictionEngine == null) return Task.FromResult("Unknown");

            var prediction = _predictionEngine.Predict(new ProductEntry
            {
                Name = product.Name,
                StoreName = product.StoreName,
                Price = (float)(product.PriceHistory.OrderByDescending(ph => ph.Timestamp).FirstOrDefault()?.Price ?? 0)
            });

            return Task.FromResult(prediction.Category);
        }

        public Task<(string Category, float Confidence)> PredictCategoryWithConfidenceAsync(Product product)
        {
            LoadModel();
            if (_predictionEngine == null) return Task.FromResult(("Unknown", 0f));

            var prediction = _predictionEngine.Predict(new ProductEntry
            {
                Name = product.Name,
                StoreName = product.StoreName,
                Price = (float)(product.PriceHistory.OrderByDescending(ph => ph.Timestamp).FirstOrDefault()?.Price ?? 0)
            });



            float maxScore = prediction.Score != null && prediction.Score.Length > 0 ? prediction.Score.Max() : 0f;

            return Task.FromResult((prediction.Category, maxScore));
        }
    }
}
