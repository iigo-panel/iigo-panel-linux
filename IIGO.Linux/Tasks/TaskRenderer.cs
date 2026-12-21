using System.Globalization;
using System.Text;
using IIGO.Linux.Backends;

namespace IIGO.Linux.Tasks
{
    /// <summary>
    /// Writes a task as a one-shot service and the timer that starts it. Its environment variables go to a separate
    /// file only root can read, as a backend's do.
    /// </summary>
    public static class TaskRenderer
    {
        public static string RenderService(ManagedTask task, string environmentFile)
        {
            var settings = task.Settings;
            var text = new StringBuilder();
            text.Append("# Written by IIGO Panel. Changes made here are replaced the next time the task is saved in the panel.\n");
            text.Append($"# Task: {SystemdUnitRenderer.Safe(task.Name)}\n\n");

            text.Append("[Unit]\n");
            text.Append($"Description={Description(task)}\n");
            text.Append("After=network.target\n\n");

            text.Append("[Service]\n");
            text.Append("Type=oneshot\n");
            text.Append($"User={SystemdUnitRenderer.Safe(settings.User)}\n");
            if (settings.Group != null)
                text.Append($"Group={SystemdUnitRenderer.Safe(settings.Group)}\n");
            if (settings.WorkingDirectory != null)
                text.Append($"WorkingDirectory={SystemdUnitRenderer.Safe(settings.WorkingDirectory)}\n");
            if (settings.Environment.Count > 0)
                text.Append($"EnvironmentFile={SystemdUnitRenderer.Safe(environmentFile)}\n");
            text.Append($"ExecStart={SystemdUnitRenderer.Command(settings.Command)}\n");
            text.Append($"TimeoutStartSec={(settings.TimeLimitMinutes > 0 ? $"{settings.TimeLimitMinutes}min" : "infinity")}\n");
            text.Append($"SyslogIdentifier=iigo-task-{SystemdUnitRenderer.Safe(task.Name)}\n");
            return text.ToString();
        }

        public static string RenderTimer(ManagedTask task)
        {
            var settings = task.Settings;
            var text = new StringBuilder();
            text.Append("# Written by IIGO Panel. Changes made here are replaced the next time the task is saved in the panel.\n");
            text.Append($"# Task: {SystemdUnitRenderer.Safe(task.Name)}\n\n");

            text.Append("[Unit]\n");
            text.Append($"Description=Schedule for IIGO task {SystemdUnitRenderer.Safe(task.Name)}\n\n");

            text.Append("[Timer]\n");
            text.Append($"OnCalendar={SystemdUnitRenderer.Safe(TaskSchedule.OnCalendar(settings))}\n");
            text.Append($"Persistent={(settings.CatchUp ? "true" : "false")}\n");
            if (settings.RandomDelayMinutes > 0)
                text.Append($"RandomizedDelaySec={settings.RandomDelayMinutes}min\n");
            // systemd may otherwise start it up to a minute late, to group wake-ups
            text.Append("AccuracySec=1s\n\n");

            text.Append("[Install]\n");
            text.Append("WantedBy=timers.target\n");
            return text.ToString();
        }

        /// <summary>KEY="value" lines, for systemd's EnvironmentFile</summary>
        public static string RenderEnvironment(ManagedTask task)
        {
            var text = new StringBuilder("# Written by IIGO Panel for the task ").Append(SystemdUnitRenderer.Safe(task.Name)).Append(".\n");
            foreach (var variable in task.Settings.Environment)
            {
                if (!BackendValidator.VariableNamePattern().IsMatch(variable.Name) || variable.Value.Any(char.IsControl))
                    throw new InvalidOperationException($"The variable {variable.Name} wasn't checked before writing.");
                text.Append($"{variable.Name}=\"{SystemdUnitRenderer.Quote(variable.Value)}\"\n");
            }
            return text.ToString();
        }

        /// <summary>The task's name and description. % starts a systemd specifier here, so it's doubled.</summary>
        static string Description(ManagedTask task)
        {
            var description = task.Settings.Description;
            if (description != null && description.Any(char.IsControl))
                throw new InvalidOperationException("The description wasn't checked before writing.");
            var text = $"IIGO task {SystemdUnitRenderer.Safe(task.Name)}";
            return string.IsNullOrEmpty(description) ? text : $"{text}: {description.Replace("%", "%%")}";
        }
    }

    /// <summary>A task's schedule as systemd's OnCalendar=, and in plain words</summary>
    public static class TaskSchedule
    {
        static readonly DayOfWeek[] Week = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];

        public static string OnCalendar(TaskSettings settings) => settings.Schedule switch
        {
            ScheduleKind.Minutes => $"*-*-* *:00/{settings.IntervalMinutes:00}:00",
            ScheduleKind.Hourly => $"*-*-* *:{settings.Minute:00}:00",
            ScheduleKind.Daily => $"*-*-* {settings.Time}:00",
            ScheduleKind.Weekly => $"{string.Join(',', Days(settings).Select(Short))} *-*-* {settings.Time}:00",
            // ~01 counts back from the end of the month: the last day
            ScheduleKind.Monthly => settings.DayOfMonth == 0 ? $"*-*~01 {settings.Time}:00" : $"*-*-{settings.DayOfMonth:00} {settings.Time}:00",
            _ => settings.Calendar ?? "",
        };

        public static string Describe(TaskSettings settings) => settings.Schedule switch
        {
            ScheduleKind.Minutes => settings.IntervalMinutes == 1 ? "Every minute" : $"Every {settings.IntervalMinutes} minutes",
            ScheduleKind.Hourly => settings.Minute == 0 ? "Every hour, on the hour" : $"Every hour at {settings.Minute} past",
            ScheduleKind.Daily => $"Every day at {settings.Time}",
            ScheduleKind.Weekly => Days(settings).Count == 7 ? $"Every day at {settings.Time}" : $"Every {string.Join(", ", Days(settings).Select(Short))} at {settings.Time}",
            ScheduleKind.Monthly => settings.DayOfMonth == 0
                ? $"On the last day of each month at {settings.Time}"
                : $"On day {settings.DayOfMonth} of each month at {settings.Time}{(settings.DayOfMonth > 28 ? ", in months that have it" : "")}",
            _ => settings.Calendar ?? "",
        };

        /// <summary>The picked days, Monday first, each once</summary>
        static List<DayOfWeek> Days(TaskSettings settings) => [.. Week.Where(settings.Days.Contains)];

        static string Short(DayOfWeek day) => CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName(day);
    }
}
