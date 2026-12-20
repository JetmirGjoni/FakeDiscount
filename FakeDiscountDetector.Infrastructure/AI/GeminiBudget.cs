using System;

namespace FakeDiscountDetector.Infrastructure.AI
{
    /// <summary>
    /// A per-process cap on Gemini requests per UTC day (Gemini:MaxRequestsPerDay; 0 = no cap),
    /// shared by the classifier, the match judge and the embedding service. Protects the bill if a
    /// bug or a flood of new products makes the app call Gemini over and over. Once the cap is hit
    /// the callers behave as if Gemini were unavailable until midnight UTC.
    /// </summary>
    public static class GeminiBudget
    {
        private static readonly object Lock = new();
        private static DateTime _day = DateTime.UtcNow.Date;
        private static int _used;
        private static bool _warned;

        public static int MaxRequestsPerDay { get; set; }

        public static int UsedToday { get { lock (Lock) { Roll(); return _used; } } }

        /// <summary>Counts one request; false (and nothing counted) when today's cap is used up.</summary>
        public static bool TryConsume()
        {
            lock (Lock)
            {
                Roll();
                if (MaxRequestsPerDay > 0 && _used >= MaxRequestsPerDay)
                {
                    if (!_warned)
                    {
                        Console.WriteLine($"Gemini daily cap of {MaxRequestsPerDay} requests reached; Gemini is off until midnight UTC.");
                        _warned = true;
                    }
                    return false;
                }
                _used++;
                return true;
            }
        }

        private static void Roll()
        {
            var today = DateTime.UtcNow.Date;
            if (today == _day) return;
            _day = today;
            _used = 0;
            _warned = false;
        }
    }
}
