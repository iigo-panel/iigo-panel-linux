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

        static CancellationToken Ct => TestContext.Current.CancellationToken;

        async Task AddBackendAsync(string address)
        {
            await using var db = await services.GetRequiredService<IDbContextFactory<SitesDbContext>>().CreateDbContextAsync(Ct);
            db.Backends.Add(new Backends.ManagedBackend
            {
                Name = "shop-api",
                Kind = Backends.BackendKind.External,
                Settings = new Backends.BackendSettings { Address = address },
            });
            await db.SaveChangesAsync(Ct);
        }

        [Theory]
        [InlineData("/var/www/example", true)]
        [InlineData("/home/shop/www", true)]
        [InlineData("/srv/app/current", true)]
        [InlineData("/etc", false)]
        [InlineData("/var/lib/iigo-panel", false)]
        [InlineData("/var/wwwroot", false)]
        // The folder itself would serve every site in it
        [InlineData("/home", false)]
        [InlineData("/", false)]
        public async Task Create_Limited_KeepsFilesToTheSiteFolders(string root, bool allowed)
        {
            var settings = Settings();
            settings.RootPath = root;

            var result = await Sites.CreateAsync("Example", settings, cancellationToken: Ct, limited: true);

            Assert.Equal(allowed, result.Succeeded);
            if (!allowed)
            {
                Assert.Contains("Only administrators", result.Errors!["RootPath"]);
                Assert.Empty(await Sites.ListAsync(Ct));
            }
        }

        [Fact]
        public async Task Create_NotLimited_TakesAnyFolder()
        {
            var settings = Settings();
            settings.RootPath = "/opt/app/public";

            Assert.True((await Sites.CreateAsync("Example", settings, cancellationToken: Ct)).Succeeded);
        }

        [Theory]
        [InlineData("http://127.0.0.1:5001", true)]
        [InlineData("http://127.0.0.1:5001/api", true)]
        [InlineData("http://127.0.0.1:5002", false)]
        [InlineData("https://127.0.0.1:5001", false)]
        [InlineData("http://169.254.169.254:80", false)]
        public async Task Create_Limited_OnlyPassesRequestsToABackend(string upstream, bool allowed)
        {
            await AddBackendAsync("http://127.0.0.1:5001");
            var settings = Settings();
            settings.ContentKind = SiteContentKind.Proxy;
            settings.RootPath = null;
            settings.Upstream = upstream;

            var result = await Sites.CreateAsync("Example", settings, cancellationToken: Ct, limited: true);

            Assert.Equal(allowed, result.Succeeded);
            if (!allowed)
                Assert.Contains("Only administrators", result.Errors!["Upstream"]);
        }

        [Fact]
        public async Task Update_Limited_LeavesWhatAnAdministratorSetButRefusesNewValues()
        {
            var settings = Settings();
            settings.RootPath = "/opt/app/public";
            settings.Locations = [new SiteLocation { Path = "/api", Kind = LocationKind.Proxy, Target = "http://10.0.0.8:8080" }];
            var id = (await Sites.CreateAsync("Example", settings, cancellationToken: Ct)).Site!.Id;

            // Another setting changes; the folder and address an administrator chose stay
            var kept = await Sites.UpdateAsync(id, x => x.Settings.Logging = false, Ct, limited: true);
            Assert.True(kept.Succeeded, kept.Message);

            var folder = await Sites.UpdateAsync(id, x => x.Settings.RootPath = "/etc/ssl", Ct, limited: true);
            Assert.Contains("RootPath", folder.Errors!.Keys);

            var location = await Sites.UpdateAsync(id, x => x.Settings.Locations.Add(new SiteLocation { Path = "/files", Target = "/root" }), Ct, limited: true);
            Assert.Contains("Locations[1]", location.Errors!.Keys);

            var address = await Sites.UpdateAsync(id, x => x.Settings.Locations[0].Target = "http://169.254.169.254:80", Ct, limited: true);
            Assert.Contains("Locations[0]", address.Errors!.Keys);

            Assert.Equal("/opt/app/public", (await Sites.GetAsync(id, Ct))!.Settings.RootPath);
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
