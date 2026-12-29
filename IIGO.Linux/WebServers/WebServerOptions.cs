namespace IIGO.Linux.WebServers
{
    /// <summary>
    /// The "WebServer" section of the settings. The defaults suit Debian and Ubuntu packages; nothing needs setting
    /// on a normal install.
    /// </summary>
    public sealed class WebServerOptions
    {
        public const string Section = "WebServer";

        /// <summary>auto, nginx or caddy. auto picks the one that's installed.</summary>
        public string Kind { get; set; } = "auto";

        /// <summary>nginx's configuration folder. Debian's sites-available layout is used when it exists, else conf.d.</summary>
        public string NginxDirectory { get; set; } = "/etc/nginx";

        public string NginxLogDirectory { get; set; } = "/var/log/nginx";

        /// <summary>Caddy's main file. The panel's site files go in an iigo folder next to it.</summary>
        public string CaddyFile { get; set; } = "/etc/caddy/Caddyfile";

        public string CaddyLogDirectory { get; set; } = "/var/log/caddy";

        /// <summary>
        /// Served at /.well-known/acme-challenge/ on nginx sites, for certbot's webroot method. Outside the panel's
        /// data folder, which only root can enter, so nginx can read it.
        /// </summary>
        public string AcmeWebroot { get; set; } = "/var/www/iigo-acme";

        /// <summary>
        /// Where users who aren't administrators may put a site's files. Administrators can use any folder. Site
        /// accounts' folders are under /home.
        /// </summary>
        public List<string> SiteFolders { get; set; } = ["/home", "/srv", "/var/www"];

        /// <summary>certbot's folder. Automatic certificates for nginx sites are in live/iigo-&lt;id&gt; under it.</summary>
        public string LetsEncryptDirectory { get; set; } = "/etc/letsencrypt";

        /// <summary>
        /// Caddy's data folder, where it keeps its certificates. Unset: the Caddy package's folder
        /// (/var/lib/caddy/.local/share/caddy), then root's.
        /// </summary>
        public string? CaddyDataDirectory { get; set; }

        /// <summary>The programs, by name (found on the path) or full path</summary>
        public string NginxExecutable { get; set; } = "nginx";

        public string CaddyExecutable { get; set; } = "caddy";

        public string CertbotExecutable { get; set; } = "certbot";

        /// <summary>Where PHP-FPM backends listen, as iigo-&lt;name&gt;.sock, and where PHP sites send .php requests</summary>
        public string PhpSocketDirectory { get; set; } = "/run/php";

        public string PhpSocket(string backendName) => ConfigText.PhpSocket(PhpSocketDirectory, backendName);

        /// <summary>Whether to reload through systemctl. Unset: when systemd is running.</summary>
        public bool? UseSystemd { get; set; }

        internal bool SystemdRunning => UseSystemd ?? Directory.Exists("/run/systemd/system");

        /// <summary>The folder certbot keeps a site's automatic certificate in</summary>
        public string AutomaticCertificateFolder(int siteId) => Path.Combine(LetsEncryptDirectory, "live", $"iigo-{siteId}");

        /// <summary>The places Caddy may keep its data, most likely first</summary>
        public IEnumerable<string> CaddyDataDirectories()
        {
            if (!string.IsNullOrWhiteSpace(CaddyDataDirectory))
            {
                yield return CaddyDataDirectory;
                yield break;
            }
            yield return "/var/lib/caddy/.local/share/caddy";
            yield return "/root/.local/share/caddy";
        }
    }
}
