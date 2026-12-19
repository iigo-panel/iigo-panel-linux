using Microsoft.Extensions.Options;

namespace IIGO.Linux.WebServers
{
    /// <summary>
    /// Picks the web server: the one set in WebServer:Kind, or the one that's installed. Checked each time, so
    /// installing nginx or Caddy while the panel runs is picked up.
    /// </summary>
    public sealed class WebServerProvider(IServiceProvider services, IOptions<WebServerOptions> options)
    {
        readonly Lazy<IWebServer> nginx = new(() => ActivatorUtilities.CreateInstance<NginxWebServer>(services, options.Value));
        readonly Lazy<IWebServer> caddy = new(() => ActivatorUtilities.CreateInstance<CaddyWebServer>(services, options.Value));

        /// <summary>The web server, or null with the reason</summary>
        public (IWebServer? Server, string? Problem) Resolve()
        {
            var settings = options.Value;
            switch (settings.Kind.Trim().ToLowerInvariant())
            {
                case "nginx":
                    return (nginx.Value, null);
                case "caddy":
                    return (caddy.Value, null);
                case "auto" or "":
                    break;
                default:
                    return (null, $"WebServer:Kind is '{settings.Kind}'. Use auto, nginx or caddy.");
            }

            var hasNginx = Executables.Find(settings.NginxExecutable) != null;
            var hasCaddy = Executables.Find(settings.CaddyExecutable) != null;
            return (hasNginx, hasCaddy) switch
            {
                (true, false) => (nginx.Value, null),
                (false, true) => (caddy.Value, null),
                (true, true) => (null, "Both nginx and Caddy are installed. Choose one with WebServer:Kind (nginx or caddy) in /etc/iigo-panel/appsettings.json, then restart the panel."),
                _ => (null, "Neither nginx nor Caddy is installed. Install one, such as with: sudo apt install nginx"),
            };
        }
    }

    internal static class Executables
    {
        // systemd's default path for services, plus the usual places packages put programs
        static readonly string[] StandardFolders = ["/usr/local/sbin", "/usr/local/bin", "/usr/sbin", "/usr/bin", "/sbin", "/bin"];

        /// <summary>The program's full path, or null when it isn't installed</summary>
        public static string? Find(string name)
        {
            if (name.Contains('/'))
                return File.Exists(name) ? name : null;
            if (OperatingSystem.IsWindows())
                return null;

            var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries).Concat(StandardFolders);
            return folders.Select(folder => Path.Combine(folder, name)).FirstOrDefault(File.Exists);
        }
    }
}
