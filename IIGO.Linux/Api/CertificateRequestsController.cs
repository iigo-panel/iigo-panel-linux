using IIGO.Api;
using IIGO.Linux.Certificates;
using IIGO.Linux.Sites;
using IIGO.Services;
using Microsoft.AspNetCore.Mvc;

namespace IIGO.Linux.Api
{
    /// <summary>
    /// Requests a certificate for an nginx site with certbot, like the Request certificate button on the site's page.
    /// The routes match the Windows edition's. A request runs in the background: starting one returns its ID straight
    /// away, and the caller checks on it until it finishes. Caddy sites get their certificates without a request.
    /// </summary>
    [ApiArea(ApiScopes.Websites)]
    public class CertificateRequestsController(
        ILogger<CertificateRequestsController> logger,
        SiteService sites,
        LinuxSiteCertificates certificates,
        CertbotService certbot) : ApiControllerBase(logger)
    {
        /// <summary>
        /// The host names that get the site's automatic certificate, why requests can't run (if they can't), the
        /// request running now, and the certificate on each https binding.
        /// </summary>
        [HttpGet("api/websites/{id:int}/certificate")]
        public async Task<ActionResult<CertificateOptionsDto>> GetOptions(int id)
        {
            var site = await sites.GetAsync(id);
            if (site == null)
                return NotFoundProblem($"Website {id} was not found");

            var server = sites.WebServer.Server;
            var running = certbot.Current is { IsRunning: true } current ? ToDto(current, includeOutput: false) : null;
            return new CertificateOptionsDto(
                certbot.Problem(server),
                [.. CertbotService.HostsFor(site).Select(x => new HostOptionDto(x, true, null, [.. Bindings(site, x)]))],
                running,
                Installed(site));
        }

        /// <summary>
        /// Starts a request for every host name with an automatic certificate on the site and returns 202 Accepted
        /// with its ID. Check on it with GET /api/certificates/requests/{requestId} until State is no longer Running.
        /// When certbot succeeds, the site's https bindings are written to nginx.
        /// </summary>
        [HttpPost("api/websites/{id:int}/certificate")]
        [ApiAccessLevel(ApiAccess.Operate)]
        public async Task<ActionResult<CertificateRequestDto>> RequestCertificate(int id)
        {
            if (await sites.GetAsync(id) == null)
                return NotFoundProblem($"Website {id} was not found");
            try
            {
                var run = await certbot.StartAsync(id, $"API key {KeyName}");
                return AcceptedAtAction(nameof(GetRequest), new { requestId = run.Id }, ToDto(run, includeOutput: false));
            }
            catch (InvalidOperationException ex)
            {
                return ConflictProblem(ex.Message);
            }
            catch (Exception ex)
            {
                return Failed(ex, $"requesting a certificate for website {id}");
            }
        }

        /// <summary>Recent requests, newest first, without their output.</summary>
        [HttpGet("api/certificates/requests")]
        public ActionResult<List<CertificateRequestDto>> GetRequests() =>
            certbot.GetRecentRuns().Select(x => ToDto(x, includeOutput: false)).ToList();

        /// <summary>
        /// A request's state and certbot's output. Pass the last response's Output.TotalLines as
        /// <paramref name="since"/> to get only new lines.
        /// </summary>
        [HttpGet("api/certificates/requests/{requestId}")]
        public async Task<ActionResult<CertificateRequestDto>> GetRequest(string requestId, [FromQuery] int since = 0)
        {
            var run = certbot.GetRun(requestId);
            if (run == null)
                return NotFoundProblem($"Certificate request {requestId} was not found. Requests are forgotten when the panel restarts.");
            var dto = ToDto(run, includeOutput: true, since);
            if (run.State == CertificateRunState.Succeeded && await sites.GetAsync(run.SiteId) is { } site)
                dto = dto with { Certificates = Installed(site) };
            return dto;
        }

        /// <summary>Stops a running request and returns 202 Accepted. A request that already finished gets 409.</summary>
        [HttpDelete("api/certificates/requests/{requestId}")]
        [ApiAccessLevel(ApiAccess.Operate)]
        public ActionResult<CertificateRequestDto> CancelRequest(string requestId)
        {
            var run = certbot.GetRun(requestId);
            if (run == null)
                return NotFoundProblem($"Certificate request {requestId} was not found. Requests are forgotten when the panel restarts.");
            if (!certbot.Cancel(run, $"API key {KeyName}"))
                return ConflictProblem($"Certificate request {requestId} already finished as {run.State}.");
            return Accepted(ToDto(run, includeOutput: false));
        }

        static IEnumerable<string> Bindings(ManagedSite site, string host) =>
            site.Settings.Bindings.Where(x => x.HostName == host).Select(x => $"{x.Protocol} {x.BindingInformation}");

        List<InstalledCertificateDto> Installed(ManagedSite site) =>
            [.. site.Settings.Bindings.Where(x => x.IsHttps).Select(binding =>
            {
                var status = certificates.GetStatus(site, binding);
                return new InstalledCertificateDto(binding.HostName, binding.BindingInformation, status.Thumbprint, status.Location,
                    status.Issuer, status.NotAfter?.ToUniversalTime(), binding.Certificate, status.Summary);
            })];

        CertificateRequestDto ToDto(CertificateRun run, bool includeOutput, int since = 0)
        {
            CertificateOutputDto? output = null;
            if (includeOutput)
            {
                var (lines, firstLine, totalLines) = run.GetLines(Math.Max(0, since));
                output = new CertificateOutputDto(firstLine, totalLines, lines);
            }

            return new CertificateRequestDto(
                run.Id,
                run.SiteId,
                run.SiteName,
                run.Hosts,
                run.Hosts.FirstOrDefault() ?? "",
                run.StartedBy,
                run.StartedAt,
                run.FinishedAt,
                run.State,
                run.ExitCode,
                Url.Action(nameof(GetRequest), new { requestId = run.Id }) ?? $"/api/certificates/requests/{run.Id}",
                null,
                output);
        }

        // Problem is why requests can't run on this server, or null when they can. Certificates covers every https binding.
        public record CertificateOptionsDto(string? Problem, List<HostOptionDto> Hosts, CertificateRequestDto? Running, List<InstalledCertificateDto> Certificates);

        public record HostOptionDto(string Host, bool Eligible, string? Reason, IReadOnlyList<string> Bindings);

        // State is Running, Succeeded, Failed or Cancelled. Times are UTC. CommonName is the first host name.
        public record CertificateRequestDto(
            string Id,
            int SiteId,
            string SiteName,
            IReadOnlyList<string> Hosts,
            string CommonName,
            string StartedBy,
            DateTime StartedAt,
            DateTime? FinishedAt,
            CertificateRunState State,
            int? ExitCode,
            string StatusUrl,
            List<InstalledCertificateDto>? Certificates,
            CertificateOutputDto? Output);

        public record CertificateOutputDto(int FirstLine, int TotalLines, IReadOnlyList<CertificateOutputLine> Lines);

        // Store is the certificate file, or Caddy. Status is the same line the site's page shows.
        public record InstalledCertificateDto(string Host, string BindingInformation, string? Thumbprint, string? Store, string? CertificateName,
            DateTime? NotAfter, CertificateSource Source, string Status);
    }
}
