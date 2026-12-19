using IIGO.Linux.Config;

namespace IIGO.Linux.Tests
{
    public class AppSettingsEditorTests
    {
        [Fact]
        public void SetHttpsEndpoint_OnEmptySettings()
        {
            var root = AppSettingsEditor.Parse("{}");
            AppSettingsEditor.SetHttpsEndpoint(root, "https://*:8443", "/etc/ssl/panel/fullchain.pem", "/etc/ssl/panel/privkey.pem");

            Assert.Equal(new HttpsEndpoint("https://*:8443", "/etc/ssl/panel/fullchain.pem", "/etc/ssl/panel/privkey.pem"),
                AppSettingsEditor.GetHttpsEndpoint(root));
        }

        [Fact]
        public void SetHttpsEndpoint_KeepsOtherSettingsAndEndpoints()
        {
            var root = AppSettingsEditor.Parse("""
                {
                  // comments are allowed when reading
                  "AllowedHosts": "panel.example.com",
                  "kestrel": {
                    "endpoints": {
                      "Http": { "Url": "http://localhost:5000" },
                      "https": {
                        "Url": "https://*:9443",
                        "Certificate": { "Subject": "panel.example.com", "Store": "My", "Location": "LocalMachine" }
                      }
                    }
                  },
                }
                """);

            AppSettingsEditor.SetHttpsEndpoint(root, "https://*:8443", "/c.pem", "/k.pem");
            var json = AppSettingsEditor.Serialize(root);

            Assert.Contains("\"AllowedHosts\": \"panel.example.com\"", json);
            Assert.Contains("http://localhost:5000", json);
            // The existing keys are reused whatever their case, so Kestrel doesn't see two endpoints
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(json, "\"https\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
            // A store certificate would conflict with the PEM files
            Assert.DoesNotContain("Subject", json);
            Assert.Equal("https://*:8443", AppSettingsEditor.GetHttpsEndpoint(root)!.Url);
        }

        [Fact]
        public void RemoveHttpsEndpoint_LeavesOtherEndpoints()
        {
            var root = AppSettingsEditor.Parse("""{ "Kestrel": { "Endpoints": { "Http": { "Url": "http://*:80" }, "Https": { "Url": "https://*:443" } } } }""");

            Assert.True(AppSettingsEditor.RemoveHttpsEndpoint(root));
            Assert.False(AppSettingsEditor.RemoveHttpsEndpoint(root));
            Assert.Null(AppSettingsEditor.GetHttpsEndpoint(root));
            Assert.Contains("http://*:80", AppSettingsEditor.Serialize(root));
        }

        [Fact]
        public void Parse_RejectsANonObject()
        {
            Assert.Throws<FormatException>(() => AppSettingsEditor.Parse("[]"));
        }

        [Fact]
        public void Save_KeepsThePreviousFileAsBak()
        {
            using var folder = new TempFolder();
            var path = Path.Combine(folder.Path, "appsettings.json");
            File.WriteAllText(path, """{ "Old": true }""");

            var root = AppSettingsEditor.Load(path);
            root["New"] = true;
            AppSettingsEditor.Save(path, root);

            Assert.Contains("\"New\": true", File.ReadAllText(path));
            Assert.Equal("""{ "Old": true }""", File.ReadAllText(path + ".bak"));
            Assert.Equal(2, Directory.GetFiles(folder.Path).Length);
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }

        [Fact]
        public void Load_MissingFileIsEmpty()
        {
            using var folder = new TempFolder();
            Assert.Empty(AppSettingsEditor.Load(Path.Combine(folder.Path, "missing.json")));
        }
    }
}
