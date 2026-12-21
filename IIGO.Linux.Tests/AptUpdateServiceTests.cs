using IIGO.Linux.Backends;
using IIGO.Linux.Server;
using IIGO.Linux.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IIGO.Linux.Tests
{
    /// <summary>Checking for and installing APT updates, against a fake apt</summary>
    public class AptUpdateServiceTests : IDisposable
    {
        const string Upgradable = "Listing...\n" +
            "curl/jammy-updates 7.81.0-1ubuntu1.20 amd64 [upgradable from: 7.81.0-1ubuntu1.18]\n" +
            "openssl/jammy-updates,jammy-security 3.0.2-0ubuntu1.18 amd64 [upgradable from: 3.0.2-0ubuntu1.15]\n" +
            "libc6:i386/jammy-security 2.35-0ubuntu3.8 i386 [upgradable from: 2.35-0ubuntu3.6]\n";

        readonly TempFolder folder = new();
        readonly FakeCommandRunner commands = new();
        readonly ServerOptions options;
        readonly AptUpdateService service;

        public AptUpdateServiceTests()
        {
            options = new ServerOptions
            {
                AptGetExecutable = Path.Combine(folder.Path, "apt-get"),
                AptExecutable = Path.Combine(folder.Path, "apt"),
                AptListsDirectory = Path.Combine(folder.Path, "lists"),
                AptConfigDirectory = Path.Combine(folder.Path, "apt.conf.d"),
                RebootRequiredFile = Path.Combine(folder.Path, "reboot-required"),
                UnattendedUpgradesExecutable = Path.Combine(folder.Path, "unattended-upgrade"),
                UnattendedUpgradesLog = Path.Combine(folder.Path, "unattended-upgrades.log"),
                UpgradeLogFile = Path.Combine(folder.Path, "apt-upgrade.log"),
            };
            File.WriteAllText(options.AptGetExecutable, "");
            Directory.CreateDirectory(options.AptListsDirectory);
            Directory.CreateDirectory(options.AptConfigDirectory);
            commands.Respond = command => command.Contains(" list --upgradable", StringComparison.Ordinal)
                ? new CommandResult(0, Upgradable, "\nWARNING: apt does not have a stable CLI interface. Use with caution in scripts.\n")
                : new CommandResult(0, "Reading package lists...\n", "");
            service = new AptUpdateService(commands, Options.Create(options), Options.Create(new BackendOptions { UseSystemd = false }), NullLogger<AptUpdateService>.Instance);
        }

        public void Dispose()
        {
            service.Dispose();
            folder.Dispose();
        }

        [Fact]
        public void Upgradable_ReadsEachPackageAndPutsSecurityFirst()
        {
            var updates = AptUpdateService.ParseUpgradable(Upgradable);

            Assert.Equal(["libc6:i386", "openssl", "curl"], updates.Select(x => x.Name));
            var openssl = updates[1];
            Assert.Equal(("3.0.2-0ubuntu1.18", "3.0.2-0ubuntu1.15", "amd64"), (openssl.NewVersion, openssl.CurrentVersion, openssl.Architecture));
            Assert.True(openssl.IsSecurity);
            Assert.False(updates[2].IsSecurity);
        }

        [Theory]
        [InlineData("bookworm-security", true)]
        [InlineData("stable-security", true)]
        [InlineData("buster/updates", true)]
        [InlineData("bookworm-updates", false)]
        [InlineData("jammy-updates", false)]
        public void Security_IsWorkedOutFromTheSuite(string suites, bool security)
        {
            Assert.Equal(security, new PackageUpdate("x", "2", "1", "amd64", suites).IsSecurity);
        }

        [Fact]
        public void Warnings_SkipAptsCliNotice()
        {
            const string output = "Hit:1 http://archive.ubuntu.com/ubuntu jammy InRelease\n" +
                "W: Failed to fetch http://example.invalid/dists/x/InRelease  Could not resolve 'example.invalid'\n" +
                "W: Some index files failed to download. They have been ignored, or old ones used instead.\n" +
                "WARNING: apt does not have a stable CLI interface. Use with caution in scripts.\n";

            Assert.Equal(2, AptUpdateService.ParseWarnings(output).Count);
        }

        [Fact]
        public void Periodic_LastSettingWins()
        {
            const string text = "APT::Periodic::Update-Package-Lists \"1\";\nAPT::Periodic::Unattended-Upgrade \"0\";\n// APT::Periodic::Unattended-Upgrade \"7\";\nAPT::Periodic::Unattended-Upgrade \"1\";\n";

            Assert.Equal("1", AptUpdateService.ParsePeriodic(text, "Unattended-Upgrade"));
            Assert.Null(AptUpdateService.ParsePeriodic(text, "AutocleanInterval"));
        }

        [Fact]
        public void AutomaticUpdates_FollowTheFilesInNameOrder()
        {
            File.WriteAllText(options.UnattendedUpgradesExecutable, "");
            File.WriteAllText(Path.Combine(options.AptConfigDirectory, "20auto-upgrades"), "APT::Periodic::Unattended-Upgrade \"1\";\n");
            Assert.True(service.GetAutomaticUpdates().Enabled);

            File.WriteAllText(Path.Combine(options.AptConfigDirectory, "99off"), "APT::Periodic::Unattended-Upgrade \"0\";\n");
            Assert.False(service.GetAutomaticUpdates().Enabled);
        }

        [Fact]
        public void AutomaticUpdates_AreOffWithoutUnattendedUpgrades()
        {
            File.WriteAllText(Path.Combine(options.AptConfigDirectory, "20auto-upgrades"), "APT::Periodic::Unattended-Upgrade \"1\";\n");

            Assert.Equal(new AutomaticUpdates(false, false, null), service.GetAutomaticUpdates());
        }

        [Fact]
        public void RebootRequired_ListsThePackages()
        {
            Assert.False(service.RebootRequired().Required);

            File.WriteAllText(options.RebootRequiredFile, "*** System restart required ***\n");
            File.WriteAllText(options.RebootRequiredFile + ".pkgs", "linux-base\nlibc6\nlinux-base\n");

            var (required, packages) = service.RebootRequired();
            Assert.True(required);
            Assert.Equal(["linux-base", "libc6"], packages);
        }

        [Fact]
        public async Task Check_DownloadsListsThenListsUpdates()
        {
            await service.CheckNowAsync();

            Assert.Equal(["update -q", "list --upgradable"], commands.Commands.Select(x => x[(x.IndexOf(' ') + 1)..]));
            Assert.Equal(3, service.Updates!.Count);
            Assert.NotNull(service.LastChecked);
            Assert.Null(service.LastError);
            Assert.False(service.IsChecking);
        }

        [Fact]
        public async Task Check_ReportsSourcesThatFailed()
        {
            commands.Respond = command => command.Contains(" list ", StringComparison.Ordinal)
                ? new CommandResult(0, Upgradable, "")
                : new CommandResult(0, "", "W: Failed to fetch http://example.invalid/x  Could not resolve 'example.invalid'\n");

            await service.CheckNowAsync();

            Assert.Contains("example.invalid", service.LastError);
            Assert.Equal(3, service.Updates!.Count);
        }

        [Fact]
        public async Task Check_FailureIsReportedNotThrown()
        {
            commands.Respond = _ => new CommandResult(100, "", "E: Could not get lock /var/lib/apt/lists/lock");

            await service.CheckNowAsync();

            Assert.Contains("Could not get lock", service.LastError);
            Assert.Null(service.Updates);
        }

        [Fact]
        public async Task Install_OnlyTakesPackagesFromTheList()
        {
            await service.CheckNowAsync();

            Assert.Throws<InvalidOperationException>(() => service.Install(["nginx"], "admin"));
            Assert.Throws<InvalidOperationException>(() => service.Install(["-o", "curl"], "admin"));
            Assert.Throws<InvalidOperationException>(() => service.Install([], "admin"));
        }

        [Fact]
        public void InstallArguments_NeverRemoveOrAsk()
        {
            var arguments = AptUpdateService.InstallArguments(["curl", "openssl"]);

            Assert.Equal(["install", "--only-upgrade", "--no-remove", "-y"], arguments.Take(4));
            Assert.Contains("Dpkg::Options::=--force-confold", arguments);
            Assert.Equal(["curl", "openssl"], arguments.TakeLast(2));
        }

        [Fact]
        public async Task Install_RunsAptAndListsAgain()
        {
            if (!OperatingSystem.IsLinux())
            {
                Assert.Skip("Runs a shell script as apt-get");
                return;
            }
            File.WriteAllText(options.AptGetExecutable, "#!/bin/sh\necho \"Setting up $DEBIAN_FRONTEND $NEEDRESTART_MODE $*\"\necho 'E: pretend' >&2\nexit 0\n");
            File.SetUnixFileMode(options.AptGetExecutable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await service.CheckNowAsync();
            var finished = new TaskCompletionSource();
            service.Changed += () =>
            {
                if (service.Current is { IsRunning: false })
                    finished.TrySetResult();
            };

            var run = service.Install(["curl"], "admin");
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            Assert.Equal(UpdateRunState.Succeeded, run.State);
            var lines = run.GetLines();
            Assert.Contains(lines, x => x.Text.StartsWith("Setting up noninteractive l install --only-upgrade", StringComparison.Ordinal) && x.Text.EndsWith(" curl", StringComparison.Ordinal));
            Assert.Contains(lines, x => x is { Text: "E: pretend", IsError: true });
            Assert.Equal(2, commands.Commands.Count(x => x.EndsWith(" list --upgradable", StringComparison.Ordinal)));
        }
    }
}
