using IIGO.Hosting;
using IIGO.Linux.Accounts;
using IIGO.Linux.Backends;
using IIGO.Linux.Certificates;
using IIGO.Linux.Config;
using IIGO.Linux.Hosting;
using IIGO.Linux.Server;
using IIGO.Linux.Services;
using IIGO.Linux.Sites;
using IIGO.Linux.WebServers;
using Microsoft.EntityFrameworkCore;

namespace IIGO.Linux
{
    /// <summary>
    /// The Linux edition. The shared part of the panel is set up by <see cref="IigoCore"/>; this adds systemd
    /// hosting, journald logging, the server's settings file and the Linux pages.
    /// </summary>
    public class Program
    {
        public static async Task<int> Main(string[] args)
        {
            // iigo-panel config ...: change this server's settings and restart the service
            if (args.Length > 0 && args[0] == "config")
                return await ConfigCommand.RunAsync(args[1..], Console.Out, Console.Error);

            var builder = WebApplication.CreateBuilder(args);
            LinuxPaths.AddServerSettings(builder.Configuration, LinuxPaths.SettingsFile);

            // Under systemd: tells it when the panel is ready (Type=notify) and writes logs in the form journald
            // expects. Does nothing when started from a terminal.
            builder.Host.UseSystemd();

            // Sign-in, users, settings, notifications, the layout and plugins. Plugins load here and see the
            // services registered so far, not the Linux services below.
            IigoCore.AddIigoCore(builder, LinuxEdition.Options);

            builder.Services.AddSingleton<SystemInfo>();
            // System pages: status, processes, services, firewall and updates
            builder.Services.AddSingleton<ProcStats>();
            builder.Services.AddSingleton<SystemdServices>();
            builder.Services.AddOptions<ServerOptions>()
                .Bind(builder.Configuration.GetSection(ServerOptions.Section))
                .Configure<IigoCore.CoreDatabase>((options, database) =>
                    options.UpgradeLogFile ??= Path.Combine(Path.GetDirectoryName(database.DataSource) ?? "/var/lib/iigo-panel", "apt-upgrade.log"));
            builder.Services.AddSingleton<UfwFirewall>();
            // Singleton so an install keeps running, and its output stays visible, after the page is closed
            builder.Services.AddSingleton<AptUpdateService>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<AptUpdateService>());
            builder.Services.AddSingleton<IIGO.Linux.Tasks.TaskService>();
            builder.Services.AddSingleton<ICommandRunner, CommandRunner>();

            // The Linux tables, in the same database file as the shared ones
            builder.Services.AddDbContextFactory<SitesDbContext>((services, options) =>
                options.UseSqlite($"Data Source={services.GetRequiredService<IigoCore.CoreDatabase>().DataSource}",
                    x => x.MigrationsHistoryTable(SitesDbContext.MigrationsHistoryTable)));

            builder.Services.Configure<WebServerOptions>(builder.Configuration.GetSection(WebServerOptions.Section));
            builder.Services.AddSingleton<WebServerProvider>();
            builder.Services.AddSingleton<SiteService>();

            // The HTTPS monitor (in the core) reads the managed sites and their certificates through these
            builder.Services.AddSingleton<LinuxSiteCertificates>();
            builder.Services.AddSingleton<IIGO.Services.ISiteDirectory>(sp => sp.GetRequiredService<LinuxSiteCertificates>());
            builder.Services.AddSingleton<IIGO.Services.ICertificateSource>(sp => sp.GetRequiredService<LinuxSiteCertificates>());
            // Singleton so a certificate request keeps running, and its output stays visible, after the page is closed
            builder.Services.AddSingleton<CertbotService>();

            // Site backends: systemd services and PHP-FPM pools, with a monitor that starts them when they stop
            builder.Services.Configure<BackendOptions>(builder.Configuration.GetSection(BackendOptions.Section));
            builder.Services.AddSingleton<BackendService>();
            builder.Services.AddSingleton<BackendMonitorService>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<BackendMonitorService>());

            // A system account per site, with its folder and PHP-FPM pool
            builder.Services.Configure<SiteAccountOptions>(builder.Configuration.GetSection(SiteAccountOptions.Section));
            builder.Services.AddSingleton<SiteAccountService>();
            builder.Services.AddSingleton<SiteSetupService>();
            builder.Services.AddScoped<IIGO.Api.IApiExceptionMapper, Api.LinuxApiExceptionMapper>();

            var app = builder.Build();

            if (app.Logger.IsEnabled(LogLevel.Information))
                app.Logger.LogInformation("Server settings: {SettingsFile}", LinuxPaths.SettingsFile);

            using (var scope = app.Services.CreateScope())
            {
                using var sites = scope.ServiceProvider.GetRequiredService<IDbContextFactory<SitesDbContext>>().CreateDbContext();
                sites.Database.Migrate();
            }

            IigoCore.UseIigoCore(app);

            await app.RunAsync();
            return 0;
        }
    }
}
