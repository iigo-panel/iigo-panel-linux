using IIGO.Linux.Services;
using IIGO.Linux.Sites;
using IIGO.Linux.WebServers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IIGO.Linux.Tests
{
    /// <summary>The site service with a real database and the nginx driver against a fake nginx</summary>
    public class SiteServiceTests : IDisposable
    {
        readonly TempFolder folder = new();
        readonly FakeCommandRunner commands = new();
        readonly ServiceProvider services;

        public SiteServiceTests()
        {
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddSingleton<ICommandRunner>(commands);
            collection.AddDbContextFactory<SitesDbContext>(options => options.UseSqlite(
                $"Data Source={Path.Combine(folder.Path, "test.db")};Pooling=false", x => x.MigrationsHistoryTable(SitesDbContext.MigrationsHistoryTable)));
            collection.Configure<WebServerOptions>(options =>
            {
                options.Kind = "nginx";
                options.NginxDirectory = Path.Combine(folder.Path, "nginx");
                options.UseSystemd = true;
            });
            collection.AddSingleton<WebServerProvider>();
            collection.AddSingleton<SiteService>();
            services = collection.BuildServiceProvider();

            Directory.CreateDirectory(Path.Combine(folder.Path, "nginx", "conf.d"));
            using var db = services.GetRequiredService<IDbContextFactory<SitesDbContext>>().CreateDbContext();
            db.Database.Migrate();
        }

        public void Dispose()
        {
            services.Dispose();
            folder.Dispose();
        }

        SiteService Sites => services.GetRequiredService<SiteService>();

        string ConfFile(int id) => Path.Combine(folder.Path, "nginx", "conf.d", $"iigo-{id}.conf");

        static SiteSettings Settings(string host = "example.com") => new()
        {
            RootPath = "/var/www/example",
            Bindings = [new SiteBinding { HostName = host }],
        };

        [Fact]
        public async Task Create_SavesTheSiteAndWritesItsFile()
        {
            var result = await Sites.CreateAsync(" Example ", Settings(), cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(result.Succeeded, result.Message);
            var site = Assert.Single(await Sites.ListAsync(TestContext.Current.CancellationToken));
            Assert.Equal("Example", site.Name);
            Assert.Contains("server_name example.com;", File.ReadAllText(ConfFile(site.Id)));
        }

        [Fact]
        public async Task Create_RefusedByNginxSavesNothing()
        {
            commands.Respond = command => command == "nginx -t" ? new CommandResult(1, "", "nginx: [emerg] bind() failed") : new CommandResult(0, "", "");

            var result = await Sites.CreateAsync("Example", Settings(), cancellationToken: TestContext.Current.CancellationToken);

            Assert.False(result.Succeeded);
            Assert.Contains("bind() failed", result.Output);
            Assert.Empty(await Sites.ListAsync(TestContext.Current.CancellationToken));
            Assert.Empty(Directory.GetFiles(Path.Combine(folder.Path, "nginx", "conf.d")));
        }

        [Fact]
        public async Task Create_InvalidValuesTouchNothing()
        {
            var result = await Sites.CreateAsync("Example", new SiteSettings { RootPath = "/var/www; }", Bindings = [new SiteBinding()] },
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.False(result.Succeeded);
            Assert.Contains("RootPath", result.Errors!.Keys);
            Assert.Empty(commands.Commands);
        }

        [Fact]
        public async Task Create_DuplicateNameOrBindingIsRefused()
        {
            await Sites.CreateAsync("Example", Settings(), cancellationToken: TestContext.Current.CancellationToken);

            var sameName = await Sites.CreateAsync("EXAMPLE", Settings("other.com"), cancellationToken: TestContext.Current.CancellationToken);
            var sameBinding = await Sites.CreateAsync("Other", Settings(), cancellationToken: TestContext.Current.CancellationToken);

            Assert.Contains("Name", sameName.Errors!.Keys);
            Assert.Contains("Bindings[0]", sameBinding.Errors!.Keys);
        }

        [Fact]
        public async Task Update_RefusedByNginxKeepsTheSavedSettings()
        {
            var created = await Sites.CreateAsync("Example", Settings(), cancellationToken: TestContext.Current.CancellationToken);
            var id = created.Site!.Id;
            var before = File.ReadAllText(ConfFile(id));
            commands.Respond = command => command == "nginx -t" ? new CommandResult(1, "", "failed") : new CommandResult(0, "", "");

            var result = await Sites.UpdateAsync(id, site => site.Settings.RootPath = "/srv/elsewhere", TestContext.Current.CancellationToken);

            Assert.False(result.Succeeded);
            Assert.Equal("/var/www/example", (await Sites.GetAsync(id, TestContext.Current.CancellationToken))!.Settings.RootPath);
            Assert.Equal(before, File.ReadAllText(ConfFile(id)));
        }

        [Fact]
        public async Task StopStartAndDelete()
        {
            var id = (await Sites.CreateAsync("Example", Settings(), cancellationToken: TestContext.Current.CancellationToken)).Site!.Id;

            Assert.True((await Sites.SetEnabledAsync(id, false, TestContext.Current.CancellationToken)).Succeeded);
            Assert.False(File.Exists(ConfFile(id)));
            Assert.Equal("Stopped", (await Sites.GetAsync(id, TestContext.Current.CancellationToken))!.State);

            Assert.True((await Sites.SetEnabledAsync(id, true, TestContext.Current.CancellationToken)).Succeeded);
            Assert.True(File.Exists(ConfFile(id)));

            Assert.True((await Sites.DeleteAsync(id, TestContext.Current.CancellationToken)).Succeeded);
            Assert.False(File.Exists(ConfFile(id)));
            Assert.Null(await Sites.GetAsync(id, TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task Delete_RefusedByNginxKeepsTheSite()
        {
            var id = (await Sites.CreateAsync("Example", Settings(), cancellationToken: TestContext.Current.CancellationToken)).Site!.Id;
            commands.Respond = command => command == "nginx -t" ? new CommandResult(1, "", "failed") : new CommandResult(0, "", "");

            Assert.False((await Sites.DeleteAsync(id, TestContext.Current.CancellationToken)).Succeeded);
            Assert.NotNull(await Sites.GetAsync(id, TestContext.Current.CancellationToken));
            Assert.True(File.Exists(ConfFile(id)));
        }

        [Fact]
        public async Task RewriteAll_ReportsWhatChanged()
        {
            var id = (await Sites.CreateAsync("Example", Settings(), cancellationToken: TestContext.Current.CancellationToken)).Site!.Id;
            Assert.Equal("Every site's file was up to date.", (await Sites.RewriteAllAsync(TestContext.Current.CancellationToken)).Notice);

            File.WriteAllText(ConfFile(id), "edited by hand");
            Assert.Equal("Rewrote 1 of 1 site files.", (await Sites.RewriteAllAsync(TestContext.Current.CancellationToken)).Notice);
            Assert.Contains("server_name example.com;", File.ReadAllText(ConfFile(id)));
        }
    }
}
