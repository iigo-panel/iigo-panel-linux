using IIGO.Linux.Backends;
using IIGO.Linux.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using System.Text.Json;

namespace IIGO.Linux.Sites
{
    /// <summary>
    /// The Linux edition's own tables. They live in the panel's database next to the shared tables, with their own
    /// migration history, so they change without touching the shared schema in IIGO.Core.
    /// </summary>
    public class SitesDbContext(DbContextOptions<SitesDbContext> options) : DbContext(options)
    {
        public const string MigrationsHistoryTable = "__LinuxMigrationsHistory";

        public DbSet<ManagedSite> Sites => Set<ManagedSite>();

        public DbSet<ManagedBackend> Backends => Set<ManagedBackend>();

        public DbSet<BackendEvent> BackendEvents => Set<BackendEvent>();

        public DbSet<ManagedTask> Tasks => Set<ManagedTask>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var site = modelBuilder.Entity<ManagedSite>();
            site.ToTable("LinuxSite");
            site.Property(x => x.Name).HasMaxLength(100).IsRequired();
            site.HasIndex(x => x.Name).IsUnique();
            site.Ignore(x => x.FileStem);
            site.Ignore(x => x.State);

            // One JSON column: the settings are always read and written whole, and never queried
            site.Property(x => x.Settings)
                .HasColumnName("SettingsJson")
                .IsRequired()
                .HasConversion(
                    value => JsonSerializer.Serialize(value, SiteJson.Options),
                    json => JsonSerializer.Deserialize<SiteSettings>(json, SiteJson.Options) ?? new SiteSettings(),
                    new ValueComparer<SiteSettings>(
                        (a, b) => JsonSerializer.Serialize(a, SiteJson.Options) == JsonSerializer.Serialize(b, SiteJson.Options),
                        value => JsonSerializer.Serialize(value, SiteJson.Options).GetHashCode(),
                        value => value.Clone()));

            var backend = modelBuilder.Entity<ManagedBackend>();
            backend.ToTable("LinuxBackend");
            backend.Property(x => x.Name).HasMaxLength(40).IsRequired();
            backend.HasIndex(x => x.Name).IsUnique();
            backend.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            backend.Ignore(x => x.UnitName);
            backend.Ignore(x => x.IsSystemdUnit);
            backend.Ignore(x => x.PoolName);
            backend.Property(x => x.Settings)
                .HasColumnName("SettingsJson")
                .IsRequired()
                .HasConversion(
                    value => JsonSerializer.Serialize(value, BackendJson.Options),
                    json => JsonSerializer.Deserialize<BackendSettings>(json, BackendJson.Options) ?? new BackendSettings(),
                    new ValueComparer<BackendSettings>(
                        (a, b) => JsonSerializer.Serialize(a, BackendJson.Options) == JsonSerializer.Serialize(b, BackendJson.Options),
                        value => JsonSerializer.Serialize(value, BackendJson.Options).GetHashCode(),
                        value => value.Clone()));

            var backendEvent = modelBuilder.Entity<BackendEvent>();
            backendEvent.ToTable("LinuxBackendEvent");
            backendEvent.Property(x => x.BackendName).HasMaxLength(40).IsRequired();
            backendEvent.Property(x => x.Kind).HasMaxLength(20).IsRequired();
            backendEvent.Property(x => x.Details).HasMaxLength(500);
            backendEvent.HasIndex(x => new { x.BackendName, x.Time });

            var task = modelBuilder.Entity<ManagedTask>();
            task.ToTable("LinuxTask");
            task.Property(x => x.Name).HasMaxLength(40).IsRequired();
            task.HasIndex(x => x.Name).IsUnique();
            task.Ignore(x => x.ServiceName);
            task.Ignore(x => x.TimerName);
            task.Property(x => x.Settings)
                .HasColumnName("SettingsJson")
                .IsRequired()
                .HasConversion(
                    value => JsonSerializer.Serialize(value, TaskJson.Options),
                    json => JsonSerializer.Deserialize<TaskSettings>(json, TaskJson.Options) ?? new TaskSettings(),
                    new ValueComparer<TaskSettings>(
                        (a, b) => JsonSerializer.Serialize(a, TaskJson.Options) == JsonSerializer.Serialize(b, TaskJson.Options),
                        value => JsonSerializer.Serialize(value, TaskJson.Options).GetHashCode(),
                        value => value.Clone()));
        }
    }
}
