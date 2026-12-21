using IIGO.Linux.Hosting;
using IIGO.Linux.Services;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace IIGO.Linux.Config
{
    /// <summary>
    /// <c>iigo-panel config</c>: shows and changes the panel's HTTPS endpoint in /etc/iigo-panel/appsettings.json,
    /// restarts the service and checks that the panel answers. The Linux counterpart of IIGO Panel Configuration.
    /// </summary>
    internal sealed class ConfigCommand(string settingsFile, ICommandRunner commands, Func<Uri, CancellationToken, Task<bool>> isAnswering,
        TextWriter output, TextWriter error)
    {
        public const string Usage = """
            Usage:
              iigo-panel config show
              iigo-panel config https --cert <fullchain.pem> --key <privkey.pem> [--url https://*:8443] [--no-restart]
              iigo-panel config https --self-signed [--name <host>] [--url https://*:8443] [--if-missing] [--no-restart]
              iigo-panel config https --remove [--no-restart]
              iigo-panel config restart

            https     Serve the panel over HTTPS with a PEM certificate and key, such as Let's Encrypt's
                      fullchain.pem and privkey.pem. The default address is https://*:8443.
                      --self-signed makes a certificate for this server's name (or --name) in the
                      certs folder beside the settings, for a first sign-in. Browsers warn about it:
                      replace it with a real one. --if-missing changes nothing if HTTPS is already set.
            restart   Restart the iigo-panel service and check that the panel answers.

            Settings are kept in {0}. The previous copy is kept as appsettings.json.bak.
            """;

        public const string DefaultUrl = "https://*:8443";

        /// <summary>How long to wait for the panel to answer after a restart</summary>
        public static TimeSpan StartupWait { get; set; } = TimeSpan.FromSeconds(30);

        public static Task<int> RunAsync(string[] args, TextWriter output, TextWriter error) =>
            new ConfigCommand(LinuxPaths.SettingsFile, new CommandRunner(), IsAnsweringAsync, output, error).RunAsync(args);

        public async Task<int> RunAsync(string[] args)
        {
            try
            {
                return args.FirstOrDefault() switch
                {
                    "show" => await ShowAsync(),
                    "https" => await HttpsAsync(Options.Parse(args[1..])),
                    "restart" => await RestartAsync(),
                    "help" or "--help" or "-h" or null => PrintUsage(output, 0),
                    _ => PrintUsage(error, 2),
                };
            }
            catch (UsageException ex)
            {
                error.WriteLine(ex.Message);
                error.WriteLine();
                return PrintUsage(error, 2);
            }
            catch (ConfigException ex)
            {
                error.WriteLine(ex.Message);
                return 1;
            }
            catch (UnauthorizedAccessException ex)
            {
                error.WriteLine($"{ex.Message} Run this with sudo.");
                return 1;
            }
            catch (Exception ex) when (ex is IOException or FormatException or System.Text.Json.JsonException)
            {
                error.WriteLine(ex.Message);
                return 1;
            }
        }

        int PrintUsage(TextWriter writer, int exitCode)
        {
            writer.WriteLine(string.Format(Usage, settingsFile));
            return exitCode;
        }

        async Task<int> ShowAsync()
        {
            output.WriteLine($"Settings file: {settingsFile}{(File.Exists(settingsFile) ? "" : " (not created yet)")}");

            var endpoint = AppSettingsEditor.GetHttpsEndpoint(AppSettingsEditor.Load(settingsFile));
            if (endpoint == null)
            {
                output.WriteLine("HTTPS: not set. Sign-in only works over HTTPS; set it with: iigo-panel config https --cert <file> --key <file>");
            }
            else
            {
                output.WriteLine($"HTTPS: {endpoint.Url}");
                if (endpoint.CertificatePath != null)
                {
                    output.WriteLine($"Certificate: {endpoint.CertificatePath}");
                    output.WriteLine($"Key: {endpoint.KeyPath}");
                    try
                    {
                        using var certificate = LoadCertificate(endpoint.CertificatePath, endpoint.KeyPath);
                        DescribeCertificate(certificate);
                    }
                    catch (ConfigException ex)
                    {
                        output.WriteLine($"  {ex.Message}");
                    }
                }
            }

            var state = await commands.RunAsync("systemctl", ["is-active", LinuxPaths.ServiceName]);
            output.WriteLine($"Service: {LinuxPaths.ServiceName} is {FirstLine(state.Output) ?? "unknown"}");
            return 0;
        }

        async Task<int> HttpsAsync(Options options)
        {
            var root = AppSettingsEditor.Load(settingsFile);

            if (options.Remove)
            {
                if (options.Certificate != null || options.Key != null || options.Url != null || options.SelfSigned || options.Name != null || options.IfMissing)
                    throw new UsageException("--remove can't be used with other options.");
                if (!AppSettingsEditor.RemoveHttpsEndpoint(root))
                {
                    output.WriteLine("No HTTPS endpoint is set, so nothing changed.");
                    return 0;
                }
                AppSettingsEditor.Save(settingsFile, root);
                output.WriteLine($"Removed the HTTPS endpoint from {settingsFile}.");
                output.WriteLine("Sign-in won't work until the panel is reached over HTTPS again, for example through a reverse proxy.");
                return options.NoRestart ? 0 : await RestartAsync();
            }

            if (options.SelfSigned && (options.Certificate != null || options.Key != null))
                throw new UsageException("--self-signed can't be used with --cert or --key.");
            if (!options.SelfSigned && (options.Certificate == null || options.Key == null))
                throw new UsageException("https needs --cert and --key, or --self-signed.");
            if (options.Name != null && !options.SelfSigned)
                throw new UsageException("--name only goes with --self-signed.");

            var url = options.Url ?? DefaultUrl;
            if (!TryParseHttpsUrl(url, out _))
                throw new UsageException($"'{url}' isn't an https address with a port, such as {DefaultUrl}.");

            if (options.IfMissing && AppSettingsEditor.GetHttpsEndpoint(root) is { } current)
            {
                output.WriteLine($"HTTPS is already set ({current.Url}), so nothing changed.");
                return 0;
            }

            string certificatePath, keyPath;
            if (options.SelfSigned)
                (certificatePath, keyPath) = WriteSelfSigned(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settingsFile))!, "certs"), options.Name ?? Dns.GetHostName());
            else
            {
                certificatePath = Path.GetFullPath(options.Certificate!);
                keyPath = Path.GetFullPath(options.Key!);
            }
            using (var certificate = LoadCertificate(certificatePath, keyPath))
                DescribeCertificate(certificate);

            AppSettingsEditor.SetHttpsEndpoint(root, url, certificatePath, keyPath);
            AppSettingsEditor.Save(settingsFile, root);
            output.WriteLine($"Saved the HTTPS endpoint {url} to {settingsFile}.");

            if (options.NoRestart)
            {
                output.WriteLine("Restart the panel to use it: iigo-panel config restart");
                return 0;
            }
            return await RestartAsync();
        }

        async Task<int> RestartAsync()
        {
            output.WriteLine($"Restarting {LinuxPaths.ServiceName}...");
            var restart = await commands.RunAsync("systemctl", ["restart", LinuxPaths.ServiceName], TimeSpan.FromSeconds(90));
            if (!restart.Succeeded)
            {
                error.WriteLine($"systemctl restart failed: {FirstLine(restart.Error) ?? FirstLine(restart.Output) ?? $"exit code {restart.ExitCode}"}");
                await PrintRecentLogAsync();
                return 1;
            }

            var endpoint = AppSettingsEditor.GetHttpsEndpoint(AppSettingsEditor.Load(settingsFile));
            if (endpoint == null || !TryParseHttpsUrl(endpoint.Url, out var check))
            {
                output.WriteLine("Restarted. No HTTPS endpoint is set, so there's nothing to check.");
                return 0;
            }

            using var timeout = new CancellationTokenSource(StartupWait);
            while (!timeout.IsCancellationRequested)
            {
                if (await isAnswering(check, timeout.Token))
                {
                    output.WriteLine($"The panel answers on {check}.");
                    return 0;
                }
                try { await Task.Delay(TimeSpan.FromSeconds(1), timeout.Token); } catch (OperationCanceledException) { }
            }

            var state = await commands.RunAsync("systemctl", ["is-active", LinuxPaths.ServiceName]);
            error.WriteLine($"The panel didn't answer on {check} within {StartupWait.TotalSeconds:0} seconds. The service is {FirstLine(state.Output) ?? "in an unknown state"}.");
            await PrintRecentLogAsync();
            return 1;
        }

        async Task PrintRecentLogAsync()
        {
            var log = await commands.RunAsync("journalctl", ["-u", LinuxPaths.ServiceName, "-n", "20", "--no-pager", "-o", "cat"]);
            if (!string.IsNullOrWhiteSpace(log.Output))
            {
                error.WriteLine($"Last lines of its log (journalctl -u {LinuxPaths.ServiceName}):");
                error.WriteLine(log.Output.TrimEnd());
            }
        }

        void DescribeCertificate(X509Certificate2 certificate)
        {
            var names = certificate.GetNameInfo(X509NameType.DnsName, false);
            output.WriteLine($"  Issued to {names}, by {certificate.GetNameInfo(X509NameType.SimpleName, true)}, expires {certificate.NotAfter:yyyy-MM-dd}.");
            if (certificate.NotAfter < DateTime.Now)
                output.WriteLine("  Warning: this certificate has expired. Browsers will refuse it.");
            else if (certificate.NotAfter < DateTime.Now.AddDays(14))
                output.WriteLine("  Warning: this certificate expires within 14 days.");
        }

        /// <summary>
        /// Writes a self-signed certificate for <paramref name="name"/> and localhost as self-signed.crt and
        /// self-signed.key, the key readable only by its owner. A name that isn't a valid host name is refused, since it
        /// goes into the certificate.
        /// </summary>
        internal static (string Certificate, string Key) WriteSelfSigned(string directory, string name)
        {
            if (Uri.CheckHostName(name) != UriHostNameType.Dns && !IPAddress.TryParse(name, out _))
                throw new UsageException($"'{name}' isn't a host name or an IP address.");

            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            if (IPAddress.TryParse(name, out var address))
                names.AddIpAddress(address);
            else
                names.AddDnsName(name);
            if (!string.Equals(name, "localhost", StringComparison.OrdinalIgnoreCase))
                names.AddDnsName("localhost");
            names.AddIpAddress(IPAddress.Loopback);
            names.AddIpAddress(IPAddress.IPv6Loopback);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(2));

            Directory.CreateDirectory(directory);
            var certificatePath = Path.Combine(directory, "self-signed.crt");
            var keyPath = Path.Combine(directory, "self-signed.key");
            WriteFile(keyPath, key.ExportPkcs8PrivateKeyPem(), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            WriteFile(certificatePath, certificate.ExportCertificatePem(), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            return (certificatePath, keyPath);
        }

        static void WriteFile(string path, string pem, UnixFileMode mode)
        {
            File.Delete(path);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = mode;
            using var writer = new StreamWriter(path, new System.Text.UTF8Encoding(false), options);
            writer.Write(pem);
            writer.Write('\n');
        }

        /// <summary>Loads the pair the way Kestrel will, so a wrong path or a key that doesn't match fails here, not at startup</summary>
        static X509Certificate2 LoadCertificate(string certificatePath, string? keyPath)
        {
            if (!File.Exists(certificatePath))
                throw new ConfigException($"The certificate file {certificatePath} doesn't exist.");
            if (keyPath != null && !File.Exists(keyPath))
                throw new ConfigException($"The key file {keyPath} doesn't exist.");
            try
            {
                return X509Certificate2.CreateFromPemFile(certificatePath, keyPath);
            }
            catch (CryptographicException ex)
            {
                throw new ConfigException($"The certificate and key can't be used together: {ex.Message}");
            }
        }

        /// <summary>
        /// An https address with an explicit port, and the address to check it on. A wildcard host (*, +, 0.0.0.0, [::])
        /// is checked on localhost.
        /// </summary>
        internal static bool TryParseHttpsUrl(string url, out Uri check)
        {
            check = null!;
            var wildcard = url.Replace("://*", "://wildcard.invalid", StringComparison.Ordinal)
                              .Replace("://+", "://wildcard.invalid", StringComparison.Ordinal);
            if (!Uri.TryCreate(wildcard, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                || uri.IsDefaultPort && !wildcard.Contains(":443", StringComparison.Ordinal)
                || uri.AbsolutePath != "/")
                return false;

            var host = uri.Host is "wildcard.invalid" or "0.0.0.0" or "[::]" or "::" ? "localhost" : uri.Host;
            check = new UriBuilder(Uri.UriSchemeHttps, host, uri.Port, "/Account/Login").Uri;
            return true;
        }

        /// <summary>
        /// True when anything answers over HTTPS. The certificate isn't checked: it's issued to the panel's public
        /// name, not localhost.
        /// </summary>
        static async Task<bool> IsAnsweringAsync(Uri address, CancellationToken cancellationToken)
        {
            using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
            try
            {
                using var response = await client.GetAsync(address, cancellationToken);
                return true;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return false;
            }
        }

        static string? FirstLine(string text) =>
            text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();

        /// <summary>The command was used wrongly: prints the usage</summary>
        internal sealed class UsageException(string message) : Exception(message);

        /// <summary>The command can't do what was asked, such as with a certificate that doesn't load</summary>
        internal sealed class ConfigException(string message) : Exception(message);

        internal sealed record Options(string? Certificate, string? Key, string? Url, bool Remove, bool NoRestart,
            bool SelfSigned = false, string? Name = null, bool IfMissing = false)
        {
            public static Options Parse(IReadOnlyList<string> args)
            {
                string? certificate = null, key = null, url = null, name = null;
                bool remove = false, noRestart = false, selfSigned = false, ifMissing = false;
                for (var i = 0; i < args.Count; i++)
                {
                    string Value() => i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                        ? args[++i]
                        : throw new UsageException($"{args[i]} needs a value.");

                    switch (args[i])
                    {
                        case "--cert": certificate = Value(); break;
                        case "--key": key = Value(); break;
                        case "--url": url = Value(); break;
                        case "--remove": remove = true; break;
                        case "--no-restart": noRestart = true; break;
                        case "--self-signed": selfSigned = true; break;
                        case "--name": name = Value(); break;
                        case "--if-missing": ifMissing = true; break;
                        default: throw new UsageException($"Unknown option {args[i]}.");
                    }
                }
                return new Options(certificate, key, url, remove, noRestart, selfSigned, name, ifMissing);
            }
        }
    }
}
