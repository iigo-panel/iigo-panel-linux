using IIGO.Linux.Sites;

namespace IIGO.Linux.Tests
{
    /// <summary>Sites used by the renderer tests, each checked by the validator first as the panel would</summary>
    internal static class SampleSites
    {
        public static ManagedSite Validated(int id, string name, SiteSettings settings, bool automaticCertificates = true)
        {
            var errors = SiteValidator.Validate(name, settings, [], automaticCertificates);
            Assert.True(errors.Count == 0, string.Join("; ", errors.Select(x => $"{x.Key}: {x.Value}")));
            return new ManagedSite { Id = id, Name = name, Settings = settings };
        }

        /// <summary>The smallest site: files from a folder on one host name</summary>
        public static ManagedSite Basic() => Validated(1, "Example", new SiteSettings
        {
            RootPath = "/var/www/example",
            Bindings = [new SiteBinding { HostName = "Example.com" }],
        });

        /// <summary>
        /// Everything at once: https from files with HSTS and the redirect, a second host, an extra port, a folder, two
        /// proxies (one keeping its prefix, one to an address with a path), an allow list and limits.
        /// </summary>
        public static ManagedSite Full() => Validated(2, "Shop", new SiteSettings
        {
            RootPath = "/srv/shop/public",
            Bindings =
            [
                new SiteBinding { HostName = "shop.example.com" },
                new SiteBinding { HostName = "www.shop.example.com" },
                new SiteBinding
                {
                    Protocol = "https", Port = 443, HostName = "shop.example.com", Certificate = CertificateSource.Files,
                    CertificatePath = "/etc/letsencrypt/live/shop.example.com/fullchain.pem",
                    KeyPath = "/etc/letsencrypt/live/shop.example.com/privkey.pem",
                },
                new SiteBinding
                {
                    Protocol = "https", Port = 443, HostName = "www.shop.example.com", Certificate = CertificateSource.Files,
                    CertificatePath = "/etc/letsencrypt/live/shop.example.com/fullchain.pem",
                    KeyPath = "/etc/letsencrypt/live/shop.example.com/privkey.pem",
                },
                new SiteBinding { Port = 8080 },
            ],
            Locations =
            [
                new SiteLocation { Path = "images", Kind = LocationKind.Directory, Target = "/srv/shop/images/" },
                new SiteLocation { Path = "/api", Kind = LocationKind.Proxy, Target = "http://127.0.0.1:5001" },
                new SiteLocation { Path = "/legacy/admin", Kind = LocationKind.Proxy, Target = "http://127.0.0.1:5002/old", StripPrefix = false },
            ],
            IpRestriction = new IpRestriction { Mode = IpRestrictionMode.AllowListed, Addresses = ["203.0.113.7", "10.0.0.0/8", "2001:db8::/32"] },
            Hsts = new HstsOptions { Enabled = true, MaxAge = 31536000, IncludeSubDomains = true, Preload = true, RedirectHttpToHttps = true },
            Limits = new SiteLimits { MaxBodySizeMb = 50, ProxyTimeoutSeconds = 120 },
        });

        /// <summary>An app behind a proxy, on one IPv4 and one IPv6 address, with a block list and no logs</summary>
        public static ManagedSite Proxy() => Validated(3, "Orders API", new SiteSettings
        {
            ContentKind = SiteContentKind.Proxy,
            Upstream = "http://localhost:5000/",
            Bindings =
            [
                new SiteBinding { Address = "10.0.0.5", Port = 8080 },
                new SiteBinding
                {
                    Protocol = "https", Address = "2001:db8::10", Port = 8443, HostName = "orders.example.net", Certificate = CertificateSource.Files,
                    CertificatePath = "/etc/ssl/orders/cert.pem", KeyPath = "/etc/ssl/orders/key.pem",
                },
            ],
            IpRestriction = new IpRestriction { Mode = IpRestrictionMode.BlockListed, Addresses = ["198.51.100.23"] },
            Logging = false,
        });

        /// <summary>PHP run by a PHP-FPM backend, with https from files and a longer timeout for slow scripts</summary>
        public static ManagedSite Php() => Validated(5, "WordPress", new SiteSettings
        {
            ContentKind = SiteContentKind.Php,
            RootPath = "/var/www/wordpress",
            Backend = "wordpress",
            Bindings =
            [
                new SiteBinding { HostName = "news.example.com" },
                new SiteBinding
                {
                    Protocol = "https", Port = 443, HostName = "news.example.com", Certificate = CertificateSource.Files,
                    CertificatePath = "/etc/ssl/news/fullchain.pem", KeyPath = "/etc/ssl/news/privkey.pem",
                },
            ],
            Locations = [new SiteLocation { Path = "/files", Kind = LocationKind.Directory, Target = "/srv/news-files" }],
            Hsts = new HstsOptions { RedirectHttpToHttps = true },
            Limits = new SiteLimits { MaxBodySizeMb = 64, ProxyTimeoutSeconds = 300 },
        });

        /// <summary>An automatic certificate, plus http on the same host without a redirect</summary>
        public static ManagedSite Automatic() => Validated(4, "Blog", new SiteSettings
        {
            RootPath = "/var/www/blog",
            Bindings =
            [
                new SiteBinding { HostName = "blog.example.org" },
                new SiteBinding { Protocol = "https", Port = 443, HostName = "blog.example.org" },
            ],
            Hsts = new HstsOptions { Enabled = true, MaxAge = 600 },
        });
    }
}
