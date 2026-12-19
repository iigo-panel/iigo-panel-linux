using IIGO.Hosting;
using IIGO.Plugins;
using IIGO.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.Options;

namespace IIGO.Linux
{
    /// <summary>
    /// What the Linux edition adds to the shared core: websites on nginx or Caddy, site backends and certificates.
    /// Services, the firewall and updates are added here as they are built.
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
                Feature.ViewSystemStatus
            ],
            DefaultManagerFeatures =
            [
                Feature.ViewWebsites,
                Feature.ViewBackends,
                Feature.ViewRoles
            ],
            ApiAreas =
            [
                new(ApiScopes.Websites, "Websites", "Sites, bindings, locations, IP restrictions, HSTS and certificates",
                    OperateLabel: "Read, start, stop, reload & request certificates"),
                new(ApiScopes.Backends, "Backends", "systemd services and PHP-FPM pools. Everything also adds, changes and deletes them",
                    OperateLabel: "Read, start, stop & restart"),
                new(ApiScopes.Monitors, "Monitors", "Backend and HTTPS monitor status, events and settings"),
            ],
            MenuItems =
            [
                new(NavSections.WebServer, "Websites", "/websites", "bi bi-globe2", Policy: Feature.ViewWebsites, Order: 10),
                new(NavSections.WebServer, "Backends", "/backends", "bi bi-boxes", Policy: Feature.ViewBackends, Order: 20),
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
