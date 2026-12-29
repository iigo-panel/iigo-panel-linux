using IIGO.Linux.Services;
using IIGO.Linux.WebServers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IIGO.Linux.Sites
{
    /// <summary>The outcome of a change to a site</summary>
    public sealed record SiteResult(
        bool Succeeded,
        ManagedSite? Site = null,
        /// <summary>Problems with the values, keyed by field</summary>
        IReadOnlyDictionary<string, string>? Errors = null,
        string? Error = null,
        /// <summary>What the web server printed when it refused the change</summary>
        string? Output = null,
        string? Notice = null)
    {
        public static SiteResult Failed(string error, string? output = null) => new(false, Error: error, Output: output);

        public string Message => Error ?? (Errors is { Count: > 0 } errors ? string.Join(" ", errors.Values.Distinct()) : Notice ?? "Done.");
    }

    /// <summary>
    /// Changes managed sites. Each change is saved to the database and written to the web server as one step: when
    /// the web server refuses the file, the database change is rolled back too, so the two always agree.
    /// </summary>
    public sealed class SiteService(IDbContextFactory<SitesDbContext> contexts, WebServerProvider webServers, ICommandRunner commands,
        IOptions<WebServerOptions> options, ILogger<SiteService> logger)
    {
        // One change at a time, so two people saving at once can't leave the database and the files out of step
        static readonly SemaphoreSlim Gate = new(1, 1);

        public (IWebServer? Server, string? Problem) WebServer => webServers.Resolve();

        public async Task<List<ManagedSite>> ListAsync(CancellationToken cancellationToken = default)
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            var sites = await db.Sites.AsNoTracking().ToListAsync(cancellationToken);
            return [.. sites.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)];
        }

        public async Task<ManagedSite?> GetAsync(int id, CancellationToken cancellationToken = default)
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            return await db.Sites.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        }

        /// <summary>The site's file as the current web server would write it, or null with no web server</summary>
        public string? Render(ManagedSite site) => webServers.Resolve().Server?.Render(site);

        /// <summary>
        /// The problems <see cref="CreateAsync"/> would report, without creating anything. <paramref name="newBackend"/>
        /// is a PHP-FPM backend about to be created for the site.
        /// </summary>
        public async Task<IReadOnlyDictionary<string, string>> CheckNewAsync(string name, SiteSettings settings, string? newBackend = null, CancellationToken cancellationToken = default,
            bool limited = false)
        {
            var (server, problem) = webServers.Resolve();
            if (server == null)
                return new Dictionary<string, string> { ["Name"] = problem! };
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            var backends = await db.Backends.AsNoTracking().ToListAsync(cancellationToken);
            if (newBackend != null)
                backends.Add(new Backends.ManagedBackend { Name = newBackend, Kind = Backends.BackendKind.PhpFpm });
            return Validate(new ManagedSite { Name = name.Trim(), Settings = settings.Clone() }, await db.Sites.AsNoTracking().ToListAsync(cancellationToken), server, backends,
                limited, previous: null);
        }

        /// <param name="limited">For callers who aren't administrators: see <see cref="SiteAccessLimits"/></param>
        public async Task<SiteResult> CreateAsync(string name, SiteSettings settings, bool enabled = true, CancellationToken cancellationToken = default,
            bool limited = false)
        {
            var (server, problem) = webServers.Resolve();
            if (server == null)
                return SiteResult.Failed(problem!);

            await Gate.WaitAsync(cancellationToken);
            try
            {
                await using var db = await contexts.CreateDbContextAsync(cancellationToken);
                var others = await db.Sites.AsNoTracking().ToListAsync(cancellationToken);
                var site = new ManagedSite { Name = name.Trim(), Enabled = enabled, Settings = settings.Clone() };

                var errors = Validate(site, others, server, await db.Backends.AsNoTracking().ToListAsync(cancellationToken), limited, previous: null);
                if (errors.Count > 0)
                    return new SiteResult(false, Errors: errors);

                site.Created = site.Updated = DateTime.UtcNow;
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                db.Sites.Add(site);
                // Saved first, for the id that names the site's file
                await db.SaveChangesAsync(cancellationToken);
                return await ApplyAsync(server, site, () => server.ApplyAsync(site, cancellationToken), transaction, cancellationToken);
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>Changes a site's name, state or settings, then writes it</summary>
        /// <param name="limited">For callers who aren't administrators: see <see cref="SiteAccessLimits"/></param>
        public async Task<SiteResult> UpdateAsync(int id, Action<ManagedSite> change, CancellationToken cancellationToken = default, bool limited = false)
        {
            var (server, problem) = webServers.Resolve();
            if (server == null)
                return SiteResult.Failed(problem!);

            await Gate.WaitAsync(cancellationToken);
            try
            {
                await using var db = await contexts.CreateDbContextAsync(cancellationToken);
                var site = await db.Sites.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
                if (site == null)
                    return SiteResult.Failed($"Website {id} was not found.");

                // Changed on a copy, so a failed change leaves nothing behind in memory
                var settings = site.Settings.Clone();
                var draft = new ManagedSite { Id = site.Id, Name = site.Name, Enabled = site.Enabled, Settings = settings };
                change(draft);

                var others = await db.Sites.AsNoTracking().Where(x => x.Id != id).ToListAsync(cancellationToken);
                draft.Name = draft.Name.Trim();
                var errors = Validate(draft, others, server, await db.Backends.AsNoTracking().ToListAsync(cancellationToken), limited, previous: site.Settings);
                if (errors.Count > 0)
                    return new SiteResult(false, Errors: errors);

                site.Name = draft.Name;
                site.Enabled = draft.Enabled;
                site.Settings = draft.Settings;
                site.Updated = DateTime.UtcNow;

                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                return await ApplyAsync(server, site, () => server.ApplyAsync(site, cancellationToken), transaction, cancellationToken);
            }
            finally
            {
                Gate.Release();
            }
        }

        public Task<SiteResult> SetEnabledAsync(int id, bool enabled, CancellationToken cancellationToken = default) =>
            UpdateAsync(id, site => site.Enabled = enabled, cancellationToken);

        public async Task<SiteResult> DeleteAsync(int id, CancellationToken cancellationToken = default)
        {
            var (server, problem) = webServers.Resolve();
            if (server == null)
                return SiteResult.Failed(problem!);

            await Gate.WaitAsync(cancellationToken);
            try
            {
                await using var db = await contexts.CreateDbContextAsync(cancellationToken);
                var site = await db.Sites.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
                if (site == null)
                    return SiteResult.Failed($"Website {id} was not found.");

                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                db.Sites.Remove(site);
                await db.SaveChangesAsync(cancellationToken);
                var result = await ApplyAsync(server, site, () => server.RemoveAsync(site, cancellationToken), transaction, cancellationToken);
                if (result.Succeeded && server.Kind == WebServerKind.Nginx)
                    await DeleteCertificateAsync(site);
                return result;
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>Reloads the web server, the Linux meaning of restarting a site</summary>
        public async Task<SiteResult> ReloadAsync(CancellationToken cancellationToken = default)
        {
            var (server, problem) = webServers.Resolve();
            if (server == null)
                return SiteResult.Failed(problem!);
            try
            {
                var result = await server.ReloadAsync(cancellationToken);
                return new SiteResult(true, Notice: result.Notice ?? $"{server.Name} reloaded.");
            }
            catch (WebServerException ex)
            {
                return SiteResult.Failed(ex.Message, ex.Output);
            }
        }

        /// <summary>Writes one site's file again, such as once certbot has its certificate</summary>
        public async Task<SiteResult> RewriteAsync(int id, CancellationToken cancellationToken = default)
        {
            var (server, problem) = webServers.Resolve();
            if (server == null)
                return SiteResult.Failed(problem!);

            await Gate.WaitAsync(cancellationToken);
            try
            {
                await using var db = await contexts.CreateDbContextAsync(cancellationToken);
                var site = await db.Sites.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
                if (site == null)
                    return SiteResult.Failed($"Website {id} was not found.");
                var result = await server.ApplyAsync(site, cancellationToken);
                return new SiteResult(true, site, Notice: result.Notice);
            }
            catch (WebServerException ex)
            {
                return SiteResult.Failed(ex.Message, ex.Output);
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>
        /// Writes every site's file again, such as after an upgrade changes how files are written. Stops at the first
        /// site the web server refuses.
        /// </summary>
        public async Task<SiteResult> RewriteAllAsync(CancellationToken cancellationToken = default)
        {
            var (server, problem) = webServers.Resolve();
            if (server == null)
                return SiteResult.Failed(problem!);

            await Gate.WaitAsync(cancellationToken);
            try
            {
                await using var db = await contexts.CreateDbContextAsync(cancellationToken);
                var sites = await db.Sites.AsNoTracking().ToListAsync(cancellationToken);
                var changed = 0;
                foreach (var site in sites)
                {
                    try
                    {
                        var result = await server.ApplyAsync(site, cancellationToken);
                        if (result.Notice != "Nothing changed.")
                            changed++;
                    }
                    catch (WebServerException ex)
                    {
                        return SiteResult.Failed($"{site.Name}: {ex.Message}", ex.Output);
                    }
                }
                return new SiteResult(true, Notice: changed == 0 ? "Every site's file was up to date." : $"Rewrote {changed} of {sites.Count} site files.");
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>Removes a deleted site's certificate from certbot, so its timer stops renewing it. Best effort.</summary>
        async Task DeleteCertificateAsync(ManagedSite site)
        {
            var settings = options.Value;
            if (!Directory.Exists(settings.AutomaticCertificateFolder(site.Id)) || Executables.Find(settings.CertbotExecutable) == null)
                return;
            try
            {
                var result = await commands.RunAsync(settings.CertbotExecutable, ["delete", "--cert-name", site.FileStem, "--non-interactive"], TimeSpan.FromMinutes(2));
                if (!result.Succeeded)
                    logger.LogWarning("certbot didn't delete the certificate {Name}: {Output}", site.FileStem, FileWebServer.CommandOutput(result));
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                logger.LogWarning(ex, "Could not delete the certificate {Name}", site.FileStem);
            }
        }

        Dictionary<string, string> Validate(ManagedSite site, IEnumerable<ManagedSite> others, IWebServer server, IReadOnlyList<Backends.ManagedBackend> backends,
            bool limited, SiteSettings? previous)
        {
            var errors = SiteValidator.Validate(site.Name, site.Settings, others, server.SupportsAutomaticCertificates, server.AutomaticCertificatesNeedHttpBinding);
            if (others.Any(x => string.Equals(x.Name, site.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
                errors.TryAdd("Name", $"A website named {site.Name.Trim()} already exists.");
            if (site.Settings.ContentKind == SiteContentKind.Php && !errors.ContainsKey("Backend")
                && !backends.Any(x => x.Kind == Backends.BackendKind.PhpFpm && x.Name == site.Settings.Backend))
                errors.TryAdd("Backend", $"There's no PHP-FPM backend named {site.Settings.Backend}.");
            // After the checks above, which put paths and addresses in their normal form
            if (limited && errors.Count == 0)
                SiteAccessLimits.Check(site.Settings, previous, backends, options.Value.SiteFolders, errors);
            return errors;
        }

        async Task<SiteResult> ApplyAsync(IWebServer server, ManagedSite site, Func<Task<ApplyResult>> write,
            Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, CancellationToken cancellationToken)
        {
            try
            {
                var result = await write();
                await transaction.CommitAsync(cancellationToken);
                return new SiteResult(true, site, Notice: result.Notice);
            }
            catch (WebServerException ex)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                logger.LogWarning("{Server} refused the change to site {Site}: {Error} {Output}", server.Name, site.Name, ex.Message, ex.Output);
                return SiteResult.Failed(ex.Message, ex.Output);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }
        }
    }
}
