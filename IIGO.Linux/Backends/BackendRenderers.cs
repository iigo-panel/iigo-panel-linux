using System.Text;

namespace IIGO.Linux.Backends
{
    /// <summary>
    /// Writes a systemd backend as a service unit, and its environment variables as a separate file that only root
    /// can read: unit files are readable by every account, and variables often hold passwords.
    /// </summary>
    public static class SystemdUnitRenderer
    {
        public static string Render(ManagedBackend backend, string environmentFile)
        {
            var settings = backend.Settings;
            var text = new StringBuilder();
            text.Append("# Written by IIGO Panel. Changes made here are replaced the next time the backend is saved in the panel.\n");
            text.Append($"# Backend: {Safe(backend.Name)}\n\n");

            text.Append("[Unit]\n");
            text.Append($"Description=IIGO backend {Safe(backend.Name)}\n");
            text.Append("After=network.target\n\n");

            text.Append("[Service]\n");
            text.Append("Type=simple\n");
            text.Append($"User={Safe(settings.User)}\n");
            if (settings.Group != null)
                text.Append($"Group={Safe(settings.Group)}\n");
            if (settings.WorkingDirectory != null)
                text.Append($"WorkingDirectory={Safe(settings.WorkingDirectory)}\n");
            if (settings.Environment.Count > 0)
                text.Append($"EnvironmentFile={Safe(environmentFile)}\n");
            text.Append($"ExecStart={Command(settings.Command)}\n");
            text.Append($"Restart={settings.Restart switch { RestartPolicy.Never => "no", RestartPolicy.Always => "always", _ => "on-failure" }}\n");
            text.Append($"RestartSec={settings.RestartDelaySeconds}\n");
            if (settings.MemoryLimitMb > 0)
                text.Append($"MemoryMax={settings.MemoryLimitMb}M\n");
            if (settings.CpuQuotaPercent > 0)
                text.Append($"CPUQuota={settings.CpuQuotaPercent}%\n");
            if (settings.Sandbox)
            {
                text.Append("NoNewPrivileges=yes\n");
                text.Append("PrivateTmp=yes\n");
                text.Append("ProtectSystem=full\n");
            }
            text.Append($"SyslogIdentifier=iigo-backend-{Safe(backend.Name)}\n\n");

            text.Append("[Install]\n");
            text.Append("WantedBy=multi-user.target\n");
            return text.ToString();
        }

        /// <summary>KEY="value" lines, for systemd's EnvironmentFile</summary>
        public static string RenderEnvironment(ManagedBackend backend)
        {
            var text = new StringBuilder("# Written by IIGO Panel for the backend ").Append(Safe(backend.Name)).Append(".\n");
            foreach (var variable in backend.Settings.Environment)
            {
                if (!BackendValidator.VariableNamePattern().IsMatch(variable.Name) || variable.Value.Any(char.IsControl))
                    throw new InvalidOperationException($"The variable {variable.Name} wasn't checked before writing.");
                text.Append($"{variable.Name}=\"{Quote(variable.Value)}\"\n");
            }
            return text.ToString();
        }

        /// <summary>
        /// Inside double quotes systemd reads a backslash before \ " ` and $ as an escape, as a shell does. Escaping
        /// all four keeps the value literal, whichever of them systemd would otherwise act on.
        /// </summary>
        internal static string Quote(string value)
        {
            var text = new StringBuilder(value.Length + 8);
            foreach (var c in value)
            {
                if (c is '\\' or '"' or '`' or '$')
                    text.Append('\\');
                text.Append(c);
            }
            return text.ToString();
        }

        /// <summary>
        /// The command as systemd should run it: % starts a systemd specifier and $ a variable, so both are doubled
        /// to mean themselves
        /// </summary>
        internal static string Command(string? command)
        {
            if (string.IsNullOrEmpty(command) || !command.StartsWith('/') || command.Any(char.IsControl) || command.EndsWith('\\'))
                throw new InvalidOperationException("The command wasn't checked before writing.");
            return command.Replace("%", "%%").Replace("$", "$$");
        }

        /// <summary>Re-checks a value on its own line: no line breaks, so it can't add settings</summary>
        internal static string Safe(string? value)
        {
            if (string.IsNullOrEmpty(value) || value.Any(char.IsControl) || value.Contains('%') || value.EndsWith('\\'))
                throw new InvalidOperationException($"The value '{value}' wasn't checked before writing.");
            return value;
        }
    }

    /// <summary>Writes a PHP-FPM backend as a pool file: its own user and socket, like an IIS app pool</summary>
    public static class PhpFpmPoolRenderer
    {
        public static string Render(ManagedBackend backend, string socket, string webServerUser)
        {
            var settings = backend.Settings;
            var text = new StringBuilder();
            text.Append("; Written by IIGO Panel. Changes made here are replaced the next time the backend is saved in the panel.\n");
            text.Append($"; Backend: {Safe(backend.Name)}\n\n");
            text.Append($"[{Safe(backend.PoolName)}]\n");
            text.Append($"user = {Safe(settings.User)}\n");
            // Left out, PHP-FPM uses the account's own group
            if (settings.Group != null)
                text.Append($"group = {Safe(settings.Group)}\n");
            text.Append('\n');

            // Only the web server can connect
            text.Append($"listen = {Safe(socket)}\n");
            text.Append($"listen.owner = {Safe(webServerUser)}\n");
            text.Append($"listen.group = {Safe(webServerUser)}\n");
            text.Append("listen.mode = 0660\n\n");

            var children = settings.MaxChildren;
            switch (settings.ProcessManager)
            {
                case PhpProcessManager.Static:
                    text.Append("pm = static\n");
                    text.Append($"pm.max_children = {children}\n");
                    break;
                case PhpProcessManager.OnDemand:
                    text.Append("pm = ondemand\n");
                    text.Append($"pm.max_children = {children}\n");
                    text.Append("pm.process_idle_timeout = 10s\n");
                    break;
                default:
                    // The spare counts PHP-FPM needs: start between min and max spare, max spare below max children
                    var maxSpare = Math.Max(1, Math.Min(children - 1, Math.Max(1, children / 2)));
                    var minSpare = Math.Max(1, Math.Min(maxSpare, children / 4));
                    var start = Math.Clamp((minSpare + maxSpare) / 2, minSpare, maxSpare);
                    text.Append("pm = dynamic\n");
                    text.Append($"pm.max_children = {children}\n");
                    text.Append($"pm.start_servers = {start}\n");
                    text.Append($"pm.min_spare_servers = {minSpare}\n");
                    text.Append($"pm.max_spare_servers = {maxSpare}\n");
                    break;
            }
            if (settings.MaxRequests > 0)
                text.Append($"pm.max_requests = {settings.MaxRequests}\n");

            text.Append("\n; PHP's errors go to the PHP-FPM log, not to visitors\n");
            text.Append("catch_workers_output = yes\n");
            text.Append("php_admin_flag[display_errors] = off\n");
            return text.ToString();
        }

        internal static string Safe(string? value)
        {
            if (string.IsNullOrEmpty(value) || value.Any(x => char.IsControl(x) || x is ';' or '=' or '[' or ']' or '"' or ' '))
                throw new InvalidOperationException($"The value '{value}' wasn't checked before writing.");
            return value;
        }
    }
}
