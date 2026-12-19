using IIGO.Api;
using IIGO.Linux.Backends;
using IIGO.Linux.Sites;
using IIGO.Services;
using IIGO.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IIGO.Linux.Api
{
    /// <summary>The backend monitor, the Linux edition's take on the app pool monitor</summary>
    [Route("api/monitors/backend")]
    public class BackendMonitorController(
        ILogger<BackendMonitorController> logger,
        BackendMonitorService monitor,
        IDbContextFactory<SitesDbContext> contexts,
        ConfigurationService configService,
        SecretProtector secrets,
        IEnumerable<IMessengerService> messengers) : MonitorsControllerBase(logger, configService, secrets, messengers)
    {
        /// <summary>Monitor status and each backend's state at the last check</summary>
        [HttpGet]
        public ActionResult<BackendMonitorStatusDto> GetBackendMonitor()
        {
            var status = Status(monitor, BackendMonitorService.Settings);
            return new BackendMonitorStatusDto(status.Enabled, status.IsRunning, status.LastRun, status.LastAttempt, status.LastError,
                monitor.LastStatus.ToDictionary(x => x.Key, x => x.Value.State));
        }

        /// <summary>Starts, restarts and outages logged in the last <paramref name="days"/> days, newest first</summary>
        [HttpGet("events")]
        public async Task<ActionResult<List<BackendEventDto>>> GetBackendEvents([FromQuery] int days = DefaultDays, CancellationToken cancellationToken = default)
        {
            days = Math.Clamp(days, 1, MaxDays);
            var since = DateTime.UtcNow.AddDays(-days);
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            var events = await db.BackendEvents.AsNoTracking().Where(x => x.Time > since).OrderByDescending(x => x.Time).ToListAsync(cancellationToken);
            return events.Select(x => new BackendEventDto(Utc(x.Time), x.BackendName, x.Kind, x.Details)).ToList();
        }

        [HttpGet("settings")]
        public ActionResult<MonitorSettingsDto> GetBackendSettings() =>
            GetSettings(BackendMonitorService.Settings, NotificationFeature.BackendMonitor);

        [HttpPut("settings")]
        public ActionResult<MonitorSettingsDto> UpdateBackendSettings([FromBody] UpdateMonitorSettingsRequest request) =>
            UpdateSettings("Backend", BackendMonitorService.Settings, NotificationFeature.BackendMonitor, request);

        // Times are UTC. States maps each backend's name to its state at the last check.
        public record BackendMonitorStatusDto(bool Enabled, bool IsRunning, DateTime? LastRun, DateTime? LastAttempt, string? LastError, Dictionary<string, string> States);

        // Kind is Started, Restarted or Unreachable
        public record BackendEventDto(DateTime Time, string BackendName, string Kind, string Details);
    }
}
