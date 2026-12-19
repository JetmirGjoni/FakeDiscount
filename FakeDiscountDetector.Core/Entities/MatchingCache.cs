using System;

namespace FakeDiscountDetector.Core.Entities
{
    /// <summary>Cached embedding of a standardised product name.</summary>
    public class NameEmbedding
    {
        public string Text { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public byte[] Vector { get; set; } = Array.Empty<byte>();
    }

    /// <summary>Cached answer to "are these two listings the same product?".</summary>
    public class MatchJudgement
    {
        public string PairKey { get; set; } = string.Empty;
        public bool IsMatch { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    /// <summary>Small key/value store for app state, such as which matcher version grouped the products.</summary>
    public class AppSetting
    {
        public string Key { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
    }
}
