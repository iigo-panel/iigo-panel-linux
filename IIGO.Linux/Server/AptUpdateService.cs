using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using IIGO.Linux.Backends;
using IIGO.Linux.Services;
using IIGO.Linux.WebServers;
using Microsoft.Extensions.Options;

namespace IIGO.Linux.Server
{
    /// <summary>A package with a newer version available, from "apt list --upgradable"</summary>
    public sealed record PackageUpdate(string Name, string NewVersion, string? CurrentVersion, string Architecture, string Suites)
    {
        /// <summary>From a security suite, such as jammy-security or bookworm-security</summary>
        public bool IsSecurity => Suites.Split(',').Any(x => x.EndsWith("-security", StringComparison.Ordinal) || x.EndsWith("/updates", StringComparison.Ordinal));
    }

    /// <summary>Whether unattended-upgrades installs security updates by itself</summary>
    public sealed record AutomaticUpdates(bool Installed, bool Enabled, DateTime? LastRun);

    public enum UpdateRunState { Running, Succeeded, Failed }

    public sealed record UpdateOutputLine(string Text, bool IsError);

    /// <summary>One install, with what apt printed</summary>
    public sealed class UpdateRun(IReadOnlyList<string> packages, string startedBy, string commandLine)
    {
        const int MaxLines = 5000;
        readonly Lock sync = new();
        readonly List<UpdateOutputLine> lines = [];

        public IReadOnlyList<string> Packages { get; } = packages;
        public string StartedBy { get; } = startedBy;
        public string CommandLine { get; } = commandLine;
        public DateTime StartedAt { get; } = DateTime.UtcNow;
        public DateTime? FinishedAt { get; private set; }
        public UpdateRunState State { get; private set; } = UpdateRunState.Running;
        public int? ExitCode { get; private set; }
        public bool IsRunning => State == UpdateRunState.Running;

        public UpdateOutputLine[] GetLines()
        {
            lock (sync)
                return [.. lines];
        }

        internal void Append(string text, bool isError)
        {
            lock (sync)
            {
                lines.Add(new UpdateOutputLine(text, isError));
                if (lines.Count > MaxLines)
                    lines.RemoveRange(0, lines.Count - MaxLines);
            }
        }

        internal void Finish(UpdateRunState state, int? exitCode)
        {
            ExitCode = exitCode;
            FinishedAt = DateTime.UtcNow;
            State = state;
        }
    }

    /// <summary>
    /// Package updates through APT. Checks once a week in the background (more often if the server's own daily APT
    /// job has fetched new lists), and installs what an administrator picks. Installs run as their own systemd
    /// unit, so they finish even if the panel restarts part way.
    /// </summary>
    public sealed partial class AptUpdateService(
        ICommandRunner commands,
        IOptions<ServerOptions> options,
        IOptions<BackendOptions> backendOptions,
        ILogger<AptUpdateService> logger) : BackgroundService
    {
        public const string UpgradeUnit = "iigo-apt-upgrade.service";

        static readonly TimeSpan CheckInterval = TimeSpan.FromDays(7);
        static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);
        static readonly TimeSpan PollInterval = TimeSpan.FromHours(1);
        static readonly TimeSpan UpdateTimeout = TimeSpan.FromMinutes(10);
        static readonly TimeSpan ListTimeout = TimeSpan.FromMinutes(2);
        static readonly TimeSpan InstallTimeout = TimeSpan.FromHours(2);

        readonly Lock checkLock = new();
        readonly Lock installLock = new();
        Task? currentCheck;
        DateTime? listedFrom;

        ServerOptions Options => options.Value;

        /// <summary>APT is on this server. False on RHEL, which comes later.</summary>
        public bool Available => File.Exists(Options.AptGetExecutable);

        public bool IsChecking { get; private set; }

        public bool IsInstalling => Current?.IsRunning == true;

        /// <summary>Null until the first check or listing finishes</summary>
        public IReadOnlyList<PackageUpdate>? Updates { get; private set; }

        /// <summary>When the package lists were last downloaded, by the panel or the server's own APT job. UTC.</summary>
        public DateTime? LastChecked { get; private set; }

        public string? LastError { get; private set; }

        /// <summary>The install running now, or the last one since the panel started</summary>
        public UpdateRun? Current { get; private set; }

        public event Action? Changed;

        public string UpgradeLogFile => Options.UpgradeLogFile ?? Path.Combine(Path.GetTempPath(), "iigo-apt-upgrade.log");

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!Available)
                return;
            var delay = StartupDelay;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(delay, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                // An install started before the panel restarted is still running: follow it
                if (Current == null && await UnitActiveAsync(stoppingToken))
                    _ = Task.Run(() => FollowAsync(new UpdateRun([], "an earlier session", "apt-get"), resumed: true), stoppingToken);

                delay = PollInterval;
                if (IsInstalling)
                    continue;
                var listsFrom = ListsDownloadedAt();
                if (listsFrom == null || DateTime.UtcNow - listsFrom.Value >= CheckInterval)
                    await CheckNowAsync();
                else if (listedFrom == null || listsFrom > listedFrom)
                    await ListAsync(stoppingToken);
            }
        }

        /// <summary>
        /// Downloads the package lists and lists what can be updated. Starts a check, or returns the one already
        /// running. Never throws; failures are reported through <see cref="LastError"/>.
        /// </summary>
        public Task CheckNowAsync()
        {
            lock (checkLock)
            {
                if (currentCheck == null || currentCheck.IsCompleted)
                    currentCheck = RunCheckAsync();
                return currentCheck;
            }
        }

        async Task RunCheckAsync()
        {
            IsChecking = true;
            Changed?.Invoke();
            try
            {
                var result = await commands.RunAsync(Options.AptGetExecutable, ["update", "-q"], UpdateTimeout);
                if (!result.Succeeded)
                    throw new InvalidOperationException($"apt-get update failed. {FileWebServer.CommandOutput(result)}".Trim());
                // apt-get update exits 0 even when a source couldn't be reached; it prints W: or E: lines instead
                var problems = ParseWarnings(result.Output + "\n" + result.Error);
                await ListAsync(CancellationToken.None);
                LastChecked = DateTime.UtcNow;
                if (problems.Count > 0)
                    LastError = string.Join(" ", problems);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                logger.LogError(ex, "APT update check failed");
            }
            finally
            {
                IsChecking = false;
                Changed?.Invoke();
            }
        }

        /// <summary>Reads the updates from the lists already downloaded. Doesn't touch the network.</summary>
        async Task ListAsync(CancellationToken cancellationToken)
        {
            try
            {
                var from = ListsDownloadedAt();
                var result = await commands.RunAsync(Options.AptExecutable, ["list", "--upgradable"], ListTimeout, cancellationToken);
                if (!result.Succeeded)
                    throw new InvalidOperationException($"apt list failed. {FileWebServer.CommandOutput(result)}".Trim());
                Updates = ParseUpgradable(result.Output);
                listedFrom = from;
                LastChecked = from > LastChecked || LastChecked == null ? from : LastChecked;
                LastError = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LastError = ex.Message;
                logger.LogError(ex, "Listing APT updates failed");
            }
            Changed?.Invoke();
        }

        /// <summary>The newest file in APT's lists folder</summary>
        DateTime? ListsDownloadedAt()
        {
            try
            {
                var folder = new DirectoryInfo(Options.AptListsDirectory);
                if (!folder.Exists)
                    return null;
                var newest = folder.EnumerateFiles().Where(x => x.Name != "lock").Select(x => x.LastWriteTimeUtc).DefaultIfEmpty().Max();
                return newest == default ? null : newest;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        // ---- Installing ----

        [GeneratedRegex(@"^[a-z0-9][a-z0-9+.-]{0,127}(:[a-z0-9-]{1,32})?$")]
        private static partial Regex PackageNamePattern();

        /// <summary>
        /// Installs the newer versions of <paramref name="packages"/>, which have to be in <see cref="Updates"/>.
        /// Nothing is removed: if an update needs a package removed, apt-get stops before changing anything.
        /// </summary>
        public UpdateRun Install(IReadOnlyList<string> packages, string actor)
        {
            if (!Available)
                throw new InvalidOperationException("APT isn't on this server.");
            var known = Updates?.Select(x => x.Name).ToHashSet() ?? [];
            var names = packages.Distinct().ToList();
            if (names.Count == 0)
                throw new InvalidOperationException("Pick at least one update.");
            if (names.FirstOrDefault(x => !PackageNamePattern().IsMatch(x) || !known.Contains(x)) is { } unknown)
                throw new InvalidOperationException($"{unknown} isn't in the list of updates. Check again and retry.");

            var aptArguments = InstallArguments(names);
            UpdateRun run;
            lock (installLock)
            {
                if (IsInstalling)
                    throw new InvalidOperationException("Updates are already being installed. Wait for them to finish.");
                if (IsChecking)
                    throw new InvalidOperationException("A check for updates is running. Wait for it to finish.");
                run = new UpdateRun(names, actor, $"apt-get {string.Join(' ', aptArguments)}");
                Current = run;
            }

            logger.LogInformation("{Actor} started installing updates: {Packages}", actor, string.Join(", ", names));
            _ = Task.Run(() => InstallAsync(run, aptArguments));
            Changed?.Invoke();
            return run;
        }

        internal static List<string> InstallArguments(IEnumerable<string> packages) =>
        [
            "install", "--only-upgrade", "--no-remove", "-y",
            // Keep the server's own changes to config files, and take the package's for files nobody changed
            "-o", "Dpkg::Options::=--force-confdef",
            "-o", "Dpkg::Options::=--force-confold",
            // Wait for the server's own daily APT job instead of failing at once
            "-o", "DPkg::Lock::Timeout=300",
            .. packages,
        ];

        async Task InstallAsync(UpdateRun run, List<string> aptArguments)
        {
            run.Append($"> {run.CommandLine}", false);
            Changed?.Invoke();
            try
            {
                if (backendOptions.Value.SystemdRunning)
                {
                    // Its own unit, so the install isn't stopped if the panel restarts. Output goes to a file the
                    // panel follows, since systemd-run's own output ends with the panel.
                    File.Delete(UpgradeLogFile);
                    await commands.RunAsync("systemctl", ["reset-failed", UpgradeUnit], TimeSpan.FromSeconds(30));
                    var start = Start("systemd-run",
                    [
                        "--unit", UpgradeUnit, "--collect", "--quiet", "--wait",
                        "--description", "Updates installed by IIGO Panel",
                        "--property", $"StandardOutput=append:{UpgradeLogFile}",
                        "--property", $"StandardError=append:{UpgradeLogFile}",
                        "--setenv", "DEBIAN_FRONTEND=noninteractive",
                        "--setenv", "LC_ALL=C",
                        // needrestart lists services that use old libraries, instead of asking which to restart
                        "--setenv", "NEEDRESTART_MODE=l",
                        "--", Options.AptGetExecutable, .. aptArguments,
                    ]);
                    using var process = Process.Start(start)!;
                    process.StandardInput.Close();
                    // systemd-run itself only prints if it can't start the unit
                    var output = process.StandardOutput.ReadToEndAsync();
                    var error = process.StandardError.ReadToEndAsync();
                    await FollowAsync(run, resumed: false, process);
                    if (!process.HasExited)
                    {
                        run.Append($"Still running after {InstallTimeout.TotalHours:0} hours. The panel has stopped following it; see journalctl -u {UpgradeUnit}.", true);
                        run.Finish(UpdateRunState.Failed, null);
                    }
                    else
                    {
                        if ($"{await output}\n{await error}".Trim() is { Length: > 0 } message)
                            run.Append(message, true);
                        Finish(run, process.ExitCode);
                    }
                }
                else
                {
                    var start = Start(Options.AptGetExecutable, aptArguments);
                    start.Environment["DEBIAN_FRONTEND"] = "noninteractive";
                    start.Environment["NEEDRESTART_MODE"] = "l";
                    using var process = new Process { StartInfo = start };
                    process.OutputDataReceived += (_, e) => OnOutput(run, e.Data, false);
                    process.ErrorDataReceived += (_, e) => OnOutput(run, e.Data, e.Data?.StartsWith("E:", StringComparison.Ordinal) == true);
                    process.Start();
                    process.StandardInput.Close();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    using var timeout = new CancellationTokenSource(InstallTimeout);
                    await process.WaitForExitAsync(timeout.Token);
                    process.WaitForExit();
                    Finish(run, process.ExitCode);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Installing updates failed");
                run.Append($"Could not install the updates: {ex.Message}", true);
                run.Finish(UpdateRunState.Failed, null);
            }

            if (run.State == UpdateRunState.Succeeded)
                logger.LogInformation("Installed updates: {Packages}", string.Join(", ", run.Packages));
            else
                logger.LogWarning("Installing updates ended as {State} with exit code {ExitCode}", run.State, run.ExitCode);
            await ListAsync(CancellationToken.None);
        }

        void Finish(UpdateRun run, int exitCode)
        {
            run.Append(exitCode == 0 ? "Finished." : $"apt-get stopped with exit code {exitCode}.", exitCode != 0);
            run.Finish(exitCode == 0 ? UpdateRunState.Succeeded : UpdateRunState.Failed, exitCode);
        }

        /// <summary>
        /// Copies the unit's log file into the run as it grows, until <paramref name="process"/> (systemd-run --wait)
        /// exits or, after a panel restart, the unit stops.
        /// </summary>
        async Task FollowAsync(UpdateRun run, bool resumed, Process? process = null)
        {
            if (resumed)
            {
                lock (installLock)
                {
                    if (Current?.IsRunning == true)
                        return;
                    Current = run;
                }
                run.Append("An install started before the panel restarted is still running.", false);
                Changed?.Invoke();
            }

            long offset = 0;
            var partial = new StringBuilder();
            var started = DateTime.UtcNow;
            while (true)
            {
                var done = process != null ? process.HasExited : !await UnitActiveAsync(CancellationToken.None);
                offset = ReadNewOutput(run, offset, partial);
                if (done || DateTime.UtcNow - started > InstallTimeout)
                    break;
                await Task.Delay(TimeSpan.FromMilliseconds(500));
            }
            if (partial.Length > 0)
                run.Append(partial.ToString(), false);
            if (resumed)
            {
                run.Append("The install has ended. Check the list below for anything left.", false);
                run.Finish(UpdateRunState.Succeeded, null);
                await ListAsync(CancellationToken.None);
            }
        }

        long ReadNewOutput(UpdateRun run, long offset, StringBuilder partial)
        {
            try
            {
                if (!File.Exists(UpgradeLogFile))
                    return offset;
                using var stream = new FileStream(UpgradeLogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length <= offset)
                    return offset;
                stream.Seek(offset, SeekOrigin.Begin);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                partial.Append(reader.ReadToEnd());
                var text = partial.ToString().Replace("\r\n", "\n").Replace('\r', '\n');
                var last = text.LastIndexOf('\n');
                if (last >= 0)
                {
                    foreach (var line in text[..last].Split('\n'))
                        run.Append(line, line.StartsWith("E:", StringComparison.Ordinal));
                    partial.Clear().Append(text[(last + 1)..]);
                    Changed?.Invoke();
                }
                return stream.Length;
            }
            catch (IOException)
            {
                return offset;
            }
        }

        void OnOutput(UpdateRun run, string? line, bool isError)
        {
            if (line == null)
                return;
            run.Append(line, isError);
            Changed?.Invoke();
        }

        async Task<bool> UnitActiveAsync(CancellationToken cancellationToken)
        {
            if (!backendOptions.Value.SystemdRunning)
                return false;
            var result = await commands.RunAsync("systemctl", ["is-active", "--quiet", UpgradeUnit], TimeSpan.FromSeconds(30), cancellationToken);
            return result.Succeeded;
        }

        static ProcessStartInfo Start(string fileName, IEnumerable<string> arguments)
        {
            var start = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            start.Environment["LC_ALL"] = "C";
            return start;
        }

        // ---- Restart and automatic updates ----

        /// <summary>Installed packages that need the server restarted, from Debian's reboot-required file</summary>
        public (bool Required, IReadOnlyList<string> Packages) RebootRequired()
        {
            try
            {
                if (!File.Exists(Options.RebootRequiredFile))
                    return (false, []);
                var list = Options.RebootRequiredFile + ".pkgs";
                return (true, File.Exists(list)
                    ? [.. File.ReadAllLines(list).Select(x => x.Trim()).Where(x => x.Length > 0).Distinct()]
                    : []);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (false, []);
            }
        }

        public AutomaticUpdates GetAutomaticUpdates()
        {
            var installed = File.Exists(Options.UnattendedUpgradesExecutable);
            var enabled = false;
            DateTime? lastRun = null;
            try
            {
                if (Directory.Exists(Options.AptConfigDirectory))
                {
                    // APT reads the files in name order; the last setting wins
                    var files = Directory.GetFiles(Options.AptConfigDirectory).Order(StringComparer.Ordinal);
                    foreach (var file in files)
                    {
                        if (ParsePeriodic(File.ReadAllText(file), "Unattended-Upgrade") is { } value)
                            enabled = value != "0" && value != "";
                    }
                }
                if (File.Exists(Options.UnattendedUpgradesLog))
                    lastRun = File.GetLastWriteTimeUtc(Options.UnattendedUpgradesLog);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not read the automatic update settings");
            }
            return new AutomaticUpdates(installed, installed && enabled, lastRun);
        }

        // ---- Parsing ----

        [GeneratedRegex(@"^(?<name>[^/\s]+)/(?<suites>\S+)\s+(?<version>\S+)\s+(?<arch>\S+)(?:\s+\[upgradable from: (?<old>[^\]]+)\])?")]
        private static partial Regex UpgradableLine();

        /// <summary>"name/suite,suite version arch [upgradable from: old]" lines, after "Listing..."</summary>
        internal static List<PackageUpdate> ParseUpgradable(string output) =>
            [.. output.Split('\n')
                .Select(x => UpgradableLine().Match(x.Trim()))
                .Where(x => x.Success)
                .Select(x => new PackageUpdate(
                    x.Groups["name"].Value,
                    x.Groups["version"].Value,
                    x.Groups["old"].Success ? x.Groups["old"].Value : null,
                    x.Groups["arch"].Value,
                    x.Groups["suites"].Value))
                .OrderByDescending(x => x.IsSecurity)
                .ThenBy(x => x.Name, StringComparer.Ordinal)];

        /// <summary>The W: and E: lines apt-get update prints for sources it couldn't use</summary>
        internal static List<string> ParseWarnings(string output) =>
            [.. output.Split('\n')
                .Select(x => x.Trim())
                .Where(x => x.StartsWith("E: ", StringComparison.Ordinal) || x.StartsWith("W: ", StringComparison.Ordinal))
                .Where(x => !x.Contains("does not have a stable CLI interface", StringComparison.Ordinal))
                .Distinct()];

        /// <summary>The value of APT::Periodic::<paramref name="name"/> in one apt.conf file, if it's set there</summary>
        internal static string? ParsePeriodic(string text, string name)
        {
            string? value = null;
            var pattern = new Regex($@"^\s*APT::Periodic::{Regex.Escape(name)}\s+""([^""]*)""\s*;", RegexOptions.Multiline);
            foreach (Match match in pattern.Matches(text))
                value = match.Groups[1].Value;
            return value;
        }
    }
}
