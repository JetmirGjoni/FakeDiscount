using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FakeDiscountDetector.Core.Entities;
using FakeDiscountDetector.Core.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace FakeDiscountDetector.Infrastructure.Data
{
    public class ProductRepository : IProductRepository
    {
        private readonly AppDbContext _context;

        public ProductRepository(AppDbContext context)
        {
            _context = context;
        }

        public async Task<Product?> GetProductByUrlAsync(string url)
        {
            return await _context.Products
                .Include(p => p.PriceHistory)
                .FirstOrDefaultAsync(p => p.Url == url);
        }

        public async Task AddProductAsync(Product product)
        {
            await _context.Products.AddAsync(product);
            await _context.SaveChangesAsync();
        }

        public async Task UpdateProductAsync(Product product)
        {
            // Tracked entities are change-detected already; Update() would mark the whole
            // graph (every price record) as modified and rewrite it.
            if (_context.Entry(product).State == EntityState.Detached)
            {
                _context.Products.Update(product);
            }
            await _context.SaveChangesAsync();
        }

        public async Task AddPriceRecordAsync(PriceRecord priceRecord)
        {
            await _context.PriceRecords.AddAsync(priceRecord);
            await _context.SaveChangesAsync();
        }

        public async Task<List<Product>> GetAllProductsAsync()
        {
            return await _context.Products
                .Include(p => p.PriceHistory)
                .ToListAsync();
        }

        public async Task<Product?> GetProductByIdAsync(int id)
        {
            return await _context.Products
                .Include(p => p.PriceHistory)
                .FirstOrDefaultAsync(p => p.Id == id);
        }

        public async Task<List<Product>> GetUngroupedProductsAsync()
        {
            return await _context.Products
                .Where(p => p.GroupId == null)
                .ToListAsync();
        }

        public async Task<List<Product>> GetProductsAsync(string? searchTerm, int pageIndex, int pageSize, string? category = null)
        {
            var query = Filter(searchTerm, category);

            return await query
                .OrderByDescending(p => p.Id) // Show newest first
                .Skip((pageIndex - 1) * pageSize)
                .Take(pageSize)
                .Include(p => p.PriceHistory)
                .ToListAsync();
        }

        public async Task<int> GetTotalCountAsync(string? searchTerm, string? category = null)
        {
            return await Filter(searchTerm, category).CountAsync();
        }

        public async Task<List<Product>> GetProductsInGroupAsync(Guid groupId, int excludeProductId)
        {
            return await _context.Products
                .Where(p => p.GroupId == groupId && p.Id != excludeProductId)
                .Include(p => p.PriceHistory)
                .ToListAsync();
        }

        /// <summary>Products without their price history: matching only needs names and stores.</summary>
        public async Task<List<Product>> GetAllProductsForMatchingAsync()
        {
            return await _context.Products.ToListAsync();
        }

        public Task<bool> AnyUngroupedAsync() => _context.Products.AnyAsync(p => p.GroupId == null);

        public async Task ResetAllGroupsAsync()
        {
            await _context.Products.ExecuteUpdateAsync(s => s.SetProperty(p => p.GroupId, (Guid?)null));
            _context.ChangeTracker.Clear();
        }

        public Task SaveChangesAsync() => _context.SaveChangesAsync();

        public async Task<string?> GetSettingAsync(string key)
        {
            return (await _context.AppSettings.FindAsync(key))?.Value;
        }

        public async Task SetSettingAsync(string key, string value)
        {
            var row = await _context.AppSettings.FindAsync(key);
            if (row == null) _context.AppSettings.Add(new AppSetting { Key = key, Value = value });
            else row.Value = value;
            await _context.SaveChangesAsync();
        }

        private IQueryable<Product> Filter(string? searchTerm, string? category)
        {
            var query = _context.Products.AsQueryable();

            if (!string.IsNullOrWhiteSpace(searchTerm))
            {
                var term = searchTerm.ToLower();
                query = query.Where(p => p.Name.ToLower().Contains(term));
            }

            if (!string.IsNullOrWhiteSpace(category))
            {
                query = query.Where(p => p.Category == category);
            }

            return query;
        }
    }
}
