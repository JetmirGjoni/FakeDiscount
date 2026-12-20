using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FakeDiscountDetector.Core.Entities;

namespace FakeDiscountDetector.Core.Interfaces
{
    public interface IProductRepository
    {
        Task<Product?> GetProductByUrlAsync(string url);
        Task AddProductAsync(Product product);
        Task UpdateProductAsync(Product product);
        Task AddPriceRecordAsync(PriceRecord priceRecord);
        Task<List<Product>> GetAllProductsAsync();
        Task<Product?> GetProductByIdAsync(int id);
        Task<List<Product>> GetUngroupedProductsAsync();

        // Search ,Pagination
        Task<List<Product>> GetProductsAsync(string? searchTerm, int pageIndex, int pageSize, string? category = null);
        Task<int> GetTotalCountAsync(string? searchTerm, string? category = null);
        Task<List<Product>> GetProductsInGroupAsync(Guid groupId, int excludeProductId);

        // Matching
        Task<List<Product>> GetAllProductsForMatchingAsync();
        Task<bool> AnyUngroupedAsync();
        Task ResetAllGroupsAsync();
        Task SaveChangesAsync();
        Task<string?> GetSettingAsync(string key);
        Task SetSettingAsync(string key, string value);
    }
}
