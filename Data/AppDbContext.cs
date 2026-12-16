using Microsoft.EntityFrameworkCore;
using Webezida.Models;

namespace Webezida.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<Source> Sources => Set<Source>();
    public DbSet<NewsItem> NewsItems => Set<NewsItem>();
    public DbSet<NewsItemSource> NewsItemSources => Set<NewsItemSource>();
    public DbSet<GeneratedPost> GeneratedPosts => Set<GeneratedPost>();
    public DbSet<NewsImage> NewsImages => Set<NewsImage>();
    public DbSet<IngestAttempt> IngestAttempts => Set<IngestAttempt>();
    public DbSet<AppSetting> Settings => Set<AppSetting>();
    public DbSet<CollectorLease> CollectorLeases => Set<CollectorLease>();
    public DbSet<TelegramPublication> TelegramPublications => Set<TelegramPublication>();
    public DbSet<InferenceTask> InferenceTasks => Set<InferenceTask>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Source>().HasIndex(x => x.FeedUrl).IsUnique();
        b.Entity<Source>().HasIndex(x => x.Enabled);
        b.Entity<Source>().HasIndex(x => new { x.Enabled, x.Language, x.ContentType });

        b.Entity<NewsItem>().HasIndex(x => x.NormalizedUrl).IsUnique();
        b.Entity<NewsItem>().HasIndex(x => x.Fingerprint);
        b.Entity<NewsItem>().HasIndex(x => x.TitleHash);
        b.Entity<NewsItem>().HasIndex(x => x.Status);
        b.Entity<NewsItem>().HasIndex(x => x.Category);
        // The content axis is a filter in its own right, and the dedupe candidate query is scoped
        // by it, so it needs its own index rather than a scan over the whole table.
        b.Entity<NewsItem>().HasIndex(x => x.ContentType);
        b.Entity<NewsItem>().HasIndex(x => x.PublishedAt);
        b.Entity<NewsItem>().HasIndex(x => x.FetchedAt);
        b.Entity<NewsItem>().HasIndex(x => x.DuplicateOfId);
        b.Entity<NewsItem>()
            .HasOne(x => x.DuplicateOf)
            .WithMany()
            .HasForeignKey(x => x.DuplicateOfId)
            .OnDelete(DeleteBehavior.SetNull);

        // One link per (item, source URL): the same article must never be attached twice, and the
        // database is the only place that can actually guarantee it.
        b.Entity<NewsItemSource>().HasIndex(x => new { x.NewsItemId, x.SourceUrl }).IsUnique();
        b.Entity<NewsItemSource>()
            .HasOne(x => x.NewsItem)
            .WithMany(n => n.LinkedSources)
            .HasForeignKey(x => x.NewsItemId)
            .OnDelete(DeleteBehavior.Cascade);

        b.Entity<GeneratedPost>().HasIndex(x => x.NewsItemId);
        b.Entity<GeneratedPost>().HasIndex(x => x.IsActive);
        b.Entity<GeneratedPost>()
            .HasOne(x => x.NewsItem)
            .WithMany(n => n.Generations)
            .HasForeignKey(x => x.NewsItemId)
            .OnDelete(DeleteBehavior.Cascade);

        b.Entity<NewsImage>().HasIndex(x => x.NewsItemId);
        b.Entity<AppSetting>().HasIndex(x => x.Key).IsUnique();
        // DbInitializer owns the SQLite DDL (EnsureCreated cannot ALTER an existing db),
        // so the entity must point at the table the DDL actually creates.
        b.Entity<AppSetting>().ToTable("AppSettings");
        b.Entity<IngestAttempt>().HasIndex(x => x.NormalizedUrl);
        b.Entity<IngestAttempt>().HasIndex(x => x.Status);
        b.Entity<CollectorLease>().HasIndex(x => x.LeaseUntilUtc);
        b.Entity<TelegramPublication>().HasIndex(x => x.NewsItemId).IsUnique();
        b.Entity<TelegramPublication>().HasIndex(x => new { x.Status, x.NextAttemptAt });
        b.Entity<TelegramPublication>()
            .HasOne(x => x.NewsItem)
            .WithMany()
            .HasForeignKey(x => x.NewsItemId)
            .OnDelete(DeleteBehavior.Cascade);
        b.Entity<InferenceTask>().HasIndex(x => x.IdempotencyKey).IsUnique();
        b.Entity<InferenceTask>().HasIndex(x => new { x.Status, x.NextAttemptAt });
        b.Entity<NewsImage>()
            .HasOne(x => x.NewsItem)
            .WithMany()
            .HasForeignKey(x => x.NewsItemId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
