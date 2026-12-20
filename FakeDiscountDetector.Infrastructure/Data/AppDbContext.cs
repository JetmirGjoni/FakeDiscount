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
        /// Two processes (Web and Worker) share one database file: WAL lets the web app read while
        /// the worker writes. The setting is stored in the file; both apps set it at startup so it
        /// holds whichever starts first.
        /// </summary>
        public void ConfigureSqlite()
        {
            Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        }

        /// <summary>
        /// Daily upkeep: folds the WAL back into the database file and truncates it (it otherwise
        /// only shrinks when no reader is active), and refreshes the query planner's statistics.
        /// </summary>
        public void RunMaintenance()
        {
            Database.ExecuteSqlRaw("PRAGMA wal_checkpoint(TRUNCATE);");
            Database.ExecuteSqlRaw("PRAGMA optimize;");
        }

        /// <summary>
        /// Writes a consistent, compacted copy of the live database to <paramref name="path"/>
        /// (VACUUM INTO works while other connections keep reading and writing).
        /// </summary>
        public void BackupTo(string path)
        {
            if (File.Exists(path)) File.Delete(path);
#pragma warning disable EF1002 // the path is ours, not user input; VACUUM INTO cannot take a parameter
            Database.ExecuteSqlRaw($"VACUUM INTO '{path.Replace("'", "''")}';");
#pragma warning restore EF1002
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
