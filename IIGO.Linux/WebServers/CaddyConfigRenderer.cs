using IIGO.Linux.Sites;
using System.Text;
using static IIGO.Linux.WebServers.ConfigText;

namespace IIGO.Linux.WebServers
{
    /// <param name="LogDirectory">Where per-site logs go, such as /var/log/caddy</param>
    /// <param name="PhpSocketDirectory">Where PHP-FPM backends listen</param>
    public sealed record CaddyRenderOptions(string LogDirectory, string PhpSocketDirectory = "/run/php");

    /// <summary>
    /// Writes a site as Caddyfile site blocks. Bindings that share an address, protocol and certificate become one
    /// block. Everything that handles requests sits in one route block, so it runs in the order written: IP checks
    /// first, then headers, then the most specific path.
    /// </summary>
    public static class CaddyConfigRenderer
    {
        const string Tab = "\t";

        public static string Render(ManagedSite site, CaddyRenderOptions options)
        {
            var settings = site.Settings;
            var text = new StringBuilder(Header("#", site));

            var groups = settings.Bindings
                .GroupBy(x => (x.Protocol, x.Address, x.CertificatePath, x.KeyPath))
                .OrderBy(x => x.Key.Protocol)
                .ThenBy(x => x.Key.Address, StringComparer.Ordinal);

            foreach (var group in groups)
            {
                var https = group.Key.Protocol == "https";
                var addresses = group.OrderBy(x => x.Port).ThenBy(x => x.HostName, StringComparer.Ordinal).Select(SiteAddress).Distinct();
                text.Append($"\n{string.Join(", ", addresses)} {{\n");

                if (group.Key.Address != "*")
                    text.Append($"{Tab}bind {Safe(group.Key.Address)}\n");
                if (https && group.Key.CertificatePath != null)
                    text.Append($"{Tab}tls {Safe(group.Key.CertificatePath)} {Safe(group.Key.KeyPath)}\n");

                if (settings.Logging)
                {
                    text.Append($"{Tab}log {{\n");
                    text.Append($"{Tab}{Tab}output file {Safe(options.LogDirectory)}/{site.FileStem}.access.log\n");
                    text.Append($"{Tab}}}\n");
                }

                if (!https && settings.Hsts.RedirectHttpToHttps && settings.Bindings.Any(x => x.IsHttps))
                {
                    text.Append($"{Tab}redir https://{{host}}{HttpsPortSuffix(settings)}{{uri}} permanent\n");
                }
                else
                {
                    AppendRoute(text, settings, https, options);
                }

                text.Append("}\n");
            }

            return text.ToString();
        }

        /// <summary>A binding as a Caddy site address. The scheme is always written, so Caddy never guesses it.</summary>
        static string SiteAddress(SiteBinding binding)
        {
            var host = binding.HostName == "" ? "" : Safe(binding.HostName);
            var port = binding.IsHttps && binding.Port == 443 || !binding.IsHttps && binding.Port == 80 ? "" : $":{binding.Port}";
            // An address without a host must name its port
            if (host == "")
                port = $":{binding.Port}";
            return $"{binding.Protocol}://{host}{port}";
        }

        static void AppendRoute(StringBuilder text, SiteSettings settings, bool https, CaddyRenderOptions options)
        {
            var restriction = settings.IpRestriction;
            if (restriction.Mode != IpRestrictionMode.Off)
            {
                var not = restriction.Mode == IpRestrictionMode.AllowListed ? "not " : "";
                text.Append($"{Tab}@ip_blocked {not}remote_ip {string.Join(' ', restriction.Addresses.Select(Safe))}\n");
            }

            text.Append($"{Tab}route {{\n");
            var inner = Tab + Tab;

            if (restriction.Mode != IpRestrictionMode.Off)
                text.Append($"{inner}abort @ip_blocked\n");
            if (https && settings.Hsts.Enabled)
                text.Append($"{inner}header Strict-Transport-Security \"{HstsValue(settings.Hsts)}\"\n");
            if (settings.Limits.MaxBodySizeMb > 0)
                text.Append($"{inner}request_body {{\n{inner}{Tab}max_size {settings.Limits.MaxBodySizeMb}MB\n{inner}}}\n");

            // In a route, the first handle block that matches wins, so the longest paths go first
            foreach (var location in settings.Locations.OrderByDescending(x => x.Path.Length).ThenBy(x => x.Path, StringComparer.Ordinal))
            {
                var path = Safe(location.Path);
                text.Append($"{inner}redir {path} {path}/ permanent\n");
                var strip = location.Kind == LocationKind.Directory || location.StripPrefix;
                text.Append($"{inner}{(strip ? "handle_path" : "handle")} {path}/* {{\n");
                if (location.Kind == LocationKind.Directory)
                    AppendFiles(text, location.Target, inner + Tab);
                else
                    AppendProxy(text, location.Target, settings.Limits, inner + Tab);
                text.Append($"{inner}}}\n");
            }

            text.Append($"{inner}handle {{\n");
            switch (settings.ContentKind)
            {
                case SiteContentKind.Static:
                    AppendFiles(text, settings.RootPath!, inner + Tab);
                    break;
                case SiteContentKind.Php:
                    // php_fastcgi also sends paths without a file to index.php, as PHP apps expect
                    text.Append($"{inner}{Tab}root * {Safe(settings.RootPath)}\n");
                    text.Append($"{inner}{Tab}php_fastcgi unix/{Safe(PhpSocket(options.PhpSocketDirectory, settings.Backend!))}\n");
                    text.Append($"{inner}{Tab}file_server\n");
                    break;
                default:
                    AppendProxy(text, settings.Upstream!, settings.Limits, inner + Tab);
                    break;
            }
            text.Append($"{inner}}}\n");

            text.Append($"{Tab}}}\n");
        }

        static void AppendFiles(StringBuilder text, string folder, string indent)
        {
            text.Append($"{indent}root * {Safe(folder)}\n");
            text.Append($"{indent}file_server\n");
        }

        static void AppendProxy(StringBuilder text, string upstream, SiteLimits limits, string indent)
        {
            // Caddy's upstream addresses can't have a path, so a path is added to the request first
            var (origin, path) = SplitUpstream(upstream);
            if (path != "")
                text.Append($"{indent}rewrite * {Safe(path)}{{uri}}\n");

            if (limits.ProxyTimeoutSeconds > 0)
            {
                text.Append($"{indent}reverse_proxy {Safe(origin)} {{\n");
                text.Append($"{indent}{Tab}transport http {{\n");
                text.Append($"{indent}{Tab}{Tab}read_timeout {limits.ProxyTimeoutSeconds}s\n");
                text.Append($"{indent}{Tab}{Tab}write_timeout {limits.ProxyTimeoutSeconds}s\n");
                text.Append($"{indent}{Tab}}}\n");
                text.Append($"{indent}}}\n");
            }
            else
            {
                text.Append($"{indent}reverse_proxy {Safe(origin)}\n");
            }
        }
    }
}
