using System.Text;
using System.Text.RegularExpressions;

namespace IIGO.Linux.WebServers
{
    /// <summary>Helpers shared by the renderers</summary>
    internal static partial class ConfigText
    {
        /// <summary>The characters a host, path, address or URL may have once validated. No spaces, quotes, ; { } # $ or line breaks.</summary>
        [GeneratedRegex(@"^[A-Za-z0-9._@+~:/\[\]*%-]+$")]
        private static partial Regex SafeValuePattern();

        /// <summary>
        /// Stops a value that slipped past validation from adding directives. Validation should have refused it
        /// already, so this is a bug if it throws.
        /// </summary>
        public static string Safe(string? value) =>
            value != null && SafeValuePattern().IsMatch(value)
                ? value
                : throw new InvalidOperationException($"Refused to write the value '{value}' into a web server file.");

        /// <summary>Text for a comment line: control characters become spaces</summary>
        public static string Comment(string text) => new(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray());

        public static string Header(string commentPrefix, Sites.ManagedSite site) =>
            $"{commentPrefix} Managed by IIGO Panel. Changes made here are overwritten; edit the site in the panel instead.\n" +
            $"{commentPrefix} Site: {Comment(site.Name)} (id {site.Id})\n";

        public static string HstsValue(Sites.HstsOptions hsts)
        {
            var value = new StringBuilder($"max-age={hsts.MaxAge}");
            if (hsts.IncludeSubDomains)
                value.Append("; includeSubDomains");
            if (hsts.Preload)
                value.Append("; preload");
            return value.ToString();
        }

        /// <summary>The socket a PHP-FPM backend listens on</summary>
        public static string PhpSocket(string directory, string backendName) => $"{directory.TrimEnd('/')}/iigo-{backendName}.sock";

        /// <summary>Splits an app address into its origin and path: http://127.0.0.1:5000/app → (http://127.0.0.1:5000, /app)</summary>
        public static (string Origin, string Path) SplitUpstream(string upstream)
        {
            var slash = upstream.IndexOf('/', upstream.IndexOf("://", StringComparison.Ordinal) + 3);
            return slash < 0 ? (upstream, "") : (upstream[..slash], upstream[slash..].TrimEnd('/'));
        }

        /// <summary>The port to put in a redirect to https: empty for 443</summary>
        public static string HttpsPortSuffix(Sites.SiteSettings settings)
        {
            var https = settings.Bindings.Where(x => x.IsHttps).OrderBy(x => x.Port == 443 ? 0 : 1).FirstOrDefault();
            return https == null || https.Port == 443 ? "" : $":{https.Port}";
        }
    }
}
