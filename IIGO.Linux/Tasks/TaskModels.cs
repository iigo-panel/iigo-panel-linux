using System.Text.Json;
using System.Text.Json.Serialization;
using IIGO.Linux.Backends;

namespace IIGO.Linux.Tasks
{
    [JsonConverter(typeof(JsonStringEnumConverter<ScheduleKind>))]
    public enum ScheduleKind
    {
        /// <summary>Every few minutes, counted from the top of the hour</summary>
        Minutes,

        /// <summary>Every hour, at one minute past</summary>
        Hourly,

        Daily,

        /// <summary>On the picked days of the week</summary>
        Weekly,

        /// <summary>On one day of the month, or the last</summary>
        Monthly,

        /// <summary>A systemd calendar expression, such as Mon..Fri *-*-* 08:30</summary>
        Custom
    }

    /// <summary>
    /// A command the panel runs on a schedule, as a systemd timer and the one-shot service it starts. Replaces the
    /// Windows edition's Task Scheduler tasks. The database is the source of truth: the unit files are written from it.
    /// </summary>
    public class ManagedTask
    {
        public int Id { get; set; }

        /// <summary>Lower-case letters, digits and hyphens. Names the files (iigo-task-&lt;name&gt;.timer), so it can't change.</summary>
        public string Name { get; set; } = "";

        /// <summary>The timer is on: the task runs on its schedule</summary>
        public bool Enabled { get; set; } = true;

        public TaskSettings Settings { get; set; } = new();

        public DateTime Created { get; set; }

        public DateTime Updated { get; set; }

        public string ServiceName => $"iigo-task-{Name}.service";

        public string TimerName => $"iigo-task-{Name}.timer";

        public ManagedTask Copy() => new() { Id = Id, Name = Name, Enabled = Enabled, Settings = Settings.Clone(), Created = Created, Updated = Updated };
    }

    /// <summary>Everything about a task except its name and state. Stored as one JSON column.</summary>
    public class TaskSettings
    {
        public string? Description { get; set; }

        /// <summary>The program and its arguments, starting with the program's full path</summary>
        public string? Command { get; set; }

        public string? WorkingDirectory { get; set; }

        /// <summary>The account it runs as. root is allowed, as SYSTEM is on Windows.</summary>
        public string User { get; set; } = "root";

        /// <summary>Blank: the user's own group</summary>
        public string? Group { get; set; }

        /// <summary>Written to a file only root can read</summary>
        public List<EnvironmentVariable> Environment { get; set; } = [];

        public ScheduleKind Schedule { get; set; } = ScheduleKind.Daily;

        /// <summary>For <see cref="ScheduleKind.Minutes"/>: 1 to 59</summary>
        public int IntervalMinutes { get; set; } = 15;

        /// <summary>For <see cref="ScheduleKind.Hourly"/>: minutes past the hour, 0 to 59</summary>
        public int Minute { get; set; }

        /// <summary>For daily, weekly and monthly schedules: HH:mm, 24-hour, in the server's time zone</summary>
        public string Time { get; set; } = "03:00";

        /// <summary>For <see cref="ScheduleKind.Weekly"/></summary>
        public List<DayOfWeek> Days { get; set; } = [DayOfWeek.Sunday];

        /// <summary>For <see cref="ScheduleKind.Monthly"/>: 1 to 31, or 0 for the last day</summary>
        public int DayOfMonth { get; set; } = 1;

        /// <summary>For <see cref="ScheduleKind.Custom"/>: systemd's OnCalendar=</summary>
        public string? Calendar { get; set; }

        /// <summary>Runs once at startup if a run was missed while the server was off, like Windows' "run as soon as possible"</summary>
        public bool CatchUp { get; set; } = true;

        /// <summary>Starts up to this many minutes late, so many servers don't all run at once. 0: on time.</summary>
        public int RandomDelayMinutes { get; set; }

        /// <summary>Stopped if still running after this long. 0: no limit.</summary>
        public int TimeLimitMinutes { get; set; } = 60;

        public TaskSettings Clone() =>
            JsonSerializer.Deserialize<TaskSettings>(JsonSerializer.Serialize(this, TaskJson.Options), TaskJson.Options)!;
    }

    internal static class TaskJson
    {
        public static readonly JsonSerializerOptions Options = new()
        {
            Converters = { new JsonStringEnumConverter() },
        };
    }
}
