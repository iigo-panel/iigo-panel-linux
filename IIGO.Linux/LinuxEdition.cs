using IIGO.Hosting;
using IIGO.Plugins;
using IIGO.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.Options;

namespace IIGO.Linux
{
    /// <summary>
    /// What the Linux edition adds to the shared core: websites on nginx or Caddy, site backends and certificates,
    /// and the System pages: status, processes, systemd services, scheduled tasks as timers, ufw and APT updates.
    /// </summary>
    internal static class LinuxEdition
    {
        public static IigoHostOptions Options { get; } = new()
        {
            EditionName = "Linux",
            HostAssembly = typeof(Program).Assembly,
            Features =
            [
                Feature.ViewWebsites,
                Feature.EditWebsites,
                Feature.CreateWebsites,
                Feature.ViewBackends,
                Feature.EditBackends,
                Feature.CreateBackends,
                Feature.ViewSettings,
                Feature.ViewRoles,
                Feature.ViewApiKeys,
                Feature.ViewSystemStatus,
                Feature.ViewServices,
                Feature.StartRestartServices,
                Feature.ViewScheduledTasks,
                Feature.EditScheduledTasks,
                Feature.ViewFirewallRules,
                Feature.EditFirewallRules
            ],
            DefaultManagerFeatures =
            [
                Feature.ViewWebsites,
                Feature.ViewBackends,
                Feature.ViewFirewallRules,
                Feature.ViewScheduledTasks,
                Feature.ViewServices,
                Feature.ViewRoles
            ],
            ApiAreas =
            [
                new(ApiScopes.Websites, "Websites", "Sites, bindings, locations, IP restrictions, HSTS and certificates. A folder outside the site folders, or an address that isn't a backend's, needs a full-access key",
                    OperateLabel: "Read, start, stop, reload & request certificates"),
                new(ApiScopes.Backends, "Backends", "systemd services and PHP-FPM pools. Everything also adds, changes and deletes them. Running one as an account the panel didn't make for a site needs a full-access key",
                    OperateLabel: "Read, start, stop & restart"),
                new(ApiScopes.Firewall, "Firewall", "ufw rules. Turning the firewall on or off is only on the Firewall page"),
                new(ApiScopes.ScheduledTasks, "Scheduled tasks", "systemd timers. Everything also enables, disables and deletes tasks. Adding and changing tasks needs a full-access key",
                    OperateLabel: "Read, run & stop"),
                new(ApiScopes.Services, "Services", "systemd services. The API can't add, change, stop or delete services",
                    OperateLabel: "Read, start & restart", HasWrite: false),
                new(ApiScopes.Monitors, "Monitors", "Backend and HTTPS monitor status, events and settings"),
                new(ApiScopes.Updates, "Package updates", "APT updates. Installing is only on the Check Updates page",
                    OperateLabel: "Read & check for updates", HasWrite: false),
            ],
            MenuItems =
            [
                new(NavSections.WebServer, "Websites", "/websites", "bi bi-globe2", Policy: Feature.ViewWebsites, Order: 10),
                new(NavSections.WebServer, "Backends", "/backends", "bi bi-boxes", Policy: Feature.ViewBackends, Order: 20),
                new(NavSections.System, "Status", "/status", "bi bi-activity", Policy: Feature.ViewSystemStatus, Order: 10),
                new(NavSections.System, "Processes", "/processes", "bi bi-cpu", Policy: Feature.ViewSystemStatus, Order: 20),
                new(NavSections.System, "Services", "/services", "bi bi-gear-wide-connected", Policy: Feature.ViewServices, Order: 30),
                new(NavSections.System, "Scheduled Tasks", "/tasks", "bi bi-calendar-check", Policy: Feature.ViewScheduledTasks, Order: 40),
                new(NavSections.System, "Firewall", "/firewall", "bi bi-shield-lock", Policy: Feature.ViewFirewallRules, Order: 50),
                new(NavSections.System, "Check updates", "/checkupdates", "bi bi-cloud-arrow-down", Roles: "Administrator", Order: 60),
            ],
            SettingsSections =
            [
                new("Certificates", typeof(Components.Shared.CertbotSettingsCard)),
            ],
            ConfigureDataProtection = ConfigureDataProtection,
            SeedSettings = SeedSettings,
        };

        static void SeedSettings(IIGO.Data.ApplicationDbContext context, bool isNewInstall)
        {
            foreach (var setting in Backends.BackendMonitorService.Settings.Concat(Certificates.CertbotSettings.Settings))
            {
                if (context.ConfigSetting.FirstOrDefault(x => x.SettingName == setting.Name) == null)
                    context.ConfigSetting.Add(new IIGO.Data.ConfigSetting { SettingName = setting.Name, SettingValue = setting.DefaultValue });
            }

            // The panel runs as root and is often reachable from the Internet, so a new install makes administrators
            // set up an authenticator app. Installs from before keep their setting: an update shouldn't lock anyone out.
            if (isNewInstall && context.ConfigSetting.FirstOrDefault(x => x.SettingName == SecuritySettings.RequireTwoFactor) == null)
                context.ConfigSetting.Add(new IIGO.Data.ConfigSetting { SettingName = SecuritySettings.RequireTwoFactor, SettingValue = SecuritySettings.TwoFactorAdministrators });
        }

        // Linux has no DPAPI. The keys sit next to the database, readable only by the panel's account (root), which
        // is what stops other accounts from reading stored secrets and forging sign-in cookies.
        static void ConfigureDataProtection(IDataProtectionBuilder dataProtection)
        {
            dataProtection.Services.AddSingleton<IConfigureOptions<KeyManagementOptions>, RestrictKeyFolder>();
        }

        /// <summary>
        /// Limits the key folder (the database folder) to its owner. The service's UMask=0077 covers files written
        /// later; this covers a folder created before, or by hand.
        /// </summary>
        sealed class RestrictKeyFolder(ILogger<RestrictKeyFolder> logger) : IConfigureOptions<KeyManagementOptions>
        {
            public void Configure(KeyManagementOptions options)
            {
                if (!OperatingSystem.IsLinux() || options.XmlRepository is not Microsoft.AspNetCore.DataProtection.Repositories.FileSystemXmlRepository repository)
                    return;

                try
                {
                    var folder = repository.Directory;
                    const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                    if (folder.Exists && folder.UnixFileMode != ownerOnly)
                    {
                        folder.UnixFileMode = ownerOnly;
                        logger.LogInformation("Limited {Folder} to its owner, since it holds the panel's keys and database.", folder.FullName);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "Could not limit the key folder to its owner. Check that only the panel's account can read it.");
                }
            }
        }
    }
}
