using System.Text.Json;
using System.Text.Json.Serialization;

namespace IIGO.Linux.Backends
{
    [JsonConverter(typeof(JsonStringEnumConverter<BackendKind>))]
    public enum BackendKind
    {
        /// <summary>A program the panel runs as a systemd service, such as a .NET, Node or Python app</summary>
        Systemd,

        /// <summary>A PHP-FPM pool with its own user and socket, the closest match to an IIS app pool</summary>
        PhpFpm,

        /// <summary>An app at an address that something else runs. Watched only.</summary>
        External,

        /// <summary>
        /// A systemd service that was already on the server, such as umbraco@shop.service. The panel starts, stops and
        /// watches it, but never writes its unit file.
        /// </summary>
        Service
    }

    /// <summary>
    /// The process behind a site's dynamic content. Replaces the Windows edition's app pools. The database is the
    /// source of truth: the unit or pool file is written from this.
    /// </summary>
    public class ManagedBackend
    {
        public int Id { get; set; }

        /// <summary>Lower-case letters, digits and hyphens. Names the files (iigo-backend-&lt;name&gt;.service), so it can't change.</summary>
        public string Name { get; set; } = "";

        public BackendKind Kind { get; set; }

        /// <summary>Should be running, and start with the server</summary>
        public bool Enabled { get; set; } = true;

        public BackendSettings Settings { get; set; } = new();

        public DateTime Created { get; set; }

        public DateTime Updated { get; set; }

        /// <summary>The systemd unit: iigo-backend-&lt;name&gt;.service, or an adopted service's own unit</summary>
        public string UnitName => Kind == BackendKind.Service ? Settings.Unit ?? "" : $"iigo-backend-{Name}.service";

        /// <summary>Run by systemd, whether or not the panel wrote the unit</summary>
        public bool IsSystemdUnit => Kind is BackendKind.Systemd or BackendKind.Service;

        /// <summary>The PHP-FPM pool's name and file stem: iigo-&lt;name&gt;</summary>
        public string PoolName => $"iigo-{Name}";
    }

    [JsonConverter(typeof(JsonStringEnumConverter<RestartPolicy>))]
    public enum RestartPolicy
    {
        /// <summary>systemd's Restart=no</summary>
        Never,

        /// <summary>Restart=on-failure: after a crash or a non-zero exit</summary>
        OnFailure,

        /// <summary>Restart=always: also after a clean exit</summary>
        Always
    }

    [JsonConverter(typeof(JsonStringEnumConverter<PhpProcessManager>))]
    public enum PhpProcessManager
    {
        Dynamic,
        OnDemand,
        Static
    }

    public class EnvironmentVariable
    {
        public string Name { get; set; } = "";

        public string Value { get; set; } = "";

        public EnvironmentVariable Copy() => (EnvironmentVariable)MemberwiseClone();
    }

    /// <summary>Everything about a backend except its name, kind and state. Stored as one JSON column.</summary>
    public class BackendSettings
    {
        // ---- systemd ----

        /// <summary>The program and its arguments, starting with the program's full path</summary>
        public string? Command { get; set; }

        public string? WorkingDirectory { get; set; }

        /// <summary>The account the program or pool runs as, like an app pool identity. Must exist.</summary>
        public string User { get; set; } = "www-data";

        /// <summary>Blank: the user's own group</summary>
        public string? Group { get; set; }

        /// <summary>
        /// Written to a file only root can read, not to the unit file, which every account can read
        /// </summary>
        public List<EnvironmentVariable> Environment { get; set; } = [];

        public RestartPolicy Restart { get; set; } = RestartPolicy.OnFailure;

        public int RestartDelaySeconds { get; set; } = 5;

        /// <summary>systemd's MemoryMax, like an app pool's private memory limit. 0: no limit.</summary>
        public int MemoryLimitMb { get; set; }

        /// <summary>systemd's CPUQuota. 100 is one whole core. 0: no limit.</summary>
        public int CpuQuotaPercent { get; set; }

        /// <summary>NoNewPrivileges, PrivateTmp and a read-only /usr, /boot and /etc</summary>
        public bool Sandbox { get; set; } = true;

        // ---- Service ----

        /// <summary>The adopted unit, such as umbraco@shop.service. Can't change.</summary>
        public string? Unit { get; set; }

        // ---- systemd, External and Service ----

        /// <summary>Where the app answers, such as http://127.0.0.1:5000. Sites proxy to it; the monitor checks External ones.</summary>
        public string? Address { get; set; }

        // ---- PHP-FPM ----

        /// <summary>Such as 8.3. One of the versions under /etc/php.</summary>
        public string? PhpVersion { get; set; }

        public PhpProcessManager ProcessManager { get; set; } = PhpProcessManager.Dynamic;

        /// <summary>pm.max_children: the most PHP processes at once</summary>
        public int MaxChildren { get; set; } = 5;

        /// <summary>pm.max_requests: each process is replaced after this many requests, like app pool recycling. 0: never.</summary>
        public int MaxRequests { get; set; } = 500;

        public BackendSettings Clone() =>
            JsonSerializer.Deserialize<BackendSettings>(JsonSerializer.Serialize(this, BackendJson.Options), BackendJson.Options)!;
    }

    /// <summary>Something the backend monitor did or saw</summary>
    public class BackendEvent
    {
        public int Id { get; set; }

        public string BackendName { get; set; } = "";

        /// <summary>Started, Restarted or Unreachable</summary>
        public string Kind { get; set; } = "";

        public string Details { get; set; } = "";

        /// <summary>UTC</summary>
        public DateTime Time { get; set; }
    }

    internal static class BackendJson
    {
        public static readonly JsonSerializerOptions Options = new()
        {
            Converters = { new JsonStringEnumConverter() },
        };
    }
}
