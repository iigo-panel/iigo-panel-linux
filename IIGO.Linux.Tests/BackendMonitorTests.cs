using IIGO.Data;
using IIGO.Linux.Backends;
using IIGO.Linux.Services;
using IIGO.Linux.Sites;
using IIGO.Linux.WebServers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IIGO.Linux.Tests
{
    /// <summary>The backend monitor's checks, against the same fake systemd as the backend service tests</summary>
    public class BackendMonitorTests : IDisposable
    {
        readonly TempFolder folder = new();
        readonly FakeCommandRunner commands = new();
        readonly ServiceProvider services;
        readonly ApplicationDbContext core;
        readonly BackendMonitorService monitor;

        string programState = Running(restarts: 0);

        public BackendMonitorTests()
        {
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddSingleton<ICommandRunner>(commands);
            collection.AddDbContextFactory<SitesDbContext>(options => options.UseSqlite(
                $"Data Source={Path.Combine(folder.Path, "sites.db")};Pooling=false", x => x.MigrationsHistoryTable(SitesDbContext.MigrationsHistoryTable)));
            collection.Configure<WebServerOptions>(options =>
            {
                options.Kind = "nginx";
                options.NginxDirectory = Path.Combine(folder.Path, "nginx");
                options.UseSystemd = true;
            });
            collection.Configure<BackendOptions>(options =>
            {
                options.SystemdDirectory = Path.Combine(folder.Path, "systemd");
                options.EnvironmentDirectory = Path.Combine(folder.Path, "env");
                options.PhpDirectory = Path.Combine(folder.Path, "php");
                options.UseSystemd = true;
            });
            collection.AddSingleton<WebServerProvider>();
            collection.AddSingleton<BackendService>();
            services = collection.BuildServiceProvider();

            using (var db = services.GetRequiredService<IDbContextFactory<SitesDbContext>>().CreateDbContext())
                db.Database.Migrate();
            core = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite($"Data Source={Path.Combine(folder.Path, "core.db")};Pooling=false").Options);
            core.Database.Migrate();

            monitor = ActivatorUtilities.CreateInstance<BackendMonitorService>(services);
            services.GetRequiredService<BackendService>().StartCheckDelay = TimeSpan.Zero;
            commands.Respond = command => command.StartsWith("systemctl show --timestamp=unix iigo-backend-", StringComparison.Ordinal)
                ? new CommandResult(0, programState, "")
                : new CommandResult(0, "", "");
        }

        public void Dispose()
        {
            core.Dispose();
            services.Dispose();
            folder.Dispose();
        }

        static CancellationToken Ct => TestContext.Current.CancellationToken;

        static string Running(int restarts) => $"ActiveState=active\nSubState=running\nLoadState=loaded\nMainPID=4242\nNRestarts={restarts}\n";

        async Task AddProgramAsync()
        {
            var result = await services.GetRequiredService<BackendService>().CreateAsync(new ManagedBackend
            {
                Name = "shop-api",
                Kind = BackendKind.Systemd,
                Enabled = true,
                Settings = new BackendSettings { Command = "/usr/bin/dotnet /srv/shop-api/Shop.Api.dll", User = "shop" },
            }, Ct);
            Assert.True(result.Succeeded, result.Message);
        }

        async Task<List<BackendEvent>> EventsAsync()
        {
            await using var db = await services.GetRequiredService<IDbContextFactory<SitesDbContext>>().CreateDbContextAsync(Ct);
            return await db.BackendEvents.OrderBy(x => x.Id).ToListAsync(Ct);
        }

        [Fact]
        public async Task RestartsFromBeforeTheFirstCheck_AreNotCounted()
        {
            programState = Running(restarts: 3);
            await AddProgramAsync();

            await monitor.CheckAsync(services, core, Ct);
            Assert.Empty(await EventsAsync());

            programState = Running(restarts: 4);
            await monitor.CheckAsync(services, core, Ct);

            var restarted = Assert.Single(await EventsAsync());
            Assert.Equal("Restarted", restarted.Kind);
            Assert.Contains("once", restarted.Details);
        }

        [Fact]
        public async Task ABackendAddedAfterTheFirstCheck_HasEveryRestartCounted()
        {
            await monitor.CheckAsync(services, core, Ct);

            // It crashed twice before the monitor's next check
            programState = Running(restarts: 2);
            await AddProgramAsync();
            await monitor.CheckAsync(services, core, Ct);

            var restarted = Assert.Single(await EventsAsync());
            Assert.Equal("Restarted", restarted.Kind);
            Assert.Contains("2 times", restarted.Details);
        }

        [Fact]
        public async Task ACrashAfterTheMonitorStartedIt_IsCounted()
        {
            await AddProgramAsync();
            // systemctl stop leaves the count where it was
            programState = "ActiveState=inactive\nSubState=dead\nLoadState=loaded\nNRestarts=1\n";
            await monitor.CheckAsync(services, core, Ct);

            // The monitor's start set it to 0, then it crashed once
            programState = Running(restarts: 1);
            await monitor.CheckAsync(services, core, Ct);

            Assert.Equal(["Started", "Restarted"], (await EventsAsync()).Select(x => x.Kind));
        }

        [Fact]
        public async Task ACountSetBackByAStart_CountsWhatCameAfter()
        {
            programState = Running(restarts: 3);
            await AddProgramAsync();
            await monitor.CheckAsync(services, core, Ct);

            // Restarted in the panel, then crashed once
            programState = Running(restarts: 1);
            await monitor.CheckAsync(services, core, Ct);

            Assert.Contains("once", Assert.Single(await EventsAsync()).Details);
        }

        [Fact]
        public async Task AStoppedBackend_IsStartedAgain()
        {
            await AddProgramAsync();
            programState = "ActiveState=inactive\nSubState=dead\nLoadState=loaded\nNRestarts=0\n";
            commands.Commands.Clear();

            await monitor.CheckAsync(services, core, Ct);

            Assert.Contains("systemctl start iigo-backend-shop-api.service", commands.Commands);
            var started = Assert.Single(await EventsAsync());
            Assert.Equal("Started", started.Kind);
            Assert.Equal("Started by the monitor.", started.Details);
        }
    }
}
