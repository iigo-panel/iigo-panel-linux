using IIGO.Linux.Sites;
using System.Text.RegularExpressions;

namespace IIGO.Linux.Backends
{
    /// <summary>
    /// Checks a backend before it's written. Every value that ends up in a unit or pool file is checked against a
    /// narrow pattern, and the renderers check again, so a value can't add settings. Whether the user or PHP version
    /// exists on this server is checked by <see cref="BackendService"/>.
    /// </summary>
    public static partial class BackendValidator
    {
        public const int MaxCommandLength = 1000;
        public const int MaxMemoryLimitMb = 1024 * 1024;
        public const int MaxChildren = 1000;

        [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,39}$")]
        public static partial Regex NamePattern();

        /// <summary>Linux account and group names, as useradd accepts them</summary>
        [GeneratedRegex(@"^[a-z_][a-z0-9_-]{0,31}$")]
        public static partial Regex AccountPattern();

        [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,127}$")]
        public static partial Regex VariableNamePattern();

        [GeneratedRegex(@"^\d{1,2}\.\d{1,2}$")]
        public static partial Regex PhpVersionPattern();

        /// <summary>Problems found, keyed by field. Empty means it can be written. Puts values in normal form.</summary>
        public static Dictionary<string, string> Validate(ManagedBackend backend, IEnumerable<ManagedBackend> others, bool isNew)
        {
            var errors = new Dictionary<string, string>();
            void Add(string key, string message) => errors.TryAdd(key, message);
            var settings = backend.Settings;

            backend.Name = backend.Name.Trim();
            if (isNew)
            {
                if (!NamePattern().IsMatch(backend.Name))
                    Add("Name", "Use 1 to 40 lower-case letters, digits and hyphens, starting with a letter or digit.");
                else if (others.Any(x => x.Name == backend.Name))
                    Add("Name", $"A backend named {backend.Name} already exists.");
            }

            switch (backend.Kind)
            {
                case BackendKind.Systemd:
                    ValidateSystemd(settings, Add);
                    break;
                case BackendKind.PhpFpm:
                    ValidatePhp(settings, Add);
                    break;
                case BackendKind.External:
                    if (!SiteValidator.TryNormalizeUpstream(settings.Address, out var external))
                        Add("Address", "Enter the app's address, such as http://10.0.0.8:8080.");
                    else
                        settings.Address = external;
                    break;
                case BackendKind.Service:
                    ValidateService(backend, others, isNew, Add);
                    break;
                default:
                    Add("Kind", "Choose systemd, PHP-FPM, external or service.");
                    break;
            }

            return errors;
        }

        static void ValidateSystemd(BackendSettings settings, Action<string, string> add)
        {
            settings.Command = settings.Command?.Trim();
            if (string.IsNullOrEmpty(settings.Command))
                add("Command", "Enter the command, such as /usr/bin/dotnet /srv/app/App.dll.");
            else if (settings.Command.Length > MaxCommandLength)
                add("Command", $"Use at most {MaxCommandLength} characters.");
            else if (settings.Command.Any(char.IsControl))
                add("Command", "The command can't contain line breaks or control characters.");
            else if (!settings.Command.StartsWith('/'))
                add("Command", "Start with the program's full path, such as /usr/bin/node.");
            else if (settings.Command.EndsWith('\\'))
                add("Command", "The command can't end with a backslash.");

            settings.WorkingDirectory = settings.WorkingDirectory?.Trim().TrimEnd('/') is { Length: > 0 } folder ? folder : null;
            if (settings.WorkingDirectory != null && !SiteValidator.IsSafePath(settings.WorkingDirectory))
                add("WorkingDirectory", "Enter a full path such as /srv/app, using letters, digits and . _ - only.");

            ValidateAccount(settings, add);

            var names = new HashSet<string>(StringComparer.Ordinal);
            settings.Environment = [.. settings.Environment.Where(x => !string.IsNullOrWhiteSpace(x.Name) || !string.IsNullOrEmpty(x.Value))];
            foreach (var variable in settings.Environment)
            {
                variable.Name = variable.Name.Trim();
                if (!VariableNamePattern().IsMatch(variable.Name))
                    add("Environment", $"'{variable.Name}' isn't a variable name. Use letters, digits and _, not starting with a digit.");
                else if (!names.Add(variable.Name))
                    add("Environment", $"{variable.Name} is listed twice.");
                if (variable.Value.Any(char.IsControl))
                    add("Environment", $"The value of {variable.Name} can't contain line breaks or control characters.");
            }

            ValidateAddress(settings, add);

            if (settings.RestartDelaySeconds is < 0 or > 3600)
                add("Restart", "The delay must be between 0 and 3600 seconds.");
            if (settings.MemoryLimitMb is < 0 or > MaxMemoryLimitMb)
                add("Limits", "The memory limit must be 0 or more.");
            if (settings.CpuQuotaPercent is < 0 or > 100000)
                add("Limits", "The CPU limit must be 0 or more.");
        }

        static void ValidateService(ManagedBackend backend, IEnumerable<ManagedBackend> others, bool isNew, Action<string, string> add)
        {
            ValidateAddress(backend.Settings, add);
            if (!isNew)
                return;

            var unit = Server.SystemdServices.NormalizeName(backend.Settings.Unit);
            if (unit == null)
                add("Unit", "Enter the service's name, such as umbraco@shop.");
            else if (ServiceFinder.IsTemplate(unit))
                add("Unit", $"{unit} is a template. Name one of its services, such as {ServiceFinder.Instance(unit, "shop")}.");
            else if (ServiceFinder.Reserved(unit) is string reserved)
                add("Unit", reserved);
            else if (others.FirstOrDefault(x => x.Kind == BackendKind.Service && x.Settings.Unit == unit) is { } other)
                add("Unit", $"The backend {other.Name} already uses {unit}.");
            else
                backend.Settings.Unit = unit;
        }

        static void ValidateAddress(BackendSettings settings, Action<string, string> add)
        {
            settings.Address = settings.Address?.Trim() is { Length: > 0 } address ? address : null;
            if (settings.Address == null)
                return;
            if (SiteValidator.TryNormalizeUpstream(settings.Address, out var normal))
                settings.Address = normal;
            else
                add("Address", "Enter the address the app answers on, such as http://127.0.0.1:5000, or leave it blank.");
        }

        static void ValidatePhp(BackendSettings settings, Action<string, string> add)
        {
            settings.PhpVersion = settings.PhpVersion?.Trim();
            if (settings.PhpVersion == null || !PhpVersionPattern().IsMatch(settings.PhpVersion))
                add("PhpVersion", "Choose a PHP version.");

            ValidateAccount(settings, add);

            if (settings.MaxChildren is < 1 or > MaxChildren)
                add("MaxChildren", $"The most processes must be between 1 and {MaxChildren}.");
            if (settings.MaxRequests is < 0 or > 1_000_000)
                add("MaxRequests", "Requests per process must be 0 or more.");
        }

        static void ValidateAccount(BackendSettings settings, Action<string, string> add)
        {
            settings.User = settings.User.Trim();
            if (!AccountPattern().IsMatch(settings.User))
                add("User", "Enter an account name, such as www-data.");
            settings.Group = settings.Group?.Trim() is { Length: > 0 } group ? group : null;
            if (settings.Group != null && !AccountPattern().IsMatch(settings.Group))
                add("Group", "Enter a group name, or leave it blank for the user's own group.");
        }
    }
}
