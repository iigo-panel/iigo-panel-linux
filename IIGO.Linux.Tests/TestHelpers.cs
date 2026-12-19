using IIGO.Linux.Services;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace IIGO.Linux.Tests
{
    /// <summary>A folder that is deleted afterwards</summary>
    internal sealed class TempFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("iigo-tests-").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>Records the commands it's given and answers with what the test set up</summary>
    internal sealed class FakeCommandRunner : ICommandRunner
    {
        public List<string> Commands { get; } = [];
        public Func<string, CommandResult> Respond { get; set; } = _ => new CommandResult(0, "", "");

        public Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            var command = string.Join(' ', [fileName, .. arguments]);
            Commands.Add(command);
            return Task.FromResult(Respond(command));
        }
    }

    internal static class TestCertificates
    {
        /// <summary>Writes a self-signed certificate and its key as PEM files, like Let's Encrypt's fullchain.pem and privkey.pem</summary>
        public static (string Certificate, string Key) WritePem(string folder, string name = "panel.example.com", int days = 90)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(name);
            request.CertificateExtensions.Add(san.Build());
            using var certificate = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(days));

            var certificatePath = Path.Combine(folder, $"{name}.crt.pem");
            var keyPath = Path.Combine(folder, $"{name}.key.pem");
            File.WriteAllText(certificatePath, certificate.ExportCertificatePem());
            File.WriteAllText(keyPath, key.ExportPkcs8PrivateKeyPem());
            return (certificatePath, keyPath);
        }
    }
}
