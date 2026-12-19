using IIGO.Linux.WebServers;

namespace IIGO.Linux.Certificates
{
    /// <summary>What the pages say about automatic certificates on each web server</summary>
    public static class CertificateText
    {
        public static string AutomaticLabel(IWebServer server) => server.Kind == WebServerKind.Caddy
            ? "Automatic (Let's Encrypt or ZeroSSL, renewed by Caddy)"
            : "Automatic (Let's Encrypt through certbot)";

        public static string? AutomaticHelp(IWebServer server) => server.Kind == WebServerKind.Nginx
            ? "Needs an http binding on port 80 for the same host name. After saving, request the certificate in the HTTPS card. certbot renews it."
            : null;
    }
}
