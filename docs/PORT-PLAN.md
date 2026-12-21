# IIGO Panel for Linux: port plan

Status: Phases 1 to 5 are built, and Phase 6 is built but its CI has not run yet. None of it is committed in this repo. Each phase has status notes below it.

## Goal

Bring IIGO's features to Linux servers running nginx or Caddy. Keep one plugin API, so a plugin such as IIGO.Pro (single sign-on) is built once and runs on both editions.

## Decisions

| Topic | Decision |
| --- | --- |
| Code sharing | A shared `IIGO.Core` project lives in the `iigo-panel` repo. This repo pulls `iigo-panel` in as a git submodule, the same way `iigo-panel-pro` does. |
| Plugin API | Plugin-facing types move to `IIGO.Core` (net10.0). The Windows `IIGO.exe` keeps `[TypeForwardedTo]` entries, so today's Pro build still loads on Windows. Pro is rebuilt once against `IIGO.Core`; that binary then runs on both editions. |
| App Pools | Replaced by **site backends**: a systemd unit (dotnet, node, python and so on) or a PHP-FPM pool that the panel manages. |
| Distros | Debian and Ubuntu LTS first. Rocky and Alma next, behind the same interfaces. |

## What the Windows edition looks like today

- `IIGO/` is one Blazor Server app targeting `net10.0-windows8.0`. It holds everything: pages, API, identity, data, services.
- About 50 of its files call Windows APIs directly: `Microsoft.Web.Administration` (IIS), `WindowsFirewallHelper`, `TaskScheduler`, `WUApiLib` (COM), `System.Management` (WMI), `PerformanceCounter`, `ServiceController`, `EventLog`, DPAPI and `X509Store`.
- The rest has no Windows ties: sign-in and 2FA, users, roles and permissions, settings, API keys and scopes, audit log, notification services, trusted proxies, the plugin loader, the layout and the shared components.
- Plugins reference `IIGO.csproj` and bind to `IIGO.dll` at run time. IIGO.Pro uses: `IIgoPlugin`, `PluginContext`, `NavMenuItem`, `IExternalLoginHandler`, `ExternalLoginResolution`, `ExternalLogins`, `IFormActionSourceProvider`, `ApplicationUser`, `ConfigurationService`, `SecretProtector`, `IIGO.Models`, and the `SectionCard`, `PageHeader` and `StatusBadge` components. None of these need Windows.

## Target layout

```
iigo-panel/                      (existing repo)
  IIGO.Core/                     NEW  net10.0 Razor class library. Shared code and the plugin API.
  IIGO/                          Windows host. IIS, firewall, tasks, updates. Type forwarders to IIGO.Core.
  IIGO.Config/, IIGO.Installer/, Microsoft.Web.Administration/   unchanged

iigo-panel-linux/                (this repo)
  iigo-panel/                    submodule
  IIGO.Linux/                    Linux host. Assembly name IIGO.Linux, net10.0.
  IIGO.Linux.Tests/              Config generation and parser tests (golden files).
  packaging/                     systemd unit, .deb, later .rpm, install script.
  docs/
```

### What goes in IIGO.Core

- **Plugin API:** `IIgoPlugin`, `PluginContext`, `NavMenuItem`, `NavSections`, `PluginLoader`, `PluginRegistry`.
- **Authentication:** `IExternalLoginHandler`, `ExternalLogins`, `IFormActionSourceProvider`, all `Components/Account` pages and middleware.
- **Data:** `ApplicationDbContext`, `ApplicationUser`, the entities and the migrations. Both editions keep one schema. Windows-only tables (`WindowsUpdate`, `AppPoolMonitoring`) stay empty on Linux. That costs nothing and keeps one migration history.
- **Services:** `ConfigurationService`, `SecretProtector`, `AuditLogService`, `ApiKeyService`, `ApiScopes`, `RolePermissionService`, `UserManagementService`, `MonitorServiceBase`, `MonitorHistoryService`, every `IMessengerService`, the trusted proxy code.
- **Pages:** Users, Roles, Role Permissions, API Keys, Audit Log, Settings, Plugins, and the account pages.
- **UI:** layout, nav shell, shared components, `wwwroot`.
- **Startup:** an `AddIigoCore()` / `UseIigoCore()` pair that holds the shared part of today's `Program.cs` (identity, rate limits, CSP, authorization policies, plugins). Each host calls it and adds its own services.
- **Platform contracts:** small interfaces that core pages need from the host: `IPlatformInfo` (edition name, OS, sections to show), `ISiteDirectory` (site names and HTTPS bindings, for the dashboard and the HTTPS monitor), `ICertificateSource` (find a site's certificate), and `IFeatureProvider` (the edition's permission list).

Edition pages (websites, firewall, services and so on) stay in each host. Their models differ too much to share one page. The API keeps the same routes and shapes where the concept matches, so API clients work against both.

### Features and API scopes

- Core features: `ViewSettings`, `ViewRoles`, `ViewApiKeys`, `ViewSystemStatus`.
- Features both editions have: `ViewWebsites`, `EditWebsites`, `CreateWebsites`, firewall, scheduled tasks, services.
- Windows only: `ViewAppPools`, `EditAppPools`, `CreateAppPools`.
- Linux only: `ViewBackends`, `EditBackends`, `CreateBackends`.
- The constants stay in `IIGO.Services.Feature` so plugins compile on both. `Feature.All` becomes the list the host registers.
- API scopes follow the same rule: `apppools` on Windows, `backends` on Linux, the rest shared.

## Linux edition design

### Hosting

| Windows | Linux |
| --- | --- |
| Windows service, LocalSystem | systemd unit `iigo-panel.service`, runs as root (the LocalSystem equivalent), with systemd hardening where it doesn't block the work |
| Event log `IIGO` | journald (`Microsoft.Extensions.Hosting.Systemd`) |
| DPAPI-protected keys | Keys in `/var/lib/iigo-panel/keys`, mode 0700, owned by root. Optional certificate protection. |
| Install folder `C:\Program Files\IIGO Panel` | Binaries in `/opt/iigo-panel`, settings in `/etc/iigo-panel/appsettings.json`, data in `/var/lib/iigo-panel` |
| `IIGO.Config.exe` (WinForms) | `iigo-panel config` command: set the HTTPS endpoint and PEM files, restart, check health |
| Kestrel cert from the machine store | Kestrel cert from PEM files, or the panel sits behind the nginx/Caddy it manages |
| MSI | `.deb` first, `.rpm` second, plus a one-line install script |

### Web servers: one interface, two drivers

`IWebServer` covers sites, bindings, document roots, reverse proxy rules, TLS and IP rules. Drivers: `NginxWebServer` and `CaddyWebServer`. The panel detects which is installed. A server runs one of them at a time.

**The database is the source of truth.** The panel stores each managed site in SQLite and writes the config file from it. It does not parse hand-written nginx or Caddy files back into its model. That is fragile and the formats are too open. Sites the panel did not create show as read-only "unmanaged" entries, with an option to adopt one later.

Each write follows the same steps:

1. Render the site's file from a template.
2. Write it to a temporary file and validate: `nginx -t` or `caddy validate`.
3. Swap it in, then reload: `systemctl reload nginx` or `caddy reload`.
4. If validation or reload fails, put the previous file back and show the error.

File locations:

| | nginx (Debian) | nginx (RHEL) | Caddy |
| --- | --- | --- | --- |
| Site file | `/etc/nginx/sites-available/iigo-<id>.conf` | `/etc/nginx/conf.d/iigo-<id>.conf` | `/etc/caddy/iigo/iigo-<id>.caddy` |
| Enable | symlink in `sites-enabled` | file present only while the site is started | file present only while started, loaded by `import iigo/*.caddy` in the main Caddyfile (added once, when an admin clicks Set up Caddy) |

How IIS ideas map:

| IIS | nginx | Caddy |
| --- | --- | --- |
| Site | `server { }` block | site block |
| Binding host + port | `server_name` + `listen` | site address |
| HTTPS binding + cert | `listen 443 ssl` + `ssl_certificate` | automatic HTTPS, or `tls <cert> <key>` |
| Physical path | `root` | `root` + `file_server` |
| Application / virtual directory | `location /alias { alias ...; }` or a proxy | `handle_path /alias*` |
| App pool | site backend (see below) | site backend |
| Start / stop site | enable / disable the file. Optional maintenance page (503). | same |
| IP security rules | `allow` / `deny` | `@blocked remote_ip ...` + `abort` |
| HSTS | `add_header Strict-Transport-Security` | `header Strict-Transport-Security` |
| Limits | `client_max_body_size`, timeouts | `request_body max_size`, timeouts |
| Failed request tracing | no match. Per-site access and error logs instead. | per-site `log` |

### Certificates

- **Caddy:** automatic HTTPS by default. The panel only reads certificate status from Caddy's storage for the HTTPS monitor.
- **nginx:** the panel runs certbot with the webroot method (`certbot certonly --webroot --cert-name iigo-<id>`) and streams its output, as the Windows edition does for its ACME client. Certificates stay where certbot keeps them, in `/etc/letsencrypt/live/iigo-<id>/`. certbot's own timer renews them, and a deploy hook reloads nginx. The webroot is `/var/www/iigo-acme`, which nginx can read.
- The HTTPS monitor moves to core and gets certificates through `ICertificateSource`. Windows reads `X509Store`. Linux reads the PEM files or Caddy's storage.

### Site backends (replaces App Pools)

A backend is the process that serves a site's dynamic content. Kinds:

- **systemd app:** the panel writes `iigo-backend-<name>.service` with the command, working directory, user, environment and port. The site proxies to `127.0.0.1:<port>` or a Unix socket.
- **PHP-FPM pool:** the panel writes `/etc/php/<ver>/fpm/pool.d/iigo-<name>.conf` with its own user and socket. This is the closest match to an app pool: per-site identity and process limits, and reload works like recycle.
- **External:** an address the admin runs. Monitored only.

Start, stop, restart and recycle map to `systemctl` or a PHP-FPM reload. Each backend can run as its own system user, like an app pool identity. The App Pool monitor becomes a **backend monitor**. It watches unit state through `systemctl show`, restarts on failure if asked, and sends notifications.

### System

| Feature | Windows | Linux |
| --- | --- | --- |
| Services | `ServiceController` + registry | `systemctl` (list-units, show, start, restart). D-Bus later if needed. |
| Scheduled tasks | Task Scheduler | systemd timers written by the panel (`iigo-task-<name>.timer` + `.service`). Existing cron entries listed read-only. |
| Firewall | Windows Firewall | `ufw` on Debian/Ubuntu, `firewalld` on RHEL. One `IFirewall`, picked by what is installed. |
| Updates | WUApiLib | `apt` (list upgradable, upgrade), `dnf` later. `unattended-upgrades` status shown. |
| Status / metrics | PerformanceCounter, WMI | `/proc/stat`, `/proc/meminfo`, `/proc/net/dev`, `statvfs` |
| Processes | WMI command line | `/proc/<pid>/cmdline`, `status`, owner uid |
| Reboot / shutdown | Win32 API | `systemctl reboot` / `poweroff` |
| Whois, domain status | shared | shared (already portable) |

Every shell call goes through one `ICommandRunner`. It takes arguments as a list, never a joined string, with timeouts, and output is captured for the audit log. Tests swap it for a fake.

## Phases

Each phase ends in a working build.

**Phase 1. Extract IIGO.Core (iigo-panel repo).** Create `IIGO.Core`. Move the portable code and the plugin API. Add the platform contracts and `AddIigoCore()`. Add type forwarders to `IIGO`. The Windows edition must behave exactly as before. Check: the Windows build runs, today's IIGO.Pro build loads and SSO sign-in works, and a Pro build against `IIGO.Core` also works. Release as a Windows minor version.

> Status (2026-12-18, branch `iigo-core` in iigo-panel, not committed): done. The host plugs in through `IigoHostOptions` (features, API areas, sidebar links, Settings sections, default settings, data protection) and `IApiExceptionMapper`. `ISiteDirectory` and `ICertificateSource` are deferred to Phase 4, together with the HTTPS monitor, which stays in the Windows host for now. The SSO round trip is untested: the dev license lacks the Pro entitlement.

**Phase 2. Linux host skeleton (this repo).** Submodule, `IIGO.Linux` project, systemd hosting, journald, key storage, PEM Kestrel config, the `config` command. Core pages run: sign-in, users, roles, settings, API keys, audit log, plugins. Load IIGO.Pro and test SSO on Linux. This phase proves the plugin goal early.

> Status (2026-12-18, not committed): done except the submodule and the SSO round trip. Tested on Ubuntu 24.04 (WSL) as a systemd user service: notify start-up, journald, owner-only data folder, keys that survive a restart, PEM HTTPS through `iigo-panel config`, and every core page. The Pro build made against IIGO.Core loads unchanged and its pages work.
> - The `iigo-core` branch is merged upstream (iigo-panel PR 436), and the `iigo-panel` submodule points at it. The build uses the submodule, or `../iigo-panel` when the submodule is missing (see `Directory.Build.props`).
> - SSO is untested: the dev license lacks the Pro entitlement.
> - Pro needs two Linux fixes: a server ID without the registry (`/etc/machine-id`), and a license path outside the program folder. IIGO.Core should give plugins the data folder for the second.
> - IIGO.Core changes made for this phase: empty sidebar sections are hidden; `Constants.IIGOVersion` is the IIGO.Core version (for plugin checks) and the footer shows the new `Constants.EditionVersion`.
> - Not done: the .deb package (Phase 6) and running as a real system service with root.

**Phase 3. Web server drivers.** `IWebServer`, the nginx driver, then the Caddy driver. Sites, bindings, paths, aliases, IP rules, HSTS, limits. Golden-file tests for the generated configs. The `websites` API matches the Windows routes where they apply.

> Status (2026-12-18, not committed): done. Sites live in the `LinuxSite` table, with their own migrations history (`__LinuxMigrationsHistory`) in the shared database. Pages: Websites, Add Website and the site page (general, bindings, folders and apps, IP restrictions, HTTPS and HSTS, limits, logging, and the generated file). The `websites` API keeps the Windows routes and request fields; App Pool fields are gone, and `upstream`, proxies, limits and logging are new. A web server's refusal is a 422 with its output.
> - Every value is checked twice: by `SiteValidator` with strict patterns, and again by the renderers before a value reaches a file. This keeps input from adding directives.
> - Tested by hand in WSL (Ubuntu 22.04, as root, no systemd) with nginx 1.18 and Caddy 2.11.9: create, the bindings, a folder location, an app location with the prefix removed, the redirect to https, HSTS, a block list, limits, start, stop, delete, the Caddy import set-up, rewriting all files, a refused change that is rolled back, the audit entries and the API. All 107 tests pass on Windows and on Linux. The golden files pass `nginx -t` and `caddy validate`.
> - Found and fixed in testing: a missing settings folder made the panel watch `/` for changes and crash on Linux (it now watches only `/etc/iigo-panel`, and only if it exists).
> - Not tested for real: reload through systemd (WSL had no systemd, so the `nginx -s reload` and `caddy reload` paths ran), nginx 1.25 or later (the `http2 on;` form is covered by a golden file only), the RHEL `conf.d` layout (unit tests only), and Caddy's automatic certificates (they need a public name).
> - Not done: the warning before overwriting a hand-edited file (see Risks), a maintenance page for stopped sites, adopting unmanaged sites, and a Websites card on the dashboard. The ACME webroot location is written for nginx, but nothing fills it until certbot arrives in Phase 4.

**Phase 4. Backends and certificates.** systemd and PHP-FPM backends, the backend monitor, certbot issuance for nginx, Caddy certificate status, the HTTPS monitor on Linux.

> Status (2026-12-19, not committed): built, and tested live in WSL with systemd 249, PHP-FPM 8.1 and certbot 1.21. Issuing from Let's Encrypt is still untested.
> - The HTTPS monitor, its page and its API (`api/monitors/https`) moved to IIGO.Core. They find bindings through `ISiteDirectory` and certificates through `ICertificateSource`. The Windows host supplies `IisSiteCertificates`; the App Pool monitor API stays in the host under the same route. Windows still builds and keeps its routes.
> - Backends live in the `LinuxBackend` table. Pages: Backends, Add Backend, the backend page (state, settings, log, the written files) and Backend Monitor. The `backends` API has the app pool verbs: start, stop, restart and recycle. It never returns environment variable values.
> - A program backend is written as `/etc/systemd/system/iigo-backend-<name>.service`. Its environment variables go in a separate file only root can read, because unit files are readable by every account. Each change runs `systemd-analyze verify` first, and the old files are put back if it fails. A program that saves but won't start is kept, and the page shows its journal.
> - A PHP-FPM backend is written as a pool, `/etc/php/<ver>/fpm/pool.d/iigo-<name>.conf`, listening on `/run/php/iigo-<name>.sock` for the web server's account. `php-fpm -t` checks it, and a reload recycles it. Sites get a third kind, PHP: a folder, plus the backend that runs its scripts.
> - The backend monitor starts stopped programs and PHP-FPM services and records systemd's own restarts. It records external backends that stop answering, and notifies on the same threshold rule as the App Pool monitor.
> - nginx sites can choose an automatic certificate. The https block is left out until certbot has the certificate, so nginx never points at a missing file. The site page shows each binding's certificate and, on nginx, a Request certificate button with live output. Caddy certificates are read from Caddy's storage.
> - Tested: 195 tests on Windows. nginx 1.18 and Caddy 2.11.9 accept the PHP site and both certificate states, `systemd-analyze verify` (systemd 249) accepts the unit, and `php-fpm8.1 -t` accepts the pool.
> - Tested live in the Ubuntu 22.04 WSL distro with systemd on:
>   - A program backend ran under systemd as its own account. Its process got an env value with quotes, `$` and backticks exactly as typed. The env file was 0600 with no BOM, and the memory limit was applied.
>   - Stop disables the unit, so the monitor leaves it alone. Start, Restart and Recycle work.
>   - A PHP-FPM pool ran a PHP site through nginx as the pool's account. Front-controller routes reached index.php, and a missing `.php` file returned 404. Deleting the pool is refused while a site uses it.
>   - The monitor started a program stopped outside the panel, and started php8.1-fpm after it was stopped.
>   - The panel ran certbot with the expected arguments, against a dead local ACME address so nothing reached Let's Encrypt. It showed the failure. nginx served the challenge folder.
>   - With a certificate placed in `/etc/letsencrypt/live/iigo-<id>/`, a rewrite added the https block, and nginx served the site with it.
> - Fixed after the live tests: a restart was missed after the monitor itself started a backend, because systemd sets its restart count back to 0 on a start. A backend added after the monitor's first check also had its early restarts missed. And certbot's output ran together on one line.
> - Not tested: issuing and renewing from Let's Encrypt (needs a public name), the `backends` API over HTTP, and the SSO round trip.

**Phase 5. System pages.** Services, timers, firewall (ufw), updates (apt), status, processes, reboot.

> Status (2026-12-21, not committed): built, and tested live in WSL (Ubuntu 22.04, systemd 249, ufw inactive). Turning the firewall on, installing updates and rebooting were not run.
> - Pages under System: Status, Processes, Services, Scheduled Tasks, Firewall and Check updates (admins only). The APIs keep the Windows routes: `api/services`, `api/tasks`, `api/firewall/rules` and `api/updates`.
> - **Status and Processes** read `/proc` and `statvfs`. A disk mounted in several places (bind mounts) is listed once.
> - **Services** list systemd services with state, start mode, account, memory and log. Start and restart are refused for the panel itself and for units the panel manages as backends or tasks.
> - **Scheduled tasks** live in the `LinuxTask` table and are written as `iigo-task-<name>.service` (oneshot) and `.timer`. Schedules: every few minutes, hourly, daily, weekly, monthly (including the last day) and a custom `OnCalendar`. The form shows the next five runs from `systemd-analyze calendar`. Each save is checked with `systemd-analyze verify`, and the old files return if it fails. Environment variables go in a root-only file, as for backends. Other timers and cron entries (`/etc/crontab`, `/etc/cron.d`, user crontabs, the `cron.daily`-style folders) are listed read-only.
> - **Firewall** drives ufw. Rules are added, changed and deleted with their comment as the name. Turning ufw on is refused until a rule lets in SSH (ports from `sshd_config`) and the panel's own ports. The page offers to add those rules.
> - **Updates** run `apt-get update` and `apt list --upgradable`, and mark `-security` packages. A background check runs hourly and checks again when the lists are 7 days old. Installs upgrade only listed packages, with `--only-upgrade --no-remove` and the old config files kept. With systemd, the install runs as its own unit (`iigo-apt-upgrade.service`), so a panel restart during an upgrade doesn't kill it, and the page follows its output. The page shows `unattended-upgrades` status and `/var/run/reboot-required`, with a Restart server button (`systemctl reboot`, audited first).
> - Tested: 309 tests pass on Windows (3 are Linux-only) and on Linux. The task unit goldens pass `systemd-analyze verify` on 249.
> - Tested live: Status and Processes; Services list, details and a restart of `cron`; firewall access rules, then add, edit and delete of a rule while ufw was off; a task created as `www-data`, run, edited to fail (exit code shown), turned off and deleted; other timers and cron lists; the update list and a recheck; a backend's start time on 249.
> - Found and fixed in testing:
>   - systemd 249 rejects `systemctl show --timestamp=unix`. Services, tasks and backends now fall back to `--timestamp=utc`, then to no flag.
>   - One disk showed three times through bind mounts.
>   - ufw prints rules in a short form, so saving an unchanged rule deleted and re-added it. The list now shows each rule without its comment.
>   - A new timer counted systemd's first stamp as a run. Deleting a task left systemd's stamp file, so a new task with the same name could run at once.
>   - systemd prints `OnUnitActiveUSec`; the page shows the unit file's `OnUnitActiveSec`.
> - Not tested: turning ufw on and off, installing updates, Restart server, service stop and start-at-boot changes, the four APIs over HTTP, and RHEL (Phase 7).

**Phase 6. Packaging and CI.** `.deb`, install script, GitHub Actions on `ubuntu-latest`, an integration job in containers with nginx and Caddy.

> Status (2026-12-21): built and pushed. Run 1 failed: the solution pointed at `../iigo-panel` instead of the submodule, and the ICU list was missing Ubuntu 26.04's `libicu78`. Both are fixed, and every job's script passes locally in Docker; the workflow has not had a full green run yet.
> - `packaging/build-deb.sh` builds `iigo-panel_<version>_<arch>.deb` (amd64, arm64) from a self-contained publish: the program in `/opt/iigo-panel`, the launcher in `/usr/bin`, the unit in `/usr/lib/systemd/system`. Dependencies are the libraries .NET needs (ICU, OpenSSL, zlib), systemd and init-system-helpers. Each release names its ICU package after the version (`libicu70` on Ubuntu 22.04, `libicu78` on 26.04), so `build-deb.sh` lists `libicu67` to `libicu84` as alternatives. The first CI run failed on 26.04 because the list stopped at 76. tzdata is recommended. nginx or Caddy, certbot and ufw are only suggested, because apt installs recommended packages: a Caddy server would otherwise get nginx, holding port 80.
> - The maintainer scripts handle the service as debhelper's do, through `deb-systemd-helper` and `deb-systemd-invoke`. They honour `policy-rc.d`, so building an image doesn't start the panel, and they remember whether the admin disabled it. A first install enables and starts it; an upgrade restarts it only if it runs; remove masks it until it's installed again. Remove keeps the settings and database. Purge deletes them, but keeps `/etc/iigo-panel` when backends or tasks still have environment files there. Neither touches sites, units, firewall rules or certificates the panel set up.
> - `iigo-panel config https --self-signed [--name host] [--if-missing]` writes a P-256 certificate to `/etc/iigo-panel/certs`, with the key readable only by root. Without HTTPS, the panel listens only on `localhost:5000`.
> - `packaging/install.sh` (published with each release) checks for Debian or Ubuntu, downloads the release's package for the machine's architecture, and installs it with apt. On a first install it adds the self-signed certificate and, if ufw is on, a rule for port 8443. Options: `--web-server nginx|caddy`, `--version`, `--file`, `--no-https`, `--no-firewall`.
> - `.github/workflows/ci.yml` runs these jobs:
>   - `test`: build and tests.
>   - `configs`: the goldens checked by `packaging/ci/validate-golden.sh` with nginx, Caddy, `systemd-analyze` and PHP-FPM on Ubuntu 22.04, 24.04 and 26.04 and Debian 12 and 13. Ubuntu 24.04 gets Caddy from Caddy's own repository; Debian 13's nginx 1.26 checks the `http2 on` form.
>   - `package`: the .deb for both architectures. Tags give the version; other builds are `<csproj version>~ci.<run>`.
>   - `install`: `packaging/ci/install-test.sh` in the five containers, without systemd.
>   - `install-systemd`: the same test on the runner, with systemd. `ubuntu-latest` is Ubuntu 26.04 since late 2026, and it moves with each LTS.
>   - `release`: on a `v*` tag, a GitHub release with the packages and `install.sh`.
> - Tested:
>   - 314 tests pass on Windows, and on Linux as an ordinary user.
>   - The package builds in WSL. Its contents, modes and fields are right.
>   - The golden checks pass in the Ubuntu 22.04 distro (nginx 1.18, Caddy 2.11.9, systemd 249, PHP 8.1), and they fail as they should on broken files.
>   - The `configs` job's checks pass in Docker on all four images: nginx 1.18, 1.22, 1.24 and 1.26 (which accepts the `http2 on` form), Caddy 2.6.2 and 2.11.9, systemd 249, 252, 255 and 257, and PHP 8.1 to 8.4.
>   - `install-test.sh` passes in Docker on all five images without systemd, and on Ubuntu 26.04 with systemd. The 26.04 checks ran nginx 1.28.3, systemd 259 and PHP 8.5.
>   - In an Ubuntu 24.04 container running systemd: `install.sh --file ... --web-server nginx` installed nginx and certbot, set up the self-signed certificate, and the panel answered. The service handling was right with `policy-rc.d` blocking starts, and for upgrades while running, stopped and disabled, for remove then reinstall, and for purge.
>   - `install-test.sh` also passed earlier, with the first version of the scripts, in the Ubuntu 22.04 WSL distro with systemd.
> - Not tested:
>   - The workflow itself, which runs on the first push.
>   - The arm64 package on arm64.
>   - `install.sh` downloading a real release, which needs the repository to be public and to have a release. (`--file` skips only the download.)
> - Open: the Maintainer field defaults to `security@iigo.dev`, the only address in the repo; set `MAINTAINER` or change the default. The default admin password is the documented one, so a new install is open to whoever signs in first; see Risks.

**Phase 7. RHEL family.** dnf, firewalld, the `conf.d` nginx layout, SELinux contexts for written files (`restorecon`), `.rpm`.

## Risks and open questions

- **First sign-in.** A new install creates `admin` with the documented default password and asks for a new one at the first sign-in. Once HTTPS is on, whoever reaches the port first can take the panel. The install script says to sign in at once. Better: generate a random first password and print it (`iigo-panel config` could set it), or keep the panel on localhost until the admin has a password. This needs a change in IIGO.Core, and the Windows edition would benefit too.

- **Root.** Running as root matches LocalSystem, but the panel is internet-facing. Later option: a small privileged helper over a Unix socket, with the web app running unprivileged. Not in the first release.
- **Pro's IdentityModel pinning.** Pro pins its OpenID Connect package to the panel's ASP.NET Core version. Both editions must ship the same ASP.NET Core and IdentityModel versions, or one Pro build won't fit both. Keep the versions in one shared `Directory.Packages.props` in `iigo-panel`.
- **Plugin target framework.** Pro targets `net10.0-windows8.0` and references `Microsoft.Web.Administration`. It must move to `net10.0` and reference only `IIGO.Core`. Plugins that use `IISService` stay Windows-only, and the loader should report that clearly on Linux.
- **Hand-edited configs.** An admin may edit a panel-managed file by hand. The panel stores a hash of what it wrote and warns before overwriting a changed file.
- **Caddyfile import.** Adding one `import` line to the main Caddyfile is the only edit to a file the panel doesn't own. The panel only adds it when an admin clicks Set up Caddy, and puts the old file back if Caddy rejects the result.
- **Branding.** "IIGO" comes from IIS. Decide whether the Linux edition keeps the name.
