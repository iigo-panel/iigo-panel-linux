using IIGO.Linux.Backends;
using IIGO.Linux.Services;
using IIGO.Linux.Sites;
using IIGO.Linux.WebServers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IIGO.Linux.Tests
{
    /// <summary>The backend service with a real database, against a fake systemd and PHP-FPM</summary>
    public class BackendServiceTests : IDisposable
    {
        readonly TempFolder folder = new();
        readonly FakeCommandRunner commands = new();
        readonly ServiceProvider services;

        // What the fake systemd says about the program after it's started
        string programState = "ActiveState=active\nSubState=running\nLoadState=loaded\nMainPID=4242\nNRestarts=0\nMemoryCurrent=52428800\nActiveEnterTimestamp=@1766000000\n";
        readonly Dictionary<string, CommandResult> overrides = [];

        public BackendServiceTests()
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
                options.PhpSocketDirectory = Path.Combine(folder.Path, "run-php");
                options.UseSystemd = true;
            });
            collection.Configure<BackendOptions>(options =>
            {
                options.SystemdDirectory = Path.Combine(folder.Path, "systemd");
                options.EnvironmentDirectory = Path.Combine(folder.Path, "env");
                options.PhpDirectory = Path.Combine(folder.Path, "php");
                options.WebServerUser = "www-data";
                options.UseSystemd = true;
            });
            collection.AddSingleton<WebServerProvider>();
            collection.AddSingleton<BackendService>();
            services = collection.BuildServiceProvider();

            Directory.CreateDirectory(Path.Combine(folder.Path, "php", "8.3", "fpm", "pool.d"));
            Directory.CreateDirectory(Path.Combine(folder.Path, "run-php"));
            using var db = services.GetRequiredService<IDbContextFactory<SitesDbContext>>().CreateDbContext();
            db.Database.Migrate();

            Backends.StartCheckDelay = TimeSpan.Zero;
            commands.Respond = Respond;
        }

        public void Dispose()
        {
            services.Dispose();
            folder.Dispose();
        }

        BackendService Backends => services.GetRequiredService<BackendService>();

        static CancellationToken Ct => TestContext.Current.CancellationToken;

        string UnitFile => Path.Combine(folder.Path, "systemd", "iigo-backend-shop-api.service");
        string EnvironmentFile => Path.Combine(folder.Path, "env", "iigo-backend-shop-api.env");
        string PoolFile => Path.Combine(folder.Path, "php", "8.3", "fpm", "pool.d", "iigo-wordpress.conf");

        CommandResult Respond(string command)
        {
            foreach (var (prefix, result) in overrides)
            {
                if (command.StartsWith(prefix, StringComparison.Ordinal))
                    return result;
            }
            if (command.StartsWith("systemctl show --timestamp=unix iigo-backend-", StringComparison.Ordinal))
                return new CommandResult(0, programState, "");
            // Not running until the panel starts it
            if (command.StartsWith("systemctl is-active iigo-backend-", StringComparison.Ordinal))
                return new CommandResult(3, "inactive", "");
            return new CommandResult(0, "", "");
        }

        static ManagedBackend Program(string name = "shop-api") => new()
        {
            Name = name,
            Kind = BackendKind.Systemd,
            Enabled = true,
            Settings = new BackendSettings
            {
                Command = "/usr/bin/dotnet /srv/shop-api/Shop.Api.dll",
                User = "shop",
                Address = "http://127.0.0.1:5001",
                Environment = [new EnvironmentVariable { Name = "DB_PASSWORD", Value = "s3cret" }],
            },
        };

        static ManagedBackend Pool() => new()
        {
            Name = "wordpress",
            Kind = BackendKind.PhpFpm,
            Enabled = true,
            Settings = new BackendSettings { PhpVersion = "8.3", User = "wordpress" },
        };

        [Fact]
        public async Task CreateProgram_WritesItsFilesThenStartsIt()
        {
            var result = await Backends.CreateAsync(Program(), Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.Null(result.Error);
            Assert.Equal("Saved and started.", result.Notice);
            Assert.Contains("ExecStart=/usr/bin/dotnet /srv/shop-api/Shop.Api.dll", File.ReadAllText(UnitFile));
            Assert.Contains($"EnvironmentFile={EnvironmentFile}", File.ReadAllText(UnitFile));
            Assert.DoesNotContain("s3cret", File.ReadAllText(UnitFile));
            Assert.Contains("DB_PASSWORD=\"s3cret\"", File.ReadAllText(EnvironmentFile));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(EnvironmentFile));

            Assert.Contains("getent passwd shop", commands.Commands);
            var applied = commands.Commands.SkipWhile(x => !x.StartsWith("systemctl daemon-reload", StringComparison.Ordinal)).Take(5).ToList();
            Assert.Equal(
                ["systemctl daemon-reload", $"systemd-analyze verify {UnitFile}", "systemctl enable iigo-backend-shop-api.service",
                 "systemctl is-active iigo-backend-shop-api.service", "systemctl start iigo-backend-shop-api.service"],
                applied);
            Assert.Single(await Backends.ListAsync(Ct));
        }

        [Fact]
        public async Task CreateProgram_RefusedBySystemdSavesNothing()
        {
            overrides["systemd-analyze verify"] = new CommandResult(1, "", "Unknown key name 'Bogus' in section 'Service'");

            var result = await Backends.CreateAsync(Program(), Ct);

            Assert.False(result.Succeeded);
            Assert.Contains("Bogus", result.Output);
            Assert.Empty(await Backends.ListAsync(Ct));
            Assert.False(File.Exists(UnitFile));
            Assert.False(File.Exists(EnvironmentFile));
            // Reloaded again after the files were taken away
            Assert.Equal(2, commands.Commands.Count(x => x == "systemctl daemon-reload"));
        }

        [Fact]
        public async Task CreateProgram_ThatExitsAtOnceIsKeptWithTheReason()
        {
            programState = "ActiveState=failed\nSubState=failed\nLoadState=loaded\nMainPID=0\nNRestarts=0\n";
            overrides["journalctl"] = new CommandResult(0, "Unhandled exception. System.IO.FileNotFoundException: appsettings.json", "");

            var result = await Backends.CreateAsync(Program(), Ct);

            Assert.True(result.Succeeded);
            Assert.Equal("Saved, but shop-api stopped right after starting.", result.Error);
            Assert.Contains("appsettings.json", result.Output);
            Assert.Single(await Backends.ListAsync(Ct));
            Assert.True(File.Exists(UnitFile));
        }

        const string SiteAccount = "shop:x:997:997:IIGO Panel site:/home/shop:/usr/sbin/nologin\n";

        [Fact]
        public async Task Create_Limited_AllowsAnAccountThePanelMade()
        {
            overrides["getent passwd shop"] = new CommandResult(0, SiteAccount, "");

            var result = await Backends.CreateAsync(Program(), Ct, limited: true);

            Assert.True(result.Succeeded, result.Message);
            Assert.True(File.Exists(UnitFile));
        }

        [Theory]
        [InlineData("root", "root:x:0:0:root:/root:/bin/bash\n")]
        [InlineData("www-data", "www-data:x:33:33:www-data:/var/www:/usr/sbin/nologin\n")]
        // The comment alone isn't enough: user 0 is root, whatever it's called
        [InlineData("toor", "toor:x:0:0:IIGO Panel site:/root:/bin/bash\n")]
        public async Task Create_Limited_RefusesOtherAccounts(string user, string entry)
        {
            overrides[$"getent passwd {user}"] = new CommandResult(0, entry, "");
            var backend = Program();
            backend.Settings.User = user;

            var result = await Backends.CreateAsync(backend, Ct, limited: true);

            Assert.False(result.Succeeded);
            Assert.Contains("Only administrators", result.Errors!["User"]);
            Assert.DoesNotContain(commands.Commands, x => x.StartsWith("systemctl", StringComparison.Ordinal));
            Assert.False(File.Exists(UnitFile));
        }

        [Fact]
        public async Task Create_Limited_RefusesAGroup()
        {
            overrides["getent passwd shop"] = new CommandResult(0, SiteAccount, "");
            var backend = Program();
            backend.Settings.Group = "docker";

            var result = await Backends.CreateAsync(backend, Ct, limited: true);

            Assert.False(result.Succeeded);
            Assert.Contains("Group", result.Errors!.Keys);
        }

        [Theory]
        [InlineData("http://127.0.0.1:5001", true)]
        [InlineData("http://localhost:5001", true)]
        [InlineData("http://[::1]:5001", true)]
        [InlineData("http://10.0.0.8:8080", false)]
        [InlineData("http://169.254.169.254:80", false)]
        [InlineData("http://internal.example.com:80", false)]
        public async Task Create_Limited_KeepsTheAddressOnThisServer(string address, bool allowed)
        {
            var backend = new ManagedBackend { Name = "shop-api", Kind = BackendKind.External, Enabled = true, Settings = new BackendSettings { Address = address } };

            var result = await Backends.CreateAsync(backend, Ct, limited: true);

            Assert.Equal(allowed, result.Succeeded);
            if (!allowed)
                Assert.Contains("Only administrators", result.Errors!["Address"]);
        }

        [Fact]
        public async Task Update_Limited_LeavesAnAddressAnAdministratorSet()
        {
            var backend = new ManagedBackend { Name = "shop-api", Kind = BackendKind.External, Enabled = true, Settings = new BackendSettings { Address = "http://10.0.0.8:8080" } };
            var id = (await Backends.CreateAsync(backend, Ct)).Backend!.Id;

            var kept = await Backends.UpdateAsync(id, x => { }, Ct, limited: true);
            var moved = await Backends.UpdateAsync(id, x => x.Settings.Address = "http://10.0.0.9:8080", Ct, limited: true);

            Assert.True(kept.Succeeded, kept.Message);
            Assert.Contains("Address", moved.Errors!.Keys);
        }

        [Fact]
        public async Task Update_Limited_RefusesChangesToABackendThatRunsAsRoot()
        {
            var backend = Program();
            backend.Settings.User = "root";
            var created = await Backends.CreateAsync(backend, Ct);
            Assert.True(created.Succeeded, created.Message);
            overrides["getent passwd root"] = new CommandResult(0, "root:x:0:0:root:/root:/bin/bash\n", "");

            var result = await Backends.UpdateAsync(created.Backend!.Id, x => x.Settings.Command = "/bin/sh -c id", Ct, limited: true);

            Assert.False(result.Succeeded);
            Assert.Contains("User", result.Errors!.Keys);
            Assert.DoesNotContain("/bin/sh", File.ReadAllText(UnitFile));
        }

        [Fact]
        public async Task Create_UnknownAccountTouchesNothing()
        {
            overrides["getent passwd"] = new CommandResult(2, "", "");

            var result = await Backends.CreateAsync(Program(), Ct);

            Assert.False(result.Succeeded);
            Assert.Contains("User", result.Errors!.Keys);
            Assert.DoesNotContain(commands.Commands, x => x.StartsWith("systemctl", StringComparison.Ordinal));
            Assert.False(File.Exists(UnitFile));
        }

        [Fact]
        public async Task Create_DuplicateNameIsRefused()
        {
            Assert.True((await Backends.CreateAsync(Program(), Ct)).Succeeded);

            var result = await Backends.CreateAsync(Program(), Ct);

            Assert.False(result.Succeeded);
            Assert.Contains("Name", result.Errors!.Keys);
        }

        [Fact]
        public async Task Update_KeepsTheNameAndRestartsTheProgram()
        {
            var created = (await Backends.CreateAsync(Program(), Ct)).Backend!;
            overrides["systemctl is-active iigo-backend-"] = new CommandResult(0, "active", "");
            commands.Commands.Clear();

            var result = await Backends.UpdateAsync(created.Id, x =>
            {
                x.Name = "renamed";
                x.Settings.MemoryLimitMb = 256;
            }, Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.Equal("Saved and restarted.", result.Notice);
            Assert.Equal("shop-api", (await Backends.GetAsync(created.Id, Ct))!.Name);
            Assert.Contains("MemoryMax=256M", File.ReadAllText(UnitFile));
            Assert.Contains("systemctl restart iigo-backend-shop-api.service", commands.Commands);
        }

        [Fact]
        public async Task Update_WithNoChangeDoesNotRestart()
        {
            var created = (await Backends.CreateAsync(Program(), Ct)).Backend!;
            overrides["systemctl is-active iigo-backend-"] = new CommandResult(0, "active", "");
            commands.Commands.Clear();

            var result = await Backends.UpdateAsync(created.Id, _ => { }, Ct);

            Assert.Equal("Nothing changed.", result.Notice);
            Assert.DoesNotContain(commands.Commands, x => x.Contains("restart", StringComparison.Ordinal));
        }

        [Fact]
        public async Task Stop_DisablesTheService()
        {
            var created = (await Backends.CreateAsync(Program(), Ct)).Backend!;

            var result = await Backends.SetEnabledAsync(created.Id, false, Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.Contains("systemctl disable --now iigo-backend-shop-api.service", commands.Commands);
            Assert.False((await Backends.GetAsync(created.Id, Ct))!.Enabled);
            Assert.True(File.Exists(UnitFile));
        }

        [Fact]
        public async Task DeleteProgram_RemovesItsFiles()
        {
            var created = (await Backends.CreateAsync(Program(), Ct)).Backend!;

            var result = await Backends.DeleteAsync(created.Id, Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.False(File.Exists(UnitFile));
            Assert.False(File.Exists(EnvironmentFile));
            Assert.Contains("systemctl disable --now iigo-backend-shop-api.service", commands.Commands);
            Assert.Empty(await Backends.ListAsync(Ct));
        }

        [Fact]
        public async Task CreatePool_WritesThePoolAndReloadsPhpFpm()
        {
            File.WriteAllText(Path.Combine(folder.Path, "run-php", "iigo-wordpress.sock"), "");

            var result = await Backends.CreateAsync(Pool(), Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.Equal("Saved. PHP-FPM runs the pool.", result.Notice);
            var pool = File.ReadAllText(PoolFile);
            Assert.Contains("[iigo-wordpress]", pool);
            var socket = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<WebServerOptions>>().Value.PhpSocket("wordpress");
            Assert.Contains($"listen = {socket}\n", pool);
            Assert.Contains("listen.owner = www-data", pool);
            Assert.Contains(commands.Commands, x => x.EndsWith("php-fpm8.3 -t", StringComparison.Ordinal));
            Assert.Contains("systemctl reload php8.3-fpm", commands.Commands);
        }

        [Fact]
        public async Task CreatePool_RefusedByPhpFpmSavesNothing()
        {
            overrides["/usr/sbin/php-fpm8.3 -t"] = new CommandResult(78, "", "ERROR: [pool iigo-wordpress] user has not been defined");
            overrides["php-fpm8.3 -t"] = overrides["/usr/sbin/php-fpm8.3 -t"];

            var result = await Backends.CreateAsync(Pool(), Ct);

            Assert.False(result.Succeeded);
            Assert.Contains("user has not been defined", result.Output);
            Assert.False(File.Exists(PoolFile));
            Assert.Empty(await Backends.ListAsync(Ct));
            Assert.DoesNotContain(commands.Commands, x => x.StartsWith("systemctl reload", StringComparison.Ordinal));
        }

        [Fact]
        public async Task CreatePool_PhpVersionThatIsNotInstalledIsRefused()
        {
            var pool = Pool();
            pool.Settings.PhpVersion = "7.4";

            var result = await Backends.CreateAsync(pool, Ct);

            Assert.False(result.Succeeded);
            Assert.Contains("PhpVersion", result.Errors!.Keys);
        }

        [Fact]
        public async Task StopPool_RemovesThePoolFile()
        {
            File.WriteAllText(Path.Combine(folder.Path, "run-php", "iigo-wordpress.sock"), "");
            var created = (await Backends.CreateAsync(Pool(), Ct)).Backend!;

            var result = await Backends.SetEnabledAsync(created.Id, false, Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.False(File.Exists(PoolFile));
        }

        [Fact]
        public async Task DeletePool_IsRefusedWhileASiteRunsItsPhp()
        {
            File.WriteAllText(Path.Combine(folder.Path, "run-php", "iigo-wordpress.sock"), "");
            var created = (await Backends.CreateAsync(Pool(), Ct)).Backend!;
            await using (var db = await services.GetRequiredService<IDbContextFactory<SitesDbContext>>().CreateDbContextAsync(Ct))
            {
                db.Sites.Add(new ManagedSite
                {
                    Name = "News",
                    Settings = new SiteSettings { ContentKind = SiteContentKind.Php, RootPath = "/var/www/news", Backend = "wordpress", Bindings = [new SiteBinding()] },
                });
                await db.SaveChangesAsync(Ct);
            }

            var result = await Backends.DeleteAsync(created.Id, Ct);

            Assert.False(result.Succeeded);
            Assert.Contains("News runs its PHP with this backend", result.Error);
            Assert.True(File.Exists(PoolFile));
        }

        [Fact]
        public async Task External_IsOnlySaved()
        {
            var result = await Backends.CreateAsync(new ManagedBackend
            {
                Name = "legacy",
                Kind = BackendKind.External,
                Settings = new BackendSettings { Address = "http://10.0.0.8:8080" },
            }, Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.Empty(commands.Commands);
            Assert.Empty(Backends.Render(result.Backend!));
        }

        [Fact]
        public async Task Status_ReadsSystemd()
        {
            var created = (await Backends.CreateAsync(Program(), Ct)).Backend!;

            var status = await Backends.GetStatusAsync(created, Ct);

            Assert.Equal("Running", status.State);
            Assert.Equal(4242, status.MainPid);
            Assert.Equal(52428800, status.MemoryBytes);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1766000000).UtcDateTime, status.Since);
        }

        [Fact]
        public void UsedBy_FindsPhpSitesAndProxies()
        {
            var sites = new[]
            {
                new ManagedSite { Name = "News", Settings = new SiteSettings { ContentKind = SiteContentKind.Php, Backend = "wordpress" } },
                new ManagedSite { Name = "Shop", Settings = new SiteSettings { ContentKind = SiteContentKind.Proxy, Upstream = "http://127.0.0.1:5001" } },
                new ManagedSite
                {
                    Name = "Admin",
                    Settings = new SiteSettings { Locations = [new SiteLocation { Path = "/api", Kind = LocationKind.Proxy, Target = "http://127.0.0.1:5001" }] },
                },
                new ManagedSite { Name = "Other", Settings = new SiteSettings { ContentKind = SiteContentKind.Proxy, Upstream = "http://127.0.0.1:9000" } },
            };

            Assert.Equal(["News"], BackendService.UsedBy(Pool(), sites));
            Assert.Equal(["Admin", "Shop"], BackendService.UsedBy(Program(), sites));
        }

        [Theory]
        [InlineData("ActiveState=active\nSubState=running\nMainPID=7\nNRestarts=2", true, "Running", 7, 2)]
        [InlineData("ActiveState=activating\nSubState=start", true, "Starting", null, 0)]
        [InlineData("ActiveState=activating\nSubState=auto-restart\nNRestarts=9", true, "Failed", null, 9)]
        [InlineData("ActiveState=failed\nSubState=failed", true, "Failed", null, 0)]
        [InlineData("ActiveState=inactive\nSubState=dead", false, "Stopped", null, 0)]
        [InlineData("ActiveState=inactive\nSubState=dead", true, "Failed", null, 0)]
        [InlineData("LoadState=not-found\nActiveState=inactive", true, "Failed", null, 0)]
        public void ParseSystemdShow_ReadsTheState(string output, bool enabled, string state, int? pid, int restarts)
        {
            var status = BackendService.ParseSystemdShow(output, enabled);

            Assert.Equal(state, status.State);
            Assert.Equal(pid, status.MainPid);
            Assert.Equal(restarts, status.Restarts);
        }

        [Fact]
        public void ParseSystemdShow_IgnoresMemoryItCannotCount()
        {
            // systemd prints the largest number when memory accounting is off
            var status = BackendService.ParseSystemdShow("ActiveState=active\nMainPID=7\nMemoryCurrent=18446744073709551615", true);

            Assert.Null(status.MemoryBytes);
        }
    }
}
