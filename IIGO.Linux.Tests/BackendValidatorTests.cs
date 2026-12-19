using IIGO.Linux.Backends;

namespace IIGO.Linux.Tests
{
    public class BackendValidatorTests
    {
        static ManagedBackend Program(Action<BackendSettings>? change = null, string name = "app")
        {
            var backend = new ManagedBackend
            {
                Name = name,
                Kind = BackendKind.Systemd,
                Settings = new BackendSettings { Command = "/usr/bin/node /srv/app/server.js" },
            };
            change?.Invoke(backend.Settings);
            return backend;
        }

        static Dictionary<string, string> Validate(ManagedBackend backend) => BackendValidator.Validate(backend, [], isNew: true);

        [Fact]
        public void AGoodProgramPasses() => Assert.Empty(Validate(Program()));

        [Theory]
        [InlineData("")]
        [InlineData("App")]
        [InlineData("-app")]
        [InlineData("my_app")]
        [InlineData("app.service")]
        [InlineData("a234567890123456789012345678901234567890x")]
        public void Name_MustSuitAUnitName(string name) => Assert.Contains("Name", Validate(Program(name: name)).Keys);

        [Fact]
        public void Name_IsTrimmed()
        {
            var backend = Program(name: "  app  ");
            Assert.Empty(Validate(backend));
            Assert.Equal("app", backend.Name);
        }

        [Fact]
        public void Name_MustBeUnique() =>
            Assert.Contains("Name", BackendValidator.Validate(Program(), [Program()], isNew: true).Keys);

        [Theory]
        [InlineData("")]
        [InlineData("node server.js")]
        [InlineData("/usr/bin/node\nExecStartPre=/bin/sh")]
        [InlineData("/usr/bin/node server.js \\")]
        public void Command_MustBeAFullPathOnOneLine(string command) =>
            Assert.Contains("Command", Validate(Program(x => x.Command = command)).Keys);

        [Theory]
        [InlineData("")]
        [InlineData("bad user")]
        [InlineData("x;y")]
        public void User_MustBeAnAccountName(string user) =>
            Assert.Contains("User", Validate(Program(x => x.User = user)).Keys);

        [Theory]
        [InlineData("1ABC", "v")]
        [InlineData("A-B", "v")]
        [InlineData("OK", "line\nbreak")]
        public void Environment_NeedsGoodNamesAndOneLineValues(string name, string value) =>
            Assert.Contains("Environment", Validate(Program(x => x.Environment = [new EnvironmentVariable { Name = name, Value = value }])).Keys);

        [Fact]
        public void Environment_RefusesTheSameNameTwice() =>
            Assert.Contains("Environment", Validate(Program(x => x.Environment =
            [
                new EnvironmentVariable { Name = "A", Value = "1" },
                new EnvironmentVariable { Name = "A", Value = "2" },
            ])).Keys);

        [Fact]
        public void Environment_DropsEmptyRows()
        {
            var backend = Program(x => x.Environment = [new EnvironmentVariable { Name = " ", Value = "" }, new EnvironmentVariable { Name = "A", Value = "" }]);
            Assert.Empty(Validate(backend));
            Assert.Equal("A", Assert.Single(backend.Settings.Environment).Name);
        }

        [Theory]
        [InlineData("/srv/app; rm -rf /")]
        [InlineData("srv/app")]
        public void WorkingDirectory_MustBeASafeFullPath(string folder) =>
            Assert.Contains("WorkingDirectory", Validate(Program(x => x.WorkingDirectory = folder)).Keys);

        [Theory]
        [InlineData(-1, 0, 0)]
        [InlineData(5, -1, 0)]
        [InlineData(5, 0, -5)]
        public void Limits_CannotBeNegative(int delay, int memory, int cpu)
        {
            var errors = Validate(Program(x => (x.RestartDelaySeconds, x.MemoryLimitMb, x.CpuQuotaPercent) = (delay, memory, cpu)));
            Assert.True(errors.ContainsKey("Restart") || errors.ContainsKey("Limits"));
        }

        [Fact]
        public void Address_IsPutInNormalForm()
        {
            var backend = Program(x => x.Address = " http://127.0.0.1:5000/ ");
            Assert.Empty(Validate(backend));
            Assert.StartsWith("http://127.0.0.1:5000", backend.Settings.Address);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("8")]
        [InlineData("8.3; rm")]
        public void Php_NeedsAVersion(string? version)
        {
            var backend = new ManagedBackend { Name = "wp", Kind = BackendKind.PhpFpm, Settings = new BackendSettings { PhpVersion = version } };
            Assert.Contains("PhpVersion", Validate(backend).Keys);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(100000)]
        public void Php_MaxChildrenIsBounded(int children)
        {
            var backend = new ManagedBackend { Name = "wp", Kind = BackendKind.PhpFpm, Settings = new BackendSettings { PhpVersion = "8.3", MaxChildren = children } };
            Assert.Contains("MaxChildren", Validate(backend).Keys);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("not an address")]
        [InlineData("ftp://10.0.0.8")]
        public void External_NeedsAnAddress(string? address)
        {
            var backend = new ManagedBackend { Name = "legacy", Kind = BackendKind.External, Settings = new BackendSettings { Address = address } };
            Assert.Contains("Address", Validate(backend).Keys);
        }
    }
}
