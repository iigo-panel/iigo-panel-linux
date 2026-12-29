using IIGO.Linux.Backends;
using System.Net;

namespace IIGO.Linux.Sites
{
    /// <summary>
    /// What users who aren't administrators may point a site at. The web server reads files and reaches addresses
    /// that people on the Internet can't, so a site rooted at /etc, or passed on to another machine's admin page or
    /// a cloud host's metadata address, would publish them. Only values the user is setting are checked: ones an
    /// administrator set before are left alone.
    /// </summary>
    public static class SiteAccessLimits
    {
        public static void Check(SiteSettings settings, SiteSettings? previous, IReadOnlyList<ManagedBackend> backends, IReadOnlyList<string> folders,
            Dictionary<string, string> errors)
        {
            var folderHelp = $"Only administrators can use a folder outside {string.Join(", ", folders)}.";
            const string addressHelp = "Only administrators can use an address that isn't a backend's. Add the app as a backend first.";

            if (settings.ContentKind == SiteContentKind.Proxy)
            {
                if (settings.Upstream != previous?.Upstream && !IsBackendAddress(settings.Upstream, backends))
                    errors.TryAdd("Upstream", addressHelp);
            }
            else if (settings.RootPath != previous?.RootPath && !IsInside(settings.RootPath, folders))
            {
                errors.TryAdd("RootPath", folderHelp);
            }

            for (var i = 0; i < settings.Locations.Count; i++)
            {
                var location = settings.Locations[i];
                if (previous?.Locations.Any(x => x.Kind == location.Kind && x.Target == location.Target) == true)
                    continue;
                if (location.Kind == LocationKind.Directory ? !IsInside(location.Target, folders) : !IsBackendAddress(location.Target, backends))
                    errors.TryAdd($"Locations[{i}]", location.Kind == LocationKind.Directory ? folderHelp : addressHelp);
            }
        }

        /// <summary>Whether the path is inside one of the folders, and not a folder itself: /home would serve every site</summary>
        public static bool IsInside(string? path, IReadOnlyList<string> folders) =>
            SiteValidator.IsSafePath(path)
            && folders.Select(x => x.TrimEnd('/')).Any(x => x.Length > 0 && path!.StartsWith(x + "/", StringComparison.Ordinal) && path.Length > x.Length + 1);

        /// <summary>Whether the address is the same scheme, host and port as a backend's</summary>
        public static bool IsBackendAddress(string? address, IReadOnlyList<ManagedBackend> backends) =>
            Uri.TryCreate(address, UriKind.Absolute, out var uri)
            && backends.Any(x => Uri.TryCreate(x.Settings.Address, UriKind.Absolute, out var backend)
                && backend.Scheme == uri.Scheme && backend.Port == uri.Port && string.Equals(backend.Host, uri.Host, StringComparison.OrdinalIgnoreCase));

        /// <summary>Whether the address is on this server: localhost or a loopback IP address</summary>
        public static bool IsLocalAddress(string? address) =>
            Uri.TryCreate(address, UriKind.Absolute, out var uri)
            && (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
    }
}
