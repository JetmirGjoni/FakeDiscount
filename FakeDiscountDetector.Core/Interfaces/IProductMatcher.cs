using FakeDiscountDetector.Core.Entities;

namespace FakeDiscountDetector.Core.Interfaces
{
    public enum MatchOutcome
    {
        /// <summary>Different products: a rule ruled it out or the names are too far apart.</summary>
        NoMatch,
        /// <summary>Close, but not certain enough to group without a second opinion.</summary>
        Uncertain,
        /// <summary>Same product.</summary>
        Match,
    }

    public readonly record struct MatchResult(MatchOutcome Outcome, double Score, string Reason);

    public interface IProductMatcher
    {
        /// <summary>
        /// Products with different keys are never the same product (different model number,
        /// model code or storage size), so callers only need to compare within one key.
        /// </summary>
        string GetMatchKey(Product product);

        /// <summary>The standardised name: what gets embedded, so spelling variants share one vector.</summary>
        string GetEmbeddingText(Product product);

        /// <summary>
        /// Compares two listings by rules and wording, and by meaning when both embeddings are given.
        /// </summary>
        MatchResult Evaluate(Product a, Product b, float[]? embeddingA = null, float[]? embeddingB = null);
    }
}
