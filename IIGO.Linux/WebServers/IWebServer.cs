using IIGO.Linux.Sites;

namespace IIGO.Linux.WebServers
{
    public enum WebServerKind
    {
        Nginx,
        Caddy
    }

    /// <summary>What the panel knows about the web server on this machine</summary>
    public sealed record WebServerStatus(
        WebServerKind Kind,
        string Name,
        string? Version,
        bool Running,
        string ConfigLocation,
        /// <summary>False when the web server doesn't load the panel's site files yet (Caddy before setup)</summary>
        bool SitesIncluded,
        string? Problem = null);

    /// <summary>A site in the web server's own files that the panel didn't create. Shown read-only.</summary>
    public sealed record UnmanagedSite(string File, IReadOnlyList<string> Addresses);

    /// <summary>What happened when a site's file was written</summary>
    public sealed record ApplyResult(bool Reloaded, string? Notice = null);

    /// <summary>
    /// The web server refused a change. The previous files were put back. Output holds what the validation or reload
    /// printed, to show the admin.
    /// </summary>
    public sealed class WebServerException(string message, string? output = null) : Exception(message)
    {
        public string? Output { get; } = output;
    }

    /// <summary>
    /// A web server the panel writes site files for. Each change is validated by the web server itself and rolled
    /// back if it fails, so the running server never loads a broken file.
    /// </summary>
    public interface IWebServer
    {
        WebServerKind Kind { get; }

        string Name { get; }

        /// <summary>
        /// Whether https bindings can use automatic certificates. Caddy gets its own; nginx through certbot.
        /// </summary>
        bool SupportsAutomaticCertificates { get; }

        /// <summary>
        /// Whether an automatic certificate needs an http binding on port 80 for the same name, for the ACME check
        /// (nginx with certbot's webroot method). Caddy answers the check itself.
        /// </summary>
        bool AutomaticCertificatesNeedHttpBinding { get; }

        Task<WebServerStatus> GetStatusAsync(CancellationToken cancellationToken = default);

        /// <summary>The site's file as it would be written. No side effects.</summary>
        string Render(ManagedSite site);

        /// <summary>Writes the site's file, or removes the active one for a stopped site, then validates and reloads</summary>
        Task<ApplyResult> ApplyAsync(ManagedSite site, CancellationToken cancellationToken = default);

        /// <summary>Removes every file for the site, then validates and reloads</summary>
        Task<ApplyResult> RemoveAsync(ManagedSite site, CancellationToken cancellationToken = default);

        /// <summary>Reloads the web server's configuration</summary>
        Task<ApplyResult> ReloadAsync(CancellationToken cancellationToken = default);

        Task<IReadOnlyList<UnmanagedSite>> GetUnmanagedSitesAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Makes the web server load the panel's site files, where that needs a change to its own configuration
        /// (Caddy's main Caddyfile). Does nothing when they are already loaded.
        /// </summary>
        Task<ApplyResult> IncludeSitesAsync(CancellationToken cancellationToken = default);
    }
}
