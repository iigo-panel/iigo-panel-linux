using System.Globalization;
using System.Text.RegularExpressions;
using IIGO.Linux.Backends;
using IIGO.Linux.Sites;

namespace IIGO.Linux.Tasks
{
    /// <summary>
    /// Checks a task before it's written. Every value that ends up in a unit file is checked against a narrow pattern,
    /// and the renderer checks again, so a value can't add settings. Whether the account exists, and whether systemd
    /// accepts a custom schedule, are checked by <see cref="TaskService"/>.
    /// </summary>
    public static partial class TaskValidator
    {
        public const int MaxDescriptionLength = 200;
        public const int MaxCalendarLength = 200;
        public const int MaxTimeLimitMinutes = 7 * 24 * 60;

        /// <summary>The characters systemd calendar expressions use, including time zone names such as Europe/Berlin</summary>
        [GeneratedRegex(@"^[A-Za-z0-9 *,.:/~+_-]+$")]
        public static partial Regex CalendarPattern();

        /// <summary>Problems found, keyed by field. Empty means it can be written. Puts values in normal form.</summary>
        public static Dictionary<string, string> Validate(ManagedTask task, IEnumerable<ManagedTask> others, bool isNew)
        {
            var errors = new Dictionary<string, string>();
            void Add(string key, string message) => errors.TryAdd(key, message);
            var settings = task.Settings;

            task.Name = task.Name.Trim();
            if (isNew)
            {
                if (!BackendValidator.NamePattern().IsMatch(task.Name))
                    Add("Name", "Use 1 to 40 lower-case letters, digits and hyphens, starting with a letter or digit.");
                else if (others.Any(x => x.Name == task.Name))
                    Add("Name", $"A task named {task.Name} already exists.");
            }

            settings.Description = settings.Description?.Trim() is { Length: > 0 } description ? description : null;
            if (settings.Description is { } text && (text.Length > MaxDescriptionLength || text.Any(char.IsControl)))
                Add("Description", $"Use up to {MaxDescriptionLength} characters on one line.");

            settings.Command = settings.Command?.Trim();
            if (string.IsNullOrEmpty(settings.Command))
                Add("Command", "Enter the command, such as /usr/bin/php /var/www/shop/cron.php.");
            else if (settings.Command.Length > BackendValidator.MaxCommandLength)
                Add("Command", $"Use at most {BackendValidator.MaxCommandLength} characters.");
            else if (settings.Command.Any(char.IsControl))
                Add("Command", "The command can't contain line breaks or control characters.");
            else if (!settings.Command.StartsWith('/'))
                Add("Command", "Start with the program's full path, such as /usr/bin/php. For shell features, use /bin/sh -c '...'.");
            else if (settings.Command.EndsWith('\\'))
                Add("Command", "The command can't end with a backslash.");

            settings.WorkingDirectory = settings.WorkingDirectory?.Trim().TrimEnd('/') is { Length: > 0 } folder ? folder : null;
            if (settings.WorkingDirectory != null && !SiteValidator.IsSafePath(settings.WorkingDirectory))
                Add("WorkingDirectory", "Enter a full path such as /srv/app, using letters, digits and . _ - only.");

            settings.User = settings.User.Trim();
            if (!BackendValidator.AccountPattern().IsMatch(settings.User))
                Add("User", "Enter an account name, such as root or www-data.");
            settings.Group = settings.Group?.Trim() is { Length: > 0 } group ? group : null;
            if (settings.Group != null && !BackendValidator.AccountPattern().IsMatch(settings.Group))
                Add("Group", "Enter a group name, or leave it blank for the user's own group.");

            var names = new HashSet<string>(StringComparer.Ordinal);
            settings.Environment = [.. settings.Environment.Where(x => !string.IsNullOrWhiteSpace(x.Name) || !string.IsNullOrEmpty(x.Value))];
            foreach (var variable in settings.Environment)
            {
                variable.Name = variable.Name.Trim();
                if (!BackendValidator.VariableNamePattern().IsMatch(variable.Name))
                    Add("Environment", $"'{variable.Name}' isn't a variable name. Use letters, digits and _, not starting with a digit.");
                else if (!names.Add(variable.Name))
                    Add("Environment", $"{variable.Name} is listed twice.");
                if (variable.Value.Any(char.IsControl))
                    Add("Environment", $"The value of {variable.Name} can't contain line breaks or control characters.");
            }

            ValidateSchedule(settings, Add);

            if (settings.RandomDelayMinutes is < 0 or > 1440)
                Add("RandomDelayMinutes", "The delay must be between 0 and 1440 minutes.");
            if (settings.TimeLimitMinutes is < 0 or > MaxTimeLimitMinutes)
                Add("TimeLimitMinutes", $"The time limit must be between 0 (none) and {MaxTimeLimitMinutes} minutes.");
            return errors;
        }

        static void ValidateSchedule(TaskSettings settings, Action<string, string> add)
        {
            var needsTime = settings.Schedule is ScheduleKind.Daily or ScheduleKind.Weekly or ScheduleKind.Monthly;
            if (needsTime)
            {
                if (TimeOnly.TryParseExact(settings.Time?.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                    settings.Time = time.ToString("HH:mm", CultureInfo.InvariantCulture);
                else
                    add("Time", "Enter a time such as 03:00 or 18:30.");
            }

            switch (settings.Schedule)
            {
                case ScheduleKind.Minutes:
                    if (settings.IntervalMinutes is < 1 or > 59)
                        add("IntervalMinutes", "Pick 1 to 59 minutes. For longer gaps, use an hourly or custom schedule.");
                    break;
                case ScheduleKind.Hourly:
                    if (settings.Minute is < 0 or > 59)
                        add("Minute", "Pick a minute from 0 to 59.");
                    break;
                case ScheduleKind.Daily:
                    break;
                case ScheduleKind.Weekly:
                    settings.Days = [.. settings.Days.Distinct().Where(Enum.IsDefined)];
                    if (settings.Days.Count == 0)
                        add("Days", "Pick at least one day.");
                    break;
                case ScheduleKind.Monthly:
                    if (settings.DayOfMonth is < 0 or > 31)
                        add("DayOfMonth", "Pick a day from 1 to 31, or the last day.");
                    break;
                case ScheduleKind.Custom:
                    settings.Calendar = settings.Calendar?.Trim();
                    if (string.IsNullOrEmpty(settings.Calendar))
                        add("Calendar", "Enter a calendar expression, such as Mon..Fri *-*-* 08:30.");
                    else if (settings.Calendar.Length > MaxCalendarLength || !CalendarPattern().IsMatch(settings.Calendar))
                        add("Calendar", "Use a systemd calendar expression: letters, digits, spaces and * , . : / ~ + _ - only.");
                    break;
                default:
                    add("Schedule", "Pick a schedule.");
                    break;
            }
        }
    }
}
