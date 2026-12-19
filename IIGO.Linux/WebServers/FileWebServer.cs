using IIGO.Linux.Services;
using IIGO.Linux.Sites;

namespace IIGO.Linux.WebServers
{
    /// <summary>
    /// One file the panel writes: its content, a link to another file, or nothing (removed)
    /// </summary>
    internal sealed record FileChange(string Path, string? Content = null, string? LinkTarget = null)
    {
        public static FileChange Remove(string path) => new(path);
    }

    /// <summary>
    /// What the two drivers share: changes are written, validated by the web server and reloaded as one step, and
    /// every file is put back as it was if validation or the reload fails.
    /// </summary>
    internal abstract class FileWebServer(ICommandRunner commands, WebServerOptions options, ILogger logger) : IWebServer
    {
        // One change at a time across the panel, so two edits can't interleave their files and checks
        static readonly SemaphoreSlim Gate = new(1, 1);

        static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(60);

        protected ICommandRunner Commands { get; } = commands;
        protected WebServerOptions Options { get; } = options;
        protected ILogger Logger { get; } = logger;

        public abstract WebServerKind Kind { get; }
        public abstract string Name { get; }
        public abstract bool SupportsAutomaticCertificates { get; }
        public virtual bool AutomaticCertificatesNeedHttpBinding => false;

        /// <summary>The systemd unit, such as nginx</summary>
        protected abstract string UnitName { get; }

        protected abstract string Executable { get; }

        public abstract Task<WebServerStatus> GetStatusAsync(CancellationToken cancellationToken = default);
        public abstract string Render(ManagedSite site);
        public abstract Task<IReadOnlyList<UnmanagedSite>> GetUnmanagedSitesAsync(CancellationToken cancellationToken = default);
        public abstract Task<ApplyResult> IncludeSitesAsync(CancellationToken cancellationToken = default);

        /// <summary>The files for the site: its content when started, and what's removed when stopped</summary>
        protected abstract IReadOnlyList<FileChange> FilesFor(ManagedSite site);

        /// <summary>Every file the panel may have written for the site, to remove it</summary>
        protected abstract IReadOnlyList<string> AllFilesFor(ManagedSite site);

        /// <summary>Checks the whole configuration, with the new files in place</summary>
        protected abstract Task<CommandResult> ValidateAsync(CancellationToken cancellationToken);

        /// <summary>Reloads without systemd</summary>
        protected abstract Task<CommandResult> ReloadDirectlyAsync(CancellationToken cancellationToken);

        public virtual Task<ApplyResult> ApplyAsync(ManagedSite site, CancellationToken cancellationToken = default) =>
            ApplyChangesAsync(FilesFor(site), cancellationToken);

        public Task<ApplyResult> RemoveAsync(ManagedSite site, CancellationToken cancellationToken = default) =>
            ApplyChangesAsync([.. AllFilesFor(site).Select(FileChange.Remove)], cancellationToken);

        public async Task<ApplyResult> ReloadAsync(CancellationToken cancellationToken = default)
        {
            await Gate.WaitAsync(cancellationToken);
            try
            {
                var (reloaded, notice, error) = await TryReloadAsync(cancellationToken);
                return error == null ? new ApplyResult(reloaded, notice) : throw new WebServerException($"{Name} didn't reload.", error);
            }
            finally
            {
                Gate.Release();
            }
        }

        protected async Task<ApplyResult> ApplyChangesAsync(IReadOnlyList<FileChange> changes, CancellationToken cancellationToken)
        {
            await Gate.WaitAsync(cancellationToken);
            try
            {
                var before = changes.Select(x => Capture(x.Path)).ToList();
                if (changes.Zip(before).All(x => Matches(x.First, x.Second)))
                    return new ApplyResult(false, "Nothing changed.");

                try
                {
                    foreach (var change in changes)
                        Write(change);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Restore(before);
                    throw new WebServerException($"Could not write {Name}'s files: {ex.Message}");
                }

                var validation = await ValidateAsync(cancellationToken);
                if (!validation.Succeeded)
                {
                    Restore(before);
                    throw new WebServerException($"{Name} refused the change, so nothing was changed.", CommandOutput(validation));
                }

                var (reloaded, notice, error) = await TryReloadAsync(cancellationToken);
                if (error != null)
                {
                    Restore(before);
                    var (_, _, restoreError) = await TryReloadAsync(cancellationToken);
                    if (restoreError != null)
                        Logger.LogError("{Server} didn't reload after the previous files were put back: {Error}", Name, restoreError);
                    throw new WebServerException($"{Name} didn't reload, so the previous files were put back.", error);
                }

                return new ApplyResult(reloaded, notice);
            }
            finally
            {
                Gate.Release();
            }
        }

        async Task<(bool Reloaded, string? Notice, string? Error)> TryReloadAsync(CancellationToken cancellationToken)
        {
            CommandResult result;
            if (Options.SystemdRunning)
            {
                var active = await Commands.RunAsync("systemctl", ["is-active", UnitName], CommandTimeout, cancellationToken);
                if (!active.Succeeded)
                    return (false, $"Saved. {Name} isn't running, so it will use this when it starts.", null);
                result = await Commands.RunAsync("systemctl", ["reload", UnitName], CommandTimeout, cancellationToken);
            }
            else
            {
                result = await ReloadDirectlyAsync(cancellationToken);
            }

            return result.Succeeded ? (true, null, null) : (false, null, CommandOutput(result));
        }

        protected Task<CommandResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
            Commands.RunAsync(Executable, arguments, CommandTimeout, cancellationToken);

        internal static string CommandOutput(CommandResult result)
        {
            var text = string.Join('\n', new[] { result.Error, result.Output }.Where(x => !string.IsNullOrWhiteSpace(x))).Trim();
            // Caddy logs every step as a JSON line; the info and debug ones bury the error that matters
            var lines = text.Split('\n');
            var kept = lines.Where(x => !x.StartsWith("{\"level\":\"info\"", StringComparison.Ordinal) && !x.StartsWith("{\"level\":\"debug\"", StringComparison.Ordinal)).ToArray();
            if (kept.Length > 0 && kept.Length < lines.Length)
                text = string.Join('\n', kept).Trim();
            if (result.TimedOut)
                text = $"Timed out.\n{text}".Trim();
            return text.Length > 0 ? text : $"Exit code {result.ExitCode}";
        }

        /// <summary>Whether a site file is the panel's: named iigo-&lt;number&gt;</summary>
        protected static bool IsPanelFile(string fileName) =>
            fileName.StartsWith("iigo-", StringComparison.Ordinal) && fileName.Length > 5 && char.IsAsciiDigit(fileName[5]);

        static FileChange Capture(string path)
        {
            var info = new FileInfo(path);
            if (info.LinkTarget != null)
                return new FileChange(path, LinkTarget: info.LinkTarget);
            return info.Exists ? new FileChange(path, File.ReadAllText(path)) : FileChange.Remove(path);
        }

        static bool Matches(FileChange wanted, FileChange current) =>
            wanted.Content == current.Content && wanted.LinkTarget == current.LinkTarget;

        void Write(FileChange change)
        {
            var info = new FileInfo(change.Path);
            if (change.Content == null && change.LinkTarget == null)
            {
                if (info.Exists || info.LinkTarget != null)
                    info.Delete();
                return;
            }

            var directory = info.Directory!;
            if (!directory.Exists)
            {
                directory.Create();
                if (!OperatingSystem.IsWindows())
                    directory.UnixFileMode = ReadableByAll | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            }

            if (change.LinkTarget != null)
            {
                if (info.Exists || info.LinkTarget != null)
                    info.Delete();
                File.CreateSymbolicLink(change.Path, change.LinkTarget);
                return;
            }

            // Written next to the old file and moved over it, so the web server never reads half a file
            var temporary = Path.Combine(directory.FullName, $".{info.Name}.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(temporary, change.Content);
                // The panel's UMask makes files private; the web server may run as its own user (Caddy does)
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temporary, ReadableByAll);
                if (info.LinkTarget != null)
                    info.Delete();
                File.Move(temporary, change.Path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }

        void Restore(IEnumerable<FileChange> before)
        {
            foreach (var change in before)
            {
                try
                {
                    Write(change);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.LogError(ex, "Could not put back {Path}", change.Path);
                }
            }
        }

        const UnixFileMode ReadableByAll = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    }
}
