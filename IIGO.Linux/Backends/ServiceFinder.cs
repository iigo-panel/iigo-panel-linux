using IIGO.Linux.Server;
using IIGO.Linux.Services;
using IIGO.Linux.WebServers;
using System.Text.RegularExpressions;

namespace IIGO.Linux.Backends
{
    /// <summary>A systemd service, or a template for services, that the panel didn't write and can adopt as a backend</summary>
    /// <param name="Unit">umbraco@shop.service, or umbraco@.service for a template</param>
    /// <param name="WorkingDirectory">Null when the unit doesn't set one, or says it may be missing</param>
    public sealed record AdoptableService(
        string Unit,
        string Description,
        string LoadState,
        string ActiveState,
        string SubState,
        string UnitFileState,
        string Type,
        string User,
        string Command,
        string? WorkingDirectory,
        string FragmentPath)
    {
        public string ShortName => Unit.EndsWith(".service", StringComparison.Ordinal) ? Unit[..^8] : Unit;

        /// <summary>umbraco@.service: runs nothing until it's given an instance name, as in umbraco@shop.service</summary>
        public bool IsTemplate => ServiceFinder.IsTemplate(Unit);

        public bool IsActive => ActiveState is "active" or "reloading" or "activating";

        public bool StartsAtBoot => UnitFileState.StartsWith("enabled", StringComparison.Ordinal);

        /// <summary>
        /// Came with a package or was made by another program, rather than written by this server's admin. systemd
        /// gives the file's real path, so a link in /etc to a package's unit counts as the package's.
        /// </summary>
        public bool IsPackaged => FragmentPath.Length == 0
            || new[] { "/usr/lib/", "/lib/", "/run/" }.Any(x => FragmentPath.StartsWith(x, StringComparison.Ordinal));

        public string RunsAs => User.Length == 0 ? "root" : User;
    }

    /// <summary>Finds the systemd services that can be adopted as backends. Only reads.</summary>
    internal sealed partial class ServiceFinder(ICommandRunner commands, BackendOptions options)
    {
        static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

        const string Properties = "--property=Id,Description,LoadState,ActiveState,SubState,UnitFileState,Type,User,ExecStart,WorkingDirectory,FragmentPath";

        /// <summary>The part of an instance's name after the @</summary>
        [GeneratedRegex(@"^[A-Za-z0-9:_.\\-]{1,100}$")]
        public static partial Regex InstancePattern();

        [GeneratedRegex(@"^php\d+\.\d+-fpm$")]
        private static partial Regex PhpFpmPattern();

        [GeneratedRegex(@"^(systemd-.*|user@.*|user-runtime-dir@.*|capsule@.*|autovt@.*|(console-|container-|serial-)?getty(@.*)?|debug-shell|emergency|rescue)$")]
        private static partial Regex SystemPattern();

        public static bool IsTemplate(string unit) => unit.EndsWith("@.service", StringComparison.Ordinal);

        /// <summary>umbraco@.service and shop, as umbraco@shop.service</summary>
        public static string Instance(string template, string instance) => $"{template[..^".service".Length]}{instance.Trim()}.service";

        /// <summary>umbraco@shop.service as umbraco@.service; null when it isn't an instance</summary>
        public static string? TemplateOf(string unit)
        {
            var at = unit.IndexOf('@');
            return at > 0 && !IsTemplate(unit) ? $"{unit[..(at + 1)]}.service" : null;
        }

        /// <summary>A backend name for the unit: umbraco@shop.service gives umbraco-shop</summary>
        public static string SuggestName(string unit)
        {
            var stem = unit.EndsWith(".service", StringComparison.Ordinal) ? unit[..^8] : unit;
            var name = string.Join('-', NotInNamePattern().Split(stem.ToLowerInvariant()).Where(x => x.Length > 0));
            return (name.Length > 40 ? name[..40] : name).Trim('-');
        }

        [GeneratedRegex("[^a-z0-9]+")]
        private static partial Regex NotInNamePattern();

        /// <summary>Why the panel won't adopt a service of this name, or null</summary>
        public static string? Reserved(string unit)
        {
            var name = unit.EndsWith(".service", StringComparison.Ordinal) ? unit[..^8] : unit;
            if (name == "iigo-panel" || unit == SystemdServices.CurrentUnit)
                return "This is the panel's own service.";
            if (name.StartsWith("iigo-backend-", StringComparison.Ordinal) || name.StartsWith("iigo-task-", StringComparison.Ordinal))
                return "The panel wrote this service, so it already manages it.";
            if (name is "nginx" or "caddy" || PhpFpmPattern().IsMatch(name))
                return "The panel already uses this service to run your sites.";
            if (SystemdServices.IsCriticalName(name))
                return "Stopping this service can cut off access to the server, so it can't be a backend.";
            // Its console logins and rescue shells too
            if (SystemPattern().IsMatch(name))
                return "This service is part of systemd, so it can't be a backend.";
            return null;
        }

        /// <summary>Why the service can't be a backend, or null</summary>
        public static string? Problem(AdoptableService service)
        {
            if (Reserved(service.Unit) is string reserved)
                return reserved;
            return service.LoadState switch
            {
                "not-found" => $"systemd doesn't know {service.Unit}.",
                "masked" => $"{service.Unit} is masked, so systemd won't start it. Unmask it first, with: sudo systemctl unmask {service.Unit}",
                "loaded" => service.Type == "oneshot" ? $"{service.Unit} runs once and exits, so it can't be kept running as a backend." : null,
                _ => $"systemd can't read the unit file of {service.Unit}.",
            };
        }

        /// <summary>Every service and template that can be adopted, apart from the ones in <paramref name="adopted"/></summary>
        public async Task<List<AdoptableService>> ListAsync(IReadOnlySet<string> adopted, CancellationToken cancellationToken)
        {
            var units = await Systemctl(["list-units", "--type=service", "--all", "--plain", "--no-legend", "--no-pager"], cancellationToken);
            var files = await Systemctl(["list-unit-files", "--type=service", "--no-legend", "--no-pager"], cancellationToken);
            var names = SystemdServices.ParseFirstColumn(units.Output).Concat(SystemdServices.ParseFirstColumn(files.Output))
                .Where(x => SystemdServices.UnitNamePattern().IsMatch(x) && Reserved(x) == null)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            // systemctl show refuses templates, so those are read from their files
            var found = names.Where(IsTemplate).Select(ReadTemplate).OfType<AdoptableService>().Where(x => x.Type != "oneshot").ToList();
            var services = names.Where(x => !IsTemplate(x)).ToList();
            if (services.Count > 0)
                found.AddRange((await ShowAsync(services, cancellationToken)).Where(x => Problem(x) == null && !adopted.Contains(x.Unit)));

            // Two names can be the same service, through an alias
            return [.. found.DistinctBy(x => x.Unit).OrderBy(x => x.Unit, StringComparer.OrdinalIgnoreCase)];
        }

        /// <summary>
        /// What systemd says about one service. An instance of a template doesn't need to have run before: systemd
        /// loads it from the template and fills in its name.
        /// </summary>
        public async Task<AdoptableService?> GetAsync(string unit, CancellationToken cancellationToken) =>
            IsTemplate(unit) ? ReadTemplate(unit) : (await ShowAsync([unit], cancellationToken)).FirstOrDefault();

        /// <summary>The unit file and its drop-ins, as systemd reads them</summary>
        public async Task<string> GetTextAsync(string unit, CancellationToken cancellationToken)
        {
            var result = await Systemctl(["cat", "--no-pager", "--", unit], cancellationToken);
            return result.Succeeded ? result.Output.TrimEnd() : FileWebServer.CommandOutput(result);
        }

        /// <summary>
        /// Whether the unit's file in systemd's folder is a link to a file elsewhere, as "systemctl link" makes.
        /// "systemctl disable" deletes such a link, and the service with it.
        /// </summary>
        public bool IsLinked(string unit) =>
            new[] { unit, TemplateOf(unit) }.OfType<string>().Any(x => new FileInfo(Path.Combine(options.SystemdDirectory, x)).LinkTarget != null);

        async Task<List<AdoptableService>> ShowAsync(IReadOnlyList<string> names, CancellationToken cancellationToken)
        {
            var result = await Systemctl(["show", Properties, "--", .. names], cancellationToken);
            if (!result.Succeeded && result.Output.Length == 0)
                throw new SystemdException("systemd didn't describe its services.", FileWebServer.CommandOutput(result));
            return [.. SystemdServices.ParseShow(result.Output).Select(ToService)];
        }

        internal static AdoptableService ToService(Dictionary<string, string> values)
        {
            string Value(string key) => values.GetValueOrDefault(key, "");
            var folder = Value("WorkingDirectory");
            return new AdoptableService(Value("Id"), Value("Description"), Value("LoadState"), Value("ActiveState"), Value("SubState"),
                Value("UnitFileState"), Value("Type"), Value("User"), SystemdServices.ParseExecStart(Value("ExecStart")),
                // "!/srv/app" is a folder that may be missing
                folder.StartsWith('/') ? folder : null, Value("FragmentPath"));
        }

        AdoptableService? ReadTemplate(string unit)
        {
            foreach (var folder in new[] { options.SystemdDirectory, "/run/systemd/system", "/usr/local/lib/systemd/system", "/usr/lib/systemd/system", "/lib/systemd/system" })
            {
                var path = Path.Combine(folder, unit);
                try
                {
                    if (!File.Exists(path))
                        continue;
                    var target = new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
                    var text = File.ReadAllText(path);
                    // An empty file, or a link to /dev/null, is how systemd masks a unit
                    return text.Length == 0 ? null : ParseTemplate(unit, target, text);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return null;
                }
            }
            return null;
        }

        /// <summary>The few settings the page shows, from the template's file. Its %i is left as written.</summary>
        internal static AdoptableService ParseTemplate(string unit, string path, string text)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            // A backslash at the end of a line carries it on to the next
            foreach (var line in text.ReplaceLineEndings("\n").Replace("\\\n", " ").Split('\n', StringSplitOptions.TrimEntries))
            {
                if (line.StartsWith('#') || line.StartsWith(';') || line.Split('=', 2, StringSplitOptions.TrimEntries) is not [var key, var value])
                    continue;
                values[key] = value;
            }
            string Value(string key) => values.GetValueOrDefault(key, "");
            var folder = Value("WorkingDirectory");
            return new AdoptableService(unit, Value("Description"), "loaded", "", "", "", Value("Type"), Value("User"), Value("ExecStart"),
                folder.StartsWith('/') ? folder : null, path);
        }

        Task<CommandResult> Systemctl(IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
            commands.RunAsync("systemctl", arguments, Timeout, cancellationToken);
    }
}
