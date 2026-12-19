using IIGO.Linux.Services;
using IIGO.Linux.Sites;
using System.Text.RegularExpressions;

namespace IIGO.Linux.WebServers
{
    /// <summary>
    /// nginx. On Debian and Ubuntu a site's file goes in sites-available and a link in sites-enabled starts it. Where
    /// there is no sites-available folder (Rocky, Alma, nginx.org packages), the file goes in conf.d while started.
    /// </summary>
    internal sealed partial class NginxWebServer(ICommandRunner commands, WebServerOptions options, ILogger<NginxWebServer> logger)
        : FileWebServer(commands, options, logger)
    {
        // Set from "nginx -v"; until then the http2 listen parameter, which every version accepts
        bool http2Directive;
        bool versionRead;
        string? version;

        public override WebServerKind Kind => WebServerKind.Nginx;
        public override string Name => "nginx";
        // certbot gets them, through the http binding for each name
        public override bool SupportsAutomaticCertificates => true;
        public override bool AutomaticCertificatesNeedHttpBinding => true;
        protected override string UnitName => "nginx";
        protected override string Executable => Options.NginxExecutable;

        string AvailableDirectory => Path.Combine(Options.NginxDirectory, "sites-available");
        string EnabledDirectory => Path.Combine(Options.NginxDirectory, "sites-enabled");
        string ConfDirectory => Path.Combine(Options.NginxDirectory, "conf.d");
        bool DebianLayout => Directory.Exists(AvailableDirectory);

        internal NginxRenderOptions RenderOptions => new(Options.NginxLogDirectory, Options.AcmeWebroot, http2Directive, Options.LetsEncryptDirectory, PhpSocketDirectory: Options.PhpSocketDirectory);

        public override string Render(ManagedSite site) => NginxConfigRenderer.Render(site, RenderOptions);

        public override async Task<ApplyResult> ApplyAsync(ManagedSite site, CancellationToken cancellationToken = default)
        {
            await ReadVersionAsync(cancellationToken);
            return await base.ApplyAsync(site, cancellationToken);
        }

        protected override IReadOnlyList<FileChange> FilesFor(ManagedSite site)
        {
            var file = $"{site.FileStem}.conf";
            if (!DebianLayout)
            {
                var path = Path.Combine(ConfDirectory, file);
                return [site.Enabled ? new FileChange(path, Render(site)) : FileChange.Remove(path)];
            }

            var available = Path.Combine(AvailableDirectory, file);
            var enabled = Path.Combine(EnabledDirectory, file);
            return
            [
                new FileChange(available, Render(site)),
                site.Enabled ? new FileChange(enabled, LinkTarget: available) : FileChange.Remove(enabled),
            ];
        }

        protected override IReadOnlyList<string> AllFilesFor(ManagedSite site)
        {
            var file = $"{site.FileStem}.conf";
            return [Path.Combine(EnabledDirectory, file), Path.Combine(AvailableDirectory, file), Path.Combine(ConfDirectory, file)];
        }

        protected override Task<CommandResult> ValidateAsync(CancellationToken cancellationToken) => RunAsync(["-t"], cancellationToken);

        protected override Task<CommandResult> ReloadDirectlyAsync(CancellationToken cancellationToken) => RunAsync(["-s", "reload"], cancellationToken);

        public override async Task<WebServerStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            await ReadVersionAsync(cancellationToken);
            var running = Options.SystemdRunning
                ? (await Commands.RunAsync("systemctl", ["is-active", UnitName], TimeSpan.FromSeconds(10), cancellationToken)).Succeeded
                : File.Exists("/run/nginx.pid");

            var mainFile = Path.Combine(Options.NginxDirectory, "nginx.conf");
            var folder = DebianLayout ? EnabledDirectory : ConfDirectory;
            var included = !File.Exists(mainFile) || File.ReadAllText(mainFile).Contains(Path.GetFileName(folder), StringComparison.Ordinal);
            return new WebServerStatus(Kind, Name, version, running, DebianLayout ? AvailableDirectory : ConfDirectory, included,
                included ? null : $"{mainFile} doesn't include {folder}, so nginx won't load the panel's sites.");
        }

        async Task ReadVersionAsync(CancellationToken cancellationToken)
        {
            if (versionRead)
                return;
            var result = await RunAsync(["-v"], cancellationToken);
            versionRead = result.Succeeded;
            // "nginx version: nginx/1.24.0 (Ubuntu)", on standard error
            var match = VersionPattern().Match(result.Error + result.Output);
            if (!match.Success)
                return;
            version = match.Groups[1].Value;
            http2Directive = Version.TryParse(version, out var parsed) && parsed >= new Version(1, 25, 1);
        }

        public override Task<IReadOnlyList<UnmanagedSite>> GetUnmanagedSitesAsync(CancellationToken cancellationToken = default)
        {
            var folder = DebianLayout ? EnabledDirectory : ConfDirectory;
            var sites = new List<UnmanagedSite>();
            if (!Directory.Exists(folder))
                return Task.FromResult<IReadOnlyList<UnmanagedSite>>(sites);

            foreach (var path in Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(path);
                if (IsPanelFile(name) || !DebianLayout && !name.EndsWith(".conf", StringComparison.Ordinal))
                    continue;
                try
                {
                    var text = File.ReadAllText(path);
                    if (!text.Contains("server", StringComparison.Ordinal))
                        continue;
                    sites.Add(new UnmanagedSite(path, ParseAddresses(text)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.LogWarning(ex, "Could not read {Path}", path);
                }
            }
            return Task.FromResult<IReadOnlyList<UnmanagedSite>>(sites);
        }

        /// <summary>The host names and ports a hand-written file serves, for the read-only list. Best effort.</summary>
        internal static IReadOnlyList<string> ParseAddresses(string text)
        {
            var lines = text.Split('\n').Select(x => x.Split('#')[0].Trim()).ToList();
            var names = lines.Select(x => ServerNamePattern().Match(x)).Where(x => x.Success)
                .SelectMany(x => x.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Where(x => x is not ("_" or "\"\"" or "localhost"));
            var ports = lines.Select(x => ListenPattern().Match(x)).Where(x => x.Success)
                .Select(x => x.Groups[1].Value.Split(':').Last())
                .Select(x => x.EndsWith(']') ? "" : x);
            return [.. names.Distinct(), .. ports.Where(x => x != "").Distinct().Select(x => $"port {x}")];
        }

        public override Task<ApplyResult> IncludeSitesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ApplyResult(false, "nginx loads the panel's sites already."));

        [GeneratedRegex(@"nginx/(\d+\.\d+\.\d+)")]
        private static partial Regex VersionPattern();

        [GeneratedRegex(@"^server_name\s+([^;]+);")]
        private static partial Regex ServerNamePattern();

        [GeneratedRegex(@"^listen\s+([^\s;]+)")]
        private static partial Regex ListenPattern();
    }
}
