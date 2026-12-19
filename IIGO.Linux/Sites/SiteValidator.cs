using System.Net;
using System.Text.RegularExpressions;

namespace IIGO.Linux.Sites
{
    /// <summary>
    /// Checks a site before it's written. Every value that ends up in a web server file is checked here against a
    /// narrow pattern, so a value can't add directives; the renderers check again before writing.
    /// </summary>
    public static partial class SiteValidator
    {
        public const int MaxNameLength = 100;
        public const int MaxBodySizeMb = 10240;
        public const int MaxProxyTimeoutSeconds = 3600;

        /// <summary>
        /// Host names, with an optional leading wildcard label. Lower-case letters only, since both servers compare
        /// host names without case.
        /// </summary>
        [GeneratedRegex(@"^(\*\.)?([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)*[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$")]
        public static partial Regex HostNamePattern();

        /// <summary>Absolute paths of letters, digits and . _ - @ + ~ only, without .. segments or spaces</summary>
        [GeneratedRegex(@"^/([A-Za-z0-9._@+~-]+/?)*$")]
        public static partial Regex SafePathPattern();

        /// <summary>Paths in a URL, such as /images or /api/v1</summary>
        [GeneratedRegex(@"^(/[A-Za-z0-9._~-]+)+$")]
        public static partial Regex UrlPathPattern();

        public static string NormalizeHostName(string? host) => (host ?? "").Trim().TrimEnd('.').ToLowerInvariant();

        public static bool IsSafePath(string? path) =>
            path != null && SafePathPattern().IsMatch(path) && !path.Split('/').Any(x => x is ".." or ".");

        /// <summary>* or a single IPv4 or IPv6 address, in its normal form</summary>
        public static bool TryNormalizeAddress(string? value, out string address)
        {
            address = (value ?? "").Trim();
            if (address is "" or "*" or "0.0.0.0")
            {
                address = "*";
                return true;
            }
            if (!IPAddress.TryParse(address.Trim('[', ']'), out var ip))
                return false;
            address = ip.ToString();
            return true;
        }

        /// <summary>An address or a CIDR range, in its normal form</summary>
        public static bool TryNormalizeIpRule(string? value, out string rule)
        {
            rule = (value ?? "").Trim();
            if (rule.Contains('/'))
            {
                // .NET accepts 10.0.0.1/8 as 10.0.0.0/8; refuse it rather than quietly widen the rule
                if (!IPNetwork.TryParse(rule, out var network)
                    || !IPAddress.TryParse(rule.Split('/')[0], out var given) || !given.Equals(network.BaseAddress))
                    return false;
                rule = network.ToString();
                return true;
            }
            if (!IPAddress.TryParse(rule, out var ip))
                return false;
            rule = ip.ToString();
            return true;
        }

        /// <summary>
        /// An http or https address of an app: scheme, host and port, and an optional path. No user name, query or
        /// fragment.
        /// </summary>
        public static bool TryNormalizeUpstream(string? value, out string upstream)
        {
            upstream = (value ?? "").Trim().TrimEnd('/');
            if (!Uri.TryCreate(upstream, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https")
                || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != ""
                || upstream.Contains(' '))
                return false;

            var host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.Host.ToLowerInvariant();
            if (uri.HostNameType is UriHostNameType.Dns && !HostNamePattern().IsMatch(host) && host != "localhost"
                || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
                return false;

            var path = uri.AbsolutePath.TrimEnd('/');
            if (path != "" && !UrlPathPattern().IsMatch(path))
                return false;

            upstream = $"{uri.Scheme}://{host}:{uri.Port}{path}";
            return true;
        }

        /// <summary>
        /// Checks the site and puts its values in normal form (lower-case host names, trimmed paths and so on).
        /// Returns the problems found, keyed by field. Empty means it can be written.
        /// </summary>
        public static Dictionary<string, string> Validate(string name, SiteSettings settings, IEnumerable<ManagedSite> otherSites, bool automaticCertificatesSupported,
            bool automaticNeedsHttpBinding = false)
        {
            var errors = new Dictionary<string, string>();
            void Add(string key, string message) => errors.TryAdd(key, message);

            if (string.IsNullOrWhiteSpace(name))
                Add("Name", "Enter a name.");
            else if (name.Trim().Length > MaxNameLength)
                Add("Name", $"Use at most {MaxNameLength} characters.");
            else if (name.Any(char.IsControl))
                Add("Name", "The name can't contain line breaks or control characters.");

            switch (settings.ContentKind)
            {
                case SiteContentKind.Static or SiteContentKind.Php:
                    settings.RootPath = settings.RootPath?.Trim().TrimEnd('/') is { Length: > 0 } root ? root : settings.RootPath?.Trim();
                    if (!IsSafePath(settings.RootPath))
                        Add("RootPath", "Enter a full path such as /var/www/example, using letters, digits and . _ - only.");
                    if (settings.ContentKind == SiteContentKind.Php)
                    {
                        settings.Backend = settings.Backend?.Trim();
                        if (settings.Backend == null || !Backends.BackendValidator.NamePattern().IsMatch(settings.Backend))
                            Add("Backend", "Choose the PHP-FPM backend that runs the site's PHP.");
                    }
                    else
                    {
                        settings.Backend = null;
                    }
                    break;
                case SiteContentKind.Proxy:
                    if (!TryNormalizeUpstream(settings.Upstream, out var upstream))
                        Add("Upstream", "Enter the app's address, such as http://127.0.0.1:5000.");
                    else
                        settings.Upstream = upstream;
                    break;
            }

            ValidateBindings(settings, otherSites, automaticCertificatesSupported, automaticNeedsHttpBinding, Add);
            ValidateLocations(settings, Add);

            var ipRules = new List<string>();
            foreach (var entry in settings.IpRestriction.Addresses.Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                if (TryNormalizeIpRule(entry, out var rule))
                {
                    if (!ipRules.Contains(rule))
                        ipRules.Add(rule);
                }
                else
                {
                    Add("IpRestriction", $"'{entry.Trim()}' isn't an IP address or a range such as 10.0.0.0/8.");
                }
            }
            settings.IpRestriction.Addresses = ipRules;
            if (settings.IpRestriction.Mode == IpRestrictionMode.AllowListed && ipRules.Count == 0)
                Add("IpRestriction", "List at least one address, or nobody could reach the site.");

            var hsts = settings.Hsts;
            if (hsts.MaxAge < 0)
                Add("Hsts", "Max age can't be negative.");
            if (hsts.Enabled && hsts.Preload && (!hsts.IncludeSubDomains || hsts.MaxAge < HstsOptions.PreloadMinimumMaxAge))
                Add("Hsts", "Preload needs Include subdomains and a max age of at least one year (31536000 seconds).");
            if ((hsts.Enabled || hsts.RedirectHttpToHttps) && !settings.Bindings.Any(x => x.IsHttps))
                Add("Hsts", "HSTS and the https redirect need an https binding.");

            if (settings.Limits.MaxBodySizeMb is < 0 or > MaxBodySizeMb)
                Add("Limits", $"The body size must be between 0 and {MaxBodySizeMb} MB.");
            if (settings.Limits.ProxyTimeoutSeconds is < 0 or > MaxProxyTimeoutSeconds)
                Add("Limits", $"The timeout must be between 0 and {MaxProxyTimeoutSeconds} seconds.");

            return errors;
        }

        static void ValidateBindings(SiteSettings settings, IEnumerable<ManagedSite> otherSites, bool automaticCertificatesSupported, bool automaticNeedsHttpBinding, Action<string, string> add)
        {
            if (settings.Bindings.Count == 0)
                add("Bindings", "Add at least one binding.");

            var others = otherSites.ToList();
            for (var i = 0; i < settings.Bindings.Count; i++)
            {
                var binding = settings.Bindings[i];
                var key = $"Bindings[{i}]";
                binding.Protocol = binding.Protocol.Trim().ToLowerInvariant();
                binding.HostName = NormalizeHostName(binding.HostName);

                if (binding.Protocol is not ("http" or "https"))
                    add(key, "The protocol must be http or https.");
                if (binding.Port is < 1 or > 65535)
                    add(key, "The port must be between 1 and 65535.");
                if (!TryNormalizeAddress(binding.Address, out var address))
                    add(key, $"'{binding.Address}' isn't an IP address. Use * for every address.");
                else
                    binding.Address = address;
                if (binding.HostName != "" && !HostNamePattern().IsMatch(binding.HostName))
                    add(key, $"'{binding.HostName}' isn't a valid host name.");

                if (binding.IsHttps)
                {
                    if (binding.Certificate == CertificateSource.Files)
                    {
                        binding.CertificatePath = binding.CertificatePath?.Trim();
                        binding.KeyPath = binding.KeyPath?.Trim();
                        if (!IsSafePath(binding.CertificatePath) || !IsSafePath(binding.KeyPath))
                            add(key, "Enter full paths to the certificate and key files, such as /etc/letsencrypt/live/example.com/fullchain.pem.");
                    }
                    else
                    {
                        binding.CertificatePath = binding.KeyPath = null;
                        if (!automaticCertificatesSupported)
                            add(key, "This web server can't get certificates by itself yet. Choose certificate files.");
                        else if (binding.HostName == "")
                            add(key, "An automatic certificate needs a host name.");
                        else if (binding.HostName.StartsWith("*.", StringComparison.Ordinal))
                            add(key, "Wildcard host names need certificate files: automatic certificates for them need a DNS challenge.");
                        else if (automaticNeedsHttpBinding && !settings.Bindings.Any(x => x.Protocol.Trim().Equals("http", StringComparison.OrdinalIgnoreCase)
                                     && x.Port == 80 && NormalizeHostName(x.HostName) == binding.HostName))
                            add(key, $"certbot checks {binding.HostName} over http on port 80. Add an http binding for it on port 80 first.");
                    }
                }
                else
                {
                    binding.Certificate = CertificateSource.Automatic;
                    binding.CertificatePath = binding.KeyPath = null;
                }

                if (settings.Bindings.Take(i).Any(x => x.SameEndpoint(binding)))
                    add(key, $"The binding {binding.Protocol} {binding.BindingInformation} is listed twice.");

                var clash = others.FirstOrDefault(s => s.Settings.Bindings.Any(x => x.SameEndpoint(binding)));
                if (clash != null)
                    add(key, $"The site {clash.Name} already uses {binding.Protocol} {binding.BindingInformation}.");

                if (settings.Bindings.Take(i).Any(x => x.Port == binding.Port && x.Address == binding.Address && x.Protocol != binding.Protocol))
                    add(key, $"Port {binding.Port} can't serve both http and https.");
            }
        }

        static void ValidateLocations(SiteSettings settings, Action<string, string> add)
        {
            for (var i = 0; i < settings.Locations.Count; i++)
            {
                var location = settings.Locations[i];
                var key = $"Locations[{i}]";
                var path = "/" + location.Path.Trim().Trim('/');
                location.Path = path;
                if (!UrlPathPattern().IsMatch(path))
                    add(key, "Enter a path such as /images, using letters, digits and . _ ~ - only.");
                else if (path.StartsWith("/.well-known", StringComparison.OrdinalIgnoreCase))
                    add(key, "/.well-known is kept for certificate checks.");
                if (settings.Locations.Take(i).Any(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase)))
                    add(key, $"{path} is listed twice.");

                if (location.Kind == LocationKind.Directory)
                {
                    location.Target = location.Target.Trim().TrimEnd('/');
                    if (!IsSafePath(location.Target))
                        add(key, "Enter a full folder path such as /srv/images, using letters, digits and . _ - only.");
                }
                else if (TryNormalizeUpstream(location.Target, out var upstream))
                {
                    location.Target = upstream;
                }
                else
                {
                    add(key, "Enter the app's address, such as http://127.0.0.1:5001.");
                }
            }
        }
    }
}
