using System;
using System.IO;
using Microsoft.Extensions.Configuration;

namespace FakeDiscountDetector.Infrastructure
{
    /// <summary>
    /// Where the apps keep their files. Set from the "Paths" config section at startup
    /// (on the VM: environment variables such as Paths__DataDir=/var/lib/fakediscount).
    /// Relative paths are resolved against the working directory, so `dotnet run` from a
    /// project folder keeps working with the defaults, which point at the repository root.
    /// </summary>
    public static class AppPaths
    {
        /// <summary>Folder for the database, backups, the trained model and the Chromium download.</summary>
        public static string DataDir { get; private set; } = Resolve("../data");

        /// <summary>The store list read by the scheduler.</summary>
        public static string ScrapersFile { get; private set; } = Resolve("../FakeDiscountDetector.Infrastructure/Scraping/scrapers.json");

        /// <summary>Training examples for the category model; Gemini answers are appended here.</summary>
        public static string TrainingCsv { get; private set; } = Resolve("../training_data.csv");

        /// <summary>The trained category model, shared by Web and Worker.</summary>
        public static string ModelFile { get; private set; } = Resolve("../data/model.zip");

        /// <summary>Daily database backups.</summary>
        public static string BackupDir => Path.Combine(DataDir, "backups");

        /// <summary>The model shipped with the build, used until one has been trained into <see cref="ModelFile"/>.</summary>
        public static string BundledModelFile => Path.Combine(AppContext.BaseDirectory, "model.zip");

        /// <summary>The model to load: the trained one if it exists, otherwise the bundled one.</summary>
        public static string ModelFileToLoad => File.Exists(ModelFile) ? ModelFile : BundledModelFile;

        public static void Configure(IConfiguration configuration)
        {
            var section = configuration.GetSection("Paths");
            DataDir = Resolve(section["DataDir"] ?? "../data");
            ScrapersFile = Resolve(section["ScrapersFile"] ?? FirstExisting(
                "../FakeDiscountDetector.Infrastructure/Scraping/scrapers.json",
                Path.Combine(AppContext.BaseDirectory, "scrapers.json")));
            TrainingCsv = Resolve(section["TrainingCsv"] ?? "../training_data.csv");
            ModelFile = Resolve(section["ModelFile"] ?? Path.Combine(DataDir, "model.zip"));

            Directory.CreateDirectory(DataDir);
        }

        private static string Resolve(string path) =>
            Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(Directory.GetCurrentDirectory(), path));

        private static string FirstExisting(params string[] candidates)
        {
            foreach (var c in candidates)
                if (File.Exists(Resolve(c))) return c;
            return candidates[^1];
        }
    }
}
