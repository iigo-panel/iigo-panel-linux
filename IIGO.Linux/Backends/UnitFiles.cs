using IIGO.Linux.Services;
using IIGO.Linux.WebServers;

namespace IIGO.Linux.Backends
{
    /// <summary>
    /// Writes systemd unit files and the like as one step with a check: if the check fails, the previous files are
    /// put back. Used for backends and scheduled tasks.
    /// </summary>
    internal sealed class UnitFiles(ICommandRunner commands, ILogger logger)
    {
        /// <summary>
        /// Writes the files, then runs the check. If the check fails, puts the files back and throws. Returns whether
        /// anything changed.
        /// </summary>
        public async Task<bool> WriteAsync(IReadOnlyList<(string Path, string? Content, bool Private)> files, Func<Task<string?>>? check, string refusal, CancellationToken cancellationToken)
        {
            var before = files.Select(x => (x.Path, Content: File.Exists(x.Path) ? File.ReadAllText(x.Path) : null, x.Private)).ToList();
            if (files.Zip(before).All(x => x.First.Content == x.Second.Content))
                return false;

            try
            {
                foreach (var file in files)
                    ConfigFiles.Write(file.Path, file.Content, file.Private);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Restore(before);
                throw new BackendException($"Could not write the files: {ex.Message}");
            }

            if (check != null && await check() is string error)
            {
                Restore(before);
                if (files.Any(x => x.Path.EndsWith(".service", StringComparison.Ordinal)))
                    await DaemonReloadAsync(CancellationToken.None);
                throw new BackendException(refusal, error);
            }
            return true;
        }

        void Restore(IEnumerable<(string Path, string? Content, bool Private)> files)
        {
            foreach (var file in files)
            {
                try
                {
                    ConfigFiles.Write(file.Path, file.Content, file.Private);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogError(ex, "Could not put back {Path}", file.Path);
                }
            }
        }

        public async Task DaemonReloadAsync(CancellationToken cancellationToken)
        {
            var result = await Systemctl(["daemon-reload"], cancellationToken);
            if (!result.Succeeded)
                throw new BackendException("systemd didn't reload its units.", FileWebServer.CommandOutput(result));
        }

        Task<CommandResult> Systemctl(IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
            commands.RunAsync("systemctl", arguments, TimeSpan.FromSeconds(60), cancellationToken);
    }
}
