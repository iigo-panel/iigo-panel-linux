using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace IIGO.Linux.Sites
{
    /// <summary>For "dotnet ef migrations add" only, so the tools don't start the panel</summary>
    internal sealed class SitesDbContextFactory : IDesignTimeDbContextFactory<SitesDbContext>
    {
        public SitesDbContext CreateDbContext(string[] args) =>
            new(new DbContextOptionsBuilder<SitesDbContext>()
                .UseSqlite("Data Source=design.db", x => x.MigrationsHistoryTable(SitesDbContext.MigrationsHistoryTable))
                .Options);
    }
}
