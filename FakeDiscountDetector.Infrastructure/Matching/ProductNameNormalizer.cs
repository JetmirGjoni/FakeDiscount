using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FakeDiscountDetector.Infrastructure.Matching
{
    /// <summary>
    /// What a product name says once its wording is standardised. Two listings can only be the
    /// same product when their <see cref="IdentityKey"/> is equal, so it doubles as a bucket key.
    /// </summary>
    public sealed class NameFeatures
    {
        /// <summary>Standardised tokens in name order, stopwords removed.</summary>
        public required IReadOnlyList<string> Tokens { get; init; }

        /// <summary>The tokens joined by spaces: the text that gets embedded and cached.</summary>
        public required string Normalized { get; init; }

        /// <summary>Model numbers, model codes and storage sizes ("17", "s24", "256gb"). Must be identical.</summary>
        public required IReadOnlySet<string> Identity { get; init; }

        /// <summary>Sorted <see cref="Identity"/>, joined: equal keys are required for a match.</summary>
        public required string IdentityKey { get; init; }

        /// <summary>Descriptive specs by unit ("inch" → {"6.3inch"}). Compared only when both names state that unit.</summary>
        public required IReadOnlyDictionary<string, HashSet<string>> Specs { get; init; }

        /// <summary>Model-line words ("pro", "max", "plus", "mini"...). Must be identical.</summary>
        public required IReadOnlySet<string> Variants { get; init; }

        /// <summary>Canonical colours ("black", "blue"...), Albanian names mapped to English.</summary>
        public required IReadOnlySet<string> Colors { get; init; }

        /// <summary>Accessory words ("case", "charger", "cable"...). A difference needs a second opinion.</summary>
        public required IReadOnlySet<string> AccessoryTypes { get; init; }
    }

    /// <summary>
    /// Turns raw store product names into <see cref="NameFeatures"/>. Handles spacing differences
    /// ("Promax"/"Pro Max", "iPhone18"/"iPhone 18", "128 GB"/"128GB"), inch marks, "+" for "plus",
    /// accents, and the Albanian words the Kosovo stores use for colours and connectors.
    /// </summary>
    public static class ProductNameNormalizer
    {
        // Units whose value decides which product it is: a different capacity is a different product.
        private static readonly HashSet<string> StrictUnits = new() { "gb", "tb", "mb" };

        // Units that describe the product; compared only when both names mention them, because
        // stores often leave them out ("iPhone 16 Pro, 6.3\", 128GB" vs "iPhone 16 Pro, 128GB").
        private static readonly HashSet<string> DescriptiveUnits = new()
        {
            "inch", "hz", "khz", "mhz", "ghz", "mah", "wh", "w", "kw", "v", "mm", "cm", "mp", "k", "ml", "kg"
        };

        private static readonly HashSet<string> AllUnits = new(StrictUnits.Concat(DescriptiveUnits));

        private static readonly HashSet<string> Ordinals = new() { "st", "nd", "rd", "th" };

        private static readonly HashSet<string> VariantWords = new()
        {
            "pro", "max", "plus", "mini", "ultra", "lite", "air", "fe", "se", "neo", "slim", "edge", "fold", "flip", "xl"
        };

        // Connector words in English and Albanian ("me" = with, "dhe" = and, "per" = for,
        // "i"/"e"/"te" are the Albanian articles in "i zi", "e zeze").
        private static readonly HashSet<string> Stopwords = new()
        {
            "with", "and", "for", "the", "of", "by", "in",
            "me", "dhe", "per", "i", "e", "te", "ne", "nga"
        };

        // Words that may not glue onto a following number ("me 2" stays two words).
        private static readonly HashSet<string> NoGlue = new() { "me", "i", "e", "te", "ne", "in", "of", "by" };

        private static readonly Dictionary<string, string> ColorAliases = new()
        {
            ["black"] = "black", ["zi"] = "black", ["zeze"] = "black", ["zeza"] = "black",
            ["white"] = "white", ["bardhe"] = "white", ["bardha"] = "white",
            ["grey"] = "grey", ["gray"] = "grey", ["gri"] = "grey", ["hirte"] = "grey", ["hirta"] = "grey", ["graphite"] = "grey",
            ["silver"] = "silver", ["argjend"] = "silver", ["argjendte"] = "silver",
            ["gold"] = "gold", ["ari"] = "gold", ["arte"] = "gold",
            ["blue"] = "blue", ["blu"] = "blue", ["kalter"] = "blue", ["kaltert"] = "blue", ["ultramarine"] = "blue", ["navy"] = "blue",
            ["red"] = "red", ["kuq"] = "red", ["kuqe"] = "red",
            ["green"] = "green", ["gjelber"] = "green", ["jeshile"] = "green", ["sage"] = "green",
            ["pink"] = "pink", ["roze"] = "pink", ["rose"] = "pink",
            ["yellow"] = "yellow", ["verdhe"] = "yellow",
            ["orange"] = "orange", ["portokalli"] = "orange",
            ["purple"] = "purple", ["vjollce"] = "purple", ["lejla"] = "purple", ["lavender"] = "purple",
            ["brown"] = "brown", ["kafe"] = "brown", ["kafte"] = "brown",
            ["beige"] = "beige", ["bezhe"] = "beige", ["krem"] = "beige", ["cream"] = "beige",
            ["teal"] = "teal", ["midnight"] = "midnight", ["starlight"] = "starlight",
        };

        private static readonly Dictionary<string, string> AccessoryAliases = new()
        {
            ["case"] = "case", ["cover"] = "case", ["kellef"] = "case", ["mbeshtjelles"] = "case", ["mbrojtese"] = "case",
            ["protector"] = "protector", ["glass"] = "protector", ["xham"] = "protector",
            ["charger"] = "charger", ["karikues"] = "charger", ["mbushes"] = "charger",
            ["cable"] = "cable", ["kabllo"] = "cable",
            ["adapter"] = "adapter", ["pershtates"] = "adapter",
            ["strap"] = "strap", ["band"] = "strap", ["rrip"] = "strap",
            ["stand"] = "stand", ["holder"] = "stand", ["mount"] = "stand", ["mbajtese"] = "stand",
            ["sleeve"] = "bag", ["bag"] = "bag", ["cante"] = "bag",
            ["dock"] = "dock", ["hub"] = "dock",
        };

        // Same word, different spelling: standardised before anything else looks at the tokens.
        private static readonly Dictionary<string, string> WordAliases = new()
        {
            ["maus"] = "mouse", ["mauspad"] = "mousepad", ["tastiere"] = "keyboard", ["tastier"] = "keyboard",
            ["kufje"] = "headphones", ["televizor"] = "tv", ["generation"] = "gen",
        };

        private static readonly Regex InchMark = new(
            @"(\d+(?:\.\d+)?)\s*(?:""|''|″|”|“|-?\s*inch(?:es)?\b)", RegexOptions.Compiled);
        private static readonly Regex DecimalComma = new(@"(\d),(\d)", RegexOptions.Compiled);
        private static readonly Regex Runs = new(@"\d+(?:\.\d+)?|[a-z]+", RegexOptions.Compiled);

        public static NameFeatures Analyze(string name)
        {
            var tokens = Tokenize(name);

            var identity = new HashSet<string>();
            var specs = new Dictionary<string, HashSet<string>>();
            var variants = new HashSet<string>();
            var colors = new HashSet<string>();
            var accessories = new HashSet<string>();

            foreach (var t in tokens)
            {
                if (t.Any(char.IsDigit))
                {
                    var unit = UnitOf(t);
                    if (unit != null && DescriptiveUnits.Contains(unit))
                    {
                        if (!specs.TryGetValue(unit, out var set)) specs[unit] = set = new HashSet<string>();
                        set.Add(t);
                    }
                    else
                    {
                        identity.Add(t);
                    }
                    continue;
                }
                if (VariantWords.Contains(t)) variants.Add(t);
                if (ColorAliases.TryGetValue(t, out var c)) colors.Add(c);
                if (AccessoryAliases.TryGetValue(t, out var a)) accessories.Add(a);
            }

            return new NameFeatures
            {
                Tokens = tokens,
                Normalized = string.Join(' ', tokens),
                Identity = identity,
                IdentityKey = string.Join('|', identity.OrderBy(x => x, StringComparer.Ordinal)),
                Specs = specs,
                Variants = variants,
                Colors = colors,
                AccessoryTypes = accessories,
            };
        }

        public static List<string> Tokenize(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return new List<string>();

            var text = RemoveDiacritics(name.ToLowerInvariant());
            text = DecimalComma.Replace(text, "$1.$2");
            text = InchMark.Replace(text, "$1inch ");
            text = text.Replace("+", " plus ");

            // 1. Split into words, then each word into letter and digit runs ("iphone18" → iphone|18).
            var words = Regex.Split(text, @"[^a-z0-9.]+").Where(w => w.Length > 0);
            var tokens = new List<string>();
            foreach (var word in words)
                tokens.AddRange(SplitRuns(word));

            // 2. Glue what belongs together when written apart: "128 gb" → 128gb, "s 24" → s24.
            var glued = new List<string>();
            for (int i = 0; i < tokens.Count; i++)
            {
                var t = tokens[i];
                var next = i + 1 < tokens.Count ? tokens[i + 1] : null;
                if (next != null && IsNumber(t) && (AllUnits.Contains(next) || next == "inches"))
                {
                    glued.Add(t + (next == "inches" ? "inch" : next));
                    i++;
                }
                else if (next != null && IsNumber(t) && Ordinals.Contains(next))
                {
                    glued.Add(t);
                    i++;
                }
                else if (next != null && t.Length <= 2 && t.All(char.IsLetter) && !NoGlue.Contains(t)
                         && IsNumber(next) && !next.Contains('.'))
                {
                    glued.Add(t + next);
                    i++;
                }
                else
                {
                    glued.Add(t);
                }
            }

            // 3. Standardise spelling, split glued model-line words ("promax" → pro max), drop stopwords.
            var result = new List<string>();
            foreach (var raw in glued)
            {
                var t = WordAliases.TryGetValue(raw, out var alias) ? alias : raw;
                if (t.Length == 0 || Stopwords.Contains(t)) continue;
                // Colours and accessory words in English, so "i zi" and "Black" are the same word.
                if (ColorAliases.TryGetValue(t, out var colour)) t = colour;
                else if (AccessoryAliases.TryGetValue(t, out var accessory)) t = accessory;

                var parts = SplitVariantCompound(t);
                if (parts != null) result.AddRange(parts);
                else result.Add(t);
            }
            return result;
        }

        /// <summary>Breaks one word into letter/digit runs, keeping model codes and units attached.</summary>
        private static IEnumerable<string> SplitRuns(string word)
        {
            var runs = Runs.Matches(word).Select(m => m.Value).ToList();
            if (runs.Count <= 1) return runs;

            var output = new List<string>();
            for (int i = 0; i < runs.Count; i++)
            {
                var r = runs[i];
                var next = i + 1 < runs.Count ? runs[i + 1] : null;

                if (IsNumber(r) && next != null && AllUnits.Contains(next)) { output.Add(r + next); i++; continue; }
                if (IsNumber(r) && next != null && Ordinals.Contains(next)) { output.Add(r); i++; continue; }

                // Short letter runs stick to their number: model codes like s24, h7, i7, 16e, 5825u.
                if (!IsNumber(r) && r.Length <= 2 && next != null && IsNumber(next)) { output.Add(r + next); i++; continue; }
                if (IsNumber(r) && next != null && !IsNumber(next) && next.Length <= 2) { output.Add(r + next); i++; continue; }

                output.Add(r);
            }
            return output;
        }

        /// <summary>"promax" → [pro, max] when the word is made only of model-line words.</summary>
        private static List<string>? SplitVariantCompound(string token)
        {
            if (VariantWords.Contains(token) || token.Length < 4 || !token.All(char.IsLetter)) return null;

            for (int i = 2; i <= token.Length - 2; i++)
            {
                var head = token[..i];
                if (!VariantWords.Contains(head)) continue;
                var tail = token[i..];
                if (VariantWords.Contains(tail)) return new List<string> { head, tail };
                var rest = SplitVariantCompound(tail);
                if (rest != null) { rest.Insert(0, head); return rest; }
            }
            return null;
        }

        private static string? UnitOf(string token)
        {
            var letters = new string(token.SkipWhile(c => char.IsDigit(c) || c == '.').ToArray());
            return letters.Length > 0 && token.Length > letters.Length && char.IsDigit(token[0]) && AllUnits.Contains(letters)
                ? letters
                : null;
        }

        private static bool IsNumber(string s) => s.Length > 0 && char.IsDigit(s[0]) && s.All(c => char.IsDigit(c) || c == '.');

        private static string RemoveDiacritics(string text)
        {
            var decomposed = text.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            foreach (var ch in decomposed)
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                    sb.Append(ch);
            return sb.ToString().Normalize(NormalizationForm.FormC);
        }
    }
}
