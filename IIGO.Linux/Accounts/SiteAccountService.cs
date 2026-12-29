using IIGO.Linux.Backends;
using IIGO.Linux.Services;
using IIGO.Linux.WebServers;
using Microsoft.Extensions.Options;
using System.Text.RegularExpressions;

namespace IIGO.Linux.Accounts
{
    /// <summary>An account couldn't be created. What was done before the failure was undone.</summary>
    public sealed class SiteAccountException(string message, string? output = null) : Exception(message)
    {
        public string? Output { get; } = output;
    }

    /// <summary>
    /// Gives a site its own system account, so one site's code can't read or change another's files. The account owns
    /// /home/&lt;account&gt; and its www folder, which nobody else can enter (0750). The web server's account joins
    /// the new account's group, so it can read the files.
    /// </summary>
    /// <remarks>
    /// Only new accounts are set up this way, never existing ones: adding the web server to the group of an account
    /// that has other uses would let it read more than a site.
    /// </remarks>
    public sealed partial class SiteAccountService(ICommandRunner commands, IOptions<SiteAccountOptions> options, WebServerProvider webServers,
        BackendService backends, ILogger<SiteAccountService> logger)
    {
        public const int MaxNameLength = 32;

        /// <summary>The comment on every account the panel makes, which is how it knows them again</summary>
        public const string AccountComment = "IIGO Panel site";

        static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(60);

        /// <summary>How long to wait for the account's last processes to exit before trying userdel again</summary>
        internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

        SiteAccountOptions Options => options.Value;

        /// <summary>Also a valid backend name, since a PHP site's pool gets the same name</summary>
        [GeneratedRegex(@"^[a-z][a-z0-9-]{0,31}$")]
        public static partial Regex NamePattern();

        [GeneratedRegex(@"[^a-z0-9]+")]
        private static partial Regex NotAllowed();

        /// <summary>Why this server can't add accounts, or null</summary>
        public string? Problem => Executables.Find(Options.UserAddExecutable) == null ? "useradd isn't installed on this server." : null;

        /// <summary>The account the web server runs as: www-data for nginx on Debian and Ubuntu, caddy for Caddy</summary>
        public string WebServerUser => backends.WebServerUser;

        public string HomeFolder(string account) => $"{Options.HomeDirectory.TrimEnd('/')}/{account}";

        /// <summary>Where the site's files go: /home/&lt;account&gt;/www</summary>
        public string WebFolder(string account) => $"{HomeFolder(account)}/www";

        /// <summary>An account name made from a site's name: "Example.com" gives example-com. Blank when nothing is left.</summary>
        public static string Suggest(string? siteName)
        {
            var name = NotAllowed().Replace((siteName ?? "").ToLowerInvariant(), "-").Trim('-');
            if (name.Length > 0 && char.IsAsciiDigit(name[0]))
                name = $"site-{name}";
            return name.Length > MaxNameLength ? name[..MaxNameLength].TrimEnd('-') : name;
        }

        /// <summary>What's wrong with the name for a new account, or null. Changes nothing.</summary>
        public async Task<string?> ValidateAsync(string account, CancellationToken cancellationToken = default)
        {
            if (Problem is string problem)
                return problem;
            if (!NamePattern().IsMatch(account))
                return $"Use 1 to {MaxNameLength} lower-case letters, digits and hyphens, starting with a letter.";
            if (await ExistsAsync("passwd", account, cancellationToken))
                return $"There's already an account named {account}. Choose another name, or clear the checkbox to use what's there.";
            if (await ExistsAsync("group", account, cancellationToken))
                return $"There's already a group named {account}. Choose another name.";
            if (Directory.Exists(HomeFolder(account)) || File.Exists(HomeFolder(account)))
                return $"{HomeFolder(account)} already exists. Choose another name, or clear the checkbox to use what's there.";
            if (!await ExistsAsync("passwd", WebServerUser, cancellationToken))
                return $"There's no account named {WebServerUser} for the web server. Install the web server first.";
            return null;
        }

        /// <summary>
        /// Creates the account and its folders, and lets the web server read them. Check the name with
        /// <see cref="ValidateAsync"/> first.
        /// </summary>
        /// <exception cref="SiteAccountException">A step failed. The steps before it were undone.</exception>
        public async Task CreateAsync(string account, CancellationToken cancellationToken = default)
        {
            if (!NamePattern().IsMatch(account))
                throw new InvalidOperationException($"The account name '{account}' wasn't checked.");

            // No password and no shell: nobody signs in with it
            await RunAsync($"The account {account} wasn't created.", Options.UserAddExecutable,
                ["--system", "--user-group", "--no-create-home", "--home-dir", HomeFolder(account), "--shell", "/usr/sbin/nologin", "--comment", AccountComment, account],
                cancellationToken);
            try
            {
                await RunAsync($"The folder {WebFolder(account)} wasn't created.", "install",
                    ["-d", "-m", "750", "-o", account, "-g", account, HomeFolder(account), WebFolder(account)], cancellationToken);
                await RunAsync($"{WebServerUser} wasn't added to the group {account}.", "usermod",
                    ["--append", "--groups", account, WebServerUser], cancellationToken);
                await RestartCaddyAsync(cancellationToken);
            }
            catch
            {
                await UndoAsync(account);
                throw;
            }
            logger.LogInformation("Created the account {Account} with the folder {Folder}, readable by {WebServerUser}", account, WebFolder(account), WebServerUser);
        }

        /// <summary>
        /// Takes back an account made a moment ago, when what it was for couldn't be created. Folders go only if
        /// they're empty.
        /// </summary>
        public async Task UndoAsync(string account)
        {
            if (!NamePattern().IsMatch(account))
                throw new InvalidOperationException($"The account name '{account}' wasn't checked.");

            // Not cancellable: half an account is worse than a slow answer. rmdir refuses a folder with files in it.
            await TryAsync("rmdir", [WebFolder(account), HomeFolder(account)]);
            // userdel keeps a group that has other members, so the web server leaves it first
            await TryAsync("gpasswd", ["--delete", WebServerUser, account]);
            // It also refuses while the account's processes run, and PHP-FPM replaces a pool's in the background
            for (var attempt = 1; !await TryAsync("userdel", [account]) && attempt < 5; attempt++)
                await Task.Delay(RetryDelay);
        }

        /// <summary>
        /// A process keeps the groups it started with. nginx's workers get theirs when nginx reloads, which saving a
        /// site does. A Caddy reload keeps the same process, so Caddy has to restart.
        /// </summary>
        async Task RestartCaddyAsync(CancellationToken cancellationToken)
        {
            if (webServers.Resolve().Server?.Kind != WebServerKind.Caddy)
                return;
            if (!(await commands.RunAsync("systemctl", ["is-active", "caddy"], CommandTimeout, cancellationToken)).Succeeded)
                return;
            await RunAsync("Caddy didn't restart, which it needs to read the new account's files.", "systemctl", ["restart", "caddy"], cancellationToken);
        }

        async Task<bool> ExistsAsync(string database, string name, CancellationToken cancellationToken) =>
            (await commands.RunAsync("getent", [database, name], CommandTimeout, cancellationToken)).Succeeded;

        async Task RunAsync(string failure, string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            CommandResult result;
            try
            {
                result = await commands.RunAsync(program, arguments, CommandTimeout, cancellationToken);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                throw new SiteAccountException(failure, ex.Message);
            }
            if (!result.Succeeded)
                throw new SiteAccountException(failure, FileWebServer.CommandOutput(result));
        }

        async Task<bool> TryAsync(string program, IReadOnlyList<string> arguments)
        {
            try
            {
                var result = await commands.RunAsync(program, arguments, CommandTimeout);
                if (!result.Succeeded)
                    logger.LogWarning("{Program} {Arguments} failed while undoing an account: {Output}", program, string.Join(' ', arguments), FileWebServer.CommandOutput(result));
                return result.Succeeded;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
            {
                logger.LogWarning(ex, "{Program} failed while undoing an account", program);
                return false;
            }
        }
    }
}
