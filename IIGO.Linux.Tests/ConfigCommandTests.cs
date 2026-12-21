using IIGO.Linux.Config;
using IIGO.Linux.Services;

namespace IIGO.Linux.Tests
{
    public class ConfigCommandTests : IDisposable
    {
        readonly TempFolder folder = new();
        readonly FakeCommandRunner commands = new();
        readonly StringWriter output = new();
        readonly StringWriter error = new();
        readonly List<Uri> checkedAddresses = [];
        bool answers = true;

        string SettingsFile => Path.Combine(folder.Path, "etc", "appsettings.json");

        ConfigCommand Command() => new(SettingsFile, commands, (address, _) =>
        {
            checkedAddresses.Add(address);
            return Task.FromResult(answers);
        }, output, error);

        public void Dispose() => folder.Dispose();

        [Theory]
        [InlineData("https://*:8443", "https://localhost:8443/Account/Login")]
        [InlineData("https://+:8443", "https://localhost:8443/Account/Login")]
        [InlineData("https://0.0.0.0:9443", "https://localhost:9443/Account/Login")]
        [InlineData("https://[::]:8443", "https://localhost:8443/Account/Login")]
        [InlineData("https://panel.example.com:443", "https://panel.example.com/Account/Login")]
        [InlineData("https://10.0.0.5:8443", "https://10.0.0.5:8443/Account/Login")]
        public void TryParseHttpsUrl_ChecksOnAReachableAddress(string url, string expected)
        {
            Assert.True(ConfigCommand.TryParseHttpsUrl(url, out var check));
            Assert.Equal(expected, check.ToString());
        }

        [Theory]
        [InlineData("http://*:8443")]
        [InlineData("https://panel.example.com")]
        [InlineData("https://*:8443/panel")]
        [InlineData("not a url")]
        public void TryParseHttpsUrl_RejectsOtherAddresses(string url)
        {
            Assert.False(ConfigCommand.TryParseHttpsUrl(url, out _));
        }

        [Fact]
        public async Task Https_SavesTheEndpointAndRestarts()
        {
            var (certificate, key) = TestCertificates.WritePem(folder.Path);

            var exit = await Command().RunAsync(["https", "--cert", certificate, "--key", key, "--url", "https://*:9443"]);

            Assert.Equal(0, exit);
            Assert.Equal(new HttpsEndpoint("https://*:9443", certificate, key), AppSettingsEditor.GetHttpsEndpoint(AppSettingsEditor.Load(SettingsFile)));
            Assert.Equal(["systemctl restart iigo-panel"], commands.Commands);
            Assert.Equal([new Uri("https://localhost:9443/Account/Login")], checkedAddresses);
            Assert.Contains("Issued to panel.example.com", output.ToString());
            Assert.Contains("The panel answers on", output.ToString());
        }

        [Fact]
        public async Task Https_NoRestartOnlySaves()
        {
            var (certificate, key) = TestCertificates.WritePem(folder.Path);

            var exit = await Command().RunAsync(["https", "--cert", certificate, "--key", key, "--no-restart"]);

            Assert.Equal(0, exit);
            Assert.Equal(ConfigCommand.DefaultUrl, AppSettingsEditor.GetHttpsEndpoint(AppSettingsEditor.Load(SettingsFile))!.Url);
            Assert.Empty(commands.Commands);
        }

        [Fact]
        public async Task Https_RefusesAKeyThatDoesNotMatch()
        {
            var (certificate, _) = TestCertificates.WritePem(folder.Path, "one.example.com");
            var (_, otherKey) = TestCertificates.WritePem(folder.Path, "two.example.com");

            var exit = await Command().RunAsync(["https", "--cert", certificate, "--key", otherKey]);

            Assert.Equal(1, exit);
            Assert.DoesNotContain("Usage:", error.ToString());
            Assert.Contains("can't be used together", error.ToString());
            Assert.False(File.Exists(SettingsFile));
            Assert.Empty(commands.Commands);
        }

        [Fact]
        public async Task Https_RefusesAMissingFile()
        {
            var exit = await Command().RunAsync(["https", "--cert", Path.Combine(folder.Path, "none.pem"), "--key", Path.Combine(folder.Path, "none.key")]);

            Assert.Equal(1, exit);
            Assert.Contains("doesn't exist", error.ToString());
        }

        [Fact]
        public async Task Https_NeedsCertAndKey()
        {
            Assert.Equal(2, await Command().RunAsync(["https", "--url", "https://*:8443"]));
            Assert.Contains("needs --cert and --key", error.ToString());
        }

        [Fact]
        public async Task Https_SelfSigned_WritesAPairKestrelCanLoad()
        {
            var exit = await Command().RunAsync(["https", "--self-signed", "--name", "panel.example.com", "--no-restart"]);

            Assert.Equal(0, exit);
            var endpoint = AppSettingsEditor.GetHttpsEndpoint(AppSettingsEditor.Load(SettingsFile))!;
            Assert.Equal(Path.Combine(folder.Path, "etc", "certs", "self-signed.crt"), endpoint.CertificatePath);
            using var certificate = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPemFile(endpoint.CertificatePath!, endpoint.KeyPath);
            Assert.True(certificate.HasPrivateKey);
            Assert.Equal("panel.example.com", certificate.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.DnsName, false));
            Assert.Equal(["panel.example.com", "localhost"], certificate.Extensions.OfType<System.Security.Cryptography.X509Certificates.X509SubjectAlternativeNameExtension>().Single().EnumerateDnsNames());
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(endpoint.KeyPath!));
        }

        [Fact]
        public async Task Https_IfMissing_KeepsAnEndpointThatIsSet()
        {
            var (certificate, key) = TestCertificates.WritePem(folder.Path);
            Assert.Equal(0, await Command().RunAsync(["https", "--cert", certificate, "--key", key, "--no-restart"]));

            Assert.Equal(0, await Command().RunAsync(["https", "--self-signed", "--if-missing"]));

            Assert.Equal(certificate, AppSettingsEditor.GetHttpsEndpoint(AppSettingsEditor.Load(SettingsFile))!.CertificatePath);
            Assert.False(Directory.Exists(Path.Combine(folder.Path, "etc", "certs")));
            Assert.Contains("already set", output.ToString());
            Assert.Empty(commands.Commands);
        }

        [Theory]
        [InlineData("--self-signed", "--cert", "a.pem")]
        [InlineData("--name", "panel.example.com")]
        [InlineData("--self-signed", "--name", "bad name;")]
        public async Task Https_SelfSigned_RefusesBadOptions(params string[] options)
        {
            Assert.Equal(2, await Command().RunAsync(["https", .. options]));
            Assert.False(File.Exists(SettingsFile));
        }

        [Fact]
        public async Task Restart_ReportsThePanelNotAnsweringWithItsLog()
        {
            var (certificate, key) = TestCertificates.WritePem(folder.Path);
            Assert.Equal(0, await Command().RunAsync(["https", "--cert", certificate, "--key", key, "--no-restart"]));

            answers = false;
            commands.Respond = command => command switch
            {
                "systemctl is-active iigo-panel" => new CommandResult(3, "failed\n", ""),
                var c when c.StartsWith("journalctl") => new CommandResult(0, "Unhandled exception. Could not bind to address\n", ""),
                _ => new CommandResult(0, "", ""),
            };

            var previous = ConfigCommand.StartupWait;
            ConfigCommand.StartupWait = TimeSpan.FromMilliseconds(200);
            try
            {
                Assert.Equal(1, await Command().RunAsync(["restart"]));
            }
            finally
            {
                ConfigCommand.StartupWait = previous;
            }

            Assert.Contains("didn't answer", error.ToString());
            Assert.Contains("The service is failed", error.ToString());
            Assert.Contains("Could not bind to address", error.ToString());
        }

        [Fact]
        public async Task Restart_ReportsSystemctlFailing()
        {
            commands.Respond = command => command == "systemctl restart iigo-panel"
                ? new CommandResult(5, "", "Failed to restart iigo-panel.service: Unit iigo-panel.service not found.\n")
                : new CommandResult(0, "", "");

            Assert.Equal(1, await Command().RunAsync(["restart"]));
            Assert.Contains("Unit iigo-panel.service not found", error.ToString());
        }

        [Fact]
        public async Task Remove_TakesTheEndpointOut()
        {
            var (certificate, key) = TestCertificates.WritePem(folder.Path);
            await Command().RunAsync(["https", "--cert", certificate, "--key", key, "--no-restart"]);

            Assert.Equal(0, await Command().RunAsync(["https", "--remove", "--no-restart"]));
            Assert.Null(AppSettingsEditor.GetHttpsEndpoint(AppSettingsEditor.Load(SettingsFile)));
            Assert.True(File.Exists(SettingsFile + ".bak"));
        }

        [Fact]
        public async Task Show_DescribesTheEndpointAndService()
        {
            var (certificate, key) = TestCertificates.WritePem(folder.Path);
            await Command().RunAsync(["https", "--cert", certificate, "--key", key, "--no-restart"]);
            commands.Respond = _ => new CommandResult(0, "active\n", "");

            Assert.Equal(0, await Command().RunAsync(["show"]));
            Assert.Contains("HTTPS: https://*:8443", output.ToString());
            Assert.Contains("Service: iigo-panel is active", output.ToString());
        }

        [Theory]
        [InlineData("bogus")]
        [InlineData("https", "--cert")]
        [InlineData("https", "--what")]
        public async Task BadArguments_PrintUsage(params string[] args)
        {
            Assert.Equal(2, await Command().RunAsync(args));
            Assert.Contains("Usage:", error.ToString());
        }
    }
}
