using IIGO.Data;
using IIGO.Linux.Services;
using IIGO.Linux.Sites;
using IIGO.Models;
using IIGO.Services;
using Microsoft.EntityFrameworkCore;

namespace IIGO.Linux.Backends
{
    /// <summary>
    /// The Linux take on the App Pool monitor. Starts backends that should be running but aren't, records each start
    /// and each restart systemd made after a crash, and notifies once a backend has done that too often. External
    /// backends are only checked for an answer.
    /// </summary>
    public class BackendMonitorService(IServiceScopeFactory scopeFactory, ILogger<BackendMonitorService> logger) : MonitorServiceBase(scopeFactory, logger)
    {
        public static readonly IReadOnlyList<MonitorSetting> Settings =
        [
            new("BackendMonitorEnabled", "Monitoring enabled", MonitorSettingType.Toggle, "true"),
            new("BackendMonitorInterval", "Check interval (minutes)", MonitorSettingType.Number, "2"),
            new("BackendMonitorExclusions", "Excluded backends", MonitorSettingType.Text, "", "Comma-separated. Backends whose name contains any of these are never started."),
            new("BackendNotificationThreshold", "Notification threshold", MonitorSettingType.NumberPair, "5,30", "Notifies on every start or restart once a backend reaches this many in the window.", PartLabels: ["starts within", "days"]),
            new("BackendNotificationEmail", "Notification recipients", MonitorSettingType.EmailList, "admin@example.com", "Comma-separated email addresses, used by email notification methods."),
            new("BackendHistoryLength", "Keep history (days)", MonitorSettingType.Number, "365")
        ];

        protected override string EnabledSetting => "BackendMonitorEnabled";
        protected override string IntervalSetting => "BackendMonitorInterval";
        protected override int DefaultIntervalMinutes => 2;

        // systemd's restart count per unit at the last check, to see crashes it recovered from on its own
        readonly Dictionary<string, int> _restarts = [];
        // After the first check, a backend seen for the first time is new, so all of its restarts count
        bool _baselined;
        // External backends that didn't answer at the last check, so each outage is recorded once
        readonly HashSet<string> _unreachable = [];

        /// <summary>Each backend's state at the last check</summary>
        public IReadOnlyDictionary<string, BackendStatus> LastStatus { get; private set; } = new Dictionary<string, BackendStatus>();

        /// <summary>Runs one check now, for tests</summary>
        internal Task CheckAsync(IServiceProvider services, ApplicationDbContext context, CancellationToken ct) => RunCheckAsync(services, context, ct);

        protected override async Task RunCheckAsync(IServiceProvider services, ApplicationDbContext context, CancellationToken ct)
        {
            var backends = services.GetRequiredService<BackendService>();
            var commands = services.GetRequiredService<ICommandRunner>();
            // Without systemd the monitor can't start anything, only watch
            var canStart = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<BackendOptions>>().Value.SystemdRunning;
            await using var db = await services.GetRequiredService<IDbContextFactory<SitesDbContext>>().CreateDbContextAsync(ct);

            var exclusions = GetSetting(context, "BackendMonitorExclusions").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var (threshold, days) = ParseThreshold(GetSetting(context, "BackendNotificationThreshold", "5,30"));
            var now = DateTime.UtcNow;
            var notify = new List<string>();
            var statuses = new Dictionary<string, BackendStatus>();

            foreach (var backend in await backends.ListAsync(ct))
            {
                ct.ThrowIfCancellationRequested();
                var status = await backends.GetStatusAsync(backend, ct);
                statuses[backend.Name] = status;

                // Stopped on purpose, or left alone by the admin
                if (!backend.Enabled || exclusions.Any(x => backend.Name.Contains(x, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var events = new List<BackendEvent>();
                switch (backend.Kind)
                {
                    case BackendKind.Systemd:
                    case BackendKind.Service:
                        var before = _restarts.TryGetValue(backend.Name, out var last) ? last : _baselined ? 0 : status.Restarts;
                        // A start that isn't one of systemd's own restarts sets its count back to 0
                        var restarts = status.Restarts >= before ? status.Restarts - before : status.Restarts;
                        if (restarts > 0)
                            events.Add(Event(backend, "Restarted", $"systemd restarted it {Times(restarts)} after it exited.", now));
                        _restarts[backend.Name] = status.Restarts;

                        if (canStart && status.State is "Failed" or "Stopped")
                        {
                            var started = await commands.RunAsync("systemctl", ["start", backend.UnitName], TimeSpan.FromSeconds(60), ct);
                            if (started.Succeeded)
                                _restarts[backend.Name] = 0;
                            events.Add(Event(backend, "Started", started.Succeeded ? "Started by the monitor." : $"The monitor couldn't start it: {Trim(started.Error)}", now));
                            logger.LogWarning("Started stopped backend {Backend}", backend.Name);
                        }
                        break;

                    case BackendKind.PhpFpm:
                        if (canStart && status.State == "Failed")
                        {
                            var service = BackendService.PhpService(backend.Settings.PhpVersion!);
                            var started = await commands.RunAsync("systemctl", ["start", service], TimeSpan.FromSeconds(60), ct);
                            events.Add(Event(backend, "Started", started.Succeeded ? $"Started {service}." : $"The monitor couldn't start {service}: {Trim(started.Error)}", now));
                            logger.LogWarning("Started {Service} for backend {Backend}", service, backend.Name);
                        }
                        break;

                    case BackendKind.External:
                        if (status.State == "Unreachable" && _unreachable.Add(backend.Name))
                            events.Add(Event(backend, "Unreachable", status.Detail ?? "No answer.", now));
                        else if (status.State == "Reachable")
                            _unreachable.Remove(backend.Name);
                        break;
                }

                if (events.Count == 0)
                    continue;

                db.BackendEvents.AddRange(events);
                await db.SaveChangesAsync(ct);

                var since = now.AddDays(-days);
                var count = await db.BackendEvents.CountAsync(x => x.BackendName == backend.Name && x.Time > since && x.Kind != "Unreachable", ct);
                if (backend.Kind == BackendKind.External || count >= threshold)
                    notify.AddRange(events.Select(x => backend.Kind == BackendKind.External
                        ? $"{backend.Name}: {x.Details}"
                        : $"{backend.Name}: {x.Details} ({count} starts and restarts in the last {days} days)"));
            }

            LastStatus = statuses;
            _baselined = true;

            if (notify.Count > 0)
            {
                await SendNotificationAsync(services, context, NotificationFeature.BackendMonitor, "BackendNotificationEmail", "Backend Notification",
                    "The following backends needed attention:\n\n" + string.Join("\n", notify), ct);
            }

            var cutoff = now.AddDays(-GetIntSetting(context, "BackendHistoryLength", 365));
            await db.BackendEvents.Where(x => x.Time < cutoff).ExecuteDeleteAsync(ct);
        }

        static BackendEvent Event(ManagedBackend backend, string kind, string details, DateTime now) =>
            new() { BackendName = backend.Name, Kind = kind, Details = details.Length > 500 ? details[..500] : details, Time = now };

        static string Times(int count) => count == 1 ? "once" : $"{count} times";

        static string Trim(string text) => text.Trim().Split('\n').FirstOrDefault() ?? "";

        // "starts,days", such as "5,30": notifies from the 5th start within 30 days
        static (int Threshold, int Days) ParseThreshold(string value)
        {
            var parts = value.Split(',', StringSplitOptions.TrimEntries);
            var threshold = parts.Length > 0 && int.TryParse(parts[0], out var t) && t > 0 ? t : 5;
            var days = parts.Length > 1 && int.TryParse(parts[1], out var d) && d > 0 ? d : 30;
            return (threshold, days);
        }
    }
}
