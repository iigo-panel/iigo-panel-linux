using IIGO.Linux.Backends;
using IIGO.Linux.Sites;
using IIGO.Linux.WebServers;
using System.Runtime.CompilerServices;

namespace IIGO.Linux.Tests
{
    /// <summary>
    /// The files the panel writes, compared with reviewed copies in Golden/. After a deliberate change, run the tests
    /// with UPDATE_GOLDEN=1 to rewrite the copies, then review the diff.
    /// </summary>
    public class RendererGoldenTests
    {
        // No automatic certificate exists unless a test says so
        static readonly NginxRenderOptions Nginx = new("/var/log/nginx", "/var/www/iigo-acme", Http2Directive: false, CertificateExists: _ => false);
        static readonly CaddyRenderOptions Caddy = new("/var/log/caddy");

        public static TheoryData<string> NginxSites => ["basic", "full", "proxy", "php"];
        public static TheoryData<string> CaddySites => ["basic", "full", "proxy", "automatic", "php"];

        static ManagedSite Site(string name) => name switch
        {
            "basic" => SampleSites.Basic(),
            "full" => SampleSites.Full(),
            "proxy" => SampleSites.Proxy(),
            "automatic" => SampleSites.Automatic(),
            "php" => SampleSites.Php(),
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };

        [Theory]
        [MemberData(nameof(NginxSites))]
        public void Nginx_MatchesGolden(string name) =>
            Compare($"{name}.nginx.conf", NginxConfigRenderer.Render(Site(name), Nginx));

        [Fact]
        public void Nginx_NewerVersionsUseTheHttp2Directive() =>
            Compare("full.nginx-1.25.conf", NginxConfigRenderer.Render(SampleSites.Full(), Nginx with { Http2Directive = true }));

        [Fact]
        public void Nginx_AutomaticCertificateWaitsForCertbot() =>
            Compare("automatic-pending.nginx.conf", NginxConfigRenderer.Render(SampleSites.Automatic(), Nginx));

        [Fact]
        public void Nginx_AutomaticCertificateFromCertbot() =>
            Compare("automatic-ready.nginx.conf", NginxConfigRenderer.Render(SampleSites.Automatic(), Nginx with { CertificateExists = _ => true }));

        [Fact]
        public void Nginx_NoRedirectToHttpsWhileTheCertificateIsPending()
        {
            var site = SampleSites.Automatic();
            site.Settings.Hsts.RedirectHttpToHttps = true;

            var pending = NginxConfigRenderer.Render(site, Nginx);
            var ready = NginxConfigRenderer.Render(site, Nginx with { CertificateExists = _ => true });

            Assert.DoesNotContain("return 301", pending);
            Assert.Contains("waits for its certificate", pending);
            Assert.Contains("location ^~ /.well-known/acme-challenge/", pending);
            Assert.Contains("return 301 https://", ready);
            Assert.Contains("ssl_certificate /etc/letsencrypt/live/iigo-4/fullchain.pem;", ready);
        }

        [Fact]
        public void Systemd_MatchesGolden()
        {
            var backend = SampleBackends.Program();
            Compare("shop-api.service", SystemdUnitRenderer.Render(backend, "/etc/iigo-panel/backends/iigo-backend-shop-api.env"));
            Compare("shop-api.env", SystemdUnitRenderer.RenderEnvironment(backend));
        }

        [Fact]
        public void PhpFpm_MatchesGolden() =>
            Compare("wordpress.pool.conf", PhpFpmPoolRenderer.Render(SampleBackends.Php(), "/run/php/iigo-wordpress.sock", "www-data"));

        [Theory]
        [InlineData(1, 1, 1, 1)]
        [InlineData(2, 1, 1, 1)]
        [InlineData(5, 1, 1, 2)]
        [InlineData(20, 5, 7, 10)]
        public void PhpFpm_SpareServersSuitPhpFpm(int children, int minSpare, int start, int maxSpare)
        {
            var backend = SampleBackends.Php();
            backend.Settings.MaxChildren = children;
            var text = PhpFpmPoolRenderer.Render(backend, "/run/php/iigo-wordpress.sock", "www-data");

            Assert.Contains($"pm.min_spare_servers = {minSpare}\n", text);
            Assert.Contains($"pm.start_servers = {start}\n", text);
            Assert.Contains($"pm.max_spare_servers = {maxSpare}\n", text);
        }

        [Fact]
        public void Renderers_RefuseABackendThatSkippedValidation()
        {
            var backend = SampleBackends.Program();
            backend.Settings.Command = "/usr/bin/app\nExecStartPre=/bin/sh -c evil";
            Assert.Throws<InvalidOperationException>(() => SystemdUnitRenderer.Render(backend, "/x.env"));

            backend = SampleBackends.Program();
            backend.Settings.Environment[0].Value = "a\nLD_PRELOAD=/tmp/x.so";
            Assert.Throws<InvalidOperationException>(() => SystemdUnitRenderer.RenderEnvironment(backend));
        }

        [Theory]
        [MemberData(nameof(CaddySites))]
        public void Caddy_MatchesGolden(string name) =>
            Compare($"{name}.caddy", CaddyConfigRenderer.Render(Site(name), Caddy));

        [Fact]
        public void Renderers_RefuseAValueThatSkippedValidation()
        {
            var site = new ManagedSite
            {
                Id = 9,
                Name = "Bad",
                Settings = new SiteSettings { RootPath = "/var/www; include /etc/shadow", Bindings = [new SiteBinding()] },
            };
            Assert.Throws<InvalidOperationException>(() => NginxConfigRenderer.Render(site, Nginx));
            Assert.Throws<InvalidOperationException>(() => CaddyConfigRenderer.Render(site, Caddy));
        }

        [Fact]
        public void Header_KeepsANameWithSymbolsOnOneCommentLine()
        {
            var site = SampleSites.Basic();
            site.Name = "Café } { # \"quoted\"";
            var text = NginxConfigRenderer.Render(site, Nginx);
            Assert.Contains("# Site: Café } { # \"quoted\" (id 1)\n", text);
        }

        internal static void Compare(string file, string actual, [CallerFilePath] string source = "")
        {
            // The source folder when run from a checkout; the copy next to the tests when run from a published build
            var folder = Path.Combine(Path.GetDirectoryName(source)!, "Golden");
            var update = Environment.GetEnvironmentVariable("UPDATE_GOLDEN") == "1";
            if (!update && !Directory.Exists(folder))
                folder = Path.Combine(AppContext.BaseDirectory, "Golden");
            var path = Path.Combine(folder, file);
            if (update)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, actual);
                return;
            }
            Assert.True(File.Exists(path), $"{path} doesn't exist. Run the tests with UPDATE_GOLDEN=1 to create it, then review it.");
            Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), actual);
        }
    }
}
