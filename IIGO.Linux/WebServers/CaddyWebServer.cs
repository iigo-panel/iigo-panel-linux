using IIGO.Linux.Services;
using IIGO.Linux.Sites;
using System.Text.RegularExpressions;

namespace IIGO.Linux.WebServers
{
    /// <summary>
    /// Caddy. A started site's file is in the iigo folder next to the main Caddyfile, which loads them with one
    /// import line. The panel adds that line only when the admin asks it to.
    /// </summary>
    internal sealed partial class CaddyWebServer(ICommandRunner commands, WebServerOptions options, ILogger<CaddyWebServer> logger)
        : FileWebServer(commands, options, logger)
    {
        public const string ImportLine = "import iigo/*.caddy";

        public override WebServerKind Kind => WebServerKind.Caddy;
        public override string Name => "Caddy";
        public override bool SupportsAutomaticCertificates => true;
        protected override string UnitName => "caddy";
        protected override string Executable => Options.CaddyExecutable;

        string SitesDirectory => Path.Combine(Path.GetDirectoryName(Options.CaddyFile)!, "iigo");

        string SiteFile(ManagedSite site) => Path.Combine(SitesDirectory, $"{site.FileStem}.caddy");

        public override string Render(ManagedSite site) => CaddyConfigRenderer.Render(site, new CaddyRenderOptions(Options.CaddyLogDirectory, Options.PhpSocketDirectory));

        protected override IReadOnlyList<FileChange> FilesFor(ManagedSite site) =>
            [site.Enabled ? new FileChange(SiteFile(site), Render(site)) : FileChange.Remove(SiteFile(site))];

        protected override IReadOnlyList<string> AllFilesFor(ManagedSite site) => [SiteFile(site)];

        protected override Task<CommandResult> ValidateAsync(CancellationToken cancellationToken) =>
            RunAsync(["validate", "--config", Options.CaddyFile, "--adapter", "caddyfile"], cancellationToken);

        protected override Task<CommandResult> ReloadDirectlyAsync(CancellationToken cancellationToken) =>
            RunAsync(["reload", "--config", Options.CaddyFile, "--adapter", "caddyfile"], cancellationToken);

        bool SitesIncluded() => File.Exists(Options.CaddyFile) && ImportPattern().IsMatch(File.ReadAllText(Options.CaddyFile));

        public override async Task<ApplyResult> ApplyAsync(ManagedSite site, CancellationToken cancellationToken = default)
        {
            if (!SitesIncluded())
                throw new WebServerException($"Caddy doesn't load the panel's sites yet. Set that up on the Websites page first.");
            return await base.ApplyAsync(site, cancellationToken);
        }

        public override async Task<WebServerStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            var result = await RunAsync(["version"], cancellationToken);
            // "v2.7.6 h1:..."
            var version = result.Succeeded ? result.Output.Trim().Split(' ')[0].TrimStart('v') : null;
            var running = Options.SystemdRunning
                ? (await Commands.RunAsync("systemctl", ["is-active", UnitName], TimeSpan.FromSeconds(10), cancellationToken)).Succeeded
                : await AdminEndpointAnswersAsync(cancellationToken);

            var included = SitesIncluded();
            return new WebServerStatus(Kind, Name, version, running, SitesDirectory, included,
                !File.Exists(Options.CaddyFile) ? $"{Options.CaddyFile} doesn't exist."
                : included ? null : $"{Options.CaddyFile} doesn't load the panel's sites yet.");
        }

        /// <summary>Without systemd: Caddy is running when its admin endpoint (localhost:2019 by default) answers</summary>
        static async Task<bool> AdminEndpointAnswersAsync(CancellationToken cancellationToken)
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            try
            {
                using var response = await client.GetAsync("http://localhost:2019/config/", cancellationToken);
                return response.IsSuccessStatusCode;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return false;
            }
        }

        public override async Task<ApplyResult> IncludeSitesAsync(CancellationToken cancellationToken = default)
        {
            if (!File.Exists(Options.CaddyFile))
                throw new WebServerException($"{Options.CaddyFile} doesn't exist. Is Caddy installed from its package?");
            if (SitesIncluded())
                return new ApplyResult(false, "Caddy loads the panel's sites already.");

            Directory.CreateDirectory(SitesDirectory);
            var text = File.ReadAllText(Options.CaddyFile);
            var updated = text.TrimEnd() + $"\n\n# Sites managed by IIGO Panel\n{ImportLine}\n";
            return await ApplyChangesAsync([new FileChange(Options.CaddyFile, updated)], cancellationToken);
        }

        public override Task<IReadOnlyList<UnmanagedSite>> GetUnmanagedSitesAsync(CancellationToken cancellationToken = default)
        {
            IReadOnlyList<UnmanagedSite> sites = [];
            try
            {
                if (File.Exists(Options.CaddyFile))
                {
                    var addresses = ParseSiteAddresses(File.ReadAllText(Options.CaddyFile));
                    if (addresses.Count > 0)
                        sites = [new UnmanagedSite(Options.CaddyFile, addresses)];
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.LogWarning(ex, "Could not read {Path}", Options.CaddyFile);
            }
            return Task.FromResult(sites);
        }

        /// <summary>
        /// The addresses of the site blocks at the top level of a Caddyfile, skipping the global options block and
        /// snippets. Best effort, for the read-only list.
        /// </summary>
        internal static IReadOnlyList<string> ParseSiteAddresses(string text)
        {
            var addresses = new List<string>();
            var depth = 0;
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Split('#')[0].Trim();
                if (line.Length == 0)
                    continue;
                if (depth == 0 && line.EndsWith('{') && line != "{" && !line.StartsWith('('))
                {
                    addresses.AddRange(line.TrimEnd('{').Split([',', ' '], StringSplitOptions.RemoveEmptyEntries));
                }
                depth += line.Count(c => c == '{') - line.Count(c => c == '}');
                depth = Math.Max(depth, 0);
            }
            return addresses.Distinct().ToList();
        }

        [GeneratedRegex(@"^\s*import\s+iigo/\*\.caddy\s*$", RegexOptions.Multiline)]
        private static partial Regex ImportPattern();
    }
}
