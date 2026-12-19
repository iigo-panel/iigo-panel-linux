using IIGO.Linux.Hosting;
using Microsoft.Extensions.Configuration;

namespace IIGO.Linux.Tests
{
    public class LinuxPathsTests
    {
        [Fact]
        public void ServerSettings_OverrideTheAppsButNotEnvironmentVariables()
        {
            using var folder = new TempFolder();
            var app = Path.Combine(folder.Path, "appsettings.json");
            var server = Path.Combine(folder.Path, "server.json");
            File.WriteAllText(app, """{ "A": "app", "B": "app", "C": "app" }""");
            File.WriteAllText(server, """{ "B": "server", "C": "server" }""");

            var builder = new ConfigurationBuilder()
                .AddJsonFile(app)
                .AddInMemoryCollection(new Dictionary<string, string?> { ["C"] = "environment" });
            LinuxPaths.AddServerSettings(builder, server);
            var configuration = builder.Build();

            Assert.Equal("app", configuration["A"]);
            Assert.Equal("server", configuration["B"]);
            Assert.Equal("environment", configuration["C"]);
        }

        [Fact]
        public void ServerSettings_MissingFileIsFine()
        {
            var builder = new ConfigurationBuilder();
            LinuxPaths.AddServerSettings(builder, "/nonexistent/iigo-panel/appsettings.json");
            // A missing folder adds nothing, so nothing watches its parent folders
            Assert.Empty(builder.Sources);
            Assert.Null(builder.Build()["A"]);
        }

        [Fact]
        public void ServerSettings_MissingFileInAnExistingFolderIsFine()
        {
            using var folder = new TempFolder();
            var builder = new ConfigurationBuilder();
            LinuxPaths.AddServerSettings(builder, Path.Combine(folder.Path, "appsettings.json"));
            Assert.Single(builder.Sources);
            using var configuration = (IDisposable)builder.Build();
            Assert.Null(((IConfiguration)configuration)["A"]);
        }
    }
}
