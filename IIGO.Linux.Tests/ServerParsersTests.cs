using IIGO.Linux.Server;
using IIGO.Linux.Services;

namespace IIGO.Linux.Tests
{
    /// <summary>The /proc and systemctl parsers behind the Status, Processes and Services pages</summary>
    public class ServerParsersTests
    {
        [Fact]
        public void CpuTimes_CountIdleAndIoWaitAsIdle()
        {
            var times = ProcParsers.ParseCpuTimes("cpu  100 0 50 800 50 0 0 0 0 0\ncpu0 1 2 3 4\nintr 5\n");

            Assert.Equal(new CpuTimes(150, 1000), times);
        }

        [Fact]
        public void CpuPercent_IsTheBusyShareBetweenReadings()
        {
            Assert.Equal(25, CpuTimes.Percent(new CpuTimes(100, 1000), new CpuTimes(150, 1200)));
            Assert.Null(CpuTimes.Percent(null, new CpuTimes(1, 2)));
            Assert.Null(CpuTimes.Percent(new CpuTimes(1, 2), new CpuTimes(1, 2)));
        }

        [Fact]
        public void MemoryDetails_ReadsTheKernelsNumbers()
        {
            const string text = "MemTotal:        8000000 kB\nMemFree:         1000000 kB\nMemAvailable:    5000000 kB\nBuffers:          200000 kB\n" +
                "Cached:          2500000 kB\nSwapCached:            0 kB\nSReclaimable:     300000 kB\nSwapTotal:       2000000 kB\nSwapFree:        1500000 kB\n";

            var memory = ProcParsers.ParseMemoryDetails(text)!;

            Assert.Equal(8000000L * 1024, memory.Total);
            Assert.Equal(5000000L * 1024, memory.Available);
            Assert.Equal(2800000L * 1024, memory.Cached);
            Assert.Equal(500000L * 1024, memory.SwapUsed);
            Assert.Equal(37.5, memory.UsedPercent, 3);
        }

        [Fact]
        public void MemoryDetails_WorksOutAvailableOnOldKernels()
        {
            var memory = ProcParsers.ParseMemoryDetails("MemTotal: 1000 kB\nMemFree: 100 kB\nBuffers: 50 kB\nCached: 250 kB\n")!;

            Assert.Equal(400L * 1024, memory.Available);
        }

        [Fact]
        public void NetDev_ReadsBytesInAndOut()
        {
            const string text = "Inter-|   Receive                                                |  Transmit\n" +
                " face |bytes    packets errs drop fifo frame compressed multicast|bytes    packets errs drop fifo colls carrier compressed\n" +
                "    lo: 1000      10    0    0    0     0          0         0     1000      10    0    0    0     0       0          0\n" +
                "  eth0:123456789 9000    0    0    0     0          0         0 98765432    8000    0    0    0     0       0          0\n";

            var counters = ProcParsers.ParseNetDev(text);

            Assert.Equal([new NetworkCounters("lo", 1000, 1000), new NetworkCounters("eth0", 123456789, 98765432)], counters);
        }

        [Fact]
        public void Mounts_DecodeEscapedSpaces()
        {
            var mounts = ProcParsers.ParseMounts("/dev/sda1 / ext4 rw,relatime 0 0\nproc /proc proc rw 0 0\n/dev/sdb1 /mnt/my\\040disk xfs rw 0 0\n");

            Assert.Equal(new MountEntry("/dev/sdb1", "/mnt/my disk", "xfs"), mounts[2]);
            Assert.Equal(3, mounts.Count);
        }

        [Fact]
        public void Mounts_ShowEachDeviceOnce()
        {
            var mounts = ProcParsers.ParseMounts("/dev/sde / ext4 rw 0 0\n/dev/sde /snap ext4 rw 0 0\n/dev/sde /mnt/wslg/distro ext4 rw 0 0\nC:\\134 /mnt/c 9p rw 0 0\n");

            Assert.Equal(["/", "/mnt/c"], ProcStats.DistinctDevices(mounts).Select(x => x.Mount));
        }

        [Fact]
        public void ProcessStat_HandlesNamesWithSpacesAndBrackets()
        {
            // pid (comm) state ppid pgrp session tty tpgid flags minflt cminflt majflt cmajflt utime stime cutime cstime prio nice threads itreal starttime vsize rss
            const string text = "4242 (my (odd) app) S 1 4242 4242 0 -1 4194560 100 0 0 0 250 50 0 0 20 0 3 0 123456 1000000 512 18446744073709551615";

            var stat = ProcParsers.ParseProcessStat(text)!;

            Assert.Equal(4242, stat.Pid);
            Assert.Equal("my (odd) app", stat.Name);
            Assert.Equal('S', stat.State);
            Assert.Equal(300, stat.CpuTicks);
            Assert.Equal(123456, stat.StartTicks);
            Assert.Equal(512, stat.ResidentPages);
        }

        [Fact]
        public void Uid_CommandLineAndPasswd()
        {
            Assert.Equal(33, ProcParsers.ParseUid("Name:\tnginx\nUid:\t33\t33\t33\t33\nGid:\t33\n"));
            Assert.Equal("/usr/bin/python3 -m http.server 5002", ProcParsers.ParseCommandLine("/usr/bin/python3\0-m\0http.server\05002\0"));
            Assert.Equal("www-data", ProcParsers.ParsePasswd("root:x:0:0:root:/root:/bin/bash\nwww-data:x:33:33::/var/www:/usr/sbin/nologin\n")[33]);
        }

        [Fact]
        public void ListProcesses_WorksOutCpuFromTwoReadings()
        {
            using var folder = new TempFolder();
            var proc = Path.Combine(folder.Path, "proc");
            void Process(int pid, string name, long utime, long start, string uid, string cmdline)
            {
                Directory.CreateDirectory(Path.Combine(proc, pid.ToString()));
                File.WriteAllText(Path.Combine(proc, pid.ToString(), "stat"), $"{pid} ({name}) S 1 1 1 0 -1 0 0 0 0 0 {utime} 0 0 0 20 0 1 0 {start} 0 10");
                File.WriteAllText(Path.Combine(proc, pid.ToString(), "status"), $"Name:\t{name}\nUid:\t{uid}\t{uid}\t{uid}\t{uid}\n");
                File.WriteAllText(Path.Combine(proc, pid.ToString(), "cmdline"), cmdline);
            }
            Process(10, "nginx", 100, 5, "33", "nginx: worker process\0");
            Process(11, "kworker/0:1", 0, 6, "0", "");
            File.WriteAllText(Path.Combine(folder.Path, "passwd"), "root:x:0:0::/root:/bin/bash\nwww-data:x:33:33::/var/www:/usr/sbin/nologin\n");
            var stats = new ProcStats(Microsoft.Extensions.Logging.Abstractions.NullLogger<ProcStats>.Instance)
            {
                ProcFolder = proc,
                PasswdFile = Path.Combine(folder.Path, "passwd"),
            };

            var before = stats.ReadProcessStats();
            Process(10, "nginx", 150, 5, "33", "nginx: worker process\0");
            var list = stats.ListProcesses(before, TimeSpan.FromSeconds(1)).OrderBy(x => x.Pid).ToList();

            Assert.Equal(50, list[0].Cpu!.Value, 3);
            Assert.Equal("www-data", list[0].User);
            Assert.Equal("[kworker/0:1]", list[1].CommandLine);
            Assert.Equal(0, list[1].Cpu);
            Assert.Equal(2, stats.CountProcesses());
        }

        // ---- systemctl ----

        [Fact]
        public void ListUnits_TakeTheFirstColumnAndSkipTheFailedBullet()
        {
            const string output = "cron.service loaded active running Regular background program processing daemon\n" +
                "● nginx.service loaded failed failed A high performance web server\n";

            Assert.Equal(["cron.service", "nginx.service"], SystemdServices.ParseFirstColumn(output));
        }

        [Fact]
        public void Show_SplitsUnitsAndReadsEachOne()
        {
            const string output = "Id=nginx.service\nDescription=A high performance web server\nLoadState=loaded\nActiveState=active\nSubState=running\n" +
                "UnitFileState=enabled\nUser=\nMainPID=812\nExecStart={ path=/usr/sbin/nginx ; argv[]=/usr/sbin/nginx -g daemon on; master_process on; ; ignore_errors=no ; start_time=[n/a] ; pid=0 ; code=(null) ; status=0/0 }\n" +
                "FragmentPath=/lib/systemd/system/nginx.service\nActiveEnterTimestamp=@1766000000\nMemoryCurrent=18446744073709551615\n\n" +
                "Id=iigo-panel.service\nDescription=IIGO Panel\nLoadState=loaded\nActiveState=active\nSubState=running\nUnitFileState=enabled\nUser=\nMainPID=900\n";

            var services = SystemdServices.ParseShow(output).Select(x => SystemdServices.ToService(x, "iigo-panel.service")).ToList();

            Assert.Equal(2, services.Count);
            var nginx = services[0];
            Assert.Equal("nginx", nginx.ShortName);
            Assert.Equal("Running", nginx.Status);
            Assert.Equal("At boot", nginx.Startup);
            Assert.Equal("root", nginx.RunsAs);
            Assert.Equal("/usr/sbin/nginx -g daemon on; master_process on;", nginx.Command);
            Assert.Equal(812, nginx.MainPid);
            Assert.Null(nginx.MemoryBytes);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1766000000).UtcDateTime, nginx.Since);
            Assert.False(nginx.IsSelf);
            Assert.True(services[1].IsSelf);
        }

        [Theory]
        [InlineData("active", "exited", "static", "Done", "When needed")]
        [InlineData("failed", "failed", "disabled", "Failed", "Manual")]
        [InlineData("inactive", "dead", "masked", "Stopped", "Masked")]
        [InlineData("activating", "start", "enabled", "Starting", "At boot")]
        public void Service_StatusAndStartupInPlainWords(string active, string sub, string fileState, string status, string startup)
        {
            var service = SystemdServices.ToService(new() { ["Id"] = "x.service", ["ActiveState"] = active, ["SubState"] = sub, ["UnitFileState"] = fileState }, null);

            Assert.Equal(status, service.Status);
            Assert.Equal(startup, service.Startup);
        }

        [Theory]
        [InlineData("nginx", "nginx.service")]
        [InlineData("nginx.service", "nginx.service")]
        [InlineData("getty@tty1", "getty@tty1.service")]
        [InlineData("systemd-fsck@dev-disk-by\\x2duuid-1.service", "systemd-fsck@dev-disk-by\\x2duuid-1.service")]
        [InlineData("-nginx", null)]
        [InlineData("../etc/passwd", null)]
        [InlineData("a b", null)]
        [InlineData("", null)]
        public void NormalizeName_AcceptsOnlyUnitNames(string name, string? expected)
        {
            Assert.Equal(expected, SystemdServices.NormalizeName(name));
        }

        [Fact]
        public async Task Show_FallsBackForOlderSystemd()
        {
            var calls = new List<string>();
            Task<CommandResult> Systemctl(IReadOnlyList<string> arguments)
            {
                calls.Add(string.Join(' ', arguments));
                // systemd 249: utc but not unix
                return Task.FromResult(arguments.Contains("--timestamp=unix")
                    ? new CommandResult(1, "", "Invalid value: unix.")
                    : new CommandResult(0, "ActiveEnterTimestamp=Mon 2026-12-21 15:33:59 UTC\n", ""));
            }

            var result = await SystemdServices.ShowWithTimesAsync(Systemctl, ["--property=ActiveEnterTimestamp", "--", "cron.service"]);

            Assert.Equal(["show --timestamp=unix --property=ActiveEnterTimestamp -- cron.service", "show --timestamp=utc --property=ActiveEnterTimestamp -- cron.service"], calls);
            Assert.Equal(new DateTime(2026, 12, 21, 15, 33, 59, DateTimeKind.Utc), SystemdServices.ParseUnixTimestamp(result.Output.Trim().Split('=')[1]));
        }

        [Theory]
        [InlineData("0::/system.slice/iigo-panel.service\n", "iigo-panel.service")]
        [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/iigo-panel-test.service\n", null)]
        [InlineData("0::/init.scope\n", null)]
        public void CgroupUnit_IsTheSystemService(string text, string? expected)
        {
            Assert.Equal(expected, SystemdServices.ParseCgroupUnit(text));
        }
    }
}
