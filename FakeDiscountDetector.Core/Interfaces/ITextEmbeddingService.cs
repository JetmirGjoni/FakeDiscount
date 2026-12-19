namespace FakeDiscountDetector.Core.Interfaces
{
    public interface ITextEmbeddingService
    {
        /// <summary>
        /// Returns a vector for each text it could embed. Texts it could not embed (no API key,
        /// rate limit, error) are left out, and callers fall back to rules and wording alone.
        /// </summary>
        Task<IReadOnlyDictionary<string, float[]>> GetEmbeddingsAsync(IReadOnlyCollection<string> texts, CancellationToken cancellationToken = default);
    }
}
