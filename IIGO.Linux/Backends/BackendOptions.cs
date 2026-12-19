namespace IIGO.Linux.Backends
{
    /// <summary>
    /// The "Backends" section of the settings. The defaults suit Debian and Ubuntu; nothing needs setting on a normal
    /// install.
    /// </summary>
    public sealed class BackendOptions
    {
        public const string Section = "Backends";

        /// <summary>Where the panel writes iigo-backend-&lt;name&gt;.service</summary>
        public string SystemdDirectory { get; set; } = "/etc/systemd/system";

        /// <summary>
        /// Where each backend's environment variables go, in a file only root can read. Under the panel's settings
        /// folder unless set.
        /// </summary>
        public string? EnvironmentDirectory { get; set; }

        /// <summary>PHP's folder, holding one folder per version (/etc/php/8.3/fpm/pool.d)</summary>
        public string PhpDirectory { get; set; } = "/etc/php";

        /// <summary>
        /// The account the web server runs as, which needs to reach PHP-FPM sockets. Unset: caddy for Caddy, and for
        /// nginx www-data where it exists, else nginx.
        /// </summary>
        public string? WebServerUser { get; set; }

        /// <summary>Whether systemd is running. Unset: checks /run/systemd/system.</summary>
        public bool? UseSystemd { get; set; }

        internal bool SystemdRunning => UseSystemd ?? Directory.Exists("/run/systemd/system");

        internal string EnvironmentFolder =>
            string.IsNullOrWhiteSpace(EnvironmentDirectory) ? Path.Combine(Hosting.LinuxPaths.ConfigDirectory, "backends") : EnvironmentDirectory;

        public string UnitFile(ManagedBackend backend) => Path.Combine(SystemdDirectory, backend.UnitName);

        public string EnvironmentFile(ManagedBackend backend) => Path.Combine(EnvironmentFolder, $"iigo-backend-{backend.Name}.env");

        public string PoolFile(ManagedBackend backend) =>
            Path.Combine(PhpDirectory, backend.Settings.PhpVersion ?? "", "fpm", "pool.d", $"{backend.PoolName}.conf");

        /// <summary>The PHP versions with PHP-FPM installed, newest first</summary>
        public IReadOnlyList<string> InstalledPhpVersions()
        {
            if (!Directory.Exists(PhpDirectory))
                return [];
            return [.. Directory.EnumerateDirectories(PhpDirectory)
                .Where(x => Directory.Exists(Path.Combine(x, "fpm", "pool.d")))
                .Select(Path.GetFileName)
                .OfType<string>()
                .Where(x => Version.TryParse(x, out _))
                .OrderByDescending(x => Version.Parse(x))];
        }
    }
}
