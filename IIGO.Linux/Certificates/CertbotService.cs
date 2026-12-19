using IIGO.Linux.Sites;
using IIGO.Linux.WebServers;
using IIGO.Services;
using Microsoft.Extensions.Options;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace IIGO.Linux.Certificates
{
    /// <summary>The settings for certbot, on the Settings page</summary>
    public static class CertbotSettings
    {
        public const string Email = "CertbotEmail";
        public const string Staging = "CertbotStaging";

        public static readonly IReadOnlyList<IIGO.Models.MonitorSetting> Settings =
        [
            new(Email, "Account email", IIGO.Models.MonitorSettingType.Email, "",
                "Let's Encrypt sends expiry warnings here. Blank registers without an email."),
            new(Staging, "Use Let's Encrypt staging", IIGO.Models.MonitorSettingType.Toggle, "false",
                "For testing: staging certificates aren't trusted by browsers, but its limits are much higher."),
        ];

        public static (string Email, bool Staging) Load(ConfigurationService config) =>
            (config.GetSetting(Email).Trim(), bool.TryParse(config.GetSetting(Staging, "false"), out var staging) && staging);
    }

    public enum CertificateRunState
    {
        Running,
        Succeeded,
        Failed,
        Cancelled
    }

    public sealed record CertificateOutputLine(string Text, bool IsError);

    /// <summary>One run of certbot and what it has printed so far</summary>
    public sealed class CertificateRun(int siteId, string siteName, IReadOnlyList<string> hosts, string startedBy, string commandLine)
    {
        // Output past this many lines is dropped from the start
        const int MaxLines = 5000;

        readonly Lock sync = new();
        readonly List<CertificateOutputLine> lines = [];
        int totalLines;

        public string Id { get; } = Guid.NewGuid().ToString("N");
        public int SiteId { get; } = siteId;
        public string SiteName { get; } = siteName;
        public IReadOnlyList<string> Hosts { get; } = hosts;
        public string StartedBy { get; } = startedBy;
        public string CommandLine { get; } = commandLine;
        public DateTime StartedAt { get; } = DateTime.UtcNow;
        public DateTime? FinishedAt { get; private set; }
        public CertificateRunState State { get; private set; } = CertificateRunState.Running;
        public int? ExitCode { get; private set; }
        public bool IsRunning => State == CertificateRunState.Running;

        internal CancellationTokenSource Cancellation { get; } = new();

        public CertificateOutputLine[] GetLines()
        {
            lock (sync)
                return [.. lines];
        }

        /// <summary>Lines from number <paramref name="since"/> on, the number of the first one returned, and the total so far</summary>
        public (CertificateOutputLine[] Lines, int FirstLine, int TotalLines) GetLines(int since)
        {
            lock (sync)
            {
                var firstKept = totalLines - lines.Count;
                var skip = Math.Clamp(since - firstKept, 0, lines.Count);
                return ([.. lines.Skip(skip)], firstKept + skip, totalLines);
            }
        }

        internal void Append(string text, bool isError)
        {
            lock (sync)
            {
                totalLines++;
                lines.Add(new CertificateOutputLine(text, isError));
                if (lines.Count > MaxLines)
                    lines.RemoveRange(0, lines.Count - MaxLines);
            }
        }

        internal void Finish(CertificateRunState state, int? exitCode)
        {
            ExitCode = exitCode;
            FinishedAt = DateTime.UtcNow;
            State = state;
        }
    }

    /// <summary>
    /// Gets Let's Encrypt certificates for nginx sites with certbot's webroot method, and keeps certbot's output so
    /// the page can show it as it arrives. certbot's own timer renews them; the deploy hook saved with each
    /// certificate reloads nginx. One request runs at a time, since certbot locks its folder.
    /// </summary>
    public sealed partial class CertbotService(IServiceScopeFactory scopeFactory, SiteService sites, IOptions<WebServerOptions> options, ILogger<CertbotService> logger) : IDisposable
    {
        static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);
        const int MaxRecentRuns = 20;

        readonly Lock sync = new();
        readonly List<CertificateRun> recent = [];

        /// <summary>The running request, or the last one to finish</summary>
        public CertificateRun? Current { get; private set; }

        /// <summary>Raised on a background thread when a request starts, prints, or finishes</summary>
        public event Action? Changed;

        public CertificateRun? GetRun(string id)
        {
            lock (sync)
                return recent.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        public IReadOnlyList<CertificateRun> GetRecentRuns()
        {
            lock (sync)
                return [.. Enumerable.Reverse(recent)];
        }

        /// <summary>The host names that get the site's automatic certificate</summary>
        public static List<string> HostsFor(ManagedSite site) =>
            [.. site.Settings.Bindings.Where(x => x.IsHttps && x.Certificate == CertificateSource.Automatic && x.HostName != "")
                .Select(x => x.HostName).Distinct(StringComparer.OrdinalIgnoreCase)];

        /// <summary>Why requests can't run on this server, or null when they can</summary>
        public string? Problem(IWebServer? server)
        {
            if (server == null)
                return "There's no web server to request certificates for.";
            if (server.Kind != WebServerKind.Nginx)
                return "Caddy gets and renews its certificates itself.";
            if (Executables.Find(options.Value.CertbotExecutable) == null)
                return "certbot isn't installed. Install it with: sudo apt install certbot";
            return null;
        }

        /// <summary>Starts a request. Throws InvalidOperationException with a message for the user when it can't start.</summary>
        public async Task<CertificateRun> StartAsync(int siteId, string actor)
        {
            var server = sites.WebServer.Server;
            if (Problem(server) is string problem)
                throw new InvalidOperationException(problem);
            var site = await sites.GetAsync(siteId) ?? throw new InvalidOperationException($"Website {siteId} was not found.");
            if (!site.Enabled)
                throw new InvalidOperationException("Start the site first: certbot checks each name through it.");
            var hosts = HostsFor(site);
            if (hosts.Count == 0)
                throw new InvalidOperationException("The site has no https binding with an automatic certificate.");

            string email;
            bool staging;
            using (var scope = scopeFactory.CreateScope())
                (email, staging) = CertbotSettings.Load(scope.ServiceProvider.GetRequiredService<ConfigurationService>());

            var settings = options.Value;
            PrepareWebroot(settings.AcmeWebroot);

            // One argument each, never through a shell. Host names were checked by the site validator.
            var args = new List<string>
            {
                "certonly", "--webroot", "-w", settings.AcmeWebroot,
                "--cert-name", site.FileStem,
                "--non-interactive", "--agree-tos", "--keep-until-expiring", "--expand",
                // Saved with the certificate, so certbot's timer reloads nginx after each renewal
                "--deploy-hook", settings.SystemdRunning ? "systemctl reload nginx" : $"{settings.NginxExecutable} -s reload",
            };
            foreach (var host in hosts)
                args.AddRange(["-d", host]);
            if (email != "")
                args.AddRange(["--email", email]);
            else
                args.Add("--register-unsafely-without-email");
            if (staging)
                args.Add("--staging");

            var start = new ProcessStartInfo(settings.CertbotExecutable)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            args.ForEach(start.ArgumentList.Add);
            start.Environment["LC_ALL"] = "C";
            var commandLine = $"certbot {string.Join(' ', args.Select(x => x.Contains(' ') ? $"\"{x}\"" : x))}";

            CertificateRun run;
            lock (sync)
            {
                if (Current?.IsRunning == true)
                    throw new InvalidOperationException($"A certificate request for {Current.SiteName} is already running. Wait for it to finish.");
                run = new CertificateRun(site.Id, site.Name, hosts, actor, commandLine);
                Current = run;
                recent.Add(run);
                if (recent.Count > MaxRecentRuns)
                    recent.RemoveRange(0, recent.Count - MaxRecentRuns);
            }

            logger.LogInformation("{Actor} requested a certificate for site {SiteId} ({SiteName}) with host names {Hosts}", actor, site.Id, site.Name, string.Join(", ", hosts));
            _ = Task.Run(() => RunAsync(run, start));
            Changed?.Invoke();
            return run;
        }

        public bool Cancel(CertificateRun? run, string actor)
        {
            if (run?.IsRunning != true)
                return false;
            logger.LogInformation("{Actor} cancelled the certificate request for site {SiteId}", actor, run.SiteId);
            run.Append($"Cancelled by {actor}.", true);
            run.Cancellation.Cancel();
            return true;
        }

        /// <summary>The webroot certbot writes its check files to. nginx (www-data) has to read it.</summary>
        static void PrepareWebroot(string webroot)
        {
            const UnixFileMode open = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
            var folder = Directory.CreateDirectory(webroot);
            if (!OperatingSystem.IsWindows() && folder.UnixFileMode != open)
                folder.UnixFileMode = open;
        }

        async Task RunAsync(CertificateRun run, ProcessStartInfo start)
        {
            run.Append($"> {run.CommandLine}", false);
            Changed?.Invoke();

            using var process = new Process { StartInfo = start };
            process.OutputDataReceived += (_, e) => OnOutput(run, e.Data, false);
            // certbot prints its progress on standard error, so neither stream marks an error
            process.ErrorDataReceived += (_, e) => OnOutput(run, e.Data, false);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(run.Cancellation.Token);
            timeout.CancelAfter(Timeout);

            try
            {
                process.Start();
                process.StandardInput.Close();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                try
                {
                    await process.WaitForExitAsync(timeout.Token);
                    process.WaitForExit();
                }
                catch (OperationCanceledException)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                    if (!run.Cancellation.IsCancellationRequested)
                        run.Append($"Stopped after {Timeout.TotalMinutes:0} minutes.", true);
                }

                if (run.Cancellation.IsCancellationRequested)
                    run.Finish(CertificateRunState.Cancelled, process.ExitCode);
                else if (timeout.IsCancellationRequested || process.ExitCode != 0)
                    run.Finish(CertificateRunState.Failed, process.ExitCode);
                else
                    await WriteHttpsAsync(run, process.ExitCode);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error running certbot for site {SiteId}", run.SiteId);
                run.Append($"Could not run certbot: {ex.Message}", true);
                run.Finish(CertificateRunState.Failed, null);
            }

            if (run.State == CertificateRunState.Succeeded)
                logger.LogInformation("Certificate request for site {SiteId} ({SiteName}) finished", run.SiteId, run.SiteName);
            else
                logger.LogWarning("Certificate request for site {SiteId} ({SiteName}) ended as {State} with exit code {ExitCode}", run.SiteId, run.SiteName, run.State, run.ExitCode);
            Changed?.Invoke();
        }

        /// <summary>Writes the site's file again, now with its https bindings</summary>
        async Task WriteHttpsAsync(CertificateRun run, int exitCode)
        {
            var result = await sites.RewriteAsync(run.SiteId);
            if (result.Succeeded)
            {
                run.Append(result.Notice == "Nothing changed." ? "The site's https bindings were already in place." : "Added the site's https bindings to nginx.", false);
                run.Finish(CertificateRunState.Succeeded, exitCode);
            }
            else
            {
                run.Append($"certbot got the certificate, but the site's file wasn't written: {result.Message}", true);
                if (result.Output != null)
                    run.Append(result.Output, true);
                run.Finish(CertificateRunState.Failed, exitCode);
            }
        }

        void OnOutput(CertificateRun run, string? line, bool error)
        {
            if (line == null)
                return;
            run.Append(AnsiEscapePattern().Replace(line, ""), error);
            Changed?.Invoke();
        }

        public void Dispose()
        {
            if (Current?.IsRunning == true)
                Current.Cancellation.Cancel();
        }

        [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]")]
        private static partial Regex AnsiEscapePattern();
    }
}
