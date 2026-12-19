using IIGO.Linux.Sites;

namespace IIGO.Linux.Tests
{
    public class SiteValidatorTests
    {
        static SiteSettings Static(string root = "/var/www/site", params SiteBinding[] bindings) =>
            new() { RootPath = root, Bindings = bindings.Length > 0 ? [.. bindings] : [new SiteBinding { HostName = "example.com" }] };

        static Dictionary<string, string> Check(SiteSettings settings, IEnumerable<ManagedSite>? others = null, bool automatic = true, string name = "Site") =>
            SiteValidator.Validate(name, settings, others ?? [], automatic);

        [Theory]
        [InlineData("/var/www/site; include /etc/shadow")]
        [InlineData("/var/www/site }")]
        [InlineData("/var/www/my site")]
        [InlineData("/var/www/../../etc")]
        [InlineData("/var/www/\"quoted\"")]
        [InlineData("relative/path")]
        [InlineData("/var/www/$document_root")]
        [InlineData("/var/www/site\nserver { }")]
        public void RootPath_RefusesAnythingThatCouldAddDirectives(string root) =>
            Assert.Contains("RootPath", Check(Static(root)).Keys);

        [Theory]
        [InlineData("exa mple.com")]
        [InlineData("example.com;")]
        [InlineData("example.com\nserver_name evil")]
        [InlineData("-example.com")]
        [InlineData("ex*ample.com")]
        public void HostName_RefusesInvalidNames(string host) =>
            Assert.Contains("Bindings[0]", Check(Static(bindings: new SiteBinding { HostName = host })).Keys);

        [Theory]
        [InlineData("http://127.0.0.1:5000; deny all")]
        [InlineData("ftp://127.0.0.1")]
        [InlineData("http://user:pass@127.0.0.1:5000")]
        [InlineData("http://127.0.0.1:5000/?x=1")]
        [InlineData("http://127.0.0.1:5000/a b")]
        [InlineData("127.0.0.1:5000")]
        public void Upstream_RefusesAnythingButAnAppAddress(string upstream) =>
            Assert.Contains("Upstream", Check(new SiteSettings
            {
                ContentKind = SiteContentKind.Proxy,
                Upstream = upstream,
                Bindings = [new SiteBinding()],
            }).Keys);

        [Fact]
        public void Values_AreNormalized()
        {
            var settings = new SiteSettings
            {
                ContentKind = SiteContentKind.Proxy,
                Upstream = " HTTP://LocalHost:5000/App/ ",
                Bindings = [new SiteBinding { Protocol = "HTTP", Address = "0.0.0.0", HostName = " Example.COM. " }],
                Locations = [new SiteLocation { Path = "images/", Target = "/srv/images/" }],
                IpRestriction = new IpRestriction { Mode = IpRestrictionMode.BlockListed, Addresses = [" 10.0.0.0/8 ", "10.0.0.0/8", ""] },
            };

            Assert.Empty(Check(settings));
            Assert.Equal("http://localhost:5000/App", settings.Upstream);
            Assert.Equal(("http", "*", "example.com"), (settings.Bindings[0].Protocol, settings.Bindings[0].Address, settings.Bindings[0].HostName));
            Assert.Equal(("/images", "/srv/images"), (settings.Locations[0].Path, settings.Locations[0].Target));
            Assert.Equal(["10.0.0.0/8"], settings.IpRestriction.Addresses);
        }

        [Fact]
        public void Binding_UsedByAnotherSiteIsRefused()
        {
            var other = new ManagedSite { Id = 5, Name = "Other", Settings = Static() };
            var errors = Check(Static(bindings: new SiteBinding { HostName = "EXAMPLE.com" }), [other]);
            Assert.Contains("The site Other already uses", errors["Bindings[0]"]);
        }

        [Fact]
        public void Binding_ListedTwiceIsRefused() =>
            Assert.Contains("listed twice", Check(Static(bindings: [new SiteBinding(), new SiteBinding()]))["Bindings[1]"]);

        [Fact]
        public void Port_CantServeHttpAndHttps()
        {
            var https = new SiteBinding { Protocol = "https", Port = 80, Certificate = CertificateSource.Files, CertificatePath = "/c.pem", KeyPath = "/k.pem" };
            Assert.Contains("both http and https", Check(Static(bindings: [new SiteBinding(), https]))["Bindings[1]"]);
        }

        [Fact]
        public void AutomaticCertificate_NeedsSupportAHostAndNoWildcard()
        {
            SiteSettings With(string host) => Static(bindings: new SiteBinding { Protocol = "https", Port = 443, HostName = host });

            Assert.Contains("can't get certificates by itself", Check(With("example.com"), automatic: false)["Bindings[0]"]);
            Assert.Contains("needs a host name", Check(With(""))["Bindings[0]"]);
            Assert.Contains("Wildcard", Check(With("*.example.com"))["Bindings[0]"]);
            Assert.Empty(Check(With("example.com")));
        }

        [Fact]
        public void CertificateFiles_MustBeSafePaths()
        {
            var binding = new SiteBinding { Protocol = "https", Port = 443, HostName = "example.com", Certificate = CertificateSource.Files, CertificatePath = "/etc/ssl/c.pem;", KeyPath = "/etc/ssl/k.pem" };
            Assert.Contains("Bindings[0]", Check(Static(bindings: binding), automatic: false).Keys);
        }

        [Fact]
        public void Http_DropsCertificateSettings()
        {
            var binding = new SiteBinding { Certificate = CertificateSource.Files, CertificatePath = "/c.pem", KeyPath = "/k.pem" };
            Assert.Empty(Check(Static(bindings: binding)));
            Assert.Null(binding.CertificatePath);
        }

        [Fact]
        public void Hsts_PreloadNeedsSubdomainsAndAYear()
        {
            var settings = Static(bindings: new SiteBinding { Protocol = "https", Port = 443, HostName = "example.com" });
            settings.Hsts = new HstsOptions { Enabled = true, Preload = true, MaxAge = 600, IncludeSubDomains = true };
            Assert.Contains("Hsts", Check(settings).Keys);
        }

        [Fact]
        public void Hsts_NeedsAnHttpsBinding()
        {
            var settings = Static();
            settings.Hsts.RedirectHttpToHttps = true;
            Assert.Contains("https binding", Check(settings)["Hsts"]);
        }

        [Fact]
        public void IpRestriction_AllowListNeedsAnAddressAndValidEntries()
        {
            var settings = Static();
            settings.IpRestriction = new IpRestriction { Mode = IpRestrictionMode.AllowListed };
            Assert.Contains("at least one", Check(settings)["IpRestriction"]);

            settings.IpRestriction.Addresses = ["10.0.0.1/8"];
            Assert.Contains("isn't an IP address", Check(settings)["IpRestriction"]);
        }

        [Theory]
        [InlineData("/.well-known/acme")]
        [InlineData("/a b")]
        [InlineData("/x;y")]
        public void Location_RefusesReservedAndUnsafePaths(string path)
        {
            var settings = Static();
            settings.Locations = [new SiteLocation { Path = path, Target = "/srv/x" }];
            Assert.Contains("Locations[0]", Check(settings).Keys);
        }

        [Fact]
        public void Name_IsRequiredAndSingleLine()
        {
            Assert.Contains("Name", Check(Static(), name: " ").Keys);
            Assert.Contains("Name", Check(Static(), name: "a\nb").Keys);
        }

        [Fact]
        public void Bindings_AtLeastOne() =>
            Assert.Contains("Bindings", Check(new SiteSettings { RootPath = "/var/www" }).Keys);
    }
}
