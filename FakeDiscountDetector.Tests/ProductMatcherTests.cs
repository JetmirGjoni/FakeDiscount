using FakeDiscountDetector.Core.Entities;
using FakeDiscountDetector.Core.Interfaces;
using FakeDiscountDetector.Infrastructure.Matching;

namespace FakeDiscountDetector.Tests
{
    public class ProductMatcherTests
    {
        private readonly ProductMatcher _matcher = new(new MatchingOptions());

        private MatchResult Compare(string a, string b, float[]? ea = null, float[]? eb = null) =>
            _matcher.Evaluate(new Product { Name = a }, new Product { Name = b }, ea, eb);

        // Same product, different spelling: rules and wording alone must group these.
        [Theory]
        [InlineData("Iphone 18 Promax", "Iphone 18 pro max")]
        [InlineData("iPhone18 Pro Max", "Apple iPhone 18 Pro Max")]
        [InlineData("Apple iPhone 17 Pro Max, 256GB, Deep Blue", "Apple iPhone 17 Pro Max 256GB Deep Blue")]
        [InlineData("Samsung Galaxy S24 Ultra 512 GB", "Samsung Galaxy S24 Ultra 512GB")]
        [InlineData("Samsung Galaxy S 24+ 256GB", "Samsung Galaxy S24 Plus 256GB")]
        [InlineData("Apple AirPods Pro3 with MagSafe Case (USB-C)", "Apple AirPods Pro 3 me MagSafe Case USB-C")]
        [InlineData("Logitech G Pro X Superlight 2, i zi", "Logitech G PRO X SuperLight 2 Black")]
        [InlineData("Logitech G Pro X Super Light 2 Black", "Logitech G Pro X Superlight 2 Black")]
        [InlineData("Apple Iphnoe 16 Pro 128GB", "Apple iPhone 16 Pro 128GB")]
        [InlineData("Apple AirPods Pro 2nd generation", "Apple AirPods Pro 2 generation")]
        [InlineData("Apple iPhone 16 Pro, 6.3\",  128GB, Desert Titanium", "Apple iPhone 16 Pro, 128GB, Desert Titanium")]
        [InlineData("Lenovo IdeaPad Slim 3 16ABR8, 16″, Ryzen 7 5825U, 16 GB RAM, 512 GB SSD", "Lenovo IdeaPad Slim 3 16ABR8 16 inch Ryzen 7 5825U 16GB RAM 512GB SSD")]
        public void Spelling_variants_match(string a, string b)
        {
            var r = Compare(a, b);
            Assert.True(r.Outcome == MatchOutcome.Match, r.Reason);
        }

        // Different products, however close in meaning: must never match, even with identical embeddings.
        [Theory]
        [InlineData("Apple iPhone 17 Pro Max 256GB", "Apple iPhone 18 Pro Max 256GB")]
        [InlineData("Apple iPhone 18 Pro Max 128GB", "Apple iPhone 18 Pro Max 256GB")]
        [InlineData("Apple iPhone 18 Pro 256GB", "Apple iPhone 18 Pro Max 256GB")]
        [InlineData("Apple iPhone 16 128GB", "Apple iPhone 16 Plus 128GB")]
        [InlineData("Apple iPhone 16 128GB", "Apple iPhone 16e 128GB")]
        [InlineData("Samsung Galaxy S24 256GB", "Samsung Galaxy A24 256GB")]
        [InlineData("Apple iPhone 17 Pro Max, 256GB, Deep Blue", "Apple iPhone 17 Pro Max, 256GB, Cosmic Orange")]
        [InlineData("Logitech G Pro X Superlight 2, i zi", "Logitech G Pro X Superlight 2 Wireless, i bardhë")]
        [InlineData("Apple 20W USB-C Power Adapter", "Apple 30W USB-C Power Adapter")]
        [InlineData("Apple AirPods Pro 2", "Apple AirPods 2")]
        [InlineData("Apple iPhone 17 Pro Max, 256GB", "Apple iPhone 17 Pro Max Clear Case with MagSafe")]
        [InlineData("Apple 240W USB-C Charge Cable, 2m", "Apple USB-C Charge Cable - USB Cable 2M")]
        [InlineData("Kuletë kartash për celular ESR, e kaftë", "Kuletë kartash për celular ESR, e zezë")]
        public void Different_products_never_match(string a, string b)
        {
            var same = new[] { 1f, 0f, 0f };
            var r = Compare(a, b, same, same);
            Assert.True(r.Outcome != MatchOutcome.Match, r.Reason);
        }

        // Phone case vs the phone (no storage stated): rules can't separate them, so a judge must decide.
        [Fact]
        public void Accessory_wording_difference_goes_to_the_judge()
        {
            var r = Compare("Apple iPhone 17 Pro Max Silicone Case, Orange", "Apple iPhone 17 Pro Max, Orange");
            Assert.Equal(MatchOutcome.Uncertain, r.Outcome);
        }

        [Fact]
        public void Close_but_not_certain_goes_to_the_judge()
        {
            var r = Compare("Kasë NZXT H7 Flow - E zezë", "Kasë Nzxt H7 Flow RGB, e zezë, Midi Tower");
            Assert.Equal(MatchOutcome.Uncertain, r.Outcome);
        }

        [Fact]
        public void High_embedding_similarity_alone_only_asks_the_judge()
        {
            var a = new[] { 1f, 0.1f, 0f };
            var b = new[] { 1f, 0.12f, 0f };
            var r = Compare("Karrige për zyre SENSE7 Neyo, e hirtë", "Karrige për zyrë SENSE7 JUNO, e hirtë", a, b);
            Assert.Equal(MatchOutcome.Uncertain, r.Outcome);
        }

        [Fact]
        public void Embedding_similarity_sends_differently_worded_pairs_to_the_judge()
        {
            var a = new[] { 1f, 0.1f, 0f };
            var b = new[] { 1f, 0.12f, 0f };
            var r = Compare("Mauspad Logitech Studio Series, i hirtë", "Logitech Desk Mat Studio - keyboard and mouse pad", a, b);
            Assert.Equal(MatchOutcome.Uncertain, r.Outcome);
        }

        [Fact]
        public void Colours_can_be_ignored_by_setting()
        {
            var m = new ProductMatcher(new MatchingOptions { ColorMustMatch = false });
            var r = m.Evaluate(new Product { Name = "Apple iPhone 17 Pro 256GB Deep Blue" },
                               new Product { Name = "Apple iPhone 17 Pro 256GB Silver" });
            Assert.NotEqual(MatchOutcome.NoMatch, r.Outcome);
        }

        [Theory]
        [InlineData("Iphone 18 Promax", "iphone 18 pro max")]
        [InlineData("Samsung Galaxy S24+ 512 GB", "samsung galaxy s24 plus 512gb")]
        [InlineData("Monitor 27\" 144 Hz", "monitor 27inch 144hz")]
        [InlineData("Maus Logitech, i zi", "mouse logitech black")]
        [InlineData("Laptop 2 in 1", "laptop 2 1")]
        public void Normalizes_names(string raw, string expected)
        {
            Assert.Equal(expected, ProductNameNormalizer.Analyze(raw).Normalized);
        }
    }
}
