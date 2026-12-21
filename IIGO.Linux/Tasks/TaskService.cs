using System.Globalization;
using IIGO.Linux.Backends;
using IIGO.Linux.Server;
using IIGO.Linux.Services;
using IIGO.Linux.Sites;
using IIGO.Linux.WebServers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IIGO.Linux.Tasks
{
    /// <summary>What a change did. Errors are by field, for the form; Error is for anything else.</summary>
    public sealed record TaskResult(
        bool Succeeded,
        ManagedTask? Task = null,
        IReadOnlyDictionary<string, string>? Errors = null,
        string? Error = null,
        string? Output = null,
        string? Notice = null)
    {
        public static TaskResult Failed(string error, string? output = null) => new(false, Error: error, Output: output);

        public string Message => Error ?? (Errors is { Count: > 0 } errors ? string.Join(" ", errors.Values.Distinct()) : Notice ?? "Done.");
    }

    /// <summary>
    /// A task's state from systemd. State is Scheduled, Running or Off. LastResult is Succeeded, Failed, Timed out
    /// or null before the first run. Times are UTC.
    /// </summary>
    public sealed record TaskRunStatus(string State, DateTime? NextRun, DateTime? LastRun, string? LastResult, int? LastExitCode)
    {
        public bool IsRunning => State == "Running";
    }

    /// <summary>When a schedule next runs, as systemd-analyze calendar works it out</summary>
    public sealed record SchedulePreview(string? Normalized, IReadOnlyList<string> NextRuns, string? Error);

    /// <summary>A timer the panel didn't write, such as apt-daily.timer. Listed only.</summary>
    public sealed record ServerTimer(string Name, string Description, string Activates, string Schedule, bool Active, DateTime? NextRun, DateTime? LastRun);

    /// <summary>A cron job, from /etc/crontab, /etc/cron.d, a user's crontab or a cron.daily-style folder. Listed only.</summary>
    public sealed record CronEntry(string Source, string Schedule, string User, string Command);

    /// <summary>
    /// Scheduled tasks as systemd timers. Each change is saved to the database and written as one step: when systemd
    /// refuses a file, the database change is rolled back and the previous files put back.
    /// </summary>
    public sealed partial class TaskService(
        IDbContextFactory<SitesDbContext> contexts,
        ICommandRunner commands,
        IOptions<BackendOptions> options,
        IOptions<ServerOptions> serverOptions,
        ILogger<TaskService> logger)
    {
        static readonly SemaphoreSlim Gate = new(1, 1);
        static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(60);
        const string StatusProperties = "--property=Id,ActiveState,SubState,UnitFileState,ActiveEnterTimestamp,NextElapseUSecRealtime,LastTriggerUSec,Result,ExecMainStatus,ExecMainStartTimestamp,ExecMainExitTimestamp";

        readonly UnitFiles unitFiles = new(commands, logger);

        BackendOptions Options => options.Value;

        /// <summary>Where systemd keeps Persistent= timers' last-run stamps</summary>
        internal string TimerStampDirectory { get; set; } = "/var/lib/systemd/timers";

        /// <summary>Why tasks can't run here, or null</summary>
        public string? Problem => Options.SystemdRunning ? null : "systemd isn't running, so the panel can't schedule tasks on this server.";

        public string ServiceFile(ManagedTask task) => Path.Combine(Options.SystemdDirectory, task.ServiceName);

        public string TimerFile(ManagedTask task) => Path.Combine(Options.SystemdDirectory, task.TimerName);

        public string EnvironmentFile(ManagedTask task) => Path.Combine(Options.EnvironmentFolder, $"iigo-task-{task.Name}.env");

        // ---- Reading ----

        public async Task<List<ManagedTask>> ListAsync(CancellationToken cancellationToken = default)
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            return await db.Tasks.AsNoTracking().OrderBy(x => x.Name).ToListAsync(cancellationToken);
        }

        public async Task<ManagedTask?> GetAsync(int id, CancellationToken cancellationToken = default)
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            return await db.Tasks.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        }

        public async Task<ManagedTask?> GetByNameAsync(string name, CancellationToken cancellationToken = default)
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            return await db.Tasks.AsNoTracking().FirstOrDefaultAsync(x => x.Name == name, cancellationToken);
        }

        /// <summary>The files as they'd be written, for showing on the task's page</summary>
        public IReadOnlyList<BackendFile> Render(ManagedTask task)
        {
            var files = new List<BackendFile>
            {
                new(TimerFile(task), TaskRenderer.RenderTimer(task)),
                new(ServiceFile(task), TaskRenderer.RenderService(task, EnvironmentFile(task))),
            };
            if (task.Settings.Environment.Count > 0)
                files.Add(new(EnvironmentFile(task), TaskRenderer.RenderEnvironment(task), Private: true));
            return files;
        }

        // ---- Changing ----

        public async Task<TaskResult> CreateAsync(ManagedTask draft, CancellationToken cancellationToken = default)
        {
            await Gate.WaitAsync(cancellationToken);
            try
            {
                await using var db = await contexts.CreateDbContextAsync(cancellationToken);
                var others = await db.Tasks.AsNoTracking().ToListAsync(cancellationToken);
                var task = new ManagedTask { Name = draft.Name, Enabled = draft.Enabled, Settings = draft.Settings.Clone() };

                var errors = await ValidateAsync(task, others, isNew: true, cancellationToken);
                if (errors.Count > 0)
                    return new TaskResult(false, Errors: errors);

                task.Created = task.Updated = DateTime.UtcNow;
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                db.Tasks.Add(task);
                await db.SaveChangesAsync(cancellationToken);
                return await ApplyAsync(task, transaction, cancellationToken);
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>Changes a task's state or settings, then writes it. The name can't change.</summary>
        public async Task<TaskResult> UpdateAsync(int id, Action<ManagedTask> change, CancellationToken cancellationToken = default)
        {
            await Gate.WaitAsync(cancellationToken);
            try
            {
                await using var db = await contexts.CreateDbContextAsync(cancellationToken);
                var task = await db.Tasks.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
                if (task == null)
                    return TaskResult.Failed($"Task {id} was not found.");

                var draft = task.Copy();
                change(draft);
                draft.Name = task.Name;

                var others = await db.Tasks.AsNoTracking().Where(x => x.Id != id).ToListAsync(cancellationToken);
                var errors = await ValidateAsync(draft, others, isNew: false, cancellationToken);
                if (errors.Count > 0)
                    return new TaskResult(false, Errors: errors);

                task.Enabled = draft.Enabled;
                task.Settings = draft.Settings;
                task.Updated = DateTime.UtcNow;

                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                return await ApplyAsync(task, transaction, cancellationToken);
            }
            finally
            {
                Gate.Release();
            }
        }

        public Task<TaskResult> SetEnabledAsync(int id, bool enabled, CancellationToken cancellationToken = default) =>
            UpdateAsync(id, x => x.Enabled = enabled, cancellationToken);

        /// <summary>Stops the timer and a run in progress, then deletes the files</summary>
        public async Task<TaskResult> DeleteAsync(int id, CancellationToken cancellationToken = default)
        {
            await Gate.WaitAsync(cancellationToken);
            try
            {
                await using var db = await contexts.CreateDbContextAsync(cancellationToken);
                var task = await db.Tasks.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
                if (task == null)
                    return TaskResult.Failed($"Task {id} was not found.");

                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                db.Tasks.Remove(task);
                await db.SaveChangesAsync(cancellationToken);
                try
                {
                    await Systemctl(["disable", "--now", task.TimerName], cancellationToken);
                    await Systemctl(["stop", task.ServiceName], cancellationToken);
                    await unitFiles.WriteAsync([(TimerFile(task), null, false), (ServiceFile(task), null, false), (EnvironmentFile(task), null, true)], null, "", cancellationToken);
                    await unitFiles.DaemonReloadAsync(cancellationToken);
                    await Systemctl(["reset-failed", task.ServiceName], cancellationToken);
                    // systemd keeps it, and a new task with the same name would then catch up on a run at once
                    var stamp = Path.Combine(TimerStampDirectory, $"stamp-{task.TimerName}");
                    if (File.Exists(stamp))
                        File.Delete(stamp);
                    await transaction.CommitAsync(cancellationToken);
                    return new TaskResult(true, task, Notice: $"Deleted {task.Name}.");
                }
                catch (BackendException ex)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return TaskResult.Failed(ex.Message, ex.Output);
                }
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>Starts a run now, whether or not the schedule is on. Returns at once; the run goes on by itself.</summary>
        public async Task<TaskResult> RunNowAsync(ManagedTask task, CancellationToken cancellationToken = default)
        {
            if (Problem is string problem)
                return TaskResult.Failed(problem);
            var result = await Systemctl(["start", "--no-block", task.ServiceName], cancellationToken);
            return result.Succeeded
                ? new TaskResult(true, task, Notice: $"Started {task.Name}.")
                : TaskResult.Failed($"{task.Name} didn't start.", FileWebServer.CommandOutput(result));
        }

        /// <summary>Stops a run in progress. The schedule stays as it is.</summary>
        public async Task<TaskResult> StopAsync(ManagedTask task, CancellationToken cancellationToken = default)
        {
            if (Problem is string problem)
                return TaskResult.Failed(problem);
            var result = await Systemctl(["stop", task.ServiceName], cancellationToken);
            return result.Succeeded
                ? new TaskResult(true, task, Notice: $"Stopped {task.Name}.")
                : TaskResult.Failed($"{task.Name} didn't stop.", FileWebServer.CommandOutput(result));
        }

        async Task<Dictionary<string, string>> ValidateAsync(ManagedTask task, List<ManagedTask> others, bool isNew, CancellationToken cancellationToken)
        {
            var errors = TaskValidator.Validate(task, others, isNew);
            if (Problem is string problem)
                errors.TryAdd("Name", problem);
            if (errors.Count > 0)
                return errors;

            if (!await AccountExistsAsync("passwd", task.Settings.User, cancellationToken))
                errors.TryAdd("User", $"There's no account named {task.Settings.User}.");
            if (task.Settings.Group != null && !await AccountExistsAsync("group", task.Settings.Group, cancellationToken))
                errors.TryAdd("Group", $"There's no group named {task.Settings.Group}.");
            if (task.Settings.WorkingDirectory != null && !Directory.Exists(task.Settings.WorkingDirectory))
                errors.TryAdd("WorkingDirectory", $"{task.Settings.WorkingDirectory} doesn't exist.");
            var preview = await PreviewAsync(task.Settings, 1, cancellationToken);
            if (preview.Error != null)
                errors.TryAdd(task.Settings.Schedule == ScheduleKind.Custom ? "Calendar" : "Schedule", preview.Error);
            return errors;
        }

        async Task<bool> AccountExistsAsync(string database, string name, CancellationToken cancellationToken) =>
            (await commands.RunAsync("getent", [database, name], TimeSpan.FromSeconds(10), cancellationToken)).Succeeded;

        async Task<TaskResult> ApplyAsync(ManagedTask task, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, CancellationToken cancellationToken)
        {
            try
            {
                var serviceFile = ServiceFile(task);
                var timerFile = TimerFile(task);
                var environmentFile = EnvironmentFile(task);
                var wanted = new List<(string Path, string? Content, bool Private)>
                {
                    (serviceFile, TaskRenderer.RenderService(task, environmentFile), false),
                    (timerFile, TaskRenderer.RenderTimer(task), false),
                    (environmentFile, task.Settings.Environment.Count > 0 ? TaskRenderer.RenderEnvironment(task) : null, true),
                };
                var changed = await unitFiles.WriteAsync(wanted, async () =>
                {
                    await unitFiles.DaemonReloadAsync(cancellationToken);
                    var verify = await commands.RunAsync("systemd-analyze", ["verify", serviceFile, timerFile], CommandTimeout, cancellationToken);
                    return verify.Succeeded ? null : FileWebServer.CommandOutput(verify);
                }, "systemd refused the task, so nothing was changed.", cancellationToken);

                // The timer, not the service, is what's enabled: it starts the service on schedule
                var timer = await Systemctl([task.Enabled ? "enable" : "disable", "--now", task.TimerName], cancellationToken);
                if (!timer.Succeeded)
                    throw new BackendException($"systemd didn't {(task.Enabled ? "turn on" : "turn off")} the schedule.", FileWebServer.CommandOutput(timer));
                // A changed schedule only takes effect when the timer starts again
                if (changed && task.Enabled)
                    await Systemctl(["restart", task.TimerName], cancellationToken);

                await transaction.CommitAsync(cancellationToken);
                var notice = task.Enabled ? (changed ? "Saved. The schedule is on." : "The schedule is on.") : (changed ? "Saved. The schedule is off." : "The schedule is off.");
                return new TaskResult(true, task, Notice: notice);
            }
            catch (BackendException ex)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                logger.LogWarning("Task {Task} wasn't changed: {Error} {Output}", task.Name, ex.Message, ex.Output);
                return TaskResult.Failed(ex.Message, ex.Output);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }
        }

        // ---- Status ----

        public async Task<Dictionary<string, TaskRunStatus>> GetStatusesAsync(IReadOnlyList<ManagedTask> tasks, CancellationToken cancellationToken = default)
        {
            var statuses = new Dictionary<string, TaskRunStatus>();
            if (tasks.Count == 0 || Problem != null)
                return statuses;
            var units = tasks.SelectMany(x => new[] { x.TimerName, x.ServiceName }).ToList();
            var result = await ShowAsync(units, StatusProperties, cancellationToken);
            var blocks = SystemdServices.ParseShow(result).ToDictionary(x => x.GetValueOrDefault("Id", ""));
            foreach (var task in tasks)
                statuses[task.Name] = ToStatus(blocks.GetValueOrDefault(task.TimerName), blocks.GetValueOrDefault(task.ServiceName));
            return statuses;
        }

        public async Task<TaskRunStatus?> GetStatusAsync(ManagedTask task, CancellationToken cancellationToken = default) =>
            (await GetStatusesAsync([task], cancellationToken)).GetValueOrDefault(task.Name);

        internal static TaskRunStatus ToStatus(Dictionary<string, string>? timer, Dictionary<string, string>? service)
        {
            string Timer(string key) => timer?.GetValueOrDefault(key) ?? "";
            string Service(string key) => service?.GetValueOrDefault(key) ?? "";

            var state = Service("ActiveState") is "activating" or "deactivating" ? "Running" : Timer("ActiveState") == "active" ? "Scheduled" : "Off";
            var exited = SystemdServices.ParseUnixTimestamp(Service("ExecMainExitTimestamp"));
            var started = SystemdServices.ParseUnixTimestamp(Service("ExecMainStartTimestamp"));
            // With Persistent=true systemd stamps a new timer when it first starts, though nothing ran then
            var triggered = SystemdServices.ParseUnixTimestamp(Timer("LastTriggerUSec"));
            var timerStarted = SystemdServices.ParseUnixTimestamp(Timer("ActiveEnterTimestamp"));
            if (triggered != null && timerStarted != null && Math.Abs((triggered.Value - timerStarted.Value).TotalSeconds) < 5)
                triggered = null;
            var lastRun = started ?? triggered;
            int? exitCode = exited != null && int.TryParse(Service("ExecMainStatus"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) ? code : null;
            string? lastResult = exited == null ? null : Service("Result") switch
            {
                "success" => "Succeeded",
                "timeout" => "Timed out",
                "" => null,
                _ => "Failed",
            };
            return new TaskRunStatus(state, state == "Off" ? null : SystemdServices.ParseUnixTimestamp(Timer("NextElapseUSecRealtime")), lastRun, lastResult, exitCode);
        }

        /// <summary>The run's output, from the journal</summary>
        public async Task<string> GetLogAsync(ManagedTask task, int lines = 100, CancellationToken cancellationToken = default)
        {
            var result = await commands.RunAsync("journalctl", ["-u", task.ServiceName, "-n", lines.ToString(CultureInfo.InvariantCulture), "--no-pager", "-o", "short-iso"], CommandTimeout, cancellationToken);
            return result.Succeeded ? result.Output.TrimEnd() : FileWebServer.CommandOutput(result);
        }

        /// <summary>The schedule's next runs, in the server's time zone, or why systemd won't take it</summary>
        public async Task<SchedulePreview> PreviewAsync(TaskSettings settings, int count = 5, CancellationToken cancellationToken = default)
        {
            var expression = TaskSchedule.OnCalendar(settings);
            if (expression.Length == 0 || !TaskValidator.CalendarPattern().IsMatch(expression))
                return new SchedulePreview(null, [], "Enter a calendar expression.");
            if (!File.Exists("/usr/bin/systemd-analyze") && !File.Exists("/bin/systemd-analyze"))
                return new SchedulePreview(null, [], null);
            var result = await commands.RunAsync("systemd-analyze", ["calendar", $"--iterations={count}", "--", expression], CommandTimeout, cancellationToken);
            if (!result.Succeeded)
                return new SchedulePreview(null, [], $"systemd doesn't accept this schedule. {FileWebServer.CommandOutput(result)}".Trim());
            var (normalized, runs) = ParseCalendar(result.Output);
            return new SchedulePreview(normalized, runs, runs.Count == 0 ? "This schedule never runs again." : null);
        }

        // ---- The rest of the server ----

        /// <summary>The server's other timers, such as apt-daily.timer and certbot.timer</summary>
        public async Task<List<ServerTimer>> ListServerTimersAsync(CancellationToken cancellationToken = default)
        {
            if (Problem != null)
                return [];
            var list = await Systemctl(["list-units", "--type=timer", "--all", "--plain", "--no-legend", "--no-pager"], cancellationToken);
            var names = SystemdServices.ParseFirstColumn(list.Output)
                .Where(x => x.EndsWith(".timer", StringComparison.Ordinal) && !x.StartsWith("iigo-task-", StringComparison.Ordinal))
                .Distinct()
                .ToList();
            if (names.Count == 0)
                return [];
            var output = await ShowAsync(names, "--property=Id,Description,ActiveState,Unit,TimersCalendar,TimersMonotonic,NextElapseUSecRealtime,LastTriggerUSec", cancellationToken);
            return [.. SystemdServices.ParseShow(output)
                .Select(x => new ServerTimer(
                    x.GetValueOrDefault("Id", ""),
                    x.GetValueOrDefault("Description", ""),
                    x.GetValueOrDefault("Unit", ""),
                    ParseTimers(x.GetValueOrDefault("TimersCalendar", "") + x.GetValueOrDefault("TimersMonotonic", "")),
                    x.GetValueOrDefault("ActiveState") == "active",
                    SystemdServices.ParseUnixTimestamp(x.GetValueOrDefault("NextElapseUSecRealtime", "")),
                    SystemdServices.ParseUnixTimestamp(x.GetValueOrDefault("LastTriggerUSec", ""))))
                .Where(x => x.Name.Length > 0)
                .OrderBy(x => x.Name, StringComparer.Ordinal)];
        }

        /// <summary>cron jobs from the system crontab, /etc/cron.d, users' crontabs and the cron.daily-style folders</summary>
        public List<CronEntry> ListCronEntries()
        {
            var settings = serverOptions.Value;
            var entries = new List<CronEntry>();
            void Read(string file, string? user)
            {
                try
                {
                    entries.AddRange(ParseCrontab(File.ReadAllText(file), file, user));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "Could not read {File}", file);
                }
            }

            if (File.Exists(settings.CrontabFile))
                Read(settings.CrontabFile, null);
            foreach (var file in Files(settings.CronDirectory).Where(x => !Path.GetFileName(x).StartsWith('.')))
                Read(file, null);
            foreach (var file in Files(settings.UserCrontabDirectory))
                Read(file, Path.GetFileName(file));
            foreach (var (folder, schedule) in new[] { ("hourly", "Hourly"), ("daily", "Daily"), ("weekly", "Weekly"), ("monthly", "Monthly") })
            {
                var directory = Path.Combine(Path.GetDirectoryName(settings.CronDirectory) ?? "/etc", $"cron.{folder}");
                foreach (var file in Files(directory).Where(x => !Path.GetFileName(x).StartsWith('.') && Path.GetFileName(x) != "placeholder"))
                    entries.Add(new CronEntry(directory, schedule, "root", file));
            }
            return entries;
        }

        static IEnumerable<string> Files(string directory)
        {
            try
            {
                return Directory.Exists(directory) ? Directory.GetFiles(directory).Order(StringComparer.Ordinal) : [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return [];
            }
        }

        async Task<string> ShowAsync(IReadOnlyList<string> units, string properties, CancellationToken cancellationToken)
        {
            var result = await SystemdServices.ShowWithTimesAsync(arguments => Systemctl(arguments, cancellationToken), [properties, "--", .. units]);
            return result.Output;
        }

        Task<CommandResult> Systemctl(IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
            commands.RunAsync("systemctl", arguments, CommandTimeout, cancellationToken);

        // ---- Parsing ----

        [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\s*=")]
        private static partial System.Text.RegularExpressions.Regex VariableLine();

        /// <summary>"Normalized form:" and the "Next elapse:" and "Iter. #n:" lines of systemd-analyze calendar</summary>
        internal static (string? Normalized, List<string> Runs) ParseCalendar(string output)
        {
            string? normalized = null;
            var runs = new List<string>();
            foreach (var line in output.Split('\n'))
            {
                var colon = line.IndexOf(':');
                if (colon < 0)
                    continue;
                var key = line[..colon].Trim();
                var value = line[(colon + 1)..].Trim();
                if (key == "Normalized form")
                    normalized = value;
                else if ((key == "Next elapse" || key.StartsWith("Iter. #", StringComparison.Ordinal)) && value != "never")
                    runs.Add(value);
            }
            return (normalized, runs);
        }

        /// <summary>
        /// TimersCalendar and TimersMonotonic as systemctl show prints them, such as
        /// "{ OnCalendar=*-*-* 06,18:00:00 ; next_elapse=... }", as "OnCalendar=*-*-* 06,18:00:00"
        /// </summary>
        internal static string ParseTimers(string value) =>
            string.Join("; ", value.Split('{', StringSplitOptions.RemoveEmptyEntries)
                // systemctl show says OnUnitActiveUSec where unit files say OnUnitActiveSec
                .Select(x => x.Split(" ; ")[0].Trim(' ', '}').Replace("USec=", "Sec=", StringComparison.Ordinal))
                .Where(x => x.StartsWith("On", StringComparison.Ordinal)));

        /// <summary>
        /// Jobs in a crontab. System crontabs (<paramref name="user"/> null) name the user after the schedule; a user's
        /// own crontab doesn't. Variable lines such as SHELL=/bin/sh and comments are skipped.
        /// </summary>
        internal static List<CronEntry> ParseCrontab(string text, string source, string? user)
        {
            var entries = new List<CronEntry>();
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                    continue;
                // NAME=value or NAME = value
                if (VariableLine().IsMatch(line))
                    continue;
                var fields = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                var scheduleFields = fields[0].StartsWith('@') ? 1 : 5;
                var userFields = user == null ? 1 : 0;
                if (fields.Length < scheduleFields + userFields + 1)
                    continue;
                var command = string.Join(' ', fields.Skip(scheduleFields + userFields));
                entries.Add(new CronEntry(source, string.Join(' ', fields.Take(scheduleFields)), user ?? fields[scheduleFields], command));
            }
            return entries;
        }
    }
}
