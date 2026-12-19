using System.Text.Json;
using System.Text.Json.Serialization;

namespace IIGO.Linux.Sites
{
    /// <summary>
    /// A site the panel manages. The database is the source of truth: the web server's file for the site is written
    /// from this, never read back.
    /// </summary>
    public class ManagedSite
    {
        public int Id { get; set; }

        /// <summary>Shown in the panel and in the site file's header. Unique.</summary>
        public string Name { get; set; } = "";

        /// <summary>A stopped site has no active file, so the web server doesn't serve it</summary>
        public bool Enabled { get; set; } = true;

        public SiteSettings Settings { get; set; } = new();

        public DateTime Created { get; set; }

        public DateTime Updated { get; set; }

        /// <summary>The file name the drivers use: iigo-&lt;id&gt;</summary>
        public string FileStem => $"iigo-{Id}";

        public string State => Enabled ? "Started" : "Stopped";
    }

    [JsonConverter(typeof(JsonStringEnumConverter<SiteContentKind>))]
    public enum SiteContentKind
    {
        /// <summary>Files from a folder</summary>
        Static,

        /// <summary>Requests passed to an app at an address, such as http://127.0.0.1:5000</summary>
        Proxy,

        /// <summary>Files from a folder, with .php files run by a PHP-FPM backend</summary>
        Php
    }

    /// <summary>Everything about a site except its name and state. Stored as one JSON column.</summary>
    public class SiteSettings
    {
        public SiteContentKind ContentKind { get; set; } = SiteContentKind.Static;

        /// <summary>The folder served when ContentKind is Static or Php</summary>
        public string? RootPath { get; set; }

        /// <summary>The PHP-FPM backend's name when ContentKind is Php</summary>
        public string? Backend { get; set; }

        /// <summary>The app's address when ContentKind is Proxy</summary>
        public string? Upstream { get; set; }

        public List<SiteBinding> Bindings { get; set; } = [];

        /// <summary>Paths served from another folder or app, like IIS virtual directories and applications</summary>
        public List<SiteLocation> Locations { get; set; } = [];

        public IpRestriction IpRestriction { get; set; } = new();

        public HstsOptions Hsts { get; set; } = new();

        public SiteLimits Limits { get; set; } = new();

        /// <summary>Per-site access and error logs</summary>
        public bool Logging { get; set; } = true;

        public SiteSettings Clone() =>
            JsonSerializer.Deserialize<SiteSettings>(JsonSerializer.Serialize(this, SiteJson.Options), SiteJson.Options)!;
    }

    [JsonConverter(typeof(JsonStringEnumConverter<CertificateSource>))]
    public enum CertificateSource
    {
        /// <summary>Caddy gets and renews the certificate itself. On nginx this comes with certbot support.</summary>
        Automatic,

        /// <summary>PEM files on the server, such as Let's Encrypt's fullchain.pem and privkey.pem</summary>
        Files
    }

    public class SiteBinding
    {
        /// <summary>http or https</summary>
        public string Protocol { get; set; } = "http";

        /// <summary>* for every address, or one IPv4 or IPv6 address</summary>
        public string Address { get; set; } = "*";

        public int Port { get; set; } = 80;

        /// <summary>Blank answers any host name on this address and port</summary>
        public string HostName { get; set; } = "";

        public CertificateSource Certificate { get; set; } = CertificateSource.Automatic;

        public string? CertificatePath { get; set; }

        public string? KeyPath { get; set; }

        [JsonIgnore]
        public bool IsHttps => Protocol == "https";

        /// <summary>"address:port:host", the same form IIS uses, so API clients can match bindings on both editions</summary>
        [JsonIgnore]
        public string BindingInformation => $"{Address}:{Port}:{HostName}";

        /// <summary>The same binding, ignoring the certificate</summary>
        public bool SameEndpoint(SiteBinding other) =>
            Protocol == other.Protocol && Address == other.Address && Port == other.Port
            && string.Equals(HostName, other.HostName, StringComparison.OrdinalIgnoreCase);

        public SiteBinding Copy() => (SiteBinding)MemberwiseClone();
    }

    [JsonConverter(typeof(JsonStringEnumConverter<LocationKind>))]
    public enum LocationKind
    {
        /// <summary>Files from another folder, like an IIS virtual directory</summary>
        Directory,

        /// <summary>Requests passed to an app, like an IIS application with its own pool</summary>
        Proxy
    }

    public class SiteLocation
    {
        /// <summary>From the site root, such as /images or /api</summary>
        public string Path { get; set; } = "";

        public LocationKind Kind { get; set; } = LocationKind.Directory;

        /// <summary>A folder for Directory, an address such as http://127.0.0.1:5001 for Proxy</summary>
        public string Target { get; set; } = "";

        /// <summary>For Proxy: the app gets /orders instead of /api/orders</summary>
        public bool StripPrefix { get; set; } = true;

        public SiteLocation Copy() => (SiteLocation)MemberwiseClone();
    }

    [JsonConverter(typeof(JsonStringEnumConverter<IpRestrictionMode>))]
    public enum IpRestrictionMode
    {
        Off,

        /// <summary>Only the listed addresses can reach the site</summary>
        AllowListed,

        /// <summary>Everyone except the listed addresses can reach the site</summary>
        BlockListed
    }

    public class IpRestriction
    {
        public IpRestrictionMode Mode { get; set; } = IpRestrictionMode.Off;

        /// <summary>Addresses or CIDR ranges, such as 203.0.113.7 or 10.0.0.0/8</summary>
        public List<string> Addresses { get; set; } = [];
    }

    /// <summary>The same fields as the Windows edition's HSTS settings</summary>
    public class HstsOptions
    {
        public const long PreloadMinimumMaxAge = 31536000;

        public bool Enabled { get; set; }

        /// <summary>Seconds</summary>
        public long MaxAge { get; set; } = PreloadMinimumMaxAge;

        public bool IncludeSubDomains { get; set; }

        public bool Preload { get; set; }

        /// <summary>Sends http requests to the site's https address</summary>
        public bool RedirectHttpToHttps { get; set; }
    }

    public class SiteLimits
    {
        /// <summary>The largest request body, such as an upload. 0 keeps the web server's default (nginx: 1 MB, Caddy: no limit).</summary>
        public int MaxBodySizeMb { get; set; }

        /// <summary>How long to wait for a proxied app to answer. 0 keeps the default (60 seconds on nginx).</summary>
        public int ProxyTimeoutSeconds { get; set; }
    }

    internal static class SiteJson
    {
        public static readonly JsonSerializerOptions Options = new()
        {
            Converters = { new JsonStringEnumConverter() },
        };
    }
}
