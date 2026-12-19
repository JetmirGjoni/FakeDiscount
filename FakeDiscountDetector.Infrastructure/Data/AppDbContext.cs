using FakeDiscountDetector.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace FakeDiscountDetector.Infrastructure.Data
{
    public class AppDbContext : DbContext
    {
        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
        {
        }

        public DbSet<Product> Products { get; set; } = null!;
        public DbSet<PriceRecord> PriceRecords { get; set; } = null!;
        public DbSet<NameEmbedding> NameEmbeddings { get; set; } = null!;
        public DbSet<MatchJudgement> MatchJudgements { get; set; } = null!;
        public DbSet<AppSetting> AppSettings { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<Product>()
                .HasIndex(p => p.Url)
                .IsUnique();

            modelBuilder.Entity<PriceRecord>()
                .HasOne(pr => pr.Product)
                .WithMany(p => p.PriceHistory)
                .HasForeignKey(pr => pr.ProductId);

            modelBuilder.Entity<NameEmbedding>().HasKey(e => e.Text);
            modelBuilder.Entity<MatchJudgement>().HasKey(j => j.PairKey);
            modelBuilder.Entity<AppSetting>().HasKey(s => s.Key);
        }

        /// <summary>
        /// EnsureCreated only builds a database that does not exist yet, so tables added later are
        /// created here for databases made before them. Keep in step with the entities above.
        /// </summary>
        public void EnsureMatchingTables()
        {
            Database.ExecuteSqlRaw(@"CREATE TABLE IF NOT EXISTS ""NameEmbeddings"" (
                ""Text"" TEXT NOT NULL CONSTRAINT ""PK_NameEmbeddings"" PRIMARY KEY,
                ""Model"" TEXT NOT NULL,
                ""Vector"" BLOB NOT NULL);");
            Database.ExecuteSqlRaw(@"CREATE TABLE IF NOT EXISTS ""MatchJudgements"" (
                ""PairKey"" TEXT NOT NULL CONSTRAINT ""PK_MatchJudgements"" PRIMARY KEY,
                ""IsMatch"" INTEGER NOT NULL,
                ""CreatedAt"" TEXT NOT NULL);");
            Database.ExecuteSqlRaw(@"CREATE TABLE IF NOT EXISTS ""AppSettings"" (
                ""Key"" TEXT NOT NULL CONSTRAINT ""PK_AppSettings"" PRIMARY KEY,
                ""Value"" TEXT NOT NULL);");
        }
    }
}
