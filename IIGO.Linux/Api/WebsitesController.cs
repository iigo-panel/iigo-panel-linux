using IIGO.Api;
using IIGO.Linux.Sites;
using IIGO.Linux.WebServers;
using IIGO.Services;
using Microsoft.AspNetCore.Mvc;
using System.ComponentModel.DataAnnotations;

namespace IIGO.Linux.Api
{
    /// <summary>
    /// Websites on nginx or Caddy: the same actions as the Websites pages. The routes match the Windows edition's
    /// where the idea is the same (sites, bindings, virtual directories, HSTS, start and stop), so a client can use
    /// both. Proxies take the place of IIS applications.
    /// </summary>
    [ApiArea(ApiScopes.Websites)]
    [Route("api/websites")]
    public class WebsitesController(ILogger<WebsitesController> logger, SiteService sites) : ApiControllerBase(logger)
    {
        [HttpGet]
        public async Task<ActionResult<List<WebsiteInfo>>> GetWebsites(CancellationToken cancellationToken) =>
            (await sites.ListAsync(cancellationToken)).Select(WebsiteInfo.From).ToList();

        [HttpGet("{id:int}")]
        public async Task<ActionResult<WebsiteDetail>> GetWebsite(int id, CancellationToken cancellationToken)
        {
            var site = await sites.GetAsync(id, cancellationToken);
            return site == null ? NotFoundProblem($"Website {id} was not found") : WebsiteDetail.From(site);
        }

        /// <summary>The site's file as the web server gets it</summary>
        [HttpGet("{id:int}/config")]
        [Produces("text/plain")]
        public async Task<IActionResult> GetConfig(int id, CancellationToken cancellationToken)
        {
            var site = await sites.GetAsync(id, cancellationToken);
            if (site == null)
                return NotFoundProblem($"Website {id} was not found");
            var text = sites.Render(site);
            return text == null ? Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: sites.WebServer.Problem) : Content(text, "text/plain");
        }

        /// <summary>The web server, and sites in its own files that the panel doesn't manage</summary>
        [HttpGet("server")]
        public async Task<ActionResult<ServerInfo>> GetServer(CancellationToken cancellationToken)
        {
            var (server, problem) = sites.WebServer;
            if (server == null)
                return new ServerInfo(null, problem, []);
            return new ServerInfo(await server.GetStatusAsync(cancellationToken), null, await server.GetUnmanagedSitesAsync(cancellationToken));
        }

        /// <summary>Creates a site with one binding. Add more bindings afterwards.</summary>
        [HttpPost]
        public async Task<ActionResult<WebsiteDetail>> CreateWebsite([FromBody] CreateWebsiteRequest request, CancellationToken cancellationToken)
        {
            var settings = new SiteSettings
            {
                ContentKind = !string.IsNullOrWhiteSpace(request.Upstream) ? SiteContentKind.Proxy
                    : !string.IsNullOrWhiteSpace(request.Backend) ? SiteContentKind.Php
                    : SiteContentKind.Static,
                RootPath = request.PhysicalPath,
                Upstream = request.Upstream,
                Backend = string.IsNullOrWhiteSpace(request.Backend) ? null : request.Backend,
                Bindings = [request.ToBinding()],
            };
            var result = await sites.CreateAsync(request.Name, settings, request.Enabled, cancellationToken, limited: !await ApiCaller.HasFullAccessAsync(HttpContext));
            if (!result.Succeeded)
                return FromFailure(result);

            Logger.LogWarning("API key {KeyName} created site {SiteName} ({SiteId})", KeyName, result.Site!.Name, result.Site.Id);
            return CreatedAtAction(nameof(GetWebsite), new { id = result.Site.Id }, WebsiteDetail.From(result.Site));
        }

        [HttpDelete("{id:int}")]
        public async Task<IActionResult> DeleteWebsite(int id, CancellationToken cancellationToken)
        {
            var result = await sites.DeleteAsync(id, cancellationToken);
            if (!result.Succeeded)
                return FromFailure(result);
            Logger.LogWarning("API key {KeyName} deleted site {SiteName} ({SiteId})", KeyName, result.Site!.Name, id);
            return NoContent();
        }

        [HttpPost("{id:int}/start"), ApiAccessLevel(ApiAccess.Operate)]
        public Task<IActionResult> StartWebsite(int id, CancellationToken cancellationToken) => ChangeState(id, true, cancellationToken);

        [HttpPost("{id:int}/stop"), ApiAccessLevel(ApiAccess.Operate)]
        public Task<IActionResult> StopWebsite(int id, CancellationToken cancellationToken) => ChangeState(id, false, cancellationToken);

        /// <summary>Reloads the web server. nginx and Caddy reload without dropping connections.</summary>
        [HttpPost("{id:int}/restart"), ApiAccessLevel(ApiAccess.Operate)]
        public async Task<IActionResult> RestartWebsite(int id, CancellationToken cancellationToken)
        {
            if (await sites.GetAsync(id, cancellationToken) == null)
                return NotFoundProblem($"Website {id} was not found");
            var result = await sites.ReloadAsync(cancellationToken);
            return result.Succeeded ? NoContent() : FromFailure(result);
        }

        async Task<IActionResult> ChangeState(int id, bool enabled, CancellationToken cancellationToken)
        {
            var result = await sites.SetEnabledAsync(id, enabled, cancellationToken);
            if (!result.Succeeded)
                return FromFailure(result);
            Logger.LogInformation("API key {KeyName} {Action} site {SiteName} ({SiteId})", KeyName, enabled ? "started" : "stopped", result.Site!.Name, id);
            return NoContent();
        }

        /// <summary>Serves the site's files from a folder, with PHP run by a PHP-FPM backend when Backend is given</summary>
        [HttpPut("{id:int}/path")]
        public Task<ActionResult<WebsiteDetail>> UpdatePath(int id, [FromBody] PathRequest request, CancellationToken cancellationToken) =>
            Edit(id, "changed the path of", site =>
            {
                var php = !string.IsNullOrWhiteSpace(request.Backend);
                site.Settings.ContentKind = php ? SiteContentKind.Php : SiteContentKind.Static;
                site.Settings.RootPath = request.PhysicalPath;
                site.Settings.Backend = php ? request.Backend : null;
            }, cancellationToken);

        /// <summary>Passes the site's requests to an app</summary>
        [HttpPut("{id:int}/upstream")]
        public Task<ActionResult<WebsiteDetail>> UpdateUpstream(int id, [FromBody] UpstreamRequest request, CancellationToken cancellationToken) =>
            Edit(id, "changed the app address of", site =>
            {
                site.Settings.ContentKind = SiteContentKind.Proxy;
                site.Settings.Upstream = request.Upstream;
            }, cancellationToken);

        [HttpPost("{id:int}/bindings")]
        public Task<ActionResult<WebsiteDetail>> AddBinding(int id, [FromBody] BindingRequest request, CancellationToken cancellationToken) =>
            Edit(id, "added a binding to", site => site.Settings.Bindings.Add(request.ToBinding()), cancellationToken);

        [HttpPut("{id:int}/bindings")]
        public async Task<ActionResult<WebsiteDetail>> UpdateBinding(int id, [FromBody] UpdateBindingRequest request, CancellationToken cancellationToken)
        {
            var missing = await MissingBinding(id, request.OriginalProtocol, request.OriginalBindingInformation, cancellationToken);
            return missing ?? await Edit(id, "changed a binding of", site =>
            {
                var index = site.Settings.Bindings.FindIndex(x => Matches(x, request.OriginalProtocol, request.OriginalBindingInformation));
                site.Settings.Bindings[index] = request.ToBinding();
            }, cancellationToken);
        }

        [HttpDelete("{id:int}/bindings")]
        public async Task<ActionResult<WebsiteDetail>> DeleteBinding(int id, [FromQuery, Required] string protocol, [FromQuery, Required] string bindingInformation, CancellationToken cancellationToken)
        {
            var missing = await MissingBinding(id, protocol, bindingInformation, cancellationToken);
            return missing ?? await Edit(id, "removed a binding from", site =>
                site.Settings.Bindings.RemoveAll(x => Matches(x, protocol, bindingInformation)), cancellationToken);
        }

        [HttpPost("{id:int}/virtual-directories")]
        public Task<ActionResult<WebsiteDetail>> AddVirtualDirectory(int id, [FromBody] AddVirtualDirectoryRequest request, CancellationToken cancellationToken) =>
            Edit(id, "added a virtual directory to", site => site.Settings.Locations.Add(new SiteLocation
            {
                Path = request.VirtualPath,
                Kind = LocationKind.Directory,
                Target = request.PhysicalPath,
            }), cancellationToken);

        [HttpPut("{id:int}/virtual-directories")]
        public Task<ActionResult<WebsiteDetail>> UpdateVirtualDirectory(int id, [FromQuery, Required] string path, [FromBody] PathRequest request, CancellationToken cancellationToken) =>
            EditLocation(id, path, LocationKind.Directory, location => location.Target = request.PhysicalPath, cancellationToken);

        [HttpDelete("{id:int}/virtual-directories")]
        public Task<ActionResult<WebsiteDetail>> DeleteVirtualDirectory(int id, [FromQuery, Required] string path, CancellationToken cancellationToken) =>
            EditLocation(id, path, LocationKind.Directory, null, cancellationToken);

        /// <summary>A path passed to an app, such as /api to http://127.0.0.1:5001. Takes the place of IIS applications.</summary>
        [HttpPost("{id:int}/proxies")]
        public Task<ActionResult<WebsiteDetail>> AddProxy(int id, [FromBody] AddProxyRequest request, CancellationToken cancellationToken) =>
            Edit(id, "added a proxy to", site => site.Settings.Locations.Add(new SiteLocation
            {
                Path = request.VirtualPath,
                Kind = LocationKind.Proxy,
                Target = request.Upstream,
                StripPrefix = request.StripPrefix,
            }), cancellationToken);

        [HttpPut("{id:int}/proxies")]
        public Task<ActionResult<WebsiteDetail>> UpdateProxy(int id, [FromQuery, Required] string path, [FromBody] ProxyRequest request, CancellationToken cancellationToken) =>
            EditLocation(id, path, LocationKind.Proxy, location =>
            {
                location.Target = request.Upstream;
                location.StripPrefix = request.StripPrefix;
            }, cancellationToken);

        [HttpDelete("{id:int}/proxies")]
        public Task<ActionResult<WebsiteDetail>> DeleteProxy(int id, [FromQuery, Required] string path, CancellationToken cancellationToken) =>
            EditLocation(id, path, LocationKind.Proxy, null, cancellationToken);

        [HttpPut("{id:int}/ip-restrictions")]
        public Task<ActionResult<WebsiteDetail>> UpdateIpRestrictions(int id, [FromBody] IpRestriction request, CancellationToken cancellationToken) =>
            Edit(id, "changed the IP restrictions of", site => site.Settings.IpRestriction = request, cancellationToken);

        [HttpPut("{id:int}/hsts")]
        public Task<ActionResult<WebsiteDetail>> UpdateHsts(int id, [FromBody] HstsOptions request, CancellationToken cancellationToken) =>
            Edit(id, "changed HSTS on", site => site.Settings.Hsts = request, cancellationToken);

        [HttpPut("{id:int}/limits")]
        public Task<ActionResult<WebsiteDetail>> UpdateLimits(int id, [FromBody] SiteLimits request, CancellationToken cancellationToken) =>
            Edit(id, "changed the limits of", site => site.Settings.Limits = request, cancellationToken);

        [HttpPut("{id:int}/logging")]
        public Task<ActionResult<WebsiteDetail>> UpdateLogging(int id, [FromBody] LoggingRequest request, CancellationToken cancellationToken) =>
            Edit(id, "changed logging on", site => site.Settings.Logging = request.Enabled, cancellationToken);

        async Task<ActionResult<WebsiteDetail>> Edit(int id, string description, Action<ManagedSite> change, CancellationToken cancellationToken)
        {
            var result = await sites.UpdateAsync(id, change, cancellationToken, limited: !await ApiCaller.HasFullAccessAsync(HttpContext));
            if (!result.Succeeded)
                return FromFailure(result);
            Logger.LogInformation("API key {KeyName} {Change} site {SiteName} ({SiteId})", KeyName, description, result.Site!.Name, id);
            return WebsiteDetail.From(result.Site);
        }

        async Task<ActionResult<WebsiteDetail>> EditLocation(int id, string path, LocationKind kind, Action<SiteLocation>? change, CancellationToken cancellationToken)
        {
            var wanted = "/" + path.Trim().Trim('/');
            bool IsMatch(SiteLocation x) => x.Kind == kind && string.Equals(x.Path, wanted, StringComparison.OrdinalIgnoreCase);

            var site = await sites.GetAsync(id, cancellationToken);
            if (site == null)
                return NotFoundProblem($"Website {id} was not found");
            if (!site.Settings.Locations.Any(IsMatch))
                return NotFoundProblem($"{(kind == LocationKind.Directory ? "Virtual directory" : "Proxy")} {wanted} was not found");

            return await Edit(id, change == null ? $"removed {wanted} from" : $"changed {wanted} on", s =>
            {
                if (change == null)
                    s.Settings.Locations.RemoveAll(IsMatch);
                else
                    change(s.Settings.Locations.First(IsMatch));
            }, cancellationToken);
        }

        async Task<ActionResult?> MissingBinding(int id, string protocol, string bindingInformation, CancellationToken cancellationToken)
        {
            var site = await sites.GetAsync(id, cancellationToken);
            if (site == null)
                return NotFoundProblem($"Website {id} was not found");
            return site.Settings.Bindings.Any(x => Matches(x, protocol, bindingInformation))
                ? null
                : NotFoundProblem($"Binding {protocol} {bindingInformation} was not found");
        }

        static bool Matches(SiteBinding binding, string protocol, string bindingInformation) =>
            string.Equals(binding.Protocol, protocol.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(binding.BindingInformation, bindingInformation.Trim(), StringComparison.OrdinalIgnoreCase);

        /// <summary>Bad values are 400 with the fields; a refusal by the web server is 422 with what it printed</summary>
        ActionResult FromFailure(SiteResult result)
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

        // ContentKind is Static, Php or Proxy. Backend is the PHP-FPM backend of a Php site.
        public sealed record WebsiteInfo(int Id, string Name, string State, string ContentKind, string? PhysicalPath, string? Upstream, List<BindingInfo> Bindings, string? Backend)
        {
            public static WebsiteInfo From(ManagedSite site) => new(site.Id, site.Name, site.State, site.Settings.ContentKind.ToString(),
                site.Settings.ContentKind != SiteContentKind.Proxy ? site.Settings.RootPath : null,
                site.Settings.ContentKind == SiteContentKind.Proxy ? site.Settings.Upstream : null,
                [.. site.Settings.Bindings.Select(x => new BindingInfo(x.Protocol, x.BindingInformation))],
                site.Settings.Backend);
        }

        // BindingInformation is "address:port:host", as on the Windows edition
        public sealed record BindingInfo(string Protocol, string BindingInformation);

        public sealed record WebsiteDetail(
            int Id,
            string Name,
            string State,
            string ContentKind,
            string? PhysicalPath,
            string? Upstream,
            List<BindingDetail> Bindings,
            List<VirtualDirectoryDetail> VirtualDirectories,
            List<ProxyDetail> Proxies,
            IpRestriction IpRestrictions,
            HstsOptions Hsts,
            SiteLimits Limits,
            bool Logging,
            string? Backend)
        {
            public static WebsiteDetail From(ManagedSite site)
            {
                var s = site.Settings;
                return new(site.Id, site.Name, site.State, s.ContentKind.ToString(),
                    s.ContentKind != SiteContentKind.Proxy ? s.RootPath : null,
                    s.ContentKind == SiteContentKind.Proxy ? s.Upstream : null,
                    [.. s.Bindings.Select(x => new BindingDetail(x.Protocol, x.BindingInformation, x.Address, x.Port, x.HostName,
                        x.IsHttps ? x.Certificate.ToString() : null, x.CertificatePath, x.KeyPath))],
                    [.. s.Locations.Where(x => x.Kind == LocationKind.Directory).Select(x => new VirtualDirectoryDetail(x.Path, x.Target))],
                    [.. s.Locations.Where(x => x.Kind == LocationKind.Proxy).Select(x => new ProxyDetail(x.Path, x.Target, x.StripPrefix))],
                    s.IpRestriction, s.Hsts, s.Limits, s.Logging, s.Backend);
            }
        }

        // Certificate is Automatic or Files on https bindings, null on http
        public sealed record BindingDetail(string Protocol, string BindingInformation, string Address, int Port, string Host,
            string? Certificate, string? CertificatePath, string? KeyPath);

        public sealed record VirtualDirectoryDetail(string Path, string PhysicalPath);

        public sealed record ProxyDetail(string Path, string Upstream, bool StripPrefix);

        public sealed record ServerInfo(WebServerStatus? Status, string? Problem, IReadOnlyList<UnmanagedSite> UnmanagedSites);

        public class BindingRequest
        {
            public string Protocol { get; set; } = "http";

            public string IPAddress { get; set; } = "*";

            [Range(1, 65535)]
            public int Port { get; set; } = 80;

            public string HostName { get; set; } = "";

            // https only: Automatic (Caddy) or Files
            public CertificateSource Certificate { get; set; } = CertificateSource.Automatic;

            public string? CertificatePath { get; set; }

            public string? KeyPath { get; set; }

            internal SiteBinding ToBinding() => new()
            {
                Protocol = Protocol,
                Address = IPAddress,
                Port = Port,
                HostName = HostName,
                Certificate = Certificate,
                CertificatePath = CertificatePath,
                KeyPath = KeyPath,
            };
        }

        public class UpdateBindingRequest : BindingRequest
        {
            [Required]
            public string OriginalProtocol { get; set; } = "";

            [Required]
            public string OriginalBindingInformation { get; set; } = "";
        }

        public class CreateWebsiteRequest : BindingRequest
        {
            [Required]
            public string Name { get; set; } = "";

            // One of the two: a folder to serve, or an app's address such as http://127.0.0.1:5000
            public string? PhysicalPath { get; set; }

            public string? Upstream { get; set; }

            // With PhysicalPath: the PHP-FPM backend that runs the folder's .php files
            public string? Backend { get; set; }

            public bool Enabled { get; set; } = true;
        }

        public class PathRequest
        {
            [Required]
            public string PhysicalPath { get; set; } = "";

            // The PHP-FPM backend that runs the folder's .php files. Leave out for plain files.
            public string? Backend { get; set; }
        }

        public class UpstreamRequest
        {
            [Required]
            public string Upstream { get; set; } = "";
        }

        public class AddVirtualDirectoryRequest : PathRequest
        {
            // e.g. "images" or "/images"
            [Required]
            public string VirtualPath { get; set; } = "";
        }

        public class ProxyRequest : UpstreamRequest
        {
            // The app gets /orders instead of /api/orders
            public bool StripPrefix { get; set; } = true;
        }

        public class AddProxyRequest : ProxyRequest
        {
            [Required]
            public string VirtualPath { get; set; } = "";
        }

        public class LoggingRequest
        {
            public bool Enabled { get; set; }
        }
    }

    /// <summary>A web server refusing a change outside the site service is a 422, with what it printed</summary>
    internal sealed class LinuxApiExceptionMapper : IApiExceptionMapper
    {
        public (int StatusCode, bool Log)? Map(Exception exception) =>
            exception is WebServerException ? (StatusCodes.Status422UnprocessableEntity, false) : null;
    }
}
