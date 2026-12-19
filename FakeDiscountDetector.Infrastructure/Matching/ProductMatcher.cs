using System.Collections.Concurrent;
using FakeDiscountDetector.Core.Entities;
using FakeDiscountDetector.Core.Interfaces;

namespace FakeDiscountDetector.Infrastructure.Matching
{
    /// <summary>
    /// Decides whether two listings are the same product in three layers:
    /// 1. hard rules on the standardised names (model numbers, storage, model line, colour) that
    ///    meaning can never override, because "iPhone 17" and "iPhone 18" mean almost the same thing;
    /// 2. wording overlap, tolerant of joined words ("superlight"/"super light") and one-letter typos;
    /// 3. embedding similarity, for wording that differs but means the same.
    /// Pairs that pass the rules but are not clearly the same come back <see cref="MatchOutcome.Uncertain"/>
    /// for an <see cref="IProductMatchJudge"/> to settle.
    /// </summary>
    public sealed class ProductMatcher : IProductMatcher
    {
        private readonly MatchingOptions _options;
        private readonly ConcurrentDictionary<string, NameFeatures> _features = new();

        public ProductMatcher(MatchingOptions options)
        {
            _options = options;
        }

        public string GetMatchKey(Product product) => Features(product.Name).IdentityKey;

        public string GetEmbeddingText(Product product) => Features(product.Name).Normalized;

        public MatchResult Evaluate(Product a, Product b, float[]? embeddingA = null, float[]? embeddingB = null)
        {
            var fa = Features(a.Name);
            var fb = Features(b.Name);
            if (fa.Tokens.Count == 0 || fb.Tokens.Count == 0)
                return new MatchResult(MatchOutcome.NoMatch, 0, "empty name");

            // Layer 1: rules.
            if (fa.IdentityKey != fb.IdentityKey)
                return new MatchResult(MatchOutcome.NoMatch, 0, $"model/storage differ ({fa.IdentityKey} vs {fb.IdentityKey})");
            if (!fa.Variants.SetEquals(fb.Variants))
                return new MatchResult(MatchOutcome.NoMatch, 0, "model line differs (pro/max/plus/...)");
            foreach (var (unit, values) in fa.Specs)
                if (fb.Specs.TryGetValue(unit, out var other) && !values.SetEquals(other))
                    return new MatchResult(MatchOutcome.NoMatch, 0, $"{unit} differs");
            if (_options.ColorMustMatch && fa.Colors.Count > 0 && fb.Colors.Count > 0 && !fa.Colors.Overlaps(fb.Colors))
                return new MatchResult(MatchOutcome.NoMatch, 0, "colour differs");

            // Layer 2 and 3: how close are they?
            var lexical = TokenSimilarity(fa.Tokens, fb.Tokens);
            double? semantic = embeddingA != null && embeddingB != null ? Cosine(embeddingA, embeddingB) : null;
            var score = Math.Max(lexical, semantic ?? 0);

            // Never decided by closeness alone:
            // - "case" on one side only: a phone vs its case, or a bundle;
            // - a spec only one name states ("240W cable" vs "cable"): maybe a different model.
            //   Screen size is let through: stores often add it to a name that already fixes it.
            string? needsReview = null;
            if (!fa.AccessoryTypes.SetEquals(fb.AccessoryTypes))
                needsReview = "accessory wording differs";
            else if (fa.Specs.Keys.Concat(fb.Specs.Keys).Any(u => u != "inch" && !(fa.Specs.ContainsKey(u) && fb.Specs.ContainsKey(u))))
                needsReview = "a spec is stated by one name only";
            if (needsReview != null)
            {
                return lexical >= _options.LexicalReview || semantic >= _options.SemanticReview
                    ? new MatchResult(MatchOutcome.Uncertain, score, needsReview)
                    : new MatchResult(MatchOutcome.NoMatch, score, needsReview);
            }

            if (lexical >= _options.LexicalMatch)
                return new MatchResult(MatchOutcome.Match, score, $"wording {lexical:F2}");
            if (semantic >= _options.SemanticMatch && lexical >= _options.LexicalReview)
                return new MatchResult(MatchOutcome.Match, score, $"meaning {semantic:F3}, wording {lexical:F2}");
            if (lexical >= _options.LexicalReview || semantic >= _options.SemanticReview)
                return new MatchResult(MatchOutcome.Uncertain, score, $"meaning {semantic?.ToString("F3") ?? "n/a"}, wording {lexical:F2}");

            return new MatchResult(MatchOutcome.NoMatch, score, $"too different (meaning {semantic?.ToString("F3") ?? "n/a"}, wording {lexical:F2})");
        }

        private NameFeatures Features(string name) => _features.GetOrAdd(name ?? string.Empty, ProductNameNormalizer.Analyze);

        /// <summary>
        /// Jaccard overlap of the two token sets, after joining words one name writes apart and the
        /// other together, and counting words one typo apart as equal.
        /// </summary>
        public static double TokenSimilarity(IReadOnlyList<string> a, IReadOnlyList<string> b)
        {
            var setA = a.ToHashSet();
            var setB = b.ToHashSet();
            var alignedA = JoinSplitWords(a, setB).ToHashSet();
            var alignedB = JoinSplitWords(b, setA).ToHashSet();

            var onlyA = alignedA.Except(alignedB).ToList();
            var onlyB = alignedB.Except(alignedA).ToList();
            int matched = alignedA.Count - onlyA.Count;

            foreach (var x in onlyA)
            {
                var y = onlyB.FirstOrDefault(t => IsTypo(x, t));
                if (y != null) { matched++; onlyB.Remove(y); }
            }

            int union = alignedA.Count + alignedB.Count - matched;
            return union == 0 ? 0 : (double)matched / union;
        }

        /// <summary>Joins 2–3 neighbouring tokens when the other name has them as one word.</summary>
        private static List<string> JoinSplitWords(IReadOnlyList<string> tokens, HashSet<string> other)
        {
            var result = new List<string>(tokens.Count);
            for (int i = 0; i < tokens.Count; i++)
            {
                string? joined = null;
                int take = 0;
                for (int n = 3; n >= 2 && joined == null; n--)
                {
                    if (i + n > tokens.Count) continue;
                    var candidate = string.Concat(tokens.Skip(i).Take(n));
                    if (other.Contains(candidate) && !other.Contains(tokens[i])) { joined = candidate; take = n; }
                }
                if (joined != null) { result.Add(joined); i += take - 1; }
                else result.Add(tokens[i]);
            }
            return result;
        }

        /// <summary>One edit apart, letters only, both at least 5 long: "iphnoe"/"iphone", not "16"/"15".</summary>
        private static bool IsTypo(string x, string y)
        {
            if (x.Length < 5 || y.Length < 5 || Math.Abs(x.Length - y.Length) > 1) return false;
            if (x.Any(char.IsDigit) || y.Any(char.IsDigit)) return false;
            return EditDistanceAtMostOne(x, y);
        }

        private static bool EditDistanceAtMostOne(string x, string y)
        {
            if (x.Length == y.Length)
            {
                int diff = 0, first = -1;
                for (int i = 0; i < x.Length; i++)
                    if (x[i] != y[i]) { if (++diff == 1) first = i; else if (diff > 2) return false; }
                if (diff <= 1) return true;
                // Two neighbouring letters swapped ("iphnoe") counts as one typo.
                return diff == 2 && first + 1 < x.Length && x[first] == y[first + 1] && x[first + 1] == y[first];
            }
            var (s, l) = x.Length < y.Length ? (x, y) : (y, x);
            int si = 0, li = 0;
            bool skipped = false;
            while (si < s.Length && li < l.Length)
            {
                if (s[si] == l[li]) { si++; li++; continue; }
                if (skipped) return false;
                skipped = true;
                li++;
            }
            return true;
        }

        public static double Cosine(float[] a, float[] b)
        {
            if (a.Length != b.Length || a.Length == 0) return 0;
            double dot = 0, na = 0, nb = 0;
            for (int i = 0; i < a.Length; i++)
            {
                dot += a[i] * b[i];
                na += a[i] * a[i];
                nb += b[i] * b[i];
            }
            return na == 0 || nb == 0 ? 0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
        }
    }
}
