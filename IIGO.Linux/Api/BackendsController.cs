using IIGO.Api;
using IIGO.Linux.Backends;
using IIGO.Linux.Sites;
using IIGO.Services;
using Microsoft.AspNetCore.Mvc;
using System.ComponentModel.DataAnnotations;

namespace IIGO.Linux.Api
{
    /// <summary>
    /// Site backends: programs run as systemd services, PHP-FPM pools, external apps the monitor watches, and services
    /// that were already on the server.
    /// They take the place of the Windows edition's app pools, so start, stop and recycle work the same way.
    /// Environment variable values are never returned, since they often hold passwords.
    /// </summary>
    [ApiArea(ApiScopes.Backends)]
    [Route("api/backends")]
    public class BackendsController(ILogger<BackendsController> logger, BackendService backends, SiteService sites) : ApiControllerBase(logger)
    {
        [HttpGet]
        public async Task<ActionResult<List<BackendInfo>>> GetBackends(CancellationToken cancellationToken)
        {
            var list = await backends.ListAsync(cancellationToken);
            var allSites = await sites.ListAsync(cancellationToken);
            var statuses = await Task.WhenAll(list.Select(x => backends.GetStatusAsync(x, cancellationToken)));
            return list.Select((x, i) => BackendInfo.From(x, statuses[i], BackendService.UsedBy(x, allSites))).ToList();
        }

        [HttpGet("{id:int}")]
        public async Task<ActionResult<BackendDetail>> GetBackend(int id, CancellationToken cancellationToken)
        {
            var backend = await backends.GetAsync(id, cancellationToken);
            if (backend == null)
                return NotFoundProblem($"Backend {id} was not found");
            var status = await backends.GetStatusAsync(backend, cancellationToken);
            return BackendDetail.From(backend, status, BackendService.UsedBy(backend, await sites.ListAsync(cancellationToken)));
        }

        /// <summary>The last lines the backend wrote to the journal</summary>
        [HttpGet("{id:int}/log")]
        [Produces("text/plain")]
        public async Task<IActionResult> GetLog(int id, [FromQuery] int lines = 100, CancellationToken cancellationToken = default)
        {
            var backend = await backends.GetAsync(id, cancellationToken);
            if (backend == null)
                return NotFoundProblem($"Backend {id} was not found");
            return Content(await backends.GetLogAsync(backend, Math.Clamp(lines, 1, 1000), cancellationToken), "text/plain");
        }

        /// <summary>
        /// Adds a backend. Without a full-access key it may only run as an account the panel made for a site: a
        /// backend runs any program as its account, so root or another privileged account would hand over the server.
        /// </summary>
        [HttpPost]
        public async Task<ActionResult<BackendDetail>> CreateBackend([FromBody] CreateBackendRequest request, CancellationToken cancellationToken)
        {
            if (!Enum.TryParse<BackendKind>(request.Kind, ignoreCase: true, out var kind))
                return Invalid("Kind", "Kind is Systemd, PhpFpm, External or Service.");

            var draft = new ManagedBackend { Name = request.Name, Kind = kind, Enabled = request.Enabled, Settings = new BackendSettings() };
            if (request.Settings != null && Apply(request.Settings, draft.Settings, previous: null) is { } problem)
                return problem;
            draft.Settings.Unit = request.Settings?.Unit;

            var result = await backends.CreateAsync(draft, cancellationToken, limited: !await ApiCaller.HasFullAccessAsync(HttpContext));
            if (!result.Succeeded)
                return FromFailure(result);
            Logger.LogWarning("API key {KeyName} created backend {Backend} ({BackendId})", KeyName, result.Backend!.Name, result.Backend.Id);
            var status = await backends.GetStatusAsync(result.Backend, cancellationToken);
            return CreatedAtAction(nameof(GetBackend), new { id = result.Backend.Id }, BackendDetail.From(result.Backend, status, [], result.Error));
        }

        /// <summary>Changes settings. Fields left out keep their values. An environment variable sent without a value keeps its value. The account rule for adding a backend applies here too.</summary>
        [HttpPut("{id:int}")]
        public async Task<ActionResult<BackendDetail>> UpdateBackend(int id, [FromBody] BackendSettingsRequest request, CancellationToken cancellationToken)
        {
            var backend = await backends.GetAsync(id, cancellationToken);
            if (backend == null)
                return NotFoundProblem($"Backend {id} was not found");
            var settings = backend.Settings.Clone();
            if (Apply(request, settings, backend.Settings) is { } problem)
                return problem;

            var result = await backends.UpdateAsync(id, x => x.Settings = settings, cancellationToken, limited: !await ApiCaller.HasFullAccessAsync(HttpContext));
            if (!result.Succeeded)
                return FromFailure(result);
            Logger.LogInformation("API key {KeyName} changed backend {Backend} ({BackendId})", KeyName, result.Backend!.Name, id);
            var status = await backends.GetStatusAsync(result.Backend, cancellationToken);
            return BackendDetail.From(result.Backend, status, BackendService.UsedBy(result.Backend, await sites.ListAsync(cancellationToken)), result.Error);
        }

        /// <summary>Removes the backend and its files. An adopted service (kind Service) is only released: it keeps running.</summary>
        [HttpDelete("{id:int}")]
        public async Task<IActionResult> DeleteBackend(int id, CancellationToken cancellationToken)
        {
            var result = await backends.DeleteAsync(id, cancellationToken);
            if (!result.Succeeded)
                return FromFailure(result);
            Logger.LogWarning("API key {KeyName} deleted backend {Backend} ({BackendId})", KeyName, result.Backend?.Name, id);
            return NoContent();
        }

        [HttpPost("{id:int}/start"), ApiAccessLevel(ApiAccess.Operate)]
        public Task<IActionResult> StartBackend(int id, CancellationToken cancellationToken) =>
            Run(id, "started", () => backends.SetEnabledAsync(id, true, cancellationToken));

        [HttpPost("{id:int}/stop"), ApiAccessLevel(ApiAccess.Operate)]
        public Task<IActionResult> StopBackend(int id, CancellationToken cancellationToken) =>
            Run(id, "stopped", () => backends.SetEnabledAsync(id, false, cancellationToken));

        /// <summary>Restarts a program, or recycles a PHP-FPM pool's processes</summary>
        [HttpPost("{id:int}/restart"), ApiAccessLevel(ApiAccess.Operate)]
        public Task<IActionResult> RestartBackend(int id, CancellationToken cancellationToken) =>
            Run(id, "restarted", () => backends.RestartAsync(id, cancellationToken));

        /// <summary>The Windows edition's word for a restart, for clients written against app pools</summary>
        [HttpPost("{id:int}/recycle"), ApiAccessLevel(ApiAccess.Operate)]
        public Task<IActionResult> RecycleBackend(int id, CancellationToken cancellationToken) =>
            Run(id, "recycled", () => backends.RestartAsync(id, cancellationToken));

        async Task<IActionResult> Run(int id, string action, Func<Task<BackendResult>> change)
        {
            var result = await change();
            if (!result.Succeeded || result.Error != null)
                return FromFailure(result);
            Logger.LogInformation("API key {KeyName} {Action} backend {Backend} ({BackendId})", KeyName, action, result.Backend?.Name, id);
            return NoContent();
        }

        // Copies the fields that were sent. Returns a problem when one can't be read.
        ActionResult? Apply(BackendSettingsRequest request, BackendSettings settings, BackendSettings? previous)
        {
            if (request.Command != null) settings.Command = request.Command;
            if (request.WorkingDirectory != null) settings.WorkingDirectory = request.WorkingDirectory == "" ? null : request.WorkingDirectory;
            if (request.User != null) settings.User = request.User;
            if (request.Group != null) settings.Group = request.Group == "" ? null : request.Group;
            if (request.Address != null) settings.Address = request.Address == "" ? null : request.Address;
            if (request.RestartDelaySeconds is int delay) settings.RestartDelaySeconds = delay;
            if (request.MemoryLimitMb is int memory) settings.MemoryLimitMb = memory;
            if (request.CpuQuotaPercent is int cpu) settings.CpuQuotaPercent = cpu;
            if (request.Sandbox is bool sandbox) settings.Sandbox = sandbox;
            if (request.PhpVersion != null) settings.PhpVersion = request.PhpVersion;
            if (request.MaxChildren is int children) settings.MaxChildren = children;
            if (request.MaxRequests is int requests) settings.MaxRequests = requests;

            if (request.Restart != null)
            {
                if (!Enum.TryParse<RestartPolicy>(request.Restart, ignoreCase: true, out var restart))
                    return Invalid("Restart", "Restart is OnFailure, Always or Never.");
                settings.Restart = restart;
            }
            if (request.ProcessManager != null)
            {
                if (!Enum.TryParse<PhpProcessManager>(request.ProcessManager, ignoreCase: true, out var pm))
                    return Invalid("ProcessManager", "ProcessManager is Dynamic, OnDemand or Static.");
                settings.ProcessManager = pm;
            }
            if (request.Environment != null)
            {
                var variables = new List<EnvironmentVariable>();
                foreach (var variable in request.Environment)
                {
                    var value = variable.Value ?? previous?.Environment.FirstOrDefault(x => x.Name == variable.Name)?.Value;
                    if (value == null)
                        return Invalid("Environment", $"{variable.Name} needs a value.");
                    variables.Add(new EnvironmentVariable { Name = variable.Name, Value = value });
                }
                settings.Environment = variables;
            }
            return null;
        }

        ActionResult Invalid(string key, string message)
        {
            ModelState.AddModelError(key, message);
            return ValidationProblem(ModelState);
        }

        ActionResult FromFailure(BackendResult result)
        {
            if (result.Errors is { Count: > 0 } errors)
            {
                foreach (var (key, message) in errors)
                    ModelState.AddModelError(key, message);
                return ValidationProblem(ModelState);
            }
            if (result.Error?.EndsWith("was not found.", StringComparison.Ordinal) == true)
                return NotFoundProblem(result.Error.TrimEnd('.'));

            var problem = Problem(statusCode: StatusCodes.Status422UnprocessableEntity, detail: result.Error);
            if (result.Output != null && problem.Value is ProblemDetails details)
                details.Extensions["output"] = result.Output;
            return problem;
        }

        public sealed record BackendStatusDto(string State, string? Detail, int? MainPid, int Restarts, DateTime? Since, long? MemoryBytes)
        {
            public static BackendStatusDto From(BackendStatus status) =>
                new(status.State, status.Detail, status.MainPid, status.Restarts, status.Since, status.MemoryBytes);
        }

        // Kind is Systemd, PhpFpm, External or Service
        public sealed record BackendInfo(int Id, string Name, string Kind, bool Enabled, BackendStatusDto Status, List<string> UsedBy)
        {
            public static BackendInfo From(ManagedBackend backend, BackendStatus status, List<string> usedBy) =>
                new(backend.Id, backend.Name, backend.Kind.ToString(), backend.Enabled, BackendStatusDto.From(status), usedBy);
        }

        /// <summary>Warning is set when a change was saved but the program didn't start</summary>
        public sealed record BackendDetail(
            int Id,
            string Name,
            string Kind,
            bool Enabled,
            BackendStatusDto Status,
            List<string> UsedBy,
            string? UnitName,
            string? Command,
            string? WorkingDirectory,
            string? User,
            string? Group,
            string? Address,
            List<string> EnvironmentNames,
            string Restart,
            int RestartDelaySeconds,
            int MemoryLimitMb,
            int CpuQuotaPercent,
            bool Sandbox,
            string? PhpVersion,
            string ProcessManager,
            int MaxChildren,
            int MaxRequests,
            DateTime Created,
            DateTime Updated,
            string? Warning)
        {
            public static BackendDetail From(ManagedBackend b, BackendStatus status, List<string> usedBy, string? warning = null)
            {
                var s = b.Settings;
                return new(b.Id, b.Name, b.Kind.ToString(), b.Enabled, BackendStatusDto.From(status), usedBy,
                    b.IsSystemdUnit ? b.UnitName : null,
                    s.Command, s.WorkingDirectory, b.Kind is BackendKind.External or BackendKind.Service ? null : s.User, s.Group, s.Address,
                    [.. s.Environment.Select(x => x.Name)],
                    s.Restart.ToString(), s.RestartDelaySeconds, s.MemoryLimitMb, s.CpuQuotaPercent, s.Sandbox,
                    s.PhpVersion, s.ProcessManager.ToString(), s.MaxChildren, s.MaxRequests,
                    DateTime.SpecifyKind(b.Created, DateTimeKind.Utc), DateTime.SpecifyKind(b.Updated, DateTimeKind.Utc), warning);
            }
        }

        public class EnvironmentVariableRequest
        {
            [Required]
            public string Name { get; set; } = "";

            // Leave out on a change to keep the current value
            public string? Value { get; set; }
        }

        public class BackendSettingsRequest
        {
            public string? Command { get; set; }

            // For kind Service: the systemd service to adopt, such as umbraco@shop.service. Can't be changed later.
            public string? Unit { get; set; }

            public string? WorkingDirectory { get; set; }
            public string? User { get; set; }
            public string? Group { get; set; }
            public string? Address { get; set; }

            // Replaces the whole list when sent
            public List<EnvironmentVariableRequest>? Environment { get; set; }

            // OnFailure, Always or Never
            public string? Restart { get; set; }
            public int? RestartDelaySeconds { get; set; }
            public int? MemoryLimitMb { get; set; }
            public int? CpuQuotaPercent { get; set; }
            public bool? Sandbox { get; set; }
            public string? PhpVersion { get; set; }

            // Dynamic, OnDemand or Static
            public string? ProcessManager { get; set; }
            public int? MaxChildren { get; set; }
            public int? MaxRequests { get; set; }
        }

        public class CreateBackendRequest
        {
            [Required]
            public string Name { get; set; } = "";

            // Systemd, PhpFpm, External or Service
            [Required]
            public string Kind { get; set; } = "";

            public bool Enabled { get; set; } = true;

            public BackendSettingsRequest? Settings { get; set; }
        }
    }
}
