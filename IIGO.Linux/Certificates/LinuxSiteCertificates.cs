using IIGO.Linux.Sites;
using IIGO.Linux.WebServers;
using IIGO.Services;
using Microsoft.Extensions.Options;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace IIGO.Linux.Certificates
{
    /// <summary>A binding's certificate as the site's page shows it</summary>
    /// <param name="Summary">One line, such as "Expires 3/14/2027 (Let's Encrypt)"</param>
    /// <param name="Level">success, warning or danger, for the badge</param>
    public sealed record BindingCertificateStatus(string Summary, string Level, DateTime? NotAfter = null, string? Issuer = null, string? Thumbprint = null, string? Location = null);

    /// <summary>
    /// The Linux side of the HTTPS monitor: the https bindings of started managed sites, and their certificates from
    /// PEM files, certbot's folder (nginx) or Caddy's storage.
    /// </summary>
    public sealed class LinuxSiteCertificates(SiteService sites, WebServerProvider webServers, IOptions<WebServerOptions> options) : ISiteDirectory, ICertificateSource
    {
        // Where an HttpsBindingInfo's Reference points
        internal const string FileLocation = "file";
        internal const string CertbotLocation = "certbot";
        internal const string CaddyLocation = "caddy";

        public async Task<IReadOnlyList<HttpsBindingInfo>> GetRunningHttpsBindingsAsync(CancellationToken ct)
        {
            var server = webServers.Resolve().Server;
            var list = new List<HttpsBindingInfo>();
            foreach (var site in (await sites.ListAsync(ct)).Where(x => x.Enabled))
            {
                foreach (var binding in site.Settings.Bindings.Where(x => x.IsHttps))
                {
                    var info = Describe(site, binding, server?.Kind);
                    if (info != null)
                        list.Add(info);
                }
            }
            return list;
        }

        /// <summary>The binding as the HTTPS monitor sees it, or null when there's nothing to check</summary>
        internal HttpsBindingInfo? Describe(ManagedSite site, SiteBinding binding, WebServerKind? kind)
        {
            var host = binding.HostName == "" ? null : binding.HostName;
            var shown = $"{binding.Protocol} {binding.BindingInformation}";
            if (binding.Certificate == CertificateSource.Files)
                return new HttpsBindingInfo(site.Name, shown, host, binding.CertificatePath, FileLocation);

            return kind switch
            {
                WebServerKind.Nginx => new HttpsBindingInfo(site.Name, shown, host, Path.Combine(options.Value.AutomaticCertificateFolder(site.Id), "fullchain.pem"), CertbotLocation),
                WebServerKind.Caddy when host != null => new HttpsBindingInfo(site.Name, shown, host, host, CaddyLocation),
                _ => null,
            };
        }

        public CertificateLookup Find(HttpsBindingInfo binding)
        {
            switch (binding.Location)
            {
                case FileLocation:
                    if (!File.Exists(binding.Reference))
                        return new CertificateLookup(CertificateLookupStatus.NotFound, Description: $"The certificate file {binding.Reference} doesn't exist");
                    return PemFiles.TryLoad(binding.Reference!) is { } fromFile
                        ? CertificateLookup.Of(fromFile)
                        : new CertificateLookup(CertificateLookupStatus.NotFound, Description: $"{binding.Reference} doesn't hold a PEM certificate");

                case CertbotLocation:
                    return File.Exists(binding.Reference) && PemFiles.TryLoad(binding.Reference!) is { } fromCertbot
                        ? CertificateLookup.Of(fromCertbot)
                        : new CertificateLookup(CertificateLookupStatus.NoCertificate, Description: "No certificate yet. Request one on the site's page.");

                case CaddyLocation:
                    return FindInCaddyStorage(binding.Reference!) is { } fromCaddy
                        ? CertificateLookup.Of(fromCaddy)
                        : new CertificateLookup(CertificateLookupStatus.NotFound,
                            Description: $"Caddy has no certificate for {binding.Reference} yet. Check that the name points to this server and that ports 80 and 443 are open.");

                default:
                    return new CertificateLookup(CertificateLookupStatus.NotFound);
            }
        }

        /// <summary>The binding's certificate for the site's page</summary>
        public BindingCertificateStatus GetStatus(ManagedSite site, SiteBinding binding, int warningDays = 14)
        {
            var info = Describe(site, binding, webServers.Resolve().Server?.Kind);
            if (info == null)
                return new BindingCertificateStatus("No web server to check with", "warning");

            using var lookup = Find(info);
            var certificate = lookup.Certificate;
            if (certificate == null)
            {
                var waiting = lookup.Status == CertificateLookupStatus.NoCertificate;
                return new BindingCertificateStatus(waiting ? "Waiting for a certificate" : lookup.Description ?? "Not found", waiting ? "warning" : "danger");
            }

            var issuer = IssuerName(certificate);
            var problems = CertificateMonitorService.CheckBinding(info, lookup, warningDays, DateTime.Now).ToList();
            var level = problems.Any(x => x.Type is CertificateIssueType.Expired) ? "danger" : problems.Count > 0 ? "warning" : "success";
            var summary = problems.Count > 0
                ? string.Join(". ", problems.Select(x => x.Description))
                : $"Valid until {certificate.NotAfter:d}";
            return new BindingCertificateStatus(summary, level, certificate.NotAfter, issuer, certificate.Thumbprint, info.Location == CaddyLocation ? "Caddy" : info.Reference);
        }

        /// <summary>The newest certificate Caddy holds for the host, from any issuer, or one for its wildcard</summary>
        internal X509Certificate2? FindInCaddyStorage(string host)
        {
            var names = new List<string> { host };
            var dot = host.IndexOf('.');
            if (dot > 0)
                names.Add($"wildcard_.{host[(dot + 1)..]}");

            X509Certificate2? newest = null;
            foreach (var dataDirectory in options.Value.CaddyDataDirectories())
            {
                var certificates = Path.Combine(dataDirectory, "certificates");
                if (!Directory.Exists(certificates))
                    continue;

                try
                {
                    foreach (var issuer in Directory.EnumerateDirectories(certificates))
                    {
                        foreach (var name in names)
                        {
                            var file = Path.Combine(issuer, name, $"{name}.crt");
                            if (!File.Exists(file) || PemFiles.TryLoad(file) is not { } candidate)
                                continue;
                            if (newest == null || candidate.NotAfter > newest.NotAfter)
                            {
                                newest?.Dispose();
                                newest = candidate;
                            }
                            else
                            {
                                candidate.Dispose();
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Caddy's own folder, which the panel may not be able to read when it doesn't run as root
                }

                // The first folder that holds certificates is the one Caddy uses
                if (newest != null)
                    break;
            }
            return newest;
        }

        static string IssuerName(X509Certificate2 certificate)
        {
            var organization = certificate.IssuerName.EnumerateRelativeDistinguishedNames()
                .FirstOrDefault(x => x.GetSingleElementType().Value == "2.5.4.10")?.GetSingleElementValue();
            return organization ?? certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: true);
        }
    }

    internal static class PemFiles
    {
        /// <summary>The first certificate in a PEM file, such as the site's own in fullchain.pem, or null</summary>
        public static X509Certificate2? TryLoad(string path)
        {
            try
            {
                return X509Certificate2.CreateFromPem(File.ReadAllText(path));
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }
    }
}
