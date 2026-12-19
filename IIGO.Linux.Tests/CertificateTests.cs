using IIGO.Linux.Certificates;
using IIGO.Linux.Services;
using IIGO.Linux.Sites;
using IIGO.Linux.WebServers;
using IIGO.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace IIGO.Linux.Tests
{
    /// <summary>Where the HTTPS monitor and the site page find each binding's certificate</summary>
    public class CertificateTests : IDisposable
    {
        readonly TempFolder folder = new();
        readonly ServiceProvider services;

        public CertificateTests()
        {
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddSingleton<ICommandRunner>(new FakeCommandRunner());
            collection.AddDbContextFactory<SitesDbContext>(options => options.UseSqlite(
                $"Data Source={Path.Combine(folder.Path, "test.db")};Pooling=false", x => x.MigrationsHistoryTable(SitesDbContext.MigrationsHistoryTable)));
            collection.Configure<WebServerOptions>(options =>
            {
                options.Kind = "nginx";
                options.NginxDirectory = Path.Combine(folder.Path, "nginx");
                options.LetsEncryptDirectory = Path.Combine(folder.Path, "letsencrypt");
                options.CaddyDataDirectory = Path.Combine(folder.Path, "caddy");
            });
            collection.AddSingleton<WebServerProvider>();
            collection.AddSingleton<SiteService>();
            collection.AddSingleton<LinuxSiteCertificates>();
            services = collection.BuildServiceProvider();
        }

        public void Dispose()
        {
            services.Dispose();
            folder.Dispose();
        }

        LinuxSiteCertificates Certificates => services.GetRequiredService<LinuxSiteCertificates>();

        static readonly DateTime Now = DateTime.Now;

        static HttpsBindingInfo Binding(string? host = "panel.example.com") => new("Panel", "https *:443:panel.example.com", host, null, null);

        static X509Certificate2 Certificate(string name, int days)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(name);
            request.CertificateExtensions.Add(san.Build());
            var notAfter = DateTimeOffset.Now.AddDays(days);
            return request.CreateSelfSigned(notAfter.AddDays(-90), notAfter);
        }

        [Fact]
        public void CheckBinding_AGoodCertificateHasNoIssues()
        {
            using var lookup = CertificateLookup.Of(Certificate("panel.example.com", 60));
            Assert.Empty(CertificateMonitorService.CheckBinding(Binding(), lookup, 14, Now));
        }

        [Theory]
        [InlineData(5, CertificateIssueType.Expiring)]
        [InlineData(-1, CertificateIssueType.Expired)]
        public void CheckBinding_FindsExpiry(int days, CertificateIssueType type)
        {
            using var lookup = CertificateLookup.Of(Certificate("panel.example.com", days));
            Assert.Equal(type, Assert.Single(CertificateMonitorService.CheckBinding(Binding(), lookup, 14, Now)).Type);
        }

        [Fact]
        public void CheckBinding_FindsAHostTheCertificateDoesNotCover()
        {
            using var lookup = CertificateLookup.Of(Certificate("other.example.com", 60));
            Assert.Equal(CertificateIssueType.HostMismatch, Assert.Single(CertificateMonitorService.CheckBinding(Binding(), lookup, 14, Now)).Type);
        }

        [Theory]
        [InlineData(CertificateLookupStatus.NoCertificate, CertificateIssueType.NoCertificate)]
        [InlineData(CertificateLookupStatus.NotFound, CertificateIssueType.NotFound)]
        public void CheckBinding_ReportsAMissingCertificate(CertificateLookupStatus status, CertificateIssueType type)
        {
            using var lookup = new CertificateLookup(status, Description: "Why");
            var issue = Assert.Single(CertificateMonitorService.CheckBinding(Binding(), lookup, 14, Now));
            Assert.Equal(type, issue.Type);
            Assert.Equal("Why", issue.Description);
        }

        [Fact]
        public void Files_AreReadFromTheBindingsPath()
        {
            var (certificate, key) = TestCertificates.WritePem(folder.Path);
            var site = new ManagedSite { Id = 3, Name = "Panel" };
            var binding = new SiteBinding { Protocol = "https", Port = 443, HostName = "panel.example.com", Certificate = CertificateSource.Files, CertificatePath = certificate, KeyPath = key };

            var info = Certificates.Describe(site, binding, WebServerKind.Nginx)!;
            using var lookup = Certificates.Find(info);

            Assert.Equal(CertificateLookupStatus.Found, lookup.Status);
            Assert.Equal("CN=panel.example.com", lookup.Certificate!.Subject);
            Assert.Empty(CertificateMonitorService.CheckBinding(info, lookup, 14, Now));
        }

        [Fact]
        public void Files_ThatAreMissingAreNotFound()
        {
            var site = new ManagedSite { Id = 3, Name = "Panel" };
            var binding = new SiteBinding { Protocol = "https", Port = 443, Certificate = CertificateSource.Files, CertificatePath = "/nowhere/cert.pem", KeyPath = "/nowhere/key.pem" };

            using var lookup = Certificates.Find(Certificates.Describe(site, binding, WebServerKind.Nginx)!);

            Assert.Equal(CertificateLookupStatus.NotFound, lookup.Status);
        }

        [Fact]
        public void Certbot_IsWaitingUntilItHasTheCertificate()
        {
            var site = new ManagedSite { Id = 7, Name = "Blog" };
            var binding = new SiteBinding { Protocol = "https", Port = 443, HostName = "panel.example.com" };
            var info = Certificates.Describe(site, binding, WebServerKind.Nginx)!;

            using (var waiting = Certificates.Find(info))
                Assert.Equal(CertificateLookupStatus.NoCertificate, waiting.Status);

            var live = Path.Combine(folder.Path, "letsencrypt", "live", "iigo-7");
            Directory.CreateDirectory(live);
            var (certificate, _) = TestCertificates.WritePem(live);
            File.Move(certificate, Path.Combine(live, "fullchain.pem"));

            using var found = Certificates.Find(info);
            Assert.Equal(CertificateLookupStatus.Found, found.Status);
        }

        [Fact]
        public void Caddy_FindsTheNewestCertificateFromAnyIssuerOrAWildcard()
        {
            void Store(string issuer, string name, int days)
            {
                var path = Path.Combine(folder.Path, "caddy", "certificates", issuer, name);
                Directory.CreateDirectory(path);
                using var certificate = Certificate(name.Replace("wildcard_", "*"), days);
                File.WriteAllText(Path.Combine(path, $"{name}.crt"), certificate.ExportCertificatePem());
            }
            Store("acme-v02.api.letsencrypt.org-directory", "panel.example.com", 20);
            Store("acme.zerossl.com-v2-dv90", "panel.example.com", 80);
            Store("acme-v02.api.letsencrypt.org-directory", "wildcard_.example.org", 50);

            using var newest = Certificates.FindInCaddyStorage("panel.example.com");
            using var wildcard = Certificates.FindInCaddyStorage("www.example.org");
            using var none = Certificates.FindInCaddyStorage("nothing.example.net");

            Assert.NotNull(newest);
            Assert.True(newest.NotAfter > DateTime.Now.AddDays(70));
            Assert.Equal("CN=*.example.org", wildcard?.Subject);
            Assert.Null(none);
        }

        [Fact]
        public void Caddy_SkipsBindingsWithoutAHostName()
        {
            var site = new ManagedSite { Id = 1, Name = "Any" };
            Assert.Null(Certificates.Describe(site, new SiteBinding { Protocol = "https", Port = 443 }, WebServerKind.Caddy));
        }
    }
}
