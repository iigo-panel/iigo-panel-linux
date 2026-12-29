using IIGO.Linux.Sites;
using System.Text;
using static IIGO.Linux.WebServers.ConfigText;

namespace IIGO.Linux.WebServers
{
    /// <param name="LogDirectory">Where per-site logs go, such as /var/log/nginx</param>
    /// <param name="AcmeWebroot">Served at /.well-known/acme-challenge/ so certbot's webroot method works</param>
    /// <param name="Http2Directive">nginx 1.25.1 and later: "http2 on;" instead of the http2 listen parameter</param>
    /// <param name="LetsEncryptDirectory">certbot's folder, holding automatic certificates in live/iigo-&lt;id&gt;</param>
    /// <param name="CertificateExists">Whether a certificate file exists. Unset: checks the disk.</param>
    /// <param name="PhpSocketDirectory">Where PHP-FPM backends listen</param>
    public sealed record NginxRenderOptions(string LogDirectory, string AcmeWebroot, bool Http2Directive,
        string LetsEncryptDirectory = "/etc/letsencrypt", Func<string, bool>? CertificateExists = null, string PhpSocketDirectory = "/run/php")
    {
        /// <summary>The certificate and key certbot writes for the site's automatic https bindings</summary>
        public (string Certificate, string Key) AutomaticCertificate(ManagedSite site)
        {
            var folder = $"{LetsEncryptDirectory.TrimEnd('/')}/live/{site.FileStem}";
            return ($"{folder}/fullchain.pem", $"{folder}/privkey.pem");
        }

        public bool HasAutomaticCertificate(ManagedSite site) =>
            (CertificateExists ?? File.Exists)(AutomaticCertificate(site).Certificate);
    }

    /// <summary>
    /// Writes a site as nginx server blocks. Bindings that share an address, port, protocol and certificate become one
    /// block, so each binding keeps its exact meaning, as an IIS binding does: a host name on one port doesn't also
    /// answer on another.
    /// </summary>
    public static class NginxConfigRenderer
    {
        const string Indent = "    ";

        public static string Render(ManagedSite site, NginxRenderOptions options)
        {
            var settings = site.Settings;
            var text = new StringBuilder(Header("#", site));

            // certbot writes the automatic certificate once the site answers on http, so until then the https
            // bindings that need it are left out: nginx refuses a file that names a missing certificate
            var automaticReady = options.HasAutomaticCertificate(site);
            var automaticCertificate = options.AutomaticCertificate(site);
            bool Active(SiteBinding binding) => !binding.IsHttps || binding.Certificate == CertificateSource.Files || automaticReady;

            var groups = settings.Bindings
                .GroupBy(x => (x.Protocol, x.Address, x.Port, x.Certificate, x.CertificatePath, x.KeyPath))
                .OrderBy(x => x.Key.Protocol)
                .ThenBy(x => x.Key.Port)
                .ThenBy(x => x.Key.Address, StringComparer.Ordinal);

            foreach (var group in groups)
            {
                var https = group.Key.Protocol == "https";
                if (!group.All(Active))
                {
                    text.Append($"\n# https {string.Join(", ", group.Select(x => x.BindingInformation))} waits for its certificate.\n");
                    text.Append("# Request it on the site's page in the panel. This block is written once certbot has it.\n");
                    continue;
                }

                text.Append("\nserver {\n");

                foreach (var listen in ListenAddresses(group.Key.Address, group.Key.Port))
                    text.Append($"{Indent}listen {listen}{(https ? options.Http2Directive ? " ssl" : " ssl http2" : "")};\n");
                if (https && options.Http2Directive)
                    text.Append($"{Indent}http2 on;\n");
                text.Append($"{Indent}server_name {ServerNames(group)};\n");

                if (https)
                {
                    var (certificate, key) = group.Key.Certificate == CertificateSource.Files
                        ? (group.Key.CertificatePath, group.Key.KeyPath)
                        : automaticCertificate;
                    text.Append($"\n{Indent}ssl_certificate {Safe(certificate)};\n");
                    text.Append($"{Indent}ssl_certificate_key {Safe(key)};\n");
                }

                text.Append('\n');
                if (settings.Logging)
                {
                    text.Append($"{Indent}access_log {Safe(options.LogDirectory)}/{site.FileStem}.access.log;\n");
                    text.Append($"{Indent}error_log {Safe(options.LogDirectory)}/{site.FileStem}.error.log;\n");
                }
                else
                {
                    text.Append($"{Indent}access_log off;\n");
                }

                var redirect = !https && settings.Hsts.RedirectHttpToHttps && settings.Bindings.Any(x => x.IsHttps && Active(x));
                if (!redirect)
                    AppendServerSettings(text, settings, https);

                // Certificate checks reach the site even when IP restrictions would block them
                text.Append($"\n{Indent}location ^~ /.well-known/acme-challenge/ {{\n");
                text.Append($"{Indent}{Indent}root {Safe(options.AcmeWebroot)};\n");
                text.Append($"{Indent}{Indent}default_type text/plain;\n");
                if (settings.IpRestriction.Mode != IpRestrictionMode.Off)
                    text.Append($"{Indent}{Indent}allow all;\n");
                text.Append($"{Indent}}}\n");

                if (redirect)
                {
                    text.Append($"\n{Indent}location / {{\n");
                    text.Append($"{Indent}{Indent}return 301 https://$host{HttpsPortSuffix(settings)}$request_uri;\n");
                    text.Append($"{Indent}}}\n");
                }
                else
                {
                    AppendLocations(text, settings, options);
                }

                text.Append("}\n");
            }

            return text.ToString();
        }

        static IEnumerable<string> ListenAddresses(string address, int port)
        {
            if (address == "*")
            {
                yield return $"{port}";
                yield return $"[::]:{port}";
            }
            else if (address.Contains(':'))
            {
                yield return $"[{Safe(address)}]:{port}";
            }
            else
            {
                yield return $"{Safe(address)}:{port}";
            }
        }

        static string ServerNames(IEnumerable<SiteBinding> bindings)
        {
            var hosts = bindings.Select(x => x.HostName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (hosts.All(x => x == ""))
                return "_";
            // "" also answers requests that arrive without a host name, as a binding with no host name does
            return string.Join(' ', hosts.OrderBy(x => x == "" ? 1 : 0).Select(x => x == "" ? "\"\"" : Safe(x)));
        }

        static void AppendServerSettings(StringBuilder text, SiteSettings settings, bool https)
        {
            if (settings.ContentKind is SiteContentKind.Static or SiteContentKind.Php)
            {
                text.Append($"\n{Indent}root {Safe(settings.RootPath)};\n");
                text.Append(settings.ContentKind == SiteContentKind.Php ? $"{Indent}index index.php index.html index.htm;\n" : $"{Indent}index index.html index.htm;\n");
            }

            // nginx's account can read every site's files, so a link inside one site to another site's file would
            // serve it. A link is only followed when its owner also owns what it points to. The site's own folder
            // is exempt, so a root such as /srv/app/current may itself be a link.
            if (settings.ContentKind == SiteContentKind.Proxy)
                text.Append('\n');
            text.Append($"{Indent}disable_symlinks if_not_owner from=$document_root;\n");

            if (settings.Limits.MaxBodySizeMb > 0)
                text.Append($"{Indent}client_max_body_size {settings.Limits.MaxBodySizeMb}m;\n");

            if (https && settings.Hsts.Enabled)
                text.Append($"{Indent}add_header Strict-Transport-Security \"{HstsValue(settings.Hsts)}\" always;\n");

            switch (settings.IpRestriction.Mode)
            {
                case IpRestrictionMode.AllowListed:
                    text.Append('\n');
                    foreach (var address in settings.IpRestriction.Addresses)
                        text.Append($"{Indent}allow {Safe(address)};\n");
                    text.Append($"{Indent}deny all;\n");
                    break;
                case IpRestrictionMode.BlockListed:
                    text.Append('\n');
                    foreach (var address in settings.IpRestriction.Addresses)
                        text.Append($"{Indent}deny {Safe(address)};\n");
                    break;
            }
        }

        static void AppendLocations(StringBuilder text, SiteSettings settings, NginxRenderOptions options)
        {
            // nginx picks the longest matching prefix whatever the order; longest first reads the same way
            foreach (var location in settings.Locations.OrderByDescending(x => x.Path.Length).ThenBy(x => x.Path, StringComparer.Ordinal))
            {
                var path = Safe(location.Path);
                text.Append($"\n{Indent}location = {path} {{\n{Indent}{Indent}return 301 {path}/;\n{Indent}}}\n");
                text.Append($"\n{Indent}location {path}/ {{\n");
                if (location.Kind == LocationKind.Directory)
                {
                    text.Append($"{Indent}{Indent}alias {Safe(location.Target)}/;\n");
                }
                else
                {
                    var (origin, upstreamPath) = SplitUpstream(location.Target);
                    // With a URI after the address, nginx swaps the location's prefix for it; without, it passes the path as is
                    var target = location.StripPrefix ? $"{origin}{upstreamPath}/" : upstreamPath == "" ? origin : $"{origin}{upstreamPath}{path}/";
                    AppendProxy(text, target, settings.Limits);
                }
                text.Append($"{Indent}}}\n");
            }

            if (settings.ContentKind == SiteContentKind.Php)
            {
                var inner = Indent + Indent;
                // Only files that exist run, so an upload named photo.jpg/x.php can't
                text.Append($"\n{Indent}location ~ \\.php$ {{\n");
                text.Append($"{inner}try_files $uri =404;\n");
                text.Append($"{inner}include fastcgi_params;\n");
                text.Append($"{inner}fastcgi_param SCRIPT_FILENAME $realpath_root$fastcgi_script_name;\n");
                text.Append($"{inner}fastcgi_param DOCUMENT_ROOT $realpath_root;\n");
                text.Append($"{inner}fastcgi_pass unix:{Safe(PhpSocket(options.PhpSocketDirectory, settings.Backend!))};\n");
                if (settings.Limits.ProxyTimeoutSeconds > 0)
                    text.Append($"{inner}fastcgi_read_timeout {settings.Limits.ProxyTimeoutSeconds}s;\n");
                text.Append($"{Indent}}}\n");
            }

            text.Append($"\n{Indent}location / {{\n");
            if (settings.ContentKind == SiteContentKind.Static)
            {
                text.Append($"{Indent}{Indent}try_files $uri $uri/ =404;\n");
            }
            else if (settings.ContentKind == SiteContentKind.Php)
            {
                // Paths without a file go to index.php, as PHP apps expect
                text.Append($"{Indent}{Indent}try_files $uri $uri/ /index.php$is_args$args;\n");
            }
            else
            {
                var (origin, upstreamPath) = SplitUpstream(settings.Upstream!);
                AppendProxy(text, upstreamPath == "" ? origin : $"{origin}{upstreamPath}/", settings.Limits);
            }
            text.Append($"{Indent}}}\n");
        }

        static void AppendProxy(StringBuilder text, string target, SiteLimits limits)
        {
            var inner = Indent + Indent;
            text.Append($"{inner}proxy_pass {Safe(target)};\n");
            text.Append($"{inner}proxy_http_version 1.1;\n");
            text.Append($"{inner}proxy_set_header Host $host;\n");
            text.Append($"{inner}proxy_set_header X-Real-IP $remote_addr;\n");
            text.Append($"{inner}proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;\n");
            text.Append($"{inner}proxy_set_header X-Forwarded-Proto $scheme;\n");
            text.Append($"{inner}proxy_set_header Upgrade $http_upgrade;\n");
            text.Append($"{inner}proxy_set_header Connection $http_connection;\n");
            if (limits.ProxyTimeoutSeconds > 0)
            {
                text.Append($"{inner}proxy_read_timeout {limits.ProxyTimeoutSeconds}s;\n");
                text.Append($"{inner}proxy_send_timeout {limits.ProxyTimeoutSeconds}s;\n");
            }
        }
    }
}
