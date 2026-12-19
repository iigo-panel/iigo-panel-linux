using IIGO.Linux.Backends;

namespace IIGO.Linux.Tests
{
    /// <summary>Backends used by the renderer tests, each checked by the validator first as the panel would</summary>
    internal static class SampleBackends
    {
        static ManagedBackend Validated(ManagedBackend backend)
        {
            var errors = BackendValidator.Validate(backend, [], isNew: true);
            Assert.True(errors.Count == 0, string.Join("; ", errors.Select(x => $"{x.Key}: {x.Value}")));
            return backend;
        }

        /// <summary>A .NET app with variables that need quoting, limits and the sandbox</summary>
        public static ManagedBackend Program() => Validated(new ManagedBackend
        {
            Id = 1,
            Name = "shop-api",
            Kind = BackendKind.Systemd,
            Enabled = true,
            Settings = new BackendSettings
            {
                // % and $ mean themselves, not systemd specifiers or variables
                Command = "/usr/bin/dotnet /srv/shop-api/Shop.Api.dll --urls http://127.0.0.1:5001 --label 100%$HOME",
                WorkingDirectory = "/srv/shop-api",
                User = "shop",
                Group = "www-data",
                Address = "http://127.0.0.1:5001",
                Environment =
                [
                    new EnvironmentVariable { Name = "ASPNETCORE_ENVIRONMENT", Value = "Production" },
                    new EnvironmentVariable { Name = "ConnectionStrings__Shop", Value = "Server=db;Password=a\"b\\c $x %y" },
                ],
                Restart = RestartPolicy.Always,
                RestartDelaySeconds = 10,
                MemoryLimitMb = 512,
                CpuQuotaPercent = 150,
            },
        });

        /// <summary>A PHP-FPM pool for the PHP sample site</summary>
        public static ManagedBackend Php() => Validated(new ManagedBackend
        {
            Id = 2,
            Name = "wordpress",
            Kind = BackendKind.PhpFpm,
            Enabled = true,
            Settings = new BackendSettings { PhpVersion = "8.3", User = "wordpress", MaxChildren = 8, MaxRequests = 500 },
        });
    }
}
