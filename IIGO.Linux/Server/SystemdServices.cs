using System.Globalization;
using System.Text.RegularExpressions;
using IIGO.Linux.Backends;
using IIGO.Linux.Services;
using IIGO.Linux.Sites;
using IIGO.Linux.WebServers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IIGO.Linux.Server
{
    /// <summary>A systemd service as the Services page shows it</summary>
    public sealed record ServiceInfo(
        string Name,
        string Description,
        string LoadState,
        string ActiveState,
        string SubState,
        string UnitFileState,
        string User,
        int? MainPid,
        string Command,
        string FragmentPath,
        DateTime? Since,
        long? MemoryBytes,
        bool IsSelf)
    {
        /// <summary>The name without ".service", as people say it: nginx, ssh</summary>
        public string ShortName => Name.EndsWith(".service", StringComparison.Ordinal) ? Name[..^8] : Name;

        public bool IsRunning => ActiveState is "active" or "reloading";

        public bool IsStopped => ActiveState is "inactive" or "failed";

        /// <summary>Running, Stopped, Failed, Starting or Stopping</summary>
        public string Status => ActiveState switch
        {
            "active" or "reloading" => SubState == "exited" ? "Done" : "Running",
            "failed" => "Failed",
            "activating" => "Starting",
            "deactivating" => "Stopping",
            _ => "Stopped",
        };

        /// <summary>
        /// How it starts, in the Windows page's terms where they fit. Static services have no [Install] section: another
        /// unit starts them when it needs them.
        /// </summary>
        public string Startup => UnitFileState switch
        {
            "enabled" or "enabled-runtime" => "At boot",
            "disabled" => "Manual",
            "static" or "indirect" or "generated" or "transient" => "When needed",
            "masked" or "masked-runtime" => "Masked",
            "alias" => "Alias",
            "" => LoadState == "not-found" ? "Not found" : "–",
            _ => UnitFileState,
        };

        /// <summary>Can be switched between starting at boot and not</summary>
        public bool CanChangeStartup => UnitFileState is "enabled" or "disabled";

        public bool IsMasked => UnitFileState.StartsWith("masked", StringComparison.Ordinal) || LoadState == "masked";

        /// <summary>The backend that adopted this service, if one did</summary>
        public int? AdoptedBy { get; init; }

        /// <summary>The panel's page that manages this unit: for units the panel writes itself, and adopted services</summary>
        public string? ManagedPage => AdoptedBy is int id ? $"/backends/{id}"
            : Name.StartsWith("iigo-backend-", StringComparison.Ordinal) ? "/backends"
            : Name.StartsWith("iigo-task-", StringComparison.Ordinal) ? "/tasks"
            : null;

        /// <summary>Stopping these can cut off access to the server</summary>
        public bool IsCritical => SystemdServices.IsCriticalName(ShortName);

        public string RunsAs => string.IsNullOrEmpty(User) ? "root" : User;

        public string SearchText => $"{Name} {Description} {Status} {Startup} {RunsAs} {Command}".ToLowerInvariant();
    }

    /// <summary>
    /// Lists and controls systemd services. Starting, stopping and the rest go through systemctl, with the unit name
    /// checked against systemd's own list first.
    /// </summary>
    public sealed partial class SystemdServices(ICommandRunner commands, IOptions<BackendOptions> backendOptions, IDbContextFactory<SitesDbContext> contexts, ILogger<SystemdServices> logger)
    {
        static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

        const string Properties = "--property=Id,Description,LoadState,ActiveState,SubState,UnitFileState,User,MainPID,ExecStart,FragmentPath,ActiveEnterTimestamp,MemoryCurrent";

        /// <summary>The panel's own unit, such as iigo-panel.service, or null when systemd didn't start it</summary>
        public string? SelfUnit => CurrentUnit;

        internal static string? CurrentUnit { get; } = ReadSelfUnit();

        internal static bool IsCriticalName(string shortName) =>
            shortName is "ssh" or "sshd" or "dbus" or "systemd-networkd" or "systemd-resolved" or "NetworkManager" or "networking"
            || shortName.StartsWith("systemd-journald", StringComparison.Ordinal);

        public bool SystemdRunning => backendOptions.Value.SystemdRunning;

        /// <summary>A unit name the panel will pass to systemctl: letters, digits and :_.@\- with .service at the end</summary>
        [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9:_.@\\-]{0,250}\.service$")]
        public static partial Regex UnitNamePattern();

        /// <summary>nginx or nginx.service, as nginx.service; null when it isn't a name the panel will use</summary>
        public static string? NormalizeName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;
            var unit = name.Trim();
            if (!unit.EndsWith(".service", StringComparison.Ordinal))
                unit += ".service";
            return UnitNamePattern().IsMatch(unit) ? unit : null;
        }

        public async Task<List<ServiceInfo>> ListAsync(CancellationToken cancellationToken = default)
        {
            if (!SystemdRunning)
                return [];

            var units = await Systemctl(["list-units", "--type=service", "--all", "--plain", "--no-legend", "--no-pager"], cancellationToken);
            var files = await Systemctl(["list-unit-files", "--type=service", "--no-legend", "--no-pager"], cancellationToken);
            var names = ParseFirstColumn(units.Output).Concat(ParseFirstColumn(files.Output))
                // Templates such as getty@.service aren't services until given an instance
                .Where(x => !x.EndsWith("@.service", StringComparison.Ordinal) && UnitNamePattern().IsMatch(x))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (names.Count == 0)
                return [];

            var shown = await ShowAsync(names, cancellationToken);
            return [.. shown.Where(x => x.LoadState != "not-found" || x.ActiveState != "inactive")
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)];
        }

        public async Task<ServiceInfo?> GetAsync(string name, CancellationToken cancellationToken = default)
        {
            var unit = NormalizeName(name);
            if (unit == null || !SystemdRunning)
                return null;
            var shown = await ShowAsync([unit], cancellationToken);
            return shown.FirstOrDefault(x => x.LoadState != "not-found");
        }

        async Task<List<ServiceInfo>> ShowAsync(IReadOnlyList<string> names, CancellationToken cancellationToken)
        {
            var result = await ShowWithTimesAsync(arguments => Systemctl(arguments, cancellationToken), [Properties, "--", .. names]);
            if (!result.Succeeded && result.Output.Length == 0)
                throw new SystemdException("systemd didn't list its services.", FileWebServer.CommandOutput(result));
            var adopted = await AdoptedAsync(cancellationToken);
            return [.. ParseShow(result.Output).Select(x => ToService(x, SelfUnit))
                .Select(x => adopted.TryGetValue(x.Name, out var id) ? x with { AdoptedBy = id } : x)];
        }

        /// <summary>The services adopted as backends, by unit name</summary>
        async Task<Dictionary<string, int>> AdoptedAsync(CancellationToken cancellationToken)
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            var backends = await db.Backends.AsNoTracking().Where(x => x.Kind == BackendKind.Service).ToListAsync(cancellationToken);
            return backends.DistinctBy(x => x.UnitName).ToDictionary(x => x.UnitName, x => x.Id, StringComparer.Ordinal);
        }

        public Task StartAsync(ServiceInfo service, CancellationToken cancellationToken = default) => Change("start", service, cancellationToken);

        public Task StopAsync(ServiceInfo service, CancellationToken cancellationToken = default)
        {
            if (service.IsSelf)
                throw new SystemdException("The panel's own service can't be stopped through the panel.");
            return Change("stop", service, cancellationToken);
        }

        public Task RestartAsync(ServiceInfo service, CancellationToken cancellationToken = default)
        {
            if (service.IsSelf)
                throw new SystemdException("The panel's own service can't be restarted through the panel.");
            return Change("restart", service, cancellationToken);
        }

        /// <summary>Whether it starts at boot. Doesn't start or stop it now.</summary>
        public Task SetStartsAtBootAsync(ServiceInfo service, bool atBoot, CancellationToken cancellationToken = default)
        {
            if (service.IsSelf && !atBoot)
                throw new SystemdException("The panel's own service has to start at boot.");
            if (!service.CanChangeStartup)
                throw new SystemdException($"{service.ShortName} is {service.Startup.ToLowerInvariant()}, so it can't be set to start at boot or not.");
            return Change(atBoot ? "enable" : "disable", service, cancellationToken);
        }

        async Task Change(string verb, ServiceInfo service, CancellationToken cancellationToken)
        {
            if (!UnitNamePattern().IsMatch(service.Name))
                throw new SystemdException($"{service.Name} isn't a service name the panel will use.");
            var result = await Systemctl([verb, "--", service.Name], cancellationToken);
            if (!result.Succeeded)
            {
                logger.LogWarning("systemctl {Verb} {Unit} failed: {Output}", verb, service.Name, FileWebServer.CommandOutput(result));
                throw new SystemdException($"systemd couldn't {verb} {service.ShortName}.", FileWebServer.CommandOutput(result));
            }
        }

        /// <summary>Restarts the whole server. systemd stops every service first, the panel included.</summary>
        public async Task RebootAsync(CancellationToken cancellationToken = default)
        {
            if (!SystemdRunning)
                throw new SystemdException("systemd isn't running, so the panel can't restart this server.");
            var result = await Systemctl(["reboot"], cancellationToken);
            if (!result.Succeeded)
                throw new SystemdException("systemd didn't restart the server.", FileWebServer.CommandOutput(result));
        }

        /// <summary>The service's last lines in the journal</summary>
        public async Task<string> GetLogAsync(ServiceInfo service, int lines = 100, CancellationToken cancellationToken = default)
        {
            var result = await commands.RunAsync("journalctl", ["-u", service.Name, "-n", lines.ToString(CultureInfo.InvariantCulture), "--no-pager", "-o", "short-iso"], Timeout, cancellationToken);
            return result.Succeeded ? result.Output.TrimEnd() : FileWebServer.CommandOutput(result);
        }

        Task<CommandResult> Systemctl(IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
            commands.RunAsync("systemctl", arguments, Timeout, cancellationToken);

        // ---- Parsing ----

        /// <summary>The unit names in list-units or list-unit-files output. A failed unit's line starts with ●.</summary>
        internal static IEnumerable<string> ParseFirstColumn(string output) =>
            output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => x.TrimStart('●', '*', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())
                .OfType<string>();

        /// <summary>systemctl show with several units: one block of KEY=value lines per unit, blocks split by a blank line</summary>
        internal static List<Dictionary<string, string>> ParseShow(string output)
        {
            var blocks = new List<Dictionary<string, string>>();
            Dictionary<string, string>? current = null;
            foreach (var raw in output.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.Length == 0)
                {
                    current = null;
                    continue;
                }
                var parts = line.Split('=', 2);
                if (parts.Length != 2)
                    continue;
                if (current == null)
                {
                    current = new Dictionary<string, string>(StringComparer.Ordinal);
                    blocks.Add(current);
                }
                current.TryAdd(parts[0], parts[1]);
            }
            return blocks;
        }

        internal static ServiceInfo ToService(Dictionary<string, string> values, string? selfUnit)
        {
            string Value(string key) => values.GetValueOrDefault(key, "");
            var name = Value("Id");
            int? pid = int.TryParse(Value("MainPID"), NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p > 0 ? p : null;
            long? memory = long.TryParse(Value("MemoryCurrent"), NumberStyles.None, CultureInfo.InvariantCulture, out var m) && m < long.MaxValue / 2 ? m : null;
            return new ServiceInfo(
                name,
                Value("Description"),
                Value("LoadState"),
                Value("ActiveState"),
                Value("SubState"),
                Value("UnitFileState"),
                Value("User"),
                pid,
                ParseExecStart(Value("ExecStart")),
                Value("FragmentPath"),
                ParseUnixTimestamp(Value("ActiveEnterTimestamp")),
                memory,
                selfUnit != null && name == selfUnit);
        }

        /// <summary>
        /// Runs systemctl show with times in a form <see cref="ParseUnixTimestamp"/> reads exactly: --timestamp=unix
        /// from systemd 251, utc from 248, and before that the server's local time.
        /// </summary>
        internal static async Task<CommandResult> ShowWithTimesAsync(Func<IReadOnlyList<string>, Task<CommandResult>> systemctl, IReadOnlyList<string> arguments)
        {
            CommandResult? result = null;
            foreach (var format in new[] { "--timestamp=unix", "--timestamp=utc", null })
            {
                result = await systemctl(format == null ? ["show", .. arguments] : ["show", format, .. arguments]);
                // An older systemd says "Invalid value" or "unrecognized option" and prints nothing
                if (result.Succeeded || result.Output.Length > 0)
                    break;
            }
            return result!;
        }

        /// <summary>
        /// A time from systemctl show, in UTC: "@1766000000" from --timestamp=unix, or before systemd 248 the
        /// server's local time, such as "Sun 2026-12-20 03:00:00 UTC". Empty or n/a gives null.
        /// </summary>
        internal static DateTime? ParseUnixTimestamp(string value)
        {
            if (value is ['@', .. var unix])
                return long.TryParse(unix, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
                    ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
                    : null;
            var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3 || !DateTime.TryParseExact($"{parts[1]} {parts[2]}", "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                return null;
            return parts.Length > 3 && parts[3] == "UTC"
                ? DateTime.SpecifyKind(time, DateTimeKind.Utc)
                : DateTime.SpecifyKind(time, DateTimeKind.Local).ToUniversalTime();
        }

        /// <summary>
        /// ExecStart as systemctl show prints it: "{ path=/usr/sbin/nginx ; argv[]=/usr/sbin/nginx -g daemon on; ; ignore_errors=no ; ... }".
        /// Gives the argv part, or the path when there's none.
        /// </summary>
        internal static string ParseExecStart(string value)
        {
            var argv = value.IndexOf("argv[]=", StringComparison.Ordinal);
            if (argv >= 0)
            {
                var start = argv + 7;
                var end = value.IndexOf(" ; ignore_errors=", start, StringComparison.Ordinal);
                return (end < 0 ? value[start..] : value[start..end]).Trim();
            }
            var path = value.IndexOf("path=", StringComparison.Ordinal);
            if (path >= 0)
            {
                var start = path + 5;
                var end = value.IndexOf(" ;", start, StringComparison.Ordinal);
                return (end < 0 ? value[start..] : value[start..end]).Trim();
            }
            return value.Trim();
        }

        /// <summary>The unit in /proc/self/cgroup, such as "0::/system.slice/iigo-panel.service"</summary>
        static string? ReadSelfUnit()
        {
            try
            {
                return File.Exists("/proc/self/cgroup") ? ParseCgroupUnit(File.ReadAllText("/proc/self/cgroup")) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        internal static string? ParseCgroupUnit(string text)
        {
            foreach (var line in text.Split('\n'))
            {
                var path = line.Split(':', 3) is [_, _, var p] ? p : null;
                var unit = path?.Split('/').LastOrDefault(x => x.EndsWith(".service", StringComparison.Ordinal));
                // A user session's cgroup ends in a scope; only a system service counts
                if (unit != null && path!.StartsWith("/system.slice/", StringComparison.Ordinal))
                    return unit;
            }
            return null;
        }
    }

    /// <summary>systemd refused or failed. Output is what it printed.</summary>
    public sealed class SystemdException(string message, string? output = null) : Exception(message)
    {
        public string? Output { get; } = output;
    }
}
