using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FakeDiscountDetector.Core.Entities;
using FakeDiscountDetector.Core.Interfaces;
using Microsoft.ML;
using Microsoft.ML.Data;

namespace FakeDiscountDetector.Infrastructure.AI
{
    public class ProductEntry
    {
        [LoadColumn(0)]
        public string Name { get; set; } = string.Empty;

        [LoadColumn(1)]
        public string StoreName { get; set; } = string.Empty;

        [LoadColumn(2)]
        public float Price { get; set; }

        [LoadColumn(3)]
        public string Category { get; set; } = string.Empty;
    }

    public class CategoryPrediction
    {
        [ColumnName("PredictedLabel")]
        public string Category { get; set; } = string.Empty;

        public float[] Score { get; set; } = Array.Empty<float>();
    }

    public class MLTrainingService : ITrainingService
    {
        private readonly MLContext _mlContext;
        private readonly string _modelPath;

        private static readonly object CsvLock = new();

        /// <summary>The shared training CSV (Paths:TrainingCsv, by default at the repository root).</summary>
        public static string DefaultCsvPath => AppPaths.TrainingCsv;

        public string ModelPath => _modelPath;

        public MLTrainingService()
        {
            _mlContext = new MLContext(seed: 0);
            _modelPath = AppPaths.ModelFile;
        }

        /// <summary>True when the training CSV changed after the model was last written.</summary>
        public bool NeedsRetraining() =>
            File.Exists(DefaultCsvPath) &&
            (!File.Exists(_modelPath) || File.GetLastWriteTimeUtc(DefaultCsvPath) > File.GetLastWriteTimeUtc(_modelPath));

        /// <summary>
        /// Drops repeated examples from the CSV (same product name and store: the latest answer wins),
        /// retrains the model from it and writes it to <see cref="ModelPath"/>. Returns the example count.
        /// </summary>
        public async Task<int> RetrainFromCsvAsync()
        {
            DeduplicateCsv();
            var entries = (await LoadFromCsvAsync(DefaultCsvPath)).ToList();
            if (entries.Count == 0) return 0;

            await TrainModelAsync(entries.Select(e => new Product
            {
                Name = e.Name,
                StoreName = e.StoreName,
                Category = e.Category,
                PriceHistory = new List<PriceRecord> { new PriceRecord { Price = (decimal)e.Price, Timestamp = DateTime.UtcNow } }
            }));
            return entries.Count;
        }

        private void DeduplicateCsv()
        {
            lock (CsvLock)
            {
                if (!File.Exists(DefaultCsvPath)) return;
                var lines = File.ReadAllLines(DefaultCsvPath);
                if (lines.Length < 2) return;

                var latest = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var order = new List<string>();
                foreach (var line in lines.Skip(1))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var f = ParseCsvLine(line);
                    if (f.Length < 4) continue;
                    var key = f[0] + "\n" + f[1];
                    if (!latest.ContainsKey(key)) order.Add(key);
                    latest[key] = line;
                }

                if (order.Count == lines.Length - 1) return; // nothing to drop
                var tmp = DefaultCsvPath + ".tmp";
                File.WriteAllLines(tmp, new[] { lines[0] }.Concat(order.Select(k => latest[k])));
                File.Move(tmp, DefaultCsvPath, overwrite: true);
            }
        }

        public Task TrainModelAsync(IEnumerable<Product> trainingData)
        {
            var data = trainingData.Select(p => new ProductEntry
            {
                Name = p.Name,
                StoreName = p.StoreName, // Using StoreName as context
                Price = (float)(p.PriceHistory.OrderByDescending(ph => ph.Timestamp).FirstOrDefault()?.Price ?? 0),
                Category = p.Category ?? "Uncategorized"
            });

            var dataView = _mlContext.Data.LoadFromEnumerable(data);

            var pipeline = _mlContext.Transforms.Conversion.MapValueToKey(inputColumnName: "Category", outputColumnName: "Label")
                .Append(_mlContext.Transforms.Text.FeaturizeText(inputColumnName: "Name", outputColumnName: "NameFeaturized"))
                .Append(_mlContext.Transforms.Text.FeaturizeText(inputColumnName: "StoreName", outputColumnName: "StoreNameFeaturized"))
                .Append(_mlContext.Transforms.Concatenate("Features", "NameFeaturized", "StoreNameFeaturized")) // We can add Price later if normalized
                .Append(_mlContext.MulticlassClassification.Trainers.SdcaMaximumEntropy("Label", "Features"))
                .Append(_mlContext.Transforms.Conversion.MapKeyToValue("PredictedLabel"));

            var model = pipeline.Fit(dataView);

            // Write next to the target and swap it in, so a reader never sees a half-written file.
            Directory.CreateDirectory(Path.GetDirectoryName(_modelPath)!);
            var tmp = _modelPath + ".tmp";
            _mlContext.Model.Save(model, dataView.Schema, tmp);
            File.Move(tmp, _modelPath, overwrite: true);

            return Task.CompletedTask;
        }

        public Task AddTrainingExampleAsync(Product product, string category)
        {


            var price = product.PriceHistory.OrderByDescending(p => p.Timestamp).FirstOrDefault()?.Price ?? 0;
            var line = string.Join(",",
                CsvEscape(product.Name),
                CsvEscape(product.StoreName),
                price.ToString(System.Globalization.CultureInfo.InvariantCulture),
                CsvEscape(category));

            lock (CsvLock)
            {
                File.AppendAllLines(DefaultCsvPath, new[] { line });
            }

            return Task.CompletedTask;
        }

        public async Task<IEnumerable<ProductEntry>> LoadFromCsvAsync(string csvPath)
        {
            if (!File.Exists(csvPath))
            {
                return Enumerable.Empty<ProductEntry>();
            }

            var entries = new List<ProductEntry>();
            var lines = await File.ReadAllLinesAsync(csvPath);

            // Skip header
            for (int i = 1; i < lines.Length; i++)
            {
                var line = lines[i];
                if (string.IsNullOrWhiteSpace(line)) continue;

               
                var fields = ParseCsvLine(line);
                if (fields.Length >= 4)
                {
                    if (float.TryParse(fields[2], System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out var price))
                    {
                        entries.Add(new ProductEntry
                        {
                            Name = fields[0],
                            StoreName = fields[1],
                            Price = price,
                            Category = fields[3]
                        });
                    }
                }
            }

            return entries;
        }

        private static string CsvEscape(string value)
        {
            value ??= string.Empty;
            // Newlines would break the one-record-per-line reader, so flatten them.
            value = value.Replace("\r", " ").Replace("\n", " ");
            return value.Contains(',') || value.Contains('"')
                ? "\"" + value.Replace("\"", "\"\"") + "\""
                : value;
        }

        private string[] ParseCsvLine(string line)
        {
            var fields = new List<string>();
            var inQuotes = false;
            var currentField = new System.Text.StringBuilder();

            for (int i = 0; i < line.Length; i++)
            {
                var c = line[i];

                if (c == '"')
                {
                    if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                    {
                        currentField.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                    }
                }
                else if (c == ',' && !inQuotes)
                {
                    fields.Add(currentField.ToString().Trim());
                    currentField.Clear();
                }
                else
                {
                    currentField.Append(c);
                }
            }

            fields.Add(currentField.ToString().Trim());
            return fields.ToArray();
        }
    }
}
