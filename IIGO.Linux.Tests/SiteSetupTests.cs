using IIGO.Linux.Accounts;
using IIGO.Linux.Backends;
using IIGO.Linux.Services;
using IIGO.Linux.Sites;
using IIGO.Linux.WebServers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IIGO.Linux.Tests
{
    /// <summary>Sites and backends created with their own system account, against a fake server that remembers its accounts</summary>
    public class SiteSetupTests : IDisposable
    {
        readonly TempFolder folder = new();
        readonly FakeCommandRunner commands = new();
        readonly ServiceProvider services;

        readonly HashSet<string> accounts = ["www-data", "caddy", "root"];
        readonly Dictionary<string, CommandResult> overrides = [];

        public SiteSetupTests()
        {
            var userAdd = Path.Combine(folder.Path, "useradd").Replace('\\', '/');
            File.WriteAllText(userAdd, "");

            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddSingleton<ICommandRunner>(commands);
            collection.AddDbContextFactory<SitesDbContext>(options => options.UseSqlite(
                $"Data Source={Path.Combine(folder.Path, "test.db")};Pooling=false", x => x.MigrationsHistoryTable(SitesDbContext.MigrationsHistoryTable)));
            collection.Configure<WebServerOptions>(options =>
            {
                options.Kind = "nginx";
                options.NginxDirectory = Path.Combine(folder.Path, "nginx");
                options.CaddyFile = Path.Combine(folder.Path, "caddy", "Caddyfile");
                // Goes into nginx's file, which takes no drive letter or backslash; without them Windows still finds the folder
                options.PhpSocketDirectory = Path.Combine(folder.Path, "run-php")[(OperatingSystem.IsWindows() ? 2 : 0)..].Replace('\\', '/');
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
            collection.Configure<SiteAccountOptions>(options =>
            {
                options.HomeDirectory = "/iigo-tests-home";
                options.UserAddExecutable = userAdd;
            });
            collection.AddSingleton<WebServerProvider>();
            collection.AddSingleton<SiteService>();
            collection.AddSingleton<BackendService>();
            collection.AddSingleton<SiteAccountService>();
            collection.AddSingleton<SiteSetupService>();
            services = collection.BuildServiceProvider();

            Directory.CreateDirectory(Path.Combine(folder.Path, "nginx", "conf.d"));
            Directory.CreateDirectory(Path.Combine(folder.Path, "caddy"));
            File.WriteAllText(Path.Combine(folder.Path, "caddy", "Caddyfile"), CaddyWebServer.ImportLine + "\n");
            Directory.CreateDirectory(Path.Combine(folder.Path, "php", "8.3", "fpm", "pool.d"));
            Directory.CreateDirectory(Path.Combine(folder.Path, "run-php"));
            using var db = services.GetRequiredService<IDbContextFactory<SitesDbContext>>().CreateDbContext();
            db.Database.Migrate();

            Backends.StartCheckDelay = TimeSpan.Zero;
            services.GetRequiredService<SiteAccountService>().RetryDelay = TimeSpan.Zero;
            commands.Respond = Respond;
        }

        public void Dispose()
        {
            services.Dispose();
            folder.Dispose();
        }

        static CancellationToken Ct => TestContext.Current.CancellationToken;
        BackendService Backends => services.GetRequiredService<BackendService>();
        SiteService Sites => services.GetRequiredService<SiteService>();
        SiteSetupService Setup => services.GetRequiredService<SiteSetupService>();

        string PoolFile(string name) => Path.Combine(folder.Path, "php", "8.3", "fpm", "pool.d", $"iigo-{name}.conf");
        string[] SiteFiles => Directory.GetFiles(Path.Combine(folder.Path, "nginx", "conf.d"));

        // The commands that change accounts, without the program's folder
        List<string> AccountCommands => [.. commands.Commands.Select(x => x[(x.IndexOf("/useradd", StringComparison.Ordinal) is >= 0 and var i ? i + 1 : 0)..])
            .Where(x => x.Split(' ')[0] is "useradd" or "install" or "usermod" or "rmdir" or "gpasswd" or "userdel")];

        CommandResult Respond(string command)
        {
            foreach (var (prefix, result) in overrides)
            {
                if (command.StartsWith(prefix, StringComparison.Ordinal))
                    return result;
            }
            var words = command.Split(' ');
            if (words[0] == "getent")
                return new CommandResult(accounts.Contains(words[2]) ? 0 : 2, "", "");
            if (words[0].EndsWith("/useradd", StringComparison.Ordinal))
                accounts.Add(words[^1]);
            if (words[0] == "userdel")
                accounts.Remove(words[^1]);
            // PHP-FPM opens a pool's socket when it reloads
            if (command == "systemctl reload php8.3-fpm")
            {
                foreach (var pool in Directory.GetFiles(Path.Combine(folder.Path, "php", "8.3", "fpm", "pool.d")))
                    File.WriteAllText(Path.Combine(folder.Path, "run-php", Path.GetFileNameWithoutExtension(pool) + ".sock"), "");
            }
            if (command.StartsWith("systemctl show ", StringComparison.Ordinal))
                return new CommandResult(0, "ActiveState=active\nSubState=running\nLoadState=loaded\nMainPID=4242\n", "");
            if (command.StartsWith("systemctl is-active iigo-backend-", StringComparison.Ordinal))
                return new CommandResult(3, "inactive", "");
            return new CommandResult(0, "", "");
        }

        static SiteSettings Settings(SiteContentKind kind = SiteContentKind.Static) => new()
        {
            ContentKind = kind,
            Bindings = [new SiteBinding { HostName = "example.com" }],
        };

        const string AddUser = "useradd --system --user-group --no-create-home --home-dir /iigo-tests-home/example --shell /usr/sbin/nologin --comment IIGO Panel site example";
        const string AddFolders = "install -d -m 750 -o example -g example /iigo-tests-home/example /iigo-tests-home/example/www";
        static readonly string[] Undo = ["rmdir /iigo-tests-home/example/www /iigo-tests-home/example", "gpasswd --delete www-data example", "userdel example"];

        [Fact]
        public async Task StaticSite_GetsAnAccountTheWebServerCanRead()
        {
            var result = await Setup.CreateSiteAsync("Example", Settings(), true, "example", null, Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.Equal([AddUser, AddFolders, "usermod --append --groups example www-data"], AccountCommands);
            Assert.Equal("/iigo-tests-home/example/www", result.Site!.Settings.RootPath);
            Assert.Contains("root /iigo-tests-home/example/www;", File.ReadAllText(Assert.Single(SiteFiles)));
            Assert.Empty(await Backends.ListAsync(Ct));
            // nginx's workers get the new group when it reloads, so that has to come after
            Assert.True(commands.Commands.IndexOf("systemctl reload nginx") > commands.Commands.IndexOf("usermod --append --groups example www-data"));
            Assert.DoesNotContain(commands.Commands, x => x.StartsWith("systemctl restart", StringComparison.Ordinal));
        }

        [Fact]
        public async Task PhpSite_GetsAPoolThatRunsAsTheAccount()
        {
            var result = await Setup.CreateSiteAsync("Example", Settings(SiteContentKind.Php), true, "example", "8.3", Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.Equal("example", result.Site!.Settings.Backend);
            Assert.Contains("user = example\n", File.ReadAllText(PoolFile("example")));
            Assert.Equal("example", Assert.Single(await Backends.ListAsync(Ct)).Settings.User);
        }

        [Fact]
        public async Task Caddy_RestartsToPickUpTheGroup()
        {
            services.GetRequiredService<Microsoft.Extensions.Options.IOptions<WebServerOptions>>().Value.Kind = "caddy";
            services.GetRequiredService<Microsoft.Extensions.Options.IOptions<BackendOptions>>().Value.WebServerUser = null;

            var result = await Setup.CreateSiteAsync("Example", Settings(), true, "example", null, Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.Contains("usermod --append --groups example caddy", AccountCommands);
            var restart = commands.Commands.IndexOf("systemctl restart caddy");
            Assert.True(restart > commands.Commands.IndexOf("usermod --append --groups example caddy"));
        }

        [Theory]
        [InlineData("root")]
        [InlineData("www-data")]
        [InlineData("Example")]
        [InlineData("a;b")]
        [InlineData("-x")]
        [InlineData("")]
        public async Task ExistingOrInvalidNames_ChangeNothing(string account)
        {
            var result = await Setup.CreateSiteAsync("Example", Settings(), true, account, null, Ct);

            Assert.False(result.Succeeded);
            Assert.Contains("Account", result.Errors!.Keys);
            Assert.Empty(AccountCommands);
            Assert.Empty(await Sites.ListAsync(Ct));
        }

        [Fact]
        public async Task ProblemsWithTheSite_AreFoundBeforeTheAccountIsMade()
        {
            var settings = Settings();
            settings.Bindings[0].HostName = "not a host";

            var result = await Setup.CreateSiteAsync("Example", settings, true, "example", null, Ct);

            Assert.Equal(["Bindings[0]"], result.Errors!.Keys);
            Assert.Empty(AccountCommands);
        }

        [Fact]
        public async Task SiteRefusedByNginx_TakesBackThePoolAndTheAccount()
        {
            overrides["nginx -t"] = new CommandResult(1, "", "[emerg] bind() failed");

            var result = await Setup.CreateSiteAsync("Example", Settings(SiteContentKind.Php), true, "example", "8.3", Ct);

            Assert.False(result.Succeeded);
            Assert.Contains("bind() failed", result.Output);
            Assert.Equal(Undo, AccountCommands[^3..]);
            Assert.False(File.Exists(PoolFile("example")));
            Assert.Empty(await Backends.ListAsync(Ct));
            Assert.Empty(await Sites.ListAsync(Ct));
            Assert.Empty(SiteFiles);
            Assert.DoesNotContain("example", accounts);
        }

        [Fact]
        public async Task AFailedStep_UndoesTheOnesBeforeIt()
        {
            overrides["usermod"] = new CommandResult(1, "", "usermod: cannot lock /etc/group");

            var result = await Setup.CreateSiteAsync("Example", Settings(), true, "example", null, Ct);

            Assert.False(result.Succeeded);
            Assert.Contains("cannot lock", result.Output);
            Assert.Equal(Undo, AccountCommands[^3..]);
            Assert.Empty(await Sites.ListAsync(Ct));
        }

        [Fact]
        public async Task FailedUserAdd_UndoesNothing()
        {
            // Someone else's account by the same name, made in between, must survive
            overrides[Path.Combine(folder.Path, "useradd").Replace('\\', '/')] = new CommandResult(9, "", "useradd: user 'example' already exists");

            var result = await Setup.CreateSiteAsync("Example", Settings(), true, "example", null, Ct);

            Assert.False(result.Succeeded);
            Assert.Equal([AddUser], AccountCommands);
        }

        [Fact]
        public async Task Undo_WaitsForTheAccountsProcesses()
        {
            overrides["nginx -t"] = new CommandResult(1, "", "failed");
            overrides["userdel"] = new CommandResult(8, "", "userdel: user example is currently used by process 42");

            await Setup.CreateSiteAsync("Example", Settings(), true, "example", null, Ct);

            Assert.Equal(5, AccountCommands.Count(x => x == "userdel example"));
        }

        [Fact]
        public async Task PhpPool_RefusesANameABackendHas()
        {
            accounts.Add("other");
            await Backends.CreateAsync(new ManagedBackend { Name = "example", Kind = BackendKind.PhpFpm, Settings = new BackendSettings { PhpVersion = "8.3", User = "other" } }, Ct);

            var result = await Setup.CreateSiteAsync("Example", Settings(SiteContentKind.Php), true, "example", "8.3", Ct);

            Assert.Contains("A backend named example already exists.", result.Errors!["Account"]);
            Assert.Empty(AccountCommands);
        }

        [Fact]
        public async Task Backend_RunsAsItsNewAccount()
        {
            var pool = new ManagedBackend { Name = "example", Kind = BackendKind.PhpFpm, Settings = new BackendSettings { PhpVersion = "8.3", User = "root", Group = "root" } };

            var result = await Setup.CreateBackendAsync(pool, "example", Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.Equal([AddUser, AddFolders, "usermod --append --groups example www-data"], AccountCommands);
            Assert.Equal(("example", null), (result.Backend!.Settings.User, result.Backend.Settings.Group));
        }

        [Fact]
        public async Task Backend_ProblemsAreFoundBeforeTheAccountIsMade()
        {
            var result = await Setup.CreateBackendAsync(new ManagedBackend { Name = "Bad Name", Kind = BackendKind.Systemd, Settings = new BackendSettings { Command = "node app.js" } }, "example", Ct);

            Assert.Equal(["Command", "Name"], result.Errors!.Keys.Order());
            Assert.Empty(AccountCommands);
        }

        [Theory]
        [InlineData("Example.com", "example-com")]
        [InlineData("  My Shop!  ", "my-shop")]
        [InlineData("123 Main", "site-123-main")]
        [InlineData("a-very-long-site-name-that-goes-on-and-on", "a-very-long-site-name-that-goes")]
        [InlineData("日本", "")]
        [InlineData(null, "")]
        public void Suggest_MakesAnAccountName(string? site, string expected)
        {
            var name = SiteAccountService.Suggest(site);

            Assert.Equal(expected, name);
            Assert.True(name == "" || SiteAccountService.NamePattern().IsMatch(name));
        }

        [Fact]
        public void Draft_FollowsTheSiteNameUntilOneIsTyped()
        {
            var draft = new SiteAccountDraft { Source = "Shop" };
            Assert.True(draft.Create);
            Assert.Equal("shop", draft.Name);
            draft.Name = "store";
            draft.Source = "Other";
            Assert.Equal("store", draft.Name);
            draft.Name = "";
            Assert.Equal("other", draft.Name);
        }
    }
}
