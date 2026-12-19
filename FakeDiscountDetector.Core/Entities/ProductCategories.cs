namespace FakeDiscountDetector.Core.Entities
{
    /// <summary>The fixed set of categories the classifiers may assign and the UI filters by.</summary>
    public static class ProductCategories
    {
        public static readonly string[] All =
        {
            "Smartphone", "Audio", "Laptop", "Tablet", "Smartwatch", "Monitor", "TV",
            "Computer Accessories", "Networking", "Gaming Console", "Gaming Accessories",
            "Camera", "Smart Home", "Storage", "Other"
        };
    }
}
