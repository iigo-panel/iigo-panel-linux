using IIGO.Linux.Backends;
using IIGO.Linux.Sites;

namespace IIGO.Linux.Accounts
{
    /// <summary>
    /// Creates a site or backend together with its own system account. The parts are made in order (account, PHP-FPM
    /// pool, site), and when one fails the ones before it are taken back.
    /// </summary>
    public sealed class SiteSetupService(SiteAccountService accounts, BackendService backends, SiteService sites)
    {
        // One at a time, so two people can't be given the same new account
        static readonly SemaphoreSlim Gate = new(1, 1);

        /// <summary>
        /// Creates a site served from a new account's folder. A PHP site also gets a PHP-FPM pool that runs as the
        /// account and has its name. <paramref name="settings"/>'s folder and backend are filled in here.
        /// </summary>
        public async Task<SiteResult> CreateSiteAsync(string name, SiteSettings settings, bool enabled, string account, string? phpVersion, CancellationToken cancellationToken = default,
            bool limited = false)
        {
            account = account.Trim();
            var site = settings.Clone();
            if (site.ContentKind == SiteContentKind.Proxy)
                throw new InvalidOperationException("An app's account belongs to its backend, not to the site.");

            var pool = site.ContentKind != SiteContentKind.Php ? null : new ManagedBackend
            {
                Name = account,
                Kind = BackendKind.PhpFpm,
                Settings = new BackendSettings { User = account, PhpVersion = phpVersion },
            };
            site.RootPath = accounts.WebFolder(account);
            site.Backend = pool?.Name;

            await Gate.WaitAsync(cancellationToken);
            try
            {
                // Everything is checked before anything is made
                var errors = new Dictionary<string, string>();
                if (await accounts.ValidateAsync(account, cancellationToken) is string problem)
                    errors["Account"] = problem;
                foreach (var (key, message) in await sites.CheckNewAsync(name, site, pool?.Name, cancellationToken, limited))
                {
                    // The folder and pool come from the account's name, so its own message is the one to show
                    if (key is not ("RootPath" or "Backend"))
                        errors.TryAdd(key, message);
                }
                if (pool != null)
                {
                    foreach (var (key, message) in await backends.CheckNewAsync(pool, accountIsNew: true, cancellationToken))
                        errors.TryAdd(key == "PhpVersion" || key == "Kind" ? "PhpVersion" : "Account", message);
                }
                if (errors.Count > 0)
                    return new SiteResult(false, Errors: errors);

                try
                {
                    await accounts.CreateAsync(account, cancellationToken);
                }
                catch (SiteAccountException ex)
                {
                    return SiteResult.Failed(ex.Message, ex.Output);
                }

                BackendResult? created = null;
                var finished = false;
                try
                {
                    if (pool != null)
                    {
                        created = await backends.CreateAsync(pool, cancellationToken, limited);
                        if (!created.Succeeded || created.Error != null)
                            return SiteResult.Failed($"The PHP-FPM pool wasn't set up, so the site wasn't created. {created.Message}", created.Output);
                    }
                    var result = await sites.CreateAsync(name, site, enabled, cancellationToken, limited);
                    finished = result.Succeeded;
                    return result;
                }
                finally
                {
                    if (!finished)
                    {
                        if (created?.Backend is { Id: > 0 } backend && created.Succeeded)
                            await backends.DeleteAsync(backend.Id, CancellationToken.None);
                        await accounts.UndoAsync(account);
                    }
                }
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>Creates a backend that runs as a new account. A program with no working folder gets the account's www folder.</summary>
        public async Task<BackendResult> CreateBackendAsync(ManagedBackend draft, string account, CancellationToken cancellationToken = default, bool limited = false)
        {
            account = account.Trim();
            var backend = new ManagedBackend { Name = draft.Name, Kind = draft.Kind, Enabled = draft.Enabled, Settings = draft.Settings.Clone() };
            if (backend.Kind == BackendKind.External)
                throw new InvalidOperationException("The panel doesn't run external backends, so they have no account.");
            backend.Settings.User = account;
            backend.Settings.Group = null;
            if (backend.Kind == BackendKind.Systemd && string.IsNullOrWhiteSpace(backend.Settings.WorkingDirectory))
                backend.Settings.WorkingDirectory = accounts.WebFolder(account);

            await Gate.WaitAsync(cancellationToken);
            try
            {
                var errors = new Dictionary<string, string>();
                if (await accounts.ValidateAsync(account, cancellationToken) is string problem)
                    errors["User"] = problem;
                foreach (var (key, message) in await backends.CheckNewAsync(backend, accountIsNew: true, cancellationToken, limited))
                    errors.TryAdd(key, message);
                if (errors.Count > 0)
                    return new BackendResult(false, Errors: errors);

                try
                {
                    await accounts.CreateAsync(account, cancellationToken);
                }
                catch (SiteAccountException ex)
                {
                    return BackendResult.Failed(ex.Message, ex.Output);
                }

                var finished = false;
                try
                {
                    // A program that's saved but didn't start counts: its files usually arrive after the account does
                    var result = await backends.CreateAsync(backend, cancellationToken, limited);
                    finished = result.Succeeded;
                    return result;
                }
                finally
                {
                    if (!finished)
                        await accounts.UndoAsync(account);
                }
            }
            finally
            {
                Gate.Release();
            }
        }
    }
}
