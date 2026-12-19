using FakeDiscountDetector.Core.Entities;

namespace FakeDiscountDetector.Core.Interfaces
{
    /// <summary>Second opinion for pairs the matcher is unsure about.</summary>
    public interface IProductMatchJudge
    {
        /// <summary>False when the judge is not set up (no API key): unsure pairs then stay unmatched.</summary>
        bool IsAvailable { get; }

        /// <summary>True or false, or null when no answer could be had (no API key, error).</summary>
        Task<bool?> AreSameProductAsync(Product a, Product b, CancellationToken cancellationToken = default);
    }
}
