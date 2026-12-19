using System.Collections.Generic;
using System.Linq;

namespace FakeDiscountDetector.Core.Configurations
{
    public class ScraperConfig
    {
        public string Name { get; set; } = string.Empty;
        public string BaseUrl { get; set; } = string.Empty;

        // Optional: waited for (best effort) after each page load, before items are looked for.
        public string WaitSelector { get; set; } = string.Empty;

        // "NextPageLink", "LoadMoreButton", "InfiniteScroll" or "None".
        public string PaginationType { get; set; } = "LoadMoreButton";
        public string PaginationSelector { get; set; } = string.Empty;

        // Safety cap only: pagination normally stops when the site has no more pages.
        // 0 or less means no cap.
        public int MaxPages { get; set; } = 100;

        // Pause between pages / clicks / scrolls, to be polite to the site.
        public int PageDelayMs { get; set; } = 3000;

        // How long to wait for a page change, new items or a navigation before giving up.
        public int PageTimeoutMs { get; set; } = 30000;

        public string ItemSelector { get; set; } = string.Empty;
        public string NameSelector { get; set; } = string.Empty;
        public string PriceSelector { get; set; } = string.Empty;
        public string OldPriceSelector { get; set; } = string.Empty;
        public string ImageSelector { get; set; } = string.Empty;

        // Web Crawling Properties
        public string? CategorySelector { get; set; }

        // Optional regexes applied to discovered category URLs. A URL is kept when it matches
        // CategoryIncludePattern (if set) and does not match CategoryExcludePattern (if set).
        public string? CategoryIncludePattern { get; set; }
        public string? CategoryExcludePattern { get; set; }

        public string? PriceCulture { get; set; } // e.g. "de-DE", "en-US"

        // For stores that format the old (list) price differently from the current price.
        // Falls back to PriceCulture when not set.
        public string? OldPriceCulture { get; set; }

        public string? TargetUrl { get; set; }

        public decimal PriceMultiplier { get; set; } = 1.0m;
        public decimal OldPriceMultiplier { get; set; } = 1.0m;

        // Every property is a string, number or nullable string, so a shallow copy is a full copy.
        // Use this instead of copying fields by hand, so new fields can't be forgotten.
        public ScraperConfig Clone() => (ScraperConfig)MemberwiseClone();
    }
}
