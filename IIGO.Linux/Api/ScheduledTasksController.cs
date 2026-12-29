using System.ComponentModel.DataAnnotations;
using IIGO.Api;
using IIGO.Linux.Backends;
using IIGO.Linux.Tasks;
using IIGO.Services;
using Microsoft.AspNetCore.Mvc;

namespace IIGO.Linux.Api
{
    /// <summary>
    /// Scheduled tasks the panel runs as systemd timers, on the Windows edition's routes. A task is named by the name
    /// it was given. Environment variable values are never returned, since they often hold passwords.
    /// </summary>
    [ApiArea(ApiScopes.ScheduledTasks)]
    [Route("api/tasks")]
    public class ScheduledTasksController(ILogger<ScheduledTasksController> logger, TaskService tasks) : ApiControllerBase(logger)
    {
        /// <summary>Lists the panel's tasks. Every word in <paramref name="search"/> has to match the name, description, command or schedule.</summary>
        [HttpGet]
        public async Task<ActionResult<List<TaskDto>>> GetTasks([FromQuery] string? search = null, CancellationToken cancellationToken = default)
        {
            var terms = (search ?? "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var list = (await tasks.ListAsync(cancellationToken)).Where(x => terms.All(SearchText(x).Contains)).ToList();
            var statuses = await tasks.GetStatusesAsync(list, cancellationToken);
            return list.Select(x => TaskDto.From(x, statuses.GetValueOrDefault(x.Name))).ToList();
        }

        [HttpGet("{name}")]
        public async Task<ActionResult<TaskDto>> GetTask(string name, CancellationToken cancellationToken)
        {
            var task = await tasks.GetByNameAsync(name, cancellationToken);
            if (task == null)
                return NotFound(name);
            return TaskDto.From(task, await tasks.GetStatusAsync(task, cancellationToken));
        }

        /// <summary>The last lines the task's runs wrote to the journal</summary>
        [HttpGet("{name}/log")]
        [Produces("text/plain")]
        public async Task<IActionResult> GetLog(string name, [FromQuery] int lines = 100, CancellationToken cancellationToken = default)
        {
            var task = await tasks.GetByNameAsync(name, cancellationToken);
            if (task == null)
                return NotFound(name);
            return Content(await tasks.GetLogAsync(task, Math.Clamp(lines, 1, 1000), cancellationToken), "text/plain");
        }

        /// <summary>
        /// Adds a task. Needs a full-access key: a task runs any command as any account, root included, so adding or
        /// changing one is as good as being an administrator.
        /// </summary>
        [HttpPost]
        [ApiFullAccess]
        public async Task<ActionResult<TaskDto>> AddTask([FromBody] CreateTaskRequest request, CancellationToken cancellationToken)
        {
            var draft = new ManagedTask { Name = request.Name, Enabled = request.Enabled };
            if (Apply(request.Settings ?? new TaskSettingsRequest(), draft.Settings, previous: null) is { } problem)
                return problem;

            var result = await tasks.CreateAsync(draft, cancellationToken);
            if (!result.Succeeded)
                return FromFailure(result);
            Logger.LogWarning("API key {KeyName} created scheduled task {Task}", KeyName, result.Task!.Name);
            return CreatedAtAction(nameof(GetTask), new { name = result.Task.Name }, TaskDto.From(result.Task, await tasks.GetStatusAsync(result.Task, cancellationToken)));
        }

        /// <summary>Changes settings. Fields left out keep their values. An environment variable sent without a value keeps its value. Needs a full-access key, like adding a task.</summary>
        [HttpPut("{name}")]
        [ApiFullAccess]
        public async Task<ActionResult<TaskDto>> UpdateTask(string name, [FromBody] TaskSettingsRequest request, CancellationToken cancellationToken)
        {
            var task = await tasks.GetByNameAsync(name, cancellationToken);
            if (task == null)
                return NotFound(name);
            var settings = task.Settings.Clone();
            if (Apply(request, settings, task.Settings) is { } problem)
                return problem;

            var result = await tasks.UpdateAsync(task.Id, x => x.Settings = settings, cancellationToken);
            if (!result.Succeeded)
                return FromFailure(result);
            Logger.LogWarning("API key {KeyName} changed scheduled task {Task}", KeyName, task.Name);
            return TaskDto.From(result.Task!, await tasks.GetStatusAsync(result.Task!, cancellationToken));
        }

        [HttpDelete("{name}")]
        public Task<IActionResult> DeleteTask(string name, CancellationToken cancellationToken) =>
            Change(name, "deleted", task => tasks.DeleteAsync(task.Id, cancellationToken), cancellationToken);

        /// <summary>Starts a run now, whether or not the schedule is on. Returns once it has started.</summary>
        [HttpPost("{name}/run"), ApiAccessLevel(ApiAccess.Operate)]
        public Task<IActionResult> RunTask(string name, CancellationToken cancellationToken) =>
            Change(name, "ran", task => tasks.RunNowAsync(task, cancellationToken), cancellationToken);

        /// <summary>Stops a run in progress. The schedule stays as it is.</summary>
        [HttpPost("{name}/stop"), ApiAccessLevel(ApiAccess.Operate)]
        public Task<IActionResult> StopTask(string name, CancellationToken cancellationToken) =>
            Change(name, "stopped", task => tasks.StopAsync(task, cancellationToken), cancellationToken);

        /// <summary>Turns the schedule on</summary>
        [HttpPost("{name}/enable")]
        public Task<IActionResult> EnableTask(string name, CancellationToken cancellationToken) =>
            Change(name, "enabled", task => tasks.SetEnabledAsync(task.Id, true, cancellationToken), cancellationToken);

        /// <summary>Turns the schedule off. A run in progress carries on.</summary>
        [HttpPost("{name}/disable")]
        public Task<IActionResult> DisableTask(string name, CancellationToken cancellationToken) =>
            Change(name, "disabled", task => tasks.SetEnabledAsync(task.Id, false, cancellationToken), cancellationToken);

        async Task<IActionResult> Change(string name, string action, Func<ManagedTask, Task<TaskResult>> change, CancellationToken cancellationToken)
        {
            var task = await tasks.GetByNameAsync(name, cancellationToken);
            if (task == null)
                return NotFound(name);
            var result = await change(task);
            if (!result.Succeeded || result.Error != null)
                return FromFailure(result);
            Logger.LogWarning("API key {KeyName} {Action} scheduled task {Task}", KeyName, action, task.Name);
            return NoContent();
        }

        static string SearchText(ManagedTask task) =>
            $"{task.Name} {task.Settings.Description} {task.Settings.Command} {TaskSchedule.Describe(task.Settings)}".ToLowerInvariant();

        ObjectResult NotFound(string name) => NotFoundProblem($"Scheduled task {name} was not found");

        // Copies the fields that were sent. Returns a problem when one can't be read.
        ActionResult? Apply(TaskSettingsRequest request, TaskSettings settings, TaskSettings? previous)
        {
            if (request.Description != null) settings.Description = request.Description == "" ? null : request.Description;
            if (request.Command != null) settings.Command = request.Command;
            if (request.WorkingDirectory != null) settings.WorkingDirectory = request.WorkingDirectory == "" ? null : request.WorkingDirectory;
            if (request.User != null) settings.User = request.User;
            if (request.Group != null) settings.Group = request.Group == "" ? null : request.Group;
            if (request.IntervalMinutes is int interval) settings.IntervalMinutes = interval;
            if (request.Minute is int minute) settings.Minute = minute;
            if (request.Time != null) settings.Time = request.Time;
            if (request.DayOfMonth is int day) settings.DayOfMonth = day;
            if (request.Calendar != null) settings.Calendar = request.Calendar;
            if (request.CatchUp is bool catchUp) settings.CatchUp = catchUp;
            if (request.RandomDelayMinutes is int delay) settings.RandomDelayMinutes = delay;
            if (request.TimeLimitMinutes is int limit) settings.TimeLimitMinutes = limit;

            if (request.Schedule != null)
            {
                if (!Enum.TryParse<ScheduleKind>(request.Schedule, ignoreCase: true, out var schedule))
                    return Invalid("Schedule", "Schedule is Minutes, Hourly, Daily, Weekly, Monthly or Custom.");
                settings.Schedule = schedule;
            }
            if (request.Days != null)
            {
                var days = new List<DayOfWeek>();
                foreach (var name in request.Days)
                {
                    if (!Enum.TryParse<DayOfWeek>(name, ignoreCase: true, out var dayOfWeek) || int.TryParse(name, out _))
                        return Invalid("Days", "Days are Monday to Sunday, spelled out.");
                    days.Add(dayOfWeek);
                }
                settings.Days = days;
            }
            if (request.Environment != null)
            {
                var variables = new List<EnvironmentVariable>();
                foreach (var variable in request.Environment)
                {
                    var value = variable.Value ?? previous?.Environment.FirstOrDefault(x => x.Name == variable.Name)?.Value;
                    if (value == null)
                        return Invalid("Environment", $"{variable.Name} needs a value.");
                    variables.Add(new EnvironmentVariable { Name = variable.Name, Value = value });
                }
                settings.Environment = variables;
            }
            return null;
        }

        ActionResult Invalid(string key, string message)
        {
            ModelState.AddModelError(key, message);
            return ValidationProblem(ModelState);
        }

        ActionResult FromFailure(TaskResult result)
        {
            if (result.Errors is { Count: > 0 } errors)
            {
                foreach (var (key, message) in errors)
                    ModelState.AddModelError(key, message);
                return ValidationProblem(ModelState);
            }
            if (result.Error?.EndsWith("was not found.", StringComparison.Ordinal) == true)
                return NotFoundProblem(result.Error.TrimEnd('.'));

            var problem = Problem(statusCode: StatusCodes.Status422UnprocessableEntity, detail: result.Error);
            if (result.Output != null && problem.Value is ProblemDetails details)
                details.Extensions["output"] = result.Output;
            return problem;
        }

        /// <summary>
        /// State is Scheduled, Running or Off. LastResult is Succeeded, Failed, Timed out, or null before the first
        /// run since the server started. Times are UTC. ScheduleText is the schedule in words; OnCalendar is systemd's.
        /// </summary>
        public sealed record TaskDto(
            string Name,
            string? Description,
            bool Enabled,
            string State,
            DateTime? NextRunTime,
            DateTime? LastRunTime,
            string? LastResult,
            int? LastExitCode,
            string Command,
            string? WorkingDirectory,
            string User,
            string? Group,
            List<string> EnvironmentNames,
            string Schedule,
            string ScheduleText,
            string OnCalendar,
            int IntervalMinutes,
            int Minute,
            string Time,
            List<string> Days,
            int DayOfMonth,
            string? Calendar,
            bool CatchUp,
            int RandomDelayMinutes,
            int TimeLimitMinutes,
            string TimerName,
            string ServiceName,
            DateTime Created,
            DateTime Updated)
        {
            public static TaskDto From(ManagedTask t, TaskRunStatus? status)
            {
                var s = t.Settings;
                return new(t.Name, s.Description, t.Enabled, status?.State ?? (t.Enabled ? "Scheduled" : "Off"),
                    status?.NextRun, status?.LastRun, status?.LastResult, status?.LastExitCode,
                    s.Command ?? "", s.WorkingDirectory, s.User, s.Group, [.. s.Environment.Select(x => x.Name)],
                    s.Schedule.ToString(), TaskSchedule.Describe(s), TaskSchedule.OnCalendar(s),
                    s.IntervalMinutes, s.Minute, s.Time, [.. s.Days.Select(x => x.ToString())], s.DayOfMonth, s.Calendar,
                    s.CatchUp, s.RandomDelayMinutes, s.TimeLimitMinutes, t.TimerName, t.ServiceName,
                    DateTime.SpecifyKind(t.Created, DateTimeKind.Utc), DateTime.SpecifyKind(t.Updated, DateTimeKind.Utc));
            }
        }

        public class EnvironmentVariableRequest
        {
            [Required]
            public string Name { get; set; } = "";

            // Leave out on a change to keep the current value
            public string? Value { get; set; }
        }

        /// <summary>Fields left out keep their values on a change, or take the defaults on a new task</summary>
        public class TaskSettingsRequest
        {
            public string? Description { get; set; }
            public string? Command { get; set; }
            public string? WorkingDirectory { get; set; }
            public string? User { get; set; }
            public string? Group { get; set; }

            // Minutes, Hourly, Daily, Weekly, Monthly or Custom
            public string? Schedule { get; set; }
            public int? IntervalMinutes { get; set; }
            public int? Minute { get; set; }

            // HH:mm in the server's time zone
            public string? Time { get; set; }

            // Monday to Sunday
            public List<string>? Days { get; set; }

            // 1 to 31, or 0 for the last day
            public int? DayOfMonth { get; set; }

            // systemd's OnCalendar=, for Custom
            public string? Calendar { get; set; }
            public bool? CatchUp { get; set; }
            public int? RandomDelayMinutes { get; set; }
            public int? TimeLimitMinutes { get; set; }

            // Replaces the whole list when sent
            public List<EnvironmentVariableRequest>? Environment { get; set; }
        }

        public class CreateTaskRequest
        {
            [Required]
            public string Name { get; set; } = "";

            // Whether the schedule starts on
            public bool Enabled { get; set; } = true;

            public TaskSettingsRequest? Settings { get; set; }
        }
    }
}
