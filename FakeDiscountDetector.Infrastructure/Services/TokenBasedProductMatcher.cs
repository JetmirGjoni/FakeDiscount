using System;
using System.Collections.Generic;
using System.Linq;
using FakeDiscountDetector.Core.Entities;
using FakeDiscountDetector.Core.Interfaces;

namespace FakeDiscountDetector.Infrastructure.Services
{
    public class TokenBasedProductMatcher : IProductMatcher
    {
        public bool AreMatch(Product productA, Product productB, double threshold = 0.6)
        {
            if (string.IsNullOrWhiteSpace(productA.Name) || string.IsNullOrWhiteSpace(productB.Name))
                return false;

            var tokensA = Tokenize(productA.Name);
            var tokensB = Tokenize(productB.Name);

            // Tokens with digits carry model numbers and capacities ("15", "128gb", "s24").
            // If those differ it's a different product, however similar the rest of the name is.
            var numericA = tokensA.Where(t => t.Any(char.IsDigit)).ToHashSet();
            var numericB = tokensB.Where(t => t.Any(char.IsDigit)).ToHashSet();
            if (!numericA.SetEquals(numericB)) return false;

            return Jaccard(tokensA, tokensB) >= threshold;
        }

        public double CalculateSimilarity(Product productA, Product productB)
        {
            if (string.IsNullOrWhiteSpace(productA.Name) || string.IsNullOrWhiteSpace(productB.Name))
                return 0.0;

            return Jaccard(Tokenize(productA.Name), Tokenize(productB.Name));
        }

        private static double Jaccard(HashSet<string> a, HashSet<string> b)
        {
            var union = a.Union(b).Count();
            return union == 0 ? 0.0 : (double)a.Intersect(b).Count() / union;
        }

        private HashSet<string> Tokenize(string text)
        {
            return text.ToLowerInvariant()
                .Split(new[] { ' ', '-', '_', ',', '(', ')', '[', ']', '/', '|', '"', '\'' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim('.'))
                .Where(t => t.Length > 0)
                .ToHashSet();
        }
    }
}
