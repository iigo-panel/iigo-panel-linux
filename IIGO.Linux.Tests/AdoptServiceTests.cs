using IIGO.Data;
using IIGO.Linux.Backends;
using IIGO.Linux.Server;
using IIGO.Linux.Services;
using IIGO.Linux.Sites;
using IIGO.Linux.WebServers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IIGO.Linux.Tests
{
    /// <summary>Adopting systemd services the panel didn't write, against a fake systemd that keeps their state</summary>
    public class AdoptServiceTests : IDisposable
    {
        const string Template = """
            [Unit]
            Description=Umbraco site %i

            [Service]
            # Runs one site
            User=umbraco
            WorkingDirectory=/srv/umbraco/%i
            ExecStart=/usr/bin/dotnet \
              /srv/umbraco/%i/Site.dll

            [Install]
            WantedBy=multi-user.target
            """;

        sealed class Unit
        {
            public string Active = "inactive", FileState = "disabled", Type = "simple", Load = "loaded", Fragment = "/etc/systemd/system/x.service";
            public string? Alias;
            public bool FailsToStart;
        }

        readonly TempFolder folder = new();
        readonly FakeCommandRunner commands = new();
        readonly ServiceProvider services;
        readonly Dictionary<string, Unit> units = new()
        {
            ["umbraco@shop.service"] = new Unit { Fragment = "/etc/systemd/system/umbraco@.service" },
            ["umbraco@blog.service"] = new Unit { Active = "active", FileState = "enabled", Fragment = "/etc/systemd/system/umbraco@.service" },
            ["cron.service"] = new Unit { Active = "active", FileState = "enabled", Fragment = "/usr/lib/systemd/system/cron.service" },
            ["backup.service"] = new Unit { Type = "oneshot" },
            ["ssh.service"] = new Unit { Active = "active", FileState = "enabled" },
            ["nginx.service"] = new Unit { Active = "active", FileState = "enabled" },
            ["iigo-panel.service"] = new Unit { Active = "active", FileState = "enabled" },
            ["iigo-backend-api.service"] = new Unit { Active = "active", FileState = "enabled" },
            ["off.service"] = new Unit { Load = "masked", FileState = "masked" },
        };

        public AdoptServiceTests()
        {
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddSingleton<ICommandRunner>(commands);
            collection.AddDbContextFactory<SitesDbContext>(options => options.UseSqlite(
                $"Data Source={Path.Combine(folder.Path, "test.db")};Pooling=false", x => x.MigrationsHistoryTable(SitesDbContext.MigrationsHistoryTable)));
            collection.Configure<WebServerOptions>(options => options.UseSystemd = true);
            collection.Configure<BackendOptions>(options =>
            {
                options.SystemdDirectory = Path.Combine(folder.Path, "systemd");
                options.EnvironmentDirectory = Path.Combine(folder.Path, "env");
                options.PhpDirectory = Path.Combine(folder.Path, "php");
                options.UseSystemd = true;
            });
            collection.AddSingleton<WebServerProvider>();
            collection.AddSingleton<BackendService>();
            collection.AddSingleton<SystemdServices>();
            services = collection.BuildServiceProvider();

            Directory.CreateDirectory(Path.Combine(folder.Path, "systemd"));
            File.WriteAllText(TemplateFile, Template);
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

        string TemplateFile => Path.Combine(folder.Path, "systemd", "umbraco@.service");

        BackendService Backends => services.GetRequiredService<BackendService>();

        static CancellationToken Ct => TestContext.Current.CancellationToken;

        CommandResult Respond(string command)
        {
            var words = command.Split(' ');
            if (words[0] != "systemctl")
                return new CommandResult(0, "", "");
            var unit = units.GetValueOrDefault(words[^1]);
            switch (words[1])
            {
                case "list-units":
                    return new CommandResult(0, string.Join('\n', units.Where(x => x.Key != "umbraco@shop.service").Select(x => $"{x.Key} loaded active running")), "");
                case "list-unit-files":
                    return new CommandResult(0, "umbraco@.service disabled enabled\ncron.service enabled enabled\n", "");
                case "show":
                    return new CommandResult(0, string.Join("\n\n", words.Where(x => x.EndsWith(".service", StringComparison.Ordinal)).Select(Show)), "");
                case "is-active":
                    return new CommandResult(unit?.Active == "active" ? 0 : 3, unit?.Active ?? "inactive", "");
                case "start":
                    if (unit is null or { FailsToStart: true })
                        return new CommandResult(1, "", "Job failed.");
                    unit.Active = "active";
                    break;
                case "stop":
                    unit!.Active = "inactive";
                    break;
                case "enable":
                    unit!.FileState = "enabled";
                    break;
                case "disable":
                    unit!.FileState = "disabled";
                    break;
            }
            return new CommandResult(0, "", "");
        }

        string Show(string name)
        {
            var unit = units.GetValueOrDefault(name);
            return unit == null
                ? $"Id={name}\nLoadState=not-found\nActiveState=inactive\n"
                : $"Id={unit.Alias ?? name}\nDescription=About {name}\nLoadState={unit.Load}\nActiveState={unit.Active}\nSubState=running\nUnitFileState={unit.FileState}\nType={unit.Type}\n"
                    + $"User=umbraco\nExecStart={{ path=/usr/bin/dotnet ; argv[]=/usr/bin/dotnet Site.dll ; ignore_errors=no ; }}\nWorkingDirectory=/srv/umbraco\nFragmentPath={unit.Fragment}\nNRestarts=0\nMainPID=7\n";
        }

        static ManagedBackend Draft(string unit = "umbraco@shop.service", bool enabled = true, string name = "shop") => new()
        {
            Name = name,
            Kind = BackendKind.Service,
            Enabled = enabled,
            Settings = new BackendSettings { Unit = unit, Address = "http://127.0.0.1:5001" },
        };

        /// <summary>The commands that change something</summary>
        List<string> Changes => [.. commands.Commands.Where(x => x.Split(' ')[1] is "start" or "stop" or "restart" or "enable" or "disable" or "daemon-reload")];

        async Task<ManagedBackend> AdoptAsync(ManagedBackend draft)
        {
            var result = await Backends.CreateAsync(draft, Ct);
            Assert.True(result.Succeeded, result.Message);
            Assert.Null(result.Error);
            commands.Commands.Clear();
            return result.Backend!;
        }

        [Fact]
        public async Task List_HasTemplatesAndServicesButNotTheOnesThatCantBeBackends()
        {
            var found = await Backends.ListAdoptableAsync(Ct);

            Assert.Equal(["cron.service", "umbraco@.service", "umbraco@blog.service"], found.Select(x => x.Unit));
            Assert.True(found[0].IsPackaged);
            var template = found[1];
            Assert.True(template.IsTemplate);
            Assert.False(template.IsPackaged);
            Assert.Equal("Umbraco site %i", template.Description);
            Assert.Equal("umbraco", template.User);
            Assert.StartsWith("/usr/bin/dotnet", template.Command);
            Assert.EndsWith("/srv/umbraco/%i/Site.dll", template.Command);
            Assert.False(found[2].IsPackaged);
        }

        [Fact]
        public async Task List_LeavesOutAdoptedServicesButKeepsTheirTemplate()
        {
            await AdoptAsync(Draft("umbraco@blog.service"));

            var found = await Backends.ListAdoptableAsync(Ct);

            Assert.Equal(["cron.service", "umbraco@.service"], found.Select(x => x.Unit));
        }

        [Fact]
        public async Task AdoptInstance_EnablesAndStartsItWithoutWritingFiles()
        {
            var result = await Backends.CreateAsync(Draft("umbraco@shop"), Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.Null(result.Error);
            Assert.Equal("Adopted and started.", result.Notice);
            Assert.Equal(["systemctl enable umbraco@shop.service", "systemctl start umbraco@shop.service"], Changes);
            Assert.Equal([TemplateFile], Directory.GetFiles(folder.Path, "*.service", SearchOption.AllDirectories));
            Assert.Equal(Template, File.ReadAllText(TemplateFile));
            Assert.False(Directory.Exists(Path.Combine(folder.Path, "env")));

            var saved = Assert.Single(await Backends.ListAsync(Ct));
            Assert.Equal("umbraco@shop.service", saved.UnitName);
            Assert.Equal("Running", (await Backends.GetStatusAsync(saved, Ct)).State);
        }

        [Fact]
        public async Task AdoptRunningService_ChangesNothing()
        {
            var result = await Backends.CreateAsync(Draft("umbraco@blog.service"), Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.Contains("wasn't restarted", result.Notice);
            Assert.Empty(Changes);
        }

        [Theory]
        [InlineData("umbraco@shop.service")]
        [InlineData("umbraco@blog.service")]
        public async Task AdoptWithoutKeepingItRunning_ChangesNothing(string unit)
        {
            var result = await Backends.CreateAsync(Draft(unit, enabled: false), Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.Empty(Changes);
        }

        [Fact]
        public async Task AdoptServiceThatDoesntStart_IsKeptWithTheReason()
        {
            units["umbraco@shop.service"].FailsToStart = true;

            var result = await Backends.CreateAsync(Draft(), Ct);

            Assert.True(result.Succeeded);
            Assert.Equal("Adopted, but shop didn't start.", result.Error);
            Assert.Contains("Job failed.", result.Output);
            Assert.Single(await Backends.ListAsync(Ct));
        }

        [Fact]
        public async Task AdoptServiceWithoutInstallSection_SaysItWontStartWithTheServer()
        {
            units["umbraco@shop.service"].FileState = "static";

            var result = await Backends.CreateAsync(Draft(), Ct);

            Assert.True(result.Succeeded);
            Assert.Contains("doesn't start with the server", result.Notice);
            Assert.Equal(["systemctl start umbraco@shop.service"], Changes);
        }

        [Theory]
        [InlineData("umbraco@.service", "template")]
        [InlineData("missing.service", "doesn't know")]
        [InlineData("backup.service", "runs once")]
        [InlineData("off.service", "masked")]
        [InlineData("ssh", "cut off access")]
        [InlineData("rescue", "part of systemd")]
        [InlineData("getty@tty1", "part of systemd")]
        [InlineData("systemd-udevd", "part of systemd")]
        [InlineData("nginx", "already uses")]
        [InlineData("php8.3-fpm", "already uses")]
        [InlineData("iigo-panel", "own service")]
        [InlineData("iigo-backend-api", "already manages")]
        [InlineData("iigo-task-backup", "already manages")]
        [InlineData("--now", "Enter the service's name")]
        [InlineData("a b", "Enter the service's name")]
        [InlineData("", "Enter the service's name")]
        public async Task Adopt_Refuses(string unit, string reason)
        {
            var result = await Backends.CreateAsync(Draft(unit), Ct);

            Assert.False(result.Succeeded);
            Assert.Contains(reason, result.Errors!["Unit"]);
            Assert.Empty(Changes);
            Assert.Empty(await Backends.ListAsync(Ct));
        }

        [Fact]
        public async Task Adopt_RefusesTheSameServiceTwice_AlsoByAnAlias()
        {
            await AdoptAsync(Draft("umbraco@blog.service"));
            units["blog.service"] = new Unit { Alias = "umbraco@blog.service" };

            foreach (var unit in new[] { "umbraco@blog.service", "blog.service" })
            {
                var result = await Backends.CreateAsync(Draft(unit, name: "again"), Ct);
                Assert.False(result.Succeeded);
                Assert.Contains("already uses", result.Errors!["Unit"]);
            }
        }

        [Fact]
        public async Task Adopt_RefusesAnAliasOfAReservedService()
        {
            units["shell.service"] = new Unit { Alias = "ssh.service" };

            var result = await Backends.CreateAsync(Draft("shell"), Ct);

            Assert.Contains("cut off access", result.Errors!["Unit"]);
        }

        [Fact]
        public async Task StopAndStart_AlsoChangeWhetherItStartsWithTheServer()
        {
            var backend = await AdoptAsync(Draft("umbraco@blog.service"));

            var stop = await Backends.SetEnabledAsync(backend.Id, false, Ct);
            Assert.Equal("Stopped. It won't start with the server.", stop.Notice);
            var start = await Backends.SetEnabledAsync(backend.Id, true, Ct);
            Assert.Equal("Started.", start.Notice);

            Assert.Equal(["systemctl stop umbraco@blog.service", "systemctl disable umbraco@blog.service",
                "systemctl enable umbraco@blog.service", "systemctl start umbraco@blog.service"], Changes);
        }

        [Fact]
        public async Task ServiceThePanelDoesntKeepRunning_CanStillBeStoppedAndRestarted()
        {
            var backend = await AdoptAsync(Draft("umbraco@blog.service", enabled: false));

            Assert.Equal("Restarted.", (await Backends.RestartAsync(backend.Id, Ct)).Notice);
            Assert.True((await Backends.SetEnabledAsync(backend.Id, false, Ct)).Succeeded);

            Assert.Equal(["systemctl restart umbraco@blog.service", "systemctl stop umbraco@blog.service", "systemctl disable umbraco@blog.service"], Changes);
            Assert.False((await Backends.RestartAsync(backend.Id, Ct)).Succeeded);
        }

        [Fact]
        public async Task Update_ChangesTheAddressOnly()
        {
            var backend = await AdoptAsync(Draft());

            var result = await Backends.UpdateAsync(backend.Id, x => (x.Settings.Address, x.Settings.Unit) = ("http://127.0.0.1:6000", "cron.service"), Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.Empty(Changes);
            var saved = await Backends.GetAsync(backend.Id, Ct);
            Assert.Equal("http://127.0.0.1:6000", saved!.Settings.Address);
            Assert.Equal("umbraco@shop.service", saved.UnitName);
        }

        [Fact]
        public async Task Release_LeavesTheServiceAlone()
        {
            var backend = await AdoptAsync(Draft());

            var result = await Backends.DeleteAsync(backend.Id, Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.Contains("left as it is", result.Notice);
            Assert.Empty(Changes);
            Assert.Equal("active", units["umbraco@shop.service"].Active);
            Assert.Empty(await Backends.ListAsync(Ct));
        }

        [Fact]
        public async Task StopLinkedUnit_DoesntDisableIt()
        {
            if (OperatingSystem.IsWindows())
                Assert.Skip("Making links needs extra rights on Windows.");
            var target = Path.Combine(folder.Path, "elsewhere.service");
            File.Move(TemplateFile, target);
            File.CreateSymbolicLink(TemplateFile, target);
            var backend = await AdoptAsync(Draft("umbraco@blog.service"));

            var result = await Backends.SetEnabledAsync(backend.Id, false, Ct);

            Assert.Contains("is a link", result.Notice);
            Assert.Equal(["systemctl stop umbraco@blog.service"], Changes);
        }

        [Fact]
        public async Task ServicesPage_PointsToTheBackend()
        {
            var backend = await AdoptAsync(Draft("umbraco@blog.service"));

            var list = await services.GetRequiredService<SystemdServices>().ListAsync(Ct);

            Assert.Equal($"/backends/{backend.Id}", list.Single(x => x.Name == "umbraco@blog.service").ManagedPage);
            Assert.Null(list.Single(x => x.Name == "cron.service").ManagedPage);
        }

        [Fact]
        public async Task Monitor_StartsAdoptedServicesItKeepsRunning()
        {
            await AdoptAsync(Draft());
            await AdoptAsync(Draft("umbraco@blog.service", enabled: false, name: "blog"));
            units["umbraco@shop.service"].Active = units["umbraco@blog.service"].Active = "inactive";
            await using var core = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite($"Data Source={Path.Combine(folder.Path, "core.db")};Pooling=false").Options);
            await core.Database.MigrateAsync(Ct);

            await ActivatorUtilities.CreateInstance<BackendMonitorService>(services).CheckAsync(services, core, Ct);

            Assert.Equal(["systemctl start umbraco@shop.service"], Changes);
        }

        [Theory]
        [InlineData("umbraco@shop.service", "umbraco-shop")]
        [InlineData("My_App.v2.service", "my-app-v2")]
        [InlineData("@.service", "")]
        public void SuggestName_FitsABackend(string unit, string name) => Assert.Equal(name, ServiceFinder.SuggestName(unit));
    }
}
