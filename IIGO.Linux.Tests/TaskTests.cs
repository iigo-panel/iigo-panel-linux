using IIGO.Linux.Backends;
using IIGO.Linux.Server;
using IIGO.Linux.Services;
using IIGO.Linux.Sites;
using IIGO.Linux.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IIGO.Linux.Tests
{
    /// <summary>Scheduled tasks: the unit files, schedules, checks and parsers</summary>
    public class TaskRendererTests
    {
        internal static ManagedTask Backup() => new()
        {
            Id = 1,
            Name = "nightly-backup",
            Settings = new TaskSettings
            {
                Description = "Back up the shop 100% of the time",
                Command = "/bin/sh -c 'tar czf /srv/backup/shop-$(date +%F).tgz /var/www/shop'",
                WorkingDirectory = "/srv/backup",
                User = "root",
                Environment = [new() { Name = "AWS_SECRET", Value = "p\"a$s" }],
                Schedule = ScheduleKind.Weekly,
                Days = [DayOfWeek.Sunday, DayOfWeek.Wednesday],
                Time = "02:30",
                RandomDelayMinutes = 10,
                TimeLimitMinutes = 120,
            },
        };

        [Fact]
        public void Units_MatchGolden()
        {
            var task = Backup();
            RendererGoldenTests.Compare("nightly-backup.service", TaskRenderer.RenderService(task, "/etc/iigo-panel/backends/iigo-task-nightly-backup.env"));
            RendererGoldenTests.Compare("nightly-backup.timer", TaskRenderer.RenderTimer(task));
            RendererGoldenTests.Compare("nightly-backup.env", TaskRenderer.RenderEnvironment(task));
        }

        [Fact]
        public void Service_DoublesPercentAndDollar()
        {
            var text = TaskRenderer.RenderService(Backup(), "/x.env");

            Assert.Contains("Description=IIGO task nightly-backup: Back up the shop 100%% of the time\n", text);
            Assert.Contains("shop-$$(date +%%F).tgz", text);
        }

        [Theory]
        [InlineData(ScheduleKind.Minutes, "*-*-* *:00/05:00", "Every 5 minutes")]
        [InlineData(ScheduleKind.Hourly, "*-*-* *:07:00", "Every hour at 7 past")]
        [InlineData(ScheduleKind.Daily, "*-*-* 02:30:00", "Every day at 02:30")]
        [InlineData(ScheduleKind.Weekly, "Wed,Sun *-*-* 02:30:00", "Every Wed, Sun at 02:30")]
        [InlineData(ScheduleKind.Monthly, "*-*-15 02:30:00", "On day 15 of each month at 02:30")]
        public void Schedule_AsCalendarAndWords(ScheduleKind kind, string calendar, string words)
        {
            var settings = new TaskSettings { Schedule = kind, IntervalMinutes = 5, Minute = 7, Time = "02:30", Days = [DayOfWeek.Sunday, DayOfWeek.Wednesday], DayOfMonth = 15 };

            Assert.Equal(calendar, TaskSchedule.OnCalendar(settings));
            Assert.Equal(words, TaskSchedule.Describe(settings));
        }

        [Fact]
        public void Schedule_LastDayOfTheMonth()
        {
            var settings = new TaskSettings { Schedule = ScheduleKind.Monthly, DayOfMonth = 0, Time = "23:00" };

            Assert.Equal("*-*~01 23:00:00", TaskSchedule.OnCalendar(settings));
            Assert.Equal("On the last day of each month at 23:00", TaskSchedule.Describe(settings));
        }

        [Fact]
        public void Validate_NormalizesTheTime()
        {
            var task = Backup();
            task.Settings.Time = " 2:05 ";

            Assert.Empty(TaskValidator.Validate(task, [], isNew: true));
            Assert.Equal("02:05", task.Settings.Time);
        }

        [Theory]
        [InlineData("Name", "Bad Name")]
        [InlineData("Command", "tar czf x.tgz /srv")]
        [InlineData("Command", "/bin/true\nExecStartPost=/bin/evil")]
        [InlineData("Description", "line\nbreak")]
        [InlineData("User", "Root User")]
        [InlineData("Time", "25:00")]
        [InlineData("IntervalMinutes", "")]
        [InlineData("Days", "")]
        [InlineData("Calendar", "daily\nPersistent=false")]
        [InlineData("Calendar", "Mon *-*-* 08:00; rm")]
        [InlineData("WorkingDirectory", "relative/path")]
        [InlineData("Environment", "")]
        public void Validate_RefusesBadValues(string field, string value)
        {
            var task = Backup();
            switch (field)
            {
                case "Name": task.Name = value; break;
                case "Command": task.Settings.Command = value; break;
                case "Description": task.Settings.Description = value; break;
                case "User": task.Settings.User = value; break;
                case "Time": task.Settings.Time = value; break;
                case "IntervalMinutes": task.Settings.Schedule = ScheduleKind.Minutes; task.Settings.IntervalMinutes = 60; break;
                case "Days": task.Settings.Days = []; break;
                case "Calendar": task.Settings.Schedule = ScheduleKind.Custom; task.Settings.Calendar = value; break;
                case "WorkingDirectory": task.Settings.WorkingDirectory = value; break;
                case "Environment": task.Settings.Environment.Add(new() { Name = "1BAD", Value = "x" }); break;
            }

            Assert.Contains(field, TaskValidator.Validate(task, [], isNew: true).Keys);
        }

        [Fact]
        public void Validate_NamesAreUnique()
        {
            Assert.Contains("Name", TaskValidator.Validate(Backup(), [Backup()], isNew: true).Keys);
            Assert.Empty(TaskValidator.Validate(Backup(), [Backup()], isNew: false));
        }

        [Fact]
        public void Calendar_ReadsNormalizedFormAndRuns()
        {
            const string output = "  Original form: Mon,Fri *-*-* 08:00\nNormalized form: Mon,Fri *-*-* 08:00:00\n    Next elapse: Mon 2026-12-21 08:00:00 UTC\n       From now: 2h left\n" +
                "       Iter. #2: Fri 2026-12-25 08:00:00 UTC\n       Iter. #3: Mon 2026-12-28 08:00:00 UTC\n";

            var (normalized, runs) = TaskService.ParseCalendar(output);

            Assert.Equal("Mon,Fri *-*-* 08:00:00", normalized);
            Assert.Equal(["Mon 2026-12-21 08:00:00 UTC", "Fri 2026-12-25 08:00:00 UTC", "Mon 2026-12-28 08:00:00 UTC"], runs);
        }

        [Fact]
        public void Timers_ReadCalendarAndMonotonic()
        {
            Assert.Equal("OnCalendar=*-*-* 06,18:00:00",
                TaskService.ParseTimers("{ OnCalendar=*-*-* 06,18:00:00 ; next_elapse=Mon 2026-12-21 18:00:00 UTC }"));
            Assert.Equal("OnBootSec=15min; OnUnitActiveSec=1d",
                TaskService.ParseTimers("{ OnBootUSec=15min ; next_elapse=0 } { OnUnitActiveUSec=1d ; next_elapse=0 }"));
        }

        [Fact]
        public void Crontab_SystemAndUserFormats()
        {
            const string system = "SHELL=/bin/sh\nPATH = /usr/bin\n# m h dom mon dow user command\n17 * * * * root cd / && run-parts --report /etc/cron.hourly\n@reboot www-data /usr/bin/start.sh\n";
            const string user = "MAILTO=\"\"\n*/5 * * * * php /var/www/shop/cron.php > /dev/null 2>&1\n";

            var systemEntries = TaskService.ParseCrontab(system, "/etc/crontab", null);
            var userEntries = TaskService.ParseCrontab(user, "/var/spool/cron/crontabs/shop", "shop");

            Assert.Equal([new CronEntry("/etc/crontab", "17 * * * *", "root", "cd / && run-parts --report /etc/cron.hourly"), new CronEntry("/etc/crontab", "@reboot", "www-data", "/usr/bin/start.sh")], systemEntries);
            Assert.Equal(new CronEntry("/var/spool/cron/crontabs/shop", "*/5 * * * *", "shop", "php /var/www/shop/cron.php > /dev/null 2>&1"), Assert.Single(userEntries));
        }

        [Fact]
        public void Status_FromTimerAndService()
        {
            var timer = new Dictionary<string, string> { ["ActiveState"] = "active", ["NextElapseUSecRealtime"] = "@1766300000", ["LastTriggerUSec"] = "@1766200000" };
            var service = new Dictionary<string, string> { ["ActiveState"] = "failed", ["Result"] = "exit-code", ["ExecMainStatus"] = "2", ["ExecMainStartTimestamp"] = "@1766200001", ["ExecMainExitTimestamp"] = "@1766200005" };

            var status = TaskService.ToStatus(timer, service);

            Assert.Equal(("Scheduled", "Failed", 2), (status.State, status.LastResult, status.LastExitCode));
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1766300000).UtcDateTime, status.NextRun);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1766200001).UtcDateTime, status.LastRun);
        }

        [Fact]
        public void Status_TheStampOfANewTimerIsNotARun()
        {
            var timer = new Dictionary<string, string> { ["ActiveState"] = "active", ["ActiveEnterTimestamp"] = "@1766331549", ["LastTriggerUSec"] = "@1766331549" };
            Assert.Null(TaskService.ToStatus(timer, new() { ["ActiveState"] = "inactive" }).LastRun);

            // After a restart of the server, the stamp is older than the timer
            timer["ActiveEnterTimestamp"] = "@1766400000";
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1766331549).UtcDateTime, TaskService.ToStatus(timer, new() { ["ActiveState"] = "inactive" }).LastRun);
        }

        [Fact]
        public void Status_RunningAndNeverRun()
        {
            Assert.True(TaskService.ToStatus(new() { ["ActiveState"] = "active" }, new() { ["ActiveState"] = "activating" }).IsRunning);

            var off = TaskService.ToStatus(new() { ["ActiveState"] = "inactive", ["NextElapseUSecRealtime"] = "" }, new() { ["ActiveState"] = "inactive", ["ExecMainExitTimestamp"] = "" });
            Assert.Equal(("Off", null, null), (off.State, off.LastResult, off.NextRun));
        }

        [Theory]
        [InlineData("Sun 2026-12-20 03:00:00 UTC", 2026, 12, 20, 3)]
        [InlineData("@1766000000", 2025, 12, 17, 19)]
        public void Timestamps_UnixAndOlderSystemd(string value, int year, int month, int day, int hour)
        {
            var time = SystemdServices.ParseUnixTimestamp(value)!.Value;

            Assert.Equal((year, month, day, hour, DateTimeKind.Utc), (time.Year, time.Month, time.Day, time.Hour, time.Kind));
            Assert.Null(SystemdServices.ParseUnixTimestamp("n/a"));
            Assert.Null(SystemdServices.ParseUnixTimestamp(""));
        }
    }

    /// <summary>The task service with a real database, against a fake systemd</summary>
    public class TaskServiceTests : IDisposable
    {
        readonly TempFolder folder = new();
        readonly FakeCommandRunner commands = new();
        readonly ServiceProvider services;
        readonly Dictionary<string, CommandResult> overrides = [];

        public TaskServiceTests()
        {
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddSingleton<ICommandRunner>(commands);
            collection.AddDbContextFactory<SitesDbContext>(options => options.UseSqlite(
                $"Data Source={Path.Combine(folder.Path, "test.db")};Pooling=false", x => x.MigrationsHistoryTable(SitesDbContext.MigrationsHistoryTable)));
            collection.Configure<BackendOptions>(options =>
            {
                options.SystemdDirectory = Path.Combine(folder.Path, "systemd");
                options.EnvironmentDirectory = Path.Combine(folder.Path, "env");
                options.UseSystemd = true;
            });
            collection.Configure<ServerOptions>(options =>
            {
                options.CrontabFile = Path.Combine(folder.Path, "crontab");
                options.CronDirectory = Path.Combine(folder.Path, "cron.d");
                options.UserCrontabDirectory = Path.Combine(folder.Path, "crontabs");
            });
            collection.AddSingleton<TaskService>();
            services = collection.BuildServiceProvider();
            using var db = services.GetRequiredService<IDbContextFactory<SitesDbContext>>().CreateDbContext();
            db.Database.Migrate();
            commands.Respond = command => overrides.FirstOrDefault(x => command.StartsWith(x.Key, StringComparison.Ordinal)).Value ?? new CommandResult(0, "", "");
            // Only asked on Linux, where systemd-analyze is there to check schedules
            overrides["systemd-analyze calendar"] = new CommandResult(0, "Normalized form: Wed,Sun *-*-* 02:30:00\n    Next elapse: Wed 2026-12-23 02:30:00 UTC\n", "");
        }

        public void Dispose()
        {
            services.Dispose();
            folder.Dispose();
        }

        TaskService Tasks => services.GetRequiredService<TaskService>();

        static CancellationToken Ct => TestContext.Current.CancellationToken;

        string TimerFile => Path.Combine(folder.Path, "systemd", "iigo-task-nightly-backup.timer");
        string ServiceFile => Path.Combine(folder.Path, "systemd", "iigo-task-nightly-backup.service");
        string EnvironmentFile => Path.Combine(folder.Path, "env", "iigo-task-nightly-backup.env");

        static ManagedTask Draft()
        {
            var task = TaskRendererTests.Backup();
            task.Id = 0;
            task.Settings.WorkingDirectory = null;
            return task;
        }

        [Fact]
        public async Task Create_WritesUnitsAndTurnsOnTheTimer()
        {
            var result = await Tasks.CreateAsync(Draft(), Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.Contains("OnCalendar=Wed,Sun *-*-* 02:30:00", File.ReadAllText(TimerFile));
            Assert.Contains("Type=oneshot", File.ReadAllText(ServiceFile));
            Assert.True(File.Exists(EnvironmentFile));
            Assert.Contains(commands.Commands, x => x.StartsWith("systemd-analyze verify ", StringComparison.Ordinal) && x.EndsWith(".service " + TimerFile, StringComparison.Ordinal));
            Assert.Contains("systemctl enable --now iigo-task-nightly-backup.timer", commands.Commands);
            Assert.Contains("systemctl restart iigo-task-nightly-backup.timer", commands.Commands);
        }

        [Fact]
        public async Task Create_RefusedBySystemdChangesNothing()
        {
            overrides["systemd-analyze verify"] = new CommandResult(1, "", "iigo-task-nightly-backup.timer: bad setting");

            var result = await Tasks.CreateAsync(Draft(), Ct);

            Assert.False(result.Succeeded);
            Assert.Equal("systemd refused the task, so nothing was changed.", result.Error);
            Assert.False(File.Exists(TimerFile));
            Assert.False(File.Exists(ServiceFile));
            Assert.Empty(await Tasks.ListAsync(Ct));
        }

        [Fact]
        public async Task Create_ChecksTheAccountExists()
        {
            overrides["getent passwd"] = new CommandResult(2, "", "");

            var result = await Tasks.CreateAsync(Draft(), Ct);

            Assert.Contains("User", result.Errors!.Keys);
            Assert.False(File.Exists(TimerFile));
        }

        [Fact]
        public async Task TurningOff_DisablesTheTimerOnly()
        {
            var created = await Tasks.CreateAsync(Draft(), Ct);
            commands.Commands.Clear();

            var result = await Tasks.SetEnabledAsync(created.Task!.Id, false, Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.Equal("The schedule is off.", result.Notice);
            Assert.Contains("systemctl disable --now iigo-task-nightly-backup.timer", commands.Commands);
            Assert.DoesNotContain(commands.Commands, x => x.Contains("restart", StringComparison.Ordinal));
            Assert.False((await Tasks.GetAsync(created.Task.Id, Ct))!.Enabled);
        }

        [Fact]
        public async Task Update_RemovesTheEnvironmentFileWhenEmptied()
        {
            var created = await Tasks.CreateAsync(Draft(), Ct);

            var result = await Tasks.UpdateAsync(created.Task!.Id, x => x.Settings.Environment.Clear(), Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.False(File.Exists(EnvironmentFile));
            Assert.DoesNotContain("EnvironmentFile=", File.ReadAllText(ServiceFile));
        }

        [Fact]
        public async Task Delete_StopsAndRemovesEverything()
        {
            var created = await Tasks.CreateAsync(Draft(), Ct);
            Tasks.TimerStampDirectory = folder.Path;
            File.WriteAllText(Path.Combine(folder.Path, "stamp-iigo-task-nightly-backup.timer"), "");

            var result = await Tasks.DeleteAsync(created.Task!.Id, Ct);

            Assert.True(result.Succeeded, result.Message);
            Assert.False(File.Exists(TimerFile));
            Assert.False(File.Exists(ServiceFile));
            Assert.False(File.Exists(EnvironmentFile));
            Assert.False(File.Exists(Path.Combine(folder.Path, "stamp-iigo-task-nightly-backup.timer")));
            Assert.Contains("systemctl disable --now iigo-task-nightly-backup.timer", commands.Commands);
            Assert.Contains("systemctl stop iigo-task-nightly-backup.service", commands.Commands);
            Assert.Empty(await Tasks.ListAsync(Ct));
        }

        [Fact]
        public async Task RunNow_StartsWithoutWaiting()
        {
            var created = await Tasks.CreateAsync(Draft(), Ct);

            var result = await Tasks.RunNowAsync(created.Task!, Ct);

            Assert.True(result.Succeeded);
            Assert.Contains("systemctl start --no-block iigo-task-nightly-backup.service", commands.Commands);
        }

        [Fact]
        public void Cron_ReadsEveryPlace()
        {
            File.WriteAllText(Path.Combine(folder.Path, "crontab"), "17 * * * * root run-parts /etc/cron.hourly\n");
            Directory.CreateDirectory(Path.Combine(folder.Path, "cron.d"));
            File.WriteAllText(Path.Combine(folder.Path, "cron.d", "certbot"), "0 */12 * * * root certbot -q renew\n");
            File.WriteAllText(Path.Combine(folder.Path, "cron.d", ".placeholder"), "# keep\n");
            Directory.CreateDirectory(Path.Combine(folder.Path, "crontabs"));
            File.WriteAllText(Path.Combine(folder.Path, "crontabs", "shop"), "*/5 * * * * php cron.php\n");
            Directory.CreateDirectory(Path.Combine(folder.Path, "cron.daily"));
            File.WriteAllText(Path.Combine(folder.Path, "cron.daily", "logrotate"), "#!/bin/sh\n");

            var entries = Tasks.ListCronEntries();

            Assert.Equal(["root", "root", "shop", "root"], entries.Select(x => x.User));
            Assert.Equal("Daily", entries[3].Schedule);
            Assert.EndsWith("logrotate", entries[3].Command);
        }
    }
}
