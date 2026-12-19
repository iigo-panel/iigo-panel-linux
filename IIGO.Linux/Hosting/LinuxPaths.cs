using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Configuration.Json;

namespace IIGO.Linux.Hosting
{
    /// <summary>
    /// Where the Linux edition keeps things. Program files go in /opt/iigo-panel, the server's settings in
    /// /etc/iigo-panel/appsettings.json, and the database and keys in /var/lib/iigo-panel (set by the connection
    /// string in the shipped appsettings.json).
    /// </summary>
    internal static class LinuxPaths
    {
        /// <summary>The systemd unit, iigo-panel.service</summary>
        public const string ServiceName = "iigo-panel";

        /// <summary>The settings folder. IIGO_CONFIG_DIR overrides it, for testing and unusual layouts.</summary>
        public static string ConfigDirectory =>
            Environment.GetEnvironmentVariable("IIGO_CONFIG_DIR") is { Length: > 0 } directory ? directory : "/etc/iigo-panel";

        /// <summary>This server's settings: the HTTPS endpoint and anything else that overrides the shipped defaults</summary>
        public static string SettingsFile => Path.Combine(ConfigDirectory, "appsettings.json");

        /// <summary>
        /// Adds the server's settings file after the app's own appsettings files and before environment variables
        /// and the command line, so it overrides the shipped defaults and can itself be overridden for one run.
        /// Upgrades replace the files in /opt/iigo-panel but never touch this one.
        /// </summary>
        public static void AddServerSettings(IConfigurationBuilder configuration, string path)
        {
            // ResolveFileProvider would fall back to the nearest folder that exists, such as /, and watch all of it
            // for changes, which overflows the stack on Linux. Watch only the settings folder, and only if it exists.
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (directory == null || !Directory.Exists(directory))
                return;
            var source = new JsonConfigurationSource
            {
                FileProvider = new PhysicalFileProvider(directory),
                Path = Path.GetFileName(path),
                Optional = true,
                ReloadOnChange = true,
            };

            var sources = configuration.Sources;
            var index = 0;
            for (var i = 0; i < sources.Count; i++)
            {
                if (sources[i] is JsonConfigurationSource)
                    index = i + 1;
            }
            sources.Insert(index, source);
        }
    }
}
