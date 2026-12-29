using IIGO.Linux.Services;
using IIGO.Linux.Sites;
using IIGO.Linux.WebServers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Net.Sockets;

namespace IIGO.Linux.Backends
{
    /// <summary>The outcome of a change to a backend</summary>
    public sealed record BackendResult(
        bool Succeeded,
        ManagedBackend? Backend = null,
        IReadOnlyDictionary<string, string>? Errors = null,
        string? Error = null,
        /// <summary>What systemd, PHP-FPM or the program printed, to show the admin</summary>
        string? Output = null,
        string? Notice = null)
    {
        public static BackendResult Failed(string error, string? output = null) => new(false, Error: error, Output: output);

        public string Message => Error ?? (Errors is { Count: > 0 } errors ? string.Join(" ", errors.Values.Distinct()) : Notice ?? "Done.");
    }

    /// <summary>What a backend is doing now</summary>
    /// <param name="State">Running, Stopped, Failed, Starting, Reachable, Unreachable or Unknown</param>
    public sealed record BackendStatus(string State, string? Detail = null, int? MainPid = null, int Restarts = 0, DateTime? Since = null, long? MemoryBytes = null)
    {
        public bool IsUp => State is "Running" or "Reachable";
    }

    /// <summary>A file the backend writes, for the page's preview</summary>
    public sealed record BackendFile(string Path, string Content, bool Private = false);

    /// <summary>
    /// Changes backends. Each change is saved to the database and written to systemd or PHP-FPM as one step: when
    /// the file is refused, the database change is rolled back and the previous files put back. A program that
    /// won't start is not a refused file: the change is kept, and the result says why it didn't start.
    /// </summary>
    public sealed class BackendService(
        IDbContextFactory<SitesDbContext> contexts,
        ICommandRunner commands,
        IOptions<BackendOptions> options,
        IOptions<WebServerOptions> webServerOptions,
        WebServerProvider webServers,
        ILogger<BackendService> logger)
    {
        static readonly SemaphoreSlim Gate = new(1, 1);
        static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(60);
        readonly UnitFiles unitFiles = new(commands, logger);
        readonly ServiceFinder finder = new(commands, options.Value);

        /// <summary>How long a started program has to stay up before it counts as started</summary>
        internal TimeSpan StartCheckDelay { get; set; } = TimeSpan.FromSeconds(2);

        BackendOptions Options => options.Value;

        // ---- Reading ----

        public async Task<List<ManagedBackend>> ListAsync(CancellationToken cancellationToken = default)
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            var backends = await db.Backends.AsNoTracking().ToListAsync(cancellationToken);
            return [.. backends.OrderBy(x => x.Name, StringComparer.Ordinal)];
        }

        public async Task<ManagedBackend?> GetAsync(int id, CancellationToken cancellationToken = default)
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            return await db.Backends.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        }

        public IReadOnlyList<string> PhpVersions => Options.InstalledPhpVersions();

        /// <summary>Why backends of this kind can't be managed on this server, or null</summary>
        public string? Problem(BackendKind kind) => kind switch
        {
            BackendKind.Systemd or BackendKind.Service when !Options.SystemdRunning => "systemd isn't running on this server, so the panel can't run programs as services here.",
            BackendKind.PhpFpm when PhpVersions.Count == 0 => "PHP-FPM isn't installed. Install it, such as with: sudo apt install php-fpm",
            _ => null,
        };

        /// <summary>The account the web server runs as, which PHP-FPM sockets are given to</summary>
        public string WebServerUser
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(Options.WebServerUser))
                    return Options.WebServerUser;
                if (webServers.Resolve().Server?.Kind == WebServerKind.Caddy)
                    return "caddy";
                return Accounts.LocalUserExists("www-data") || !Accounts.LocalUserExists("nginx") ? "www-data" : "nginx";
            }
        }

        /// <summary>The files the backend is written as. External backends have none.</summary>
        public IReadOnlyList<BackendFile> Render(ManagedBackend backend) => backend.Kind switch
        {
            BackendKind.Systemd =>
            [
                new BackendFile(Options.UnitFile(backend), SystemdUnitRenderer.Render(backend, Options.EnvironmentFile(backend))),
                .. backend.Settings.Environment.Count > 0
                    ? [new BackendFile(Options.EnvironmentFile(backend), SystemdUnitRenderer.RenderEnvironment(backend), Private: true)]
                    : Array.Empty<BackendFile>(),
            ],
            BackendKind.PhpFpm =>
            [
                new BackendFile(Options.PoolFile(backend), PhpFpmPoolRenderer.Render(backend, webServerOptions.Value.PhpSocket(backend.Name), WebServerUser)),
            ],
            _ => [],
        };

        /// <summary>The sites that use the backend: PHP sites it runs, and sites or paths that proxy to its address</summary>
        public static List<string> UsedBy(ManagedBackend backend, IEnumerable<ManagedSite> sites) =>
            [.. sites.Where(site =>
                    site.Settings.ContentKind == SiteContentKind.Php && site.Settings.Backend == backend.Name
                    || backend.Settings.Address != null && (site.Settings.Upstream == backend.Settings.Address
                        || site.Settings.Locations.Any(x => x.Kind == LocationKind.Proxy && x.Target == backend.Settings.Address)))
                .Select(x => x.Name)
                .Order(StringComparer.OrdinalIgnoreCase)];

        // ---- Services the panel didn't write ----

        /// <summary>The services and templates already on this server that can become backends</summary>
        public async Task<List<AdoptableService>> ListAdoptableAsync(CancellationToken cancellationToken = default)
        {
            if (!Options.SystemdRunning)
                return [];
            var adopted = (await ListAsync(cancellationToken)).Where(x => x.Kind == BackendKind.Service).Select(x => x.UnitName).ToHashSet(StringComparer.Ordinal);
            return await finder.ListAsync(adopted, cancellationToken);
        }

        /// <summary>What systemd says about one service or template; null when the name can't be a service's</summary>
        public async Task<AdoptableService?> GetServiceAsync(string? unit, CancellationToken cancellationToken = default) =>
            Options.SystemdRunning && Server.SystemdServices.NormalizeName(unit) is string name ? await finder.GetAsync(name, cancellationToken) : null;

        /// <summary>An adopted service's unit file and drop-ins</summary>
        public Task<string> GetUnitTextAsync(ManagedBackend backend, CancellationToken cancellationToken = default) =>
            Options.SystemdRunning ? finder.GetTextAsync(backend.UnitName, cancellationToken) : Task.FromResult("");

        // ---- Changing ----

        /// <summary>
        /// The problems <see cref="CreateAsync"/> would report, without creating anything. With
        /// <paramref name="accountIsNew"/>, the account and its folders are about to be created, so they aren't looked for.
        /// </summary>
        public async Task<IReadOnlyDictionary<string, string>> CheckNewAsync(ManagedBackend draft, bool accountIsNew = false, CancellationToken cancellationToken = default,
            bool limited = false)
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            var backend = new ManagedBackend { Name = draft.Name, Kind = draft.Kind, Enabled = draft.Enabled, Settings = draft.Settings.Clone() };
            return await ValidateAsync(backend, await db.Backends.AsNoTracking().ToListAsync(cancellationToken), isNew: true, cancellationToken, accountIsNew, limited);
        }

        /// <param name="limited">
        /// For callers who aren't administrators. The backend may only run as an account the panel made for a site:
        /// a backend runs any program as its account, so root or another privileged account would hand them the server.
        /// Its address must be on this server, so a site can't be pointed at other machines through it.
        /// </param>
        public async Task<BackendResult> CreateAsync(ManagedBackend draft, CancellationToken cancellationToken = default, bool limited = false)
        {
            await Gate.WaitAsync(cancellationToken);
            try
            {
                await using var db = await contexts.CreateDbContextAsync(cancellationToken);
                var others = await db.Backends.AsNoTracking().ToListAsync(cancellationToken);
                var backend = new ManagedBackend { Name = draft.Name, Kind = draft.Kind, Enabled = draft.Enabled, Settings = draft.Settings.Clone() };

                var errors = await ValidateAsync(backend, others, isNew: true, cancellationToken, limited: limited);
                if (errors.Count > 0)
                    return new BackendResult(false, Errors: errors);

                backend.Created = backend.Updated = DateTime.UtcNow;
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                db.Backends.Add(backend);
                await db.SaveChangesAsync(cancellationToken);
                return await ApplyAsync(backend, previous: null, transaction, cancellationToken);
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>Changes a backend's state or settings, then writes it. The name and kind can't change.</summary>
        /// <param name="limited">As for <see cref="CreateAsync"/>. Also refuses changes to a backend that already runs as another account.</param>
        public Task<BackendResult> UpdateAsync(int id, Action<ManagedBackend> change, CancellationToken cancellationToken = default, bool limited = false) =>
            UpdateAsync(id, change, setState: false, cancellationToken, limited);

        /// <param name="setState">The admin asked to start or stop it, so do that even if the panel thinks it's done</param>
        async Task<BackendResult> UpdateAsync(int id, Action<ManagedBackend> change, bool setState, CancellationToken cancellationToken, bool limited = false)
        {
            await Gate.WaitAsync(cancellationToken);
            try
            {
                await using var db = await contexts.CreateDbContextAsync(cancellationToken);
                var backend = await db.Backends.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
                if (backend == null)
                    return BackendResult.Failed($"Backend {id} was not found.");

                var previous = new ManagedBackend { Id = backend.Id, Name = backend.Name, Kind = backend.Kind, Enabled = backend.Enabled, Settings = backend.Settings.Clone() };
                var draft = new ManagedBackend { Id = backend.Id, Name = backend.Name, Kind = backend.Kind, Enabled = backend.Enabled, Settings = backend.Settings.Clone() };
                change(draft);
                draft.Name = backend.Name;
                draft.Kind = backend.Kind;
                draft.Settings.Unit = backend.Settings.Unit;

                var others = await db.Backends.AsNoTracking().Where(x => x.Id != id).ToListAsync(cancellationToken);
                // An address someone else set is left alone
                var errors = await ValidateAsync(draft, others, isNew: false, cancellationToken, limited: limited,
                    keptAddress: backend.Settings.Address);
                if (errors.Count > 0)
                    return new BackendResult(false, Errors: errors);

                backend.Enabled = draft.Enabled;
                backend.Settings = draft.Settings;
                backend.Updated = DateTime.UtcNow;

                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                return await ApplyAsync(backend, previous, transaction, cancellationToken, setState);
            }
            finally
            {
                Gate.Release();
            }
        }

        public Task<BackendResult> SetEnabledAsync(int id, bool enabled, CancellationToken cancellationToken = default) =>
            UpdateAsync(id, x => x.Enabled = enabled, setState: true, cancellationToken);

        /// <summary>Removes the backend and the files the panel wrote for it. An adopted service is left as it is.</summary>
        public async Task<BackendResult> DeleteAsync(int id, CancellationToken cancellationToken = default)
        {
            await Gate.WaitAsync(cancellationToken);
            try
            {
                await using var db = await contexts.CreateDbContextAsync(cancellationToken);
                var backend = await db.Backends.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
                if (backend == null)
                    return BackendResult.Failed($"Backend {id} was not found.");

                var phpSites = await db.Sites.AsNoTracking().ToListAsync(cancellationToken);
                var users = phpSites.Where(x => x.Settings.ContentKind == SiteContentKind.Php && x.Settings.Backend == backend.Name).Select(x => x.Name).ToList();
                if (users.Count > 0)
                    return BackendResult.Failed($"{string.Join(", ", users)} {(users.Count == 1 ? "runs its" : "run their")} PHP with this backend. Change {(users.Count == 1 ? "that site" : "those sites")} first.");

                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                db.Backends.Remove(backend);
                await db.SaveChangesAsync(cancellationToken);
                try
                {
                    await RemoveAsync(backend, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return new BackendResult(true, backend, Notice: backend.Kind == BackendKind.Service
                        ? $"Released {backend.Name}. {backend.UnitName} was left as it is."
                        : $"Deleted {backend.Name}.");
                }
                catch (BackendException ex)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return BackendResult.Failed(ex.Message, ex.Output);
                }
            }
            finally
            {
                Gate.Release();
            }
        }

        public async Task<BackendResult> RestartAsync(int id, CancellationToken cancellationToken = default)
        {
            var backend = await GetAsync(id, cancellationToken);
            if (backend == null)
                return BackendResult.Failed($"Backend {id} was not found.");
            // An adopted service can be running without the panel keeping it so
            if (!backend.Enabled && !(backend.Kind == BackendKind.Service && (await GetStatusAsync(backend, cancellationToken)).IsUp))
                return BackendResult.Failed($"{backend.Name} is stopped. Start it instead.");

            await Gate.WaitAsync(cancellationToken);
            try
            {
                switch (backend.Kind)
                {
                    case BackendKind.Systemd:
                    case BackendKind.Service:
                        var restart = await Systemctl(["restart", backend.UnitName], cancellationToken);
                        if (!restart.Succeeded)
                            return BackendResult.Failed($"{backend.Name} didn't restart.", await StartFailureOutputAsync(backend, restart, cancellationToken));
                        return await CheckStartedAsync(backend, "Restarted.", cancellationToken, saved: false);
                    case BackendKind.PhpFpm:
                        // PHP-FPM restarts every pool's processes gracefully on reload, as an app pool recycle does
                        var reload = await ReloadPhpAsync(backend.Settings.PhpVersion!, cancellationToken);
                        return reload == null ? new BackendResult(true, backend, Notice: "Recycled: PHP-FPM replaced its processes.") : BackendResult.Failed("PHP-FPM didn't reload.", reload);
                    default:
                        return BackendResult.Failed($"{backend.Name} is run by something else, so the panel can't restart it.");
                }
            }
            catch (BackendException ex)
            {
                return BackendResult.Failed(ex.Message, ex.Output);
            }
            finally
            {
                Gate.Release();
            }
        }

        // ---- Status ----

        public async Task<BackendStatus> GetStatusAsync(ManagedBackend backend, CancellationToken cancellationToken = default)
        {
            try
            {
                return backend.Kind switch
                {
                    BackendKind.Systemd or BackendKind.Service => await SystemdStatusAsync(backend, cancellationToken),
                    BackendKind.PhpFpm => await PhpStatusAsync(backend, cancellationToken),
                    _ => await ReachableAsync(backend.Settings.Address, cancellationToken)
                        ? new BackendStatus("Reachable", backend.Settings.Address)
                        : new BackendStatus("Unreachable", $"Nothing answered at {backend.Settings.Address}."),
                };
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                return new BackendStatus("Unknown", ex.Message);
            }
        }

        async Task<BackendStatus> SystemdStatusAsync(ManagedBackend backend, CancellationToken cancellationToken)
        {
            if (!Options.SystemdRunning)
                return new BackendStatus("Unknown", "systemd isn't running.");

            const string properties = "--property=LoadState,ActiveState,SubState,MainPID,NRestarts,MemoryCurrent,ActiveEnterTimestamp";
            var result = await Server.SystemdServices.ShowWithTimesAsync(arguments => Systemctl(arguments, cancellationToken), [backend.UnitName, properties]);
            if (!result.Succeeded)
                return new BackendStatus("Unknown", FileWebServer.CommandOutput(result));
            return ParseSystemdShow(result.Output, backend.Enabled, adopted: backend.Kind == BackendKind.Service);
        }

        /// <summary>Reads systemctl show's KEY=value lines</summary>
        internal static BackendStatus ParseSystemdShow(string output, bool enabled, bool adopted = false)
        {
            var values = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => x.Split('=', 2))
                .Where(x => x.Length == 2)
                .GroupBy(x => x[0])
                .ToDictionary(x => x.Key, x => x.First()[1]);
            string Value(string key) => values.GetValueOrDefault(key, "");

            int? pid = int.TryParse(Value("MainPID"), out var p) && p > 0 ? p : null;
            var restarts = int.TryParse(Value("NRestarts"), out var r) ? r : 0;
            long? memory = long.TryParse(Value("MemoryCurrent"), out var m) && m < long.MaxValue / 2 ? m : null;
            var since = Server.SystemdServices.ParseUnixTimestamp(Value("ActiveEnterTimestamp"));

            if (Value("LoadState") == "not-found")
                return new BackendStatus(enabled ? "Failed" : "Stopped", adopted
                    ? "systemd doesn't know the service any more. Its unit file may have been removed."
                    : "systemd doesn't know the unit. Save the backend to write it again.");

            var state = Value("ActiveState") switch
            {
                "active" or "reloading" => "Running",
                "activating" => Value("SubState") == "auto-restart" ? "Failed" : "Starting",
                "failed" => "Failed",
                _ => enabled ? "Failed" : "Stopped",
            };
            var detail = Value("SubState") == "auto-restart" ? "It keeps exiting, and systemd is restarting it." : null;
            return new BackendStatus(state, detail, state == "Running" ? pid : null, restarts, state == "Running" ? since : null, state == "Running" ? memory : null);
        }

        async Task<BackendStatus> PhpStatusAsync(ManagedBackend backend, CancellationToken cancellationToken)
        {
            if (!backend.Enabled)
                return new BackendStatus("Stopped");
            var socket = webServerOptions.Value.PhpSocket(backend.Name);
            var service = PhpService(backend.Settings.PhpVersion!);
            if (Options.SystemdRunning && !(await Systemctl(["is-active", service], cancellationToken)).Succeeded)
                return new BackendStatus("Failed", $"{service} isn't running.");
            return File.Exists(socket) ? new BackendStatus("Running", socket) : new BackendStatus("Failed", $"PHP-FPM hasn't opened {socket}.");
        }

        static async Task<bool> ReachableAsync(string? address, CancellationToken cancellationToken)
        {
            if (address == null || !Uri.TryCreate(address, UriKind.Absolute, out var uri))
                return false;
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await client.ConnectAsync(uri.Host, uri.Port, timeout.Token);
                return true;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }

        /// <summary>The backend's recent log lines from the journal</summary>
        public async Task<string> GetLogAsync(ManagedBackend backend, int lines = 100, CancellationToken cancellationToken = default)
        {
            if (backend.Kind == BackendKind.External)
                return "";
            if (!Options.SystemdRunning)
                return "The journal needs systemd.";
            var unit = backend.IsSystemdUnit ? backend.UnitName : PhpService(backend.Settings.PhpVersion!);
            var result = await commands.RunAsync("journalctl", ["-u", unit, "-n", lines.ToString(CultureInfo.InvariantCulture), "--no-pager", "-o", "short-iso"], CommandTimeout, cancellationToken);
            return result.Succeeded ? result.Output.TrimEnd() : FileWebServer.CommandOutput(result);
        }

        // ---- Writing ----

        async Task<Dictionary<string, string>> ValidateAsync(ManagedBackend backend, List<ManagedBackend> others, bool isNew, CancellationToken cancellationToken, bool accountIsNew = false,
            bool limited = false, string? keptAddress = null)
        {
            var errors = BackendValidator.Validate(backend, others, isNew);
            if (limited && backend.Settings.Address is { } address && address != keptAddress && !SiteAccessLimits.IsLocalAddress(address))
                errors.TryAdd("Address", "Only administrators can use an address on another machine. Use one on this server, such as http://127.0.0.1:5000.");
            if (Problem(backend.Kind) is string problem)
                errors.TryAdd("Kind", problem);
            if (errors.Count > 0 || backend.Kind == BackendKind.External)
                return errors;

            if (backend.Kind == BackendKind.Service)
            {
                if (isNew)
                    await ValidateServiceAsync(backend, others, errors, cancellationToken);
                return errors;
            }

            if (backend.Kind == BackendKind.PhpFpm && !PhpVersions.Contains(backend.Settings.PhpVersion!))
                errors.TryAdd("PhpVersion", $"PHP {backend.Settings.PhpVersion} with PHP-FPM isn't installed.");
            if (accountIsNew)
                return errors;
            if (limited)
            {
                if (!await IsSiteAccountAsync(backend.Settings.User, cancellationToken))
                    errors.TryAdd("User", $"Only administrators can run a backend as {backend.Settings.User}. Choose an account the panel made for a site.");
                if (backend.Settings.Group != null)
                    errors.TryAdd("Group", "Only administrators can set a group. Leave it blank for the user's own group.");
            }
            if (!await AccountExistsAsync("passwd", backend.Settings.User, cancellationToken))
                errors.TryAdd("User", $"There's no account named {backend.Settings.User}. Create it first, such as with: sudo useradd --system --no-create-home {backend.Settings.User}");
            if (backend.Settings.Group != null && !await AccountExistsAsync("group", backend.Settings.Group, cancellationToken))
                errors.TryAdd("Group", $"There's no group named {backend.Settings.Group}.");
            if (backend.Kind == BackendKind.Systemd && backend.Settings.WorkingDirectory != null && !Directory.Exists(backend.Settings.WorkingDirectory))
                errors.TryAdd("WorkingDirectory", $"{backend.Settings.WorkingDirectory} doesn't exist.");
            return errors;
        }

        async Task ValidateServiceAsync(ManagedBackend backend, List<ManagedBackend> others, Dictionary<string, string> errors, CancellationToken cancellationToken)
        {
            AdoptableService? service;
            try
            {
                service = await finder.GetAsync(backend.Settings.Unit!, cancellationToken);
            }
            catch (Server.SystemdException ex)
            {
                errors.TryAdd("Unit", $"{ex.Message} {ex.Output}".Trim());
                return;
            }

            if (service == null || service.Unit.Length == 0)
                errors.TryAdd("Unit", $"systemd doesn't know {backend.Settings.Unit}.");
            else if (ServiceFinder.Problem(service) is string problem)
                errors.TryAdd("Unit", problem);
            else if (others.FirstOrDefault(x => x.Kind == BackendKind.Service && x.Settings.Unit == service.Unit) is { } other)
                errors.TryAdd("Unit", $"The backend {other.Name} already uses {service.Unit}.");
            else
                // An alias becomes the service's real name, which is how systemd reports it
                backend.Settings.Unit = service.Unit;
        }

        /// <summary>
        /// Whether the panel made this account for a site: a system account that isn't root and carries the panel's
        /// comment, which only root can set
        /// </summary>
        async Task<bool> IsSiteAccountAsync(string name, CancellationToken cancellationToken)
        {
            if (!BackendValidator.AccountPattern().IsMatch(name))
                return false;
            var result = await commands.RunAsync("getent", ["passwd", name], TimeSpan.FromSeconds(10), cancellationToken);
            return result.Succeeded && IsSiteAccountEntry(result.Output);
        }

        /// <summary>Reads a passwd line: name:x:uid:gid:comment:home:shell</summary>
        internal static bool IsSiteAccountEntry(string passwdLine)
        {
            var fields = passwdLine.Trim().Split(':');
            return fields.Length >= 5 && fields[2] != "0" && fields[4] == IIGO.Linux.Accounts.SiteAccountService.AccountComment;
        }

        async Task<bool> AccountExistsAsync(string database, string name, CancellationToken cancellationToken) =>
            (await commands.RunAsync("getent", [database, name], TimeSpan.FromSeconds(10), cancellationToken)).Succeeded;

        async Task<BackendResult> ApplyAsync(ManagedBackend backend, ManagedBackend? previous,
            Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, CancellationToken cancellationToken, bool setState = false)
        {
            try
            {
                var result = backend.Kind switch
                {
                    BackendKind.Systemd => await ApplySystemdAsync(backend, cancellationToken),
                    BackendKind.PhpFpm => await ApplyPhpAsync(backend, previous, cancellationToken),
                    BackendKind.Service => await ApplyServiceAsync(backend, previous, setState, cancellationToken),
                    _ => new BackendResult(true, backend, Notice: "Saved. The panel only watches external backends."),
                };
                await transaction.CommitAsync(cancellationToken);
                return result;
            }
            catch (BackendException ex)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                logger.LogWarning("Backend {Backend} wasn't changed: {Error} {Output}", backend.Name, ex.Message, ex.Output);
                return BackendResult.Failed(ex.Message, ex.Output);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }
        }

        async Task<BackendResult> ApplySystemdAsync(ManagedBackend backend, CancellationToken cancellationToken)
        {
            var unitFile = Options.UnitFile(backend);
            var environmentFile = Options.EnvironmentFile(backend);
            var wanted = new List<(string Path, string? Content, bool Private)>
            {
                (unitFile, SystemdUnitRenderer.Render(backend, environmentFile), false),
                (environmentFile, backend.Settings.Environment.Count > 0 ? SystemdUnitRenderer.RenderEnvironment(backend) : null, true),
            };
            var changed = await WriteFilesAsync(wanted, async () =>
            {
                await DaemonReloadAsync(cancellationToken);
                var verify = await commands.RunAsync("systemd-analyze", ["verify", unitFile], CommandTimeout, cancellationToken);
                return verify.Succeeded ? null : FileWebServer.CommandOutput(verify);
            }, "systemd refused the unit, so nothing was changed.", cancellationToken);

            if (!backend.Enabled)
            {
                await Systemctl(["disable", "--now", backend.UnitName], cancellationToken);
                return new BackendResult(true, backend, Notice: changed ? "Saved and stopped." : "Stopped.");
            }

            await Systemctl(["enable", backend.UnitName], cancellationToken);
            var active = (await Systemctl(["is-active", backend.UnitName], cancellationToken)).Succeeded;
            if (active && !changed)
                return new BackendResult(true, backend, Notice: "Nothing changed.");

            var start = await Systemctl([active ? "restart" : "start", backend.UnitName], cancellationToken);
            if (!start.Succeeded)
                return new BackendResult(true, backend, Error: $"Saved, but {backend.Name} didn't start.", Output: await StartFailureOutputAsync(backend, start, cancellationToken));
            return await CheckStartedAsync(backend, active ? "Saved and restarted." : "Saved and started.", cancellationToken);
        }

        /// <summary>
        /// Starts or stops an adopted service. Its unit file is never written, a running service is never restarted,
        /// and one the panel doesn't keep running is only stopped when the admin asks.
        /// </summary>
        async Task<BackendResult> ApplyServiceAsync(ManagedBackend backend, ManagedBackend? previous, bool setState, CancellationToken cancellationToken)
        {
            var adopting = previous == null;
            if (!backend.Enabled)
                return setState ? await StopServiceAsync(backend, cancellationToken)
                    : new BackendResult(true, backend, Notice: adopting ? "Adopted. The panel doesn't keep it running until you start it." : "Saved.");
            if (!adopting && !setState)
                return new BackendResult(true, backend, Notice: "Saved.");

            var saved = adopting ? "Adopted" : "Saved";
            var bootProblem = await EnableServiceAsync(backend, cancellationToken);
            if ((await Systemctl(["is-active", backend.UnitName], cancellationToken)).Succeeded)
                return new BackendResult(true, backend, Notice: Sentences(adopting ? "Adopted. It was already running, so it wasn't restarted." : "It's already running.", bootProblem));

            var start = await Systemctl(["start", backend.UnitName], cancellationToken);
            if (!start.Succeeded)
                return new BackendResult(true, backend, Error: $"{saved}, but {backend.Name} didn't start.", Output: await StartFailureOutputAsync(backend, start, cancellationToken));
            return await CheckStartedAsync(backend, Sentences(adopting ? "Adopted and started." : "Started.", bootProblem), cancellationToken);
        }

        static string Sentences(string first, string? second) => second == null ? first : $"{first} {second}";

        /// <summary>Makes the service start with the server. Returns why it won't, or null.</summary>
        async Task<string?> EnableServiceAsync(ManagedBackend backend, CancellationToken cancellationToken)
        {
            var state = await UnitFileStateAsync(backend, cancellationToken);
            if (state == "enabled")
                return null;
            if (state is "static" or "generated" or "transient" or "")
                return "Its unit has no [Install] section, so it doesn't start with the server on its own.";
            var enable = await Systemctl(["enable", backend.UnitName], cancellationToken);
            return enable.Succeeded ? null : $"systemd couldn't set it to start with the server: {FileWebServer.CommandOutput(enable)}";
        }

        /// <summary>Such as enabled, disabled or static; null when systemd doesn't say</summary>
        async Task<string?> UnitFileStateAsync(ManagedBackend backend, CancellationToken cancellationToken)
        {
            try
            {
                return (await finder.GetAsync(backend.UnitName, cancellationToken))?.UnitFileState;
            }
            catch (Server.SystemdException ex)
            {
                logger.LogWarning("Could not read how {Unit} starts: {Error}", backend.UnitName, ex.Output);
                return null;
            }
        }

        async Task<BackendResult> StopServiceAsync(ManagedBackend backend, CancellationToken cancellationToken)
        {
            var stop = await Systemctl(["stop", backend.UnitName], cancellationToken);
            if (!stop.Succeeded)
                throw new BackendException($"systemd couldn't stop {backend.UnitName}.", FileWebServer.CommandOutput(stop));

            if (await UnitFileStateAsync(backend, cancellationToken) is { } state && !state.StartsWith("enabled", StringComparison.Ordinal))
                return new BackendResult(true, backend, Notice: "Stopped.");
            // Disabling a linked unit deletes the link, and systemd would no longer know the service
            if (finder.IsLinked(backend.UnitName))
                return new BackendResult(true, backend, Notice: "Stopped. Its unit file is a link, so the panel left it set to start with the server.");
            var disable = await Systemctl(["disable", backend.UnitName], cancellationToken);
            return new BackendResult(true, backend, Notice: disable.Succeeded
                ? "Stopped. It won't start with the server."
                : $"Stopped, but it still starts with the server: {FileWebServer.CommandOutput(disable)}");
        }

        /// <summary>A program can start and exit at once; wait a moment, then look</summary>
        async Task<BackendResult> CheckStartedAsync(ManagedBackend backend, string notice, CancellationToken cancellationToken, bool saved = true)
        {
            await Task.Delay(StartCheckDelay, cancellationToken);
            var status = await SystemdStatusAsync(backend, cancellationToken);
            if (status.State is "Running" or "Starting")
                return new BackendResult(true, backend, Notice: notice);
            return new BackendResult(true, backend, Error: $"{(saved ? "Saved, but " : "")}{backend.Name} stopped right after starting.", Output: await GetLogAsync(backend, 20, cancellationToken));
        }

        async Task<string> StartFailureOutputAsync(ManagedBackend backend, CommandResult result, CancellationToken cancellationToken)
        {
            var log = await GetLogAsync(backend, 20, cancellationToken);
            return $"{FileWebServer.CommandOutput(result)}\n\n{log}".Trim();
        }

        async Task<BackendResult> ApplyPhpAsync(ManagedBackend backend, ManagedBackend? previous, CancellationToken cancellationToken)
        {
            var version = backend.Settings.PhpVersion!;
            var wanted = new List<(string Path, string? Content, bool Private)>
            {
                (Options.PoolFile(backend), backend.Enabled ? Render(backend)[0].Content : null, false),
            };
            var oldVersion = previous?.Settings.PhpVersion;
            if (oldVersion != null && oldVersion != version)
                wanted.Add((Options.PoolFile(previous!), null, false));

            var changed = await WriteFilesAsync(wanted, async () =>
            {
                var test = await commands.RunAsync(PhpFpmProgram(version), ["-t"], CommandTimeout, cancellationToken);
                return test.Succeeded ? null : FileWebServer.CommandOutput(test);
            }, "PHP-FPM refused the pool, so nothing was changed.", cancellationToken);

            if (!changed)
                return new BackendResult(true, backend, Notice: "Nothing changed.");

            var error = await ReloadPhpAsync(version, cancellationToken);
            if (error == null && oldVersion != null && oldVersion != version)
                error = await ReloadPhpAsync(oldVersion, cancellationToken);
            if (error != null)
                return new BackendResult(true, backend, Error: "Saved, but PHP-FPM didn't reload.", Output: error);

            if (!backend.Enabled)
                return new BackendResult(true, backend, Notice: "Stopped: PHP-FPM no longer runs the pool.");
            await Task.Delay(StartCheckDelay, cancellationToken);
            var status = await PhpStatusAsync(backend, cancellationToken);
            return status.IsUp
                ? new BackendResult(true, backend, Notice: "Saved. PHP-FPM runs the pool.")
                : new BackendResult(true, backend, Error: $"Saved, but the pool isn't running. {status.Detail}", Output: await GetLogAsync(backend, 20, cancellationToken));
        }

        async Task RemoveAsync(ManagedBackend backend, CancellationToken cancellationToken)
        {
            switch (backend.Kind)
            {
                case BackendKind.Systemd:
                    await Systemctl(["disable", "--now", backend.UnitName], cancellationToken);
                    await WriteFilesAsync([(Options.UnitFile(backend), null, false), (Options.EnvironmentFile(backend), null, true)], null, "", cancellationToken);
                    await DaemonReloadAsync(cancellationToken);
                    break;
                case BackendKind.PhpFpm:
                    if (await WriteFilesAsync([(Options.PoolFile(backend), null, false)], null, "", cancellationToken))
                        await ReloadPhpAsync(backend.Settings.PhpVersion!, cancellationToken);
                    break;
            }
        }

        Task<bool> WriteFilesAsync(IReadOnlyList<(string Path, string? Content, bool Private)> files, Func<Task<string?>>? check, string refusal, CancellationToken cancellationToken) =>
            unitFiles.WriteAsync(files, check, refusal, cancellationToken);

        Task DaemonReloadAsync(CancellationToken cancellationToken) => unitFiles.DaemonReloadAsync(cancellationToken);

        /// <summary>Reloads PHP-FPM, or starts it if it isn't running. Returns the error, or null.</summary>
        async Task<string?> ReloadPhpAsync(string version, CancellationToken cancellationToken)
        {
            var service = PhpService(version);
            if (Options.SystemdRunning)
            {
                var active = (await Systemctl(["is-active", service], cancellationToken)).Succeeded;
                var result = await Systemctl([active ? "reload" : "start", service], cancellationToken);
                return result.Succeeded ? null : FileWebServer.CommandOutput(result);
            }

            // Without systemd: USR2 makes the PHP-FPM master reload gracefully
            var pidFile = $"/run/php/php{version}-fpm.pid";
            if (!File.Exists(pidFile))
                return $"PHP-FPM {version} isn't running. Start it, and it will use the new pool.";
            var pid = File.ReadAllText(pidFile).Trim();
            if (!int.TryParse(pid, out _))
                return $"{pidFile} doesn't hold a process ID.";
            var signal = await commands.RunAsync("kill", ["-USR2", pid], CommandTimeout, cancellationToken);
            return signal.Succeeded ? null : FileWebServer.CommandOutput(signal);
        }

        Task<CommandResult> Systemctl(IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
            commands.RunAsync("systemctl", arguments, CommandTimeout, cancellationToken);

        internal static string PhpService(string version) => $"php{version}-fpm";

        static string PhpFpmProgram(string version) =>
            Executables.Find($"php-fpm{version}") ?? $"/usr/sbin/php-fpm{version}";
    }

    /// <summary>systemd or PHP-FPM refused a file. The previous files were put back.</summary>
    public sealed class BackendException(string message, string? output = null) : Exception(message)
    {
        public string? Output { get; } = output;
    }

    internal static class Accounts
    {
        /// <summary>Whether /etc/passwd lists the account. Only for choosing defaults; checks use getent.</summary>
        public static bool LocalUserExists(string name)
        {
            try
            {
                return File.Exists("/etc/passwd") && File.ReadLines("/etc/passwd").Any(x => x.StartsWith(name + ":", StringComparison.Ordinal));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>Writes configuration files whole, so a reader never sees half of one</summary>
    internal static class ConfigFiles
    {
        const UnixFileMode ReadableByAll = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        /// <summary>Writes the file, or deletes it when <paramref name="content"/> is null. Private files only root can read.</summary>
        public static void Write(string path, string? content, bool isPrivate)
        {
            if (content == null)
            {
                if (File.Exists(path))
                    File.Delete(path);
                return;
            }

            var directory = Path.GetDirectoryName(path)!;
            if (!Directory.Exists(directory))
            {
                var created = Directory.CreateDirectory(directory);
                if (!OperatingSystem.IsWindows())
                    created.UnixFileMode = isPrivate
                        ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                        : ReadableByAll | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            }

            var temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            try
            {
                // Created with its final mode, so a private file is never readable by others, even for a moment
                var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows())
                    create.UnixCreateMode = isPrivate ? OwnerOnly : ReadableByAll;
                using (var writer = new StreamWriter(temporary, new System.Text.UTF8Encoding(false), create))
                    writer.Write(content);
                // The umask can take bits away from the create mode; set it exactly
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temporary, isPrivate ? OwnerOnly : ReadableByAll);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
    }
}
