using IIGO.Linux.Services;
using IIGO.Linux.Sites;
using IIGO.Linux.WebServers;
using Microsoft.Extensions.Logging.Abstractions;

namespace IIGO.Linux.Tests
{
    /// <summary>The drivers against a fake nginx and Caddy: the files they write and how they recover</summary>
    public class WebServerDriverTests : IDisposable
    {
        readonly TempFolder folder = new();
        readonly FakeCommandRunner commands = new();

        public void Dispose() => folder.Dispose();

        WebServerOptions Options(bool systemd = true) => new()
        {
            NginxDirectory = Path.Combine(folder.Path, "nginx"),
            CaddyFile = Path.Combine(folder.Path, "caddy", "Caddyfile"),
            UseSystemd = systemd,
        };

        NginxWebServer Nginx(bool debian = true, bool systemd = true)
        {
            var options = Options(systemd);
            Directory.CreateDirectory(Path.Combine(options.NginxDirectory, debian ? "sites-available" : "conf.d"));
            if (debian)
                Directory.CreateDirectory(Path.Combine(options.NginxDirectory, "sites-enabled"));
            return new NginxWebServer(commands, options, NullLogger<NginxWebServer>.Instance);
        }

        CaddyWebServer Caddy(string caddyfile = ":80 {\n\troot * /usr/share/caddy\n\tfile_server\n}\n")
        {
            var options = Options();
            Directory.CreateDirectory(Path.GetDirectoryName(options.CaddyFile)!);
            File.WriteAllText(options.CaddyFile, caddyfile);
            return new CaddyWebServer(commands, options, NullLogger<CaddyWebServer>.Instance);
        }

        string NginxPath(params string[] parts) => Path.Combine([folder.Path, "nginx", .. parts]);

        static bool LinksSupported()
        {
            if (!OperatingSystem.IsWindows())
                return true;
            // Windows needs Developer Mode or admin rights for symbolic links
            var test = Path.Combine(Path.GetTempPath(), $"iigo-link-{Guid.NewGuid():N}");
            try
            {
                File.CreateSymbolicLink(test, Path.GetTempPath());
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            finally
            {
                if (new FileInfo(test).LinkTarget != null)
                    File.Delete(test);
            }
        }

        [Fact]
        public async Task Nginx_Debian_WritesTheFileAndLinkThenChecksAndReloads()
        {
            Assert.SkipUnless(LinksSupported(), "Symbolic links need Developer Mode on Windows");
            var nginx = Nginx();
            var site = SampleSites.Basic();

            var result = await nginx.ApplyAsync(site, TestContext.Current.CancellationToken);

            Assert.True(result.Reloaded);
            var available = NginxPath("sites-available", "iigo-1.conf");
            Assert.Equal(nginx.Render(site), File.ReadAllText(available));
            Assert.Equal(available, new FileInfo(NginxPath("sites-enabled", "iigo-1.conf")).LinkTarget);
            Assert.Equal(["nginx -v", "nginx -t", "systemctl is-active nginx", "systemctl reload nginx"], commands.Commands);
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead, File.GetUnixFileMode(available));
        }

        [Fact]
        public async Task Nginx_Debian_StoppingRemovesOnlyTheLink()
        {
            Assert.SkipUnless(LinksSupported(), "Symbolic links need Developer Mode on Windows");
            var nginx = Nginx();
            var site = SampleSites.Basic();
            await nginx.ApplyAsync(site, TestContext.Current.CancellationToken);

            site.Enabled = false;
            await nginx.ApplyAsync(site, TestContext.Current.CancellationToken);

            Assert.True(File.Exists(NginxPath("sites-available", "iigo-1.conf")));
            Assert.False(File.Exists(NginxPath("sites-enabled", "iigo-1.conf")));
        }

        [Fact]
        public async Task Nginx_ConfD_FileIsThereOnlyWhileStarted()
        {
            var nginx = Nginx(debian: false);
            var site = SampleSites.Basic();
            var path = NginxPath("conf.d", "iigo-1.conf");

            await nginx.ApplyAsync(site, TestContext.Current.CancellationToken);
            Assert.True(File.Exists(path));

            site.Enabled = false;
            await nginx.ApplyAsync(site, TestContext.Current.CancellationToken);
            Assert.False(File.Exists(path));
        }

        [Fact]
        public async Task Nginx_RefusedChangePutsThePreviousFileBack()
        {
            var nginx = Nginx(debian: false);
            var site = SampleSites.Basic();
            await nginx.ApplyAsync(site, TestContext.Current.CancellationToken);
            var path = NginxPath("conf.d", "iigo-1.conf");
            var before = File.ReadAllText(path);

            commands.Commands.Clear();
            commands.Respond = command => command == "nginx -t"
                ? new CommandResult(1, "", "nginx: [emerg] unknown directive \"bogus\" in iigo-1.conf:12\nnginx: configuration file /etc/nginx/nginx.conf test failed\n")
                : new CommandResult(0, "", "");
            site.Settings.RootPath = "/var/www/other";

            var ex = await Assert.ThrowsAsync<WebServerException>(() => nginx.ApplyAsync(site, TestContext.Current.CancellationToken));

            Assert.Contains("refused the change", ex.Message);
            Assert.Contains("unknown directive", ex.Output);
            Assert.Equal(before, File.ReadAllText(path));
            Assert.DoesNotContain(commands.Commands, x => x.Contains("reload"));
            Assert.Single(Directory.GetFiles(NginxPath("conf.d")));
        }

        [Fact]
        public async Task Nginx_RefusedNewSiteLeavesNoFile()
        {
            var nginx = Nginx(debian: false);
            commands.Respond = command => command == "nginx -t" ? new CommandResult(1, "", "failed") : new CommandResult(0, "", "");

            await Assert.ThrowsAsync<WebServerException>(() => nginx.ApplyAsync(SampleSites.Basic(), TestContext.Current.CancellationToken));

            Assert.Empty(Directory.GetFiles(NginxPath("conf.d")));
        }

        [Fact]
        public async Task Nginx_FailedReloadPutsThePreviousFileBackAndReloadsAgain()
        {
            var nginx = Nginx(debian: false);
            commands.Respond = command => command == "systemctl reload nginx" ? new CommandResult(1, "", "Job for nginx.service failed.") : new CommandResult(0, "", "");

            var ex = await Assert.ThrowsAsync<WebServerException>(() => nginx.ApplyAsync(SampleSites.Basic(), TestContext.Current.CancellationToken));

            Assert.Contains("didn't reload", ex.Message);
            Assert.Empty(Directory.GetFiles(NginxPath("conf.d")));
            Assert.Equal(2, commands.Commands.Count(x => x == "systemctl reload nginx"));
        }

        [Fact]
        public async Task Nginx_NotRunningSavesWithoutReloading()
        {
            var nginx = Nginx(debian: false);
            commands.Respond = command => command == "systemctl is-active nginx" ? new CommandResult(3, "inactive\n", "") : new CommandResult(0, "", "");

            var result = await nginx.ApplyAsync(SampleSites.Basic(), TestContext.Current.CancellationToken);

            Assert.False(result.Reloaded);
            Assert.Contains("isn't running", result.Notice);
            Assert.DoesNotContain("systemctl reload nginx", commands.Commands);
        }

        [Fact]
        public async Task Nginx_WithoutSystemdSignalsNginx()
        {
            var nginx = Nginx(debian: false, systemd: false);
            await nginx.ApplyAsync(SampleSites.Basic(), TestContext.Current.CancellationToken);
            Assert.Contains("nginx -s reload", commands.Commands);
        }

        [Fact]
        public async Task Nginx_UnchangedFileIsNotReloaded()
        {
            var nginx = Nginx(debian: false);
            await nginx.ApplyAsync(SampleSites.Basic(), TestContext.Current.CancellationToken);
            commands.Commands.Clear();

            var result = await nginx.ApplyAsync(SampleSites.Basic(), TestContext.Current.CancellationToken);

            Assert.Equal("Nothing changed.", result.Notice);
            Assert.Empty(commands.Commands);
        }

        [Fact]
        public async Task Nginx_NewVersionSwitchesToTheHttp2Directive()
        {
            var nginx = Nginx(debian: false);
            commands.Respond = command => command == "nginx -v" ? new CommandResult(0, "", "nginx version: nginx/1.27.3\n") : new CommandResult(0, "", "");

            var status = await nginx.GetStatusAsync(TestContext.Current.CancellationToken);

            Assert.Equal("1.27.3", status.Version);
            Assert.Contains("http2 on;", nginx.Render(SampleSites.Full()));
        }

        [Fact]
        public async Task Nginx_RemoveDeletesEveryFile()
        {
            var nginx = Nginx(debian: false);
            var site = SampleSites.Basic();
            await nginx.ApplyAsync(site, TestContext.Current.CancellationToken);

            await nginx.RemoveAsync(site, TestContext.Current.CancellationToken);

            Assert.Empty(Directory.GetFiles(NginxPath("conf.d")));
        }

        [Fact]
        public async Task Nginx_ListsHandWrittenSitesButNotItsOwn()
        {
            var nginx = Nginx(debian: false);
            await nginx.ApplyAsync(SampleSites.Basic(), TestContext.Current.CancellationToken);
            File.WriteAllText(NginxPath("conf.d", "legacy.conf"), "server {\n    listen 80;\n    server_name legacy.example.com www.legacy.example.com; # old\n}\n");
            File.WriteAllText(NginxPath("conf.d", "gzip.conf"), "gzip on;\n");
            File.WriteAllText(NginxPath("conf.d", "notes.txt"), "server {}\n");

            var sites = await nginx.GetUnmanagedSitesAsync(TestContext.Current.CancellationToken);

            var site = Assert.Single(sites);
            Assert.EndsWith("legacy.conf", site.File);
            Assert.Equal(["legacy.example.com", "www.legacy.example.com", "port 80"], site.Addresses);
        }

        [Fact]
        public async Task Caddy_RefusesToWriteUntilItsSitesAreIncluded()
        {
            var caddy = Caddy();
            var ex = await Assert.ThrowsAsync<WebServerException>(() => caddy.ApplyAsync(SampleSites.Basic(), TestContext.Current.CancellationToken));
            Assert.Contains("doesn't load the panel's sites", ex.Message);
            Assert.Empty(commands.Commands);
        }

        [Fact]
        public async Task Caddy_IncludeAddsTheImportLineOnce()
        {
            var caddy = Caddy();

            await caddy.IncludeSitesAsync(TestContext.Current.CancellationToken);
            var second = await caddy.IncludeSitesAsync(TestContext.Current.CancellationToken);

            var text = File.ReadAllText(Options().CaddyFile);
            Assert.StartsWith(":80 {", text);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "import iigo/\\*\\.caddy"));
            Assert.Contains("already", second.Notice);
            Assert.Contains($"caddy validate --config {Options().CaddyFile} --adapter caddyfile", commands.Commands);
        }

        [Fact]
        public async Task Caddy_RefusedIncludePutsTheCaddyfileBack()
        {
            var caddy = Caddy();
            var before = File.ReadAllText(Options().CaddyFile);
            commands.Respond = command => command.StartsWith("caddy validate", StringComparison.Ordinal) ? new CommandResult(1, "", "Error: adapting config") : new CommandResult(0, "", "");

            await Assert.ThrowsAsync<WebServerException>(() => caddy.IncludeSitesAsync(TestContext.Current.CancellationToken));

            Assert.Equal(before, File.ReadAllText(Options().CaddyFile));
        }

        [Fact]
        public async Task Caddy_WritesStartedSitesInTheIigoFolder()
        {
            var caddy = Caddy();
            await caddy.IncludeSitesAsync(TestContext.Current.CancellationToken);
            var site = SampleSites.Automatic();
            var path = Path.Combine(folder.Path, "caddy", "iigo", "iigo-4.caddy");

            await caddy.ApplyAsync(site, TestContext.Current.CancellationToken);
            Assert.Equal(caddy.Render(site), File.ReadAllText(path));

            site.Enabled = false;
            await caddy.ApplyAsync(site, TestContext.Current.CancellationToken);
            Assert.False(File.Exists(path));
        }

        [Fact]
        public async Task Caddy_ListsTheCaddyfilesOwnSites()
        {
            var caddy = Caddy("""
                {
                	email admin@example.com
                }

                (common) {
                	encode gzip
                }

                example.com, www.example.com {
                	import common
                	reverse_proxy localhost:3000 {
                		header_up Host {host}
                	}
                }

                :80 {
                	file_server
                }

                import iigo/*.caddy
                """);

            var site = Assert.Single(await caddy.GetUnmanagedSitesAsync(TestContext.Current.CancellationToken));
            Assert.Equal(["example.com", "www.example.com", ":80"], site.Addresses);
        }
    
        [Fact]
        public void RefusalOutput_LeavesOutCaddyInfoLines()
        {
            var output = string.Join('\n',
                """{"level":"info","ts":1,"msg":"using config from file"}""",
                """{"level":"info","ts":2,"msg":"adapted config to JSON"}""",
                """Error: loading http app module: provision http: loading certificate: open /x.pem: no such file or directory""");
            Assert.Equal("Error: loading http app module: provision http: loading certificate: open /x.pem: no such file or directory",
                FileWebServer.CommandOutput(new CommandResult(1, "", output, false)));

            // Output made only of info lines is kept as it is, so there is always something to show
            Assert.Equal("""{"level":"info","ts":1,"msg":"x"}""", FileWebServer.CommandOutput(new CommandResult(1, "", """{"level":"info","ts":1,"msg":"x"}""", false)));
        }
    }
}
