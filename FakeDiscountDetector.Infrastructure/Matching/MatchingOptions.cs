using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace FakeDiscountDetector.Infrastructure.Matching
{
    /// <summary>Settings from the "Matching" section of appsettings.json. Every value has a default.</summary>
    public sealed class MatchingOptions
    {
        /// <summary>Wording overlap (0–1) at which two names count as the same product outright.</summary>
        public double LexicalMatch { get; init; } = 0.8;

        /// <summary>Wording overlap at which a pair is close enough to ask the judge.</summary>
        public double LexicalReview { get; init; } = 0.5;

        /// <summary>Embedding similarity at which a pair matches without asking the judge (needs LexicalReview too).</summary>
        public double SemanticMatch { get; init; } = 0.95;

        /// <summary>Embedding similarity at which a pair is close enough to ask the judge.</summary>
        public double SemanticReview { get; init; } = 0.85;

        /// <summary>When both names state a colour, they must agree. Turn off to group colours together.</summary>
        public bool ColorMustMatch { get; init; } = true;

        /// <summary>Most judge (LLM) calls per matching run, to bound cost. Answers are cached.</summary>
        public int MaxJudgeCallsPerRun { get; init; } = 100;

        /// <summary>How many of the closest uncertain groups the judge is asked about per product.</summary>
        public int JudgeCandidatesPerProduct { get; init; } = 3;

        public string EmbeddingModel { get; init; } = "gemini-embedding-001";
        public int EmbeddingDimensions { get; init; } = 768;

        public static MatchingOptions From(IConfiguration configuration)
        {
            var s = configuration.GetSection("Matching");
            var d = new MatchingOptions();
            return new MatchingOptions
            {
                LexicalMatch = Double(s["LexicalMatch"], d.LexicalMatch),
                LexicalReview = Double(s["LexicalReview"], d.LexicalReview),
                SemanticMatch = Double(s["SemanticMatch"], d.SemanticMatch),
                SemanticReview = Double(s["SemanticReview"], d.SemanticReview),
                ColorMustMatch = bool.TryParse(s["ColorMustMatch"], out var c) ? c : d.ColorMustMatch,
                MaxJudgeCallsPerRun = int.TryParse(s["MaxJudgeCallsPerRun"], out var m) ? m : d.MaxJudgeCallsPerRun,
                JudgeCandidatesPerProduct = int.TryParse(s["JudgeCandidatesPerProduct"], out var j) ? j : d.JudgeCandidatesPerProduct,
                EmbeddingModel = string.IsNullOrWhiteSpace(s["EmbeddingModel"]) ? d.EmbeddingModel : s["EmbeddingModel"]!,
                EmbeddingDimensions = int.TryParse(s["EmbeddingDimensions"], out var e) ? e : d.EmbeddingDimensions,
            };
        }

        private static double Double(string? value, double fallback) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    }
}
