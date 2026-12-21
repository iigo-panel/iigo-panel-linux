using IIGO.Api;
using IIGO.Linux.Server;
using IIGO.Services;
using Microsoft.AspNetCore.Mvc;

namespace IIGO.Linux.Api
{
    /// <summary>
    /// systemd services: view, start and restart, the same as the Windows edition's routes. Stopping, and changing
    /// whether a service starts at boot, are only on the Services page.
    /// </summary>
    /// <remarks>A service is named with or without ".service": nginx and nginx.service are the same.</remarks>
    [ApiArea(ApiScopes.Services)]
    [Route("api/services")]
    public class ServicesController(ILogger<ServicesController> logger, SystemdServices serviceManager) : ApiControllerBase(logger)
    {
        /// <summary>Lists services. Every word in <paramref name="search"/> has to match somewhere in the service, like the page's filter.</summary>
        [HttpGet]
        public async Task<ActionResult<List<ServiceDto>>> GetServices([FromQuery] string? search = null, CancellationToken cancellationToken = default)
        {
            if (!serviceManager.SystemdRunning)
                return ConflictProblem("systemd isn't running on this server");
            try
            {
                var terms = (search ?? "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var services = await serviceManager.ListAsync(cancellationToken);
                return services.Where(x => terms.All(x.SearchText.Contains)).Select(ServiceDto.From).ToList();
            }
            catch (Exception ex)
            {
                return Failed(ex, "loading services");
            }
        }

        [HttpGet("{name}")]
        public async Task<ActionResult<ServiceDto>> GetService(string name, CancellationToken cancellationToken)
        {
            var service = await serviceManager.GetAsync(name, cancellationToken);
            return service == null ? NotFound(name) : ServiceDto.From(service);
        }

        /// <summary>Starts the service. A running service is returned unchanged.</summary>
        [HttpPost("{name}/start"), ApiAccessLevel(ApiAccess.Operate)]
        public async Task<ActionResult<ServiceDto>> StartService(string name, CancellationToken cancellationToken)
        {
            var service = await serviceManager.GetAsync(name, cancellationToken);
            if (service == null)
                return NotFound(name);
            if (service.IsRunning)
                return ServiceDto.From(service);
            if (service.ManagedPage != null)
                return ConflictProblem($"The panel manages {service.ShortName}; use its own API instead");

            Logger.LogWarning("API key {KeyName} is starting service {ServiceName}", KeyName, service.Name);
            return await Run(service, "start", () => serviceManager.StartAsync(service, cancellationToken), cancellationToken);
        }

        /// <summary>Stops and starts the service. The panel's own service can't be restarted here.</summary>
        [HttpPost("{name}/restart"), ApiAccessLevel(ApiAccess.Operate)]
        public async Task<ActionResult<ServiceDto>> RestartService(string name, CancellationToken cancellationToken)
        {
            var service = await serviceManager.GetAsync(name, cancellationToken);
            if (service == null)
                return NotFound(name);
            if (service.IsSelf)
                return ConflictProblem("The panel's own service can't be restarted through the panel");
            if (service.ManagedPage != null)
                return ConflictProblem($"The panel manages {service.ShortName}; use its own API instead");

            Logger.LogWarning("API key {KeyName} is restarting service {ServiceName}", KeyName, service.Name);
            return await Run(service, "restart", () => serviceManager.RestartAsync(service, cancellationToken), cancellationToken);
        }

        async Task<ActionResult<ServiceDto>> Run(ServiceInfo service, string action, Func<Task> work, CancellationToken cancellationToken)
        {
            try
            {
                await work();
            }
            catch (SystemdException ex)
            {
                Logger.LogError("API error running {Action} on service {ServiceName}: {Error}", action, service.Name, ex.Output);
                return ConflictProblem($"Could not {action} {service.ShortName}: {ex.Output ?? ex.Message}");
            }
            catch (Exception ex)
            {
                return Failed(ex, $"running {action} on service {service.Name}");
            }

            var current = await serviceManager.GetAsync(service.Name, cancellationToken);
            return current == null ? NoContent() : ServiceDto.From(current);
        }

        ObjectResult NotFound(string name) => NotFoundProblem($"Service {name} was not found");

        /// <summary>
        /// The fields the Windows edition also has keep their names. Status is Running, Stopped, Failed, Starting,
        /// Stopping or Done (a one-shot service that ran). StartMode is systemd's unit file state, such as enabled.
        /// </summary>
        public record ServiceDto(
            string Name,
            string DisplayName,
            string Description,
            string Status,
            string StartMode,
            string Startup,
            string LogOnAs,
            string PathName,
            bool CanStop,
            bool IsSelf,
            string Unit,
            string ActiveState,
            string SubState,
            int? MainPid,
            long? MemoryBytes,
            DateTime? Since,
            bool ManagedByPanel)
        {
            public static ServiceDto From(ServiceInfo info) => new(
                info.ShortName,
                info.ShortName,
                info.Description,
                info.Status,
                info.UnitFileState,
                info.Startup,
                info.RunsAs,
                info.Command,
                !info.IsSelf && info.ManagedPage == null,
                info.IsSelf,
                info.Name,
                info.ActiveState,
                info.SubState,
                info.MainPid,
                info.MemoryBytes,
                info.IsRunning ? info.Since : null,
                info.ManagedPage != null);
        }
    }
}
