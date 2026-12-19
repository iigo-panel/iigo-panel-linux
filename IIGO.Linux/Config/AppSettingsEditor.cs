using System.Text.Json;
using System.Text.Json.Nodes;

namespace IIGO.Linux.Config
{
    /// <summary>The panel's HTTPS endpoint as the settings file has it</summary>
    internal sealed record HttpsEndpoint(string Url, string? CertificatePath, string? KeyPath);

    /// <summary>
    /// Reads and changes the server's appsettings.json. Settings it doesn't manage, and other Kestrel endpoints, are
    /// kept. Comments are not: the file is written back as plain JSON.
    /// </summary>
    internal static class AppSettingsEditor
    {
        /// <summary>The endpoint this tool manages, the same name the Windows configuration tool uses</summary>
        public const string EndpointName = "Https";

        static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = true };
        static readonly JsonDocumentOptions ReadOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

        public static JsonObject Parse(string json) =>
            JsonNode.Parse(json, NodeOptions, ReadOptions) as JsonObject
            ?? throw new FormatException("The settings file must hold a JSON object.");

        /// <summary>The file's settings, or none when it doesn't exist yet</summary>
        public static JsonObject Load(string path) =>
            File.Exists(path) ? Parse(File.ReadAllText(path)) : new JsonObject(NodeOptions);

        public static HttpsEndpoint? GetHttpsEndpoint(JsonObject root)
        {
            if (root["Kestrel"]?["Endpoints"]?[EndpointName] is not JsonObject endpoint)
                return null;
            var url = endpoint["Url"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(url))
                return null;
            var certificate = endpoint["Certificate"] as JsonObject;
            return new HttpsEndpoint(url, certificate?["Path"]?.GetValue<string>(), certificate?["KeyPath"]?.GetValue<string>());
        }

        /// <summary>
        /// Points the HTTPS endpoint at a PEM certificate and key. Kestrel reads them at startup, so a renewed
        /// certificate written to the same files is picked up on the next restart.
        /// </summary>
        public static void SetHttpsEndpoint(JsonObject root, string url, string certificatePath, string keyPath)
        {
            var endpoints = Child(Child(root, "Kestrel"), "Endpoints");
            var endpoint = Child(endpoints, EndpointName);
            endpoint["Url"] = url;

            // A certificate from a store, a .pfx or another key would conflict with the new files
            endpoint["Certificate"] = new JsonObject(NodeOptions)
            {
                ["Path"] = certificatePath,
                ["KeyPath"] = keyPath,
            };
        }

        /// <summary>Removes the HTTPS endpoint. False when there was none.</summary>
        public static bool RemoveHttpsEndpoint(JsonObject root)
        {
            if (root["Kestrel"]?["Endpoints"] is not JsonObject endpoints)
                return false;
            var name = endpoints.Select(x => x.Key).FirstOrDefault(k => string.Equals(k, EndpointName, StringComparison.OrdinalIgnoreCase));
            return name != null && endpoints.Remove(name);
        }

        public static string Serialize(JsonObject root) => root.ToJsonString(WriteOptions) + Environment.NewLine;

        /// <summary>
        /// Writes the settings, keeping the previous file as appsettings.json.bak. The new file is written next to the
        /// old one and moved into place, so a failure never leaves half a file. Only the owner can read it, since it
        /// can hold passwords.
        /// </summary>
        public static void Save(string path, JsonObject root)
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            Directory.CreateDirectory(directory);

            var temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(temporary, Serialize(root));
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);

                if (File.Exists(path))
                    File.Copy(path, path + ".bak", overwrite: true);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }

        static JsonObject Child(JsonObject parent, string name)
        {
            var key = parent.Select(x => x.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
            if (key != null && parent[key] is JsonObject existing)
                return existing;

            var created = new JsonObject(NodeOptions);
            parent[key ?? name] = created;
            return created;
        }
    }
}
