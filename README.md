# IIGO Panel for Linux

A web control panel for Linux servers. It is the Linux edition of IIGO Panel and runs on the same core, so sign-in, users, roles, settings, notifications, the audit log and plugins work the same on both editions.

Status: early. Websites on nginx or Caddy, site backends, certificates, services, scheduled tasks, the firewall and package updates work on Debian and Ubuntu. RHEL and its family come next. See [docs/PORT-PLAN.md](docs/PORT-PLAN.md).

## Installing

On Debian 12 or later, or Ubuntu 22.04 or later, on amd64 or arm64:

```
curl -fsSL https://github.com/iigo-panel/iigo-panel-linux/releases/latest/download/install.sh | sudo bash
```

This installs the latest release with its dependencies. On a first install it also gives the panel a self-signed certificate and opens port 8443 if ufw is on. Then open `https://<server>:8443` and sign in as `admin` with the password the installer prints. The panel makes a random first password on each new install and keeps it in `/var/lib/iigo-panel/initial-passwords.txt`, which only root can read (`sudo cat` it if you missed it). The panel asks for a new password at once, and deletes the file after that.

A new install also makes administrators set up an authenticator app at first sign-in. Change that under Settings, Require two-factor authentication. Installs from before keep their setting.

The installer checks the package against the SHA-256 the release lists for it, and installs nothing if they differ. That catches a download that was changed or cut short. It doesn't prove who published the release: the script and the checksum both come from GitHub.

Options go after `bash -s --`, as in `... | sudo bash -s -- --web-server nginx`:

| Option | What it does |
| --- | --- |
| `--web-server nginx` or `caddy` | Also installs a web server (with certbot for nginx). |
| `--version 0.2.0` | Installs that release instead of the latest. |
| `--file iigo-panel_0.2.0_amd64.deb` | Installs a package you downloaded. |
| `--no-https` | Leaves HTTPS for you to set up. |
| `--no-firewall` | Doesn't add the ufw rule. |

Running it again upgrades the panel and keeps its settings and database. You can also install the package yourself with `sudo apt install ./iigo-panel_<version>_<arch>.deb`. Then set up HTTPS as below.

To uninstall, `sudo apt remove iigo-panel` removes the program and keeps the settings and database. `sudo apt purge iigo-panel` deletes those too. Neither touches what the panel set up: sites, backends, tasks, firewall rules and certificates keep working.

## Building

You need the .NET 10 SDK or later, and the iigo-panel source, which holds IIGO.Core. It comes as a submodule: clone with `git clone --recurse-submodules`, or run `git submodule update --init` in a clone you have.

The solution, `IIGO.Linux.slnx`, uses the submodule. A project build looks for IIGO.Core in this order:

1. `-p:IIGOPanelDir=<path>` on the command line.
2. The `iigo-panel` submodule in this folder.
3. A sibling checkout at `../iigo-panel`.

```
dotnet build IIGO.Linux.slnx
dotnet test --project IIGO.Linux.Tests
dotnet publish IIGO.Linux -c Release -r linux-x64 --self-contained -o publish
```

To build the package, run this on Debian or Ubuntu (or in WSL) after publishing:

```
bash packaging/build-deb.sh publish 0.1.0 amd64 dist
```

[CI](.github/workflows/ci.yml) builds and tests every push. It also checks the files the panel writes with real nginx, Caddy, systemd and PHP-FPM on Ubuntu 22.04, 24.04 and 26.04 and Debian 12 and 13, and installs, upgrades and purges the package on each. A `v*` tag publishes a release with the packages and `install.sh`.

To run it on a development machine, use the `https` launch profile. It keeps the database in `bin/.../Data`.

## Layout on a server

| Path | What it holds |
| --- | --- |
| `/opt/iigo-panel` | The program. Upgrades replace it. |
| `/etc/iigo-panel/appsettings.json` | This server's settings, such as the HTTPS endpoint. Upgrades never touch it. |
| `/var/lib/iigo-panel` | The database and the keys that protect stored secrets and sign-in cookies. Only root can read it. |
| `/usr/bin/iigo-panel` | A launcher, so `sudo iigo-panel config ...` works from anywhere. |

The panel runs as the `iigo-panel` systemd service ([packaging/iigo-panel.service](packaging/iigo-panel.service)). It runs as root, as the Windows edition runs as LocalSystem, because it manages web server configuration, services and the firewall. Its logs go to the journal:

```
journalctl -u iigo-panel
```

## HTTPS

Sign-in only works over HTTPS. Point the panel at a PEM certificate and key, such as Let's Encrypt's:

```
sudo iigo-panel config https --cert /etc/letsencrypt/live/panel.example.com/fullchain.pem --key /etc/letsencrypt/live/panel.example.com/privkey.pem
```

This checks that the certificate and key match, saves them to `/etc/iigo-panel/appsettings.json`, restarts the service and checks that the panel answers. The default address is `https://*:8443`; change it with `--url`. `sudo iigo-panel config show` shows the current settings.

Without a certificate yet, `sudo iigo-panel config https --self-signed` makes one for this server's name (or `--name`) in `/etc/iigo-panel/certs`. Browsers warn about it, so replace it with a real one once you have it.

The panel reads the certificate when it starts. After a renewal, restart it with `sudo iigo-panel config restart`, for example from a certbot deploy hook.

## Websites

The panel manages sites on nginx or Caddy, whichever is installed. If both are, set `WebServer:Kind` to `nginx` or `caddy` in `/etc/iigo-panel/appsettings.json`.

The panel keeps each site in its database and writes the site's file from it, so edits made to those files by hand are overwritten. Each change is checked by the web server (`nginx -t` or `caddy validate`) before it's used. If the check or the reload fails, the old file is put back and the panel shows the web server's message.

| Web server | Site files | Started sites |
| --- | --- | --- |
| nginx on Debian or Ubuntu | `/etc/nginx/sites-available/iigo-<id>.conf` | linked from `sites-enabled` |
| nginx elsewhere | `/etc/nginx/conf.d/iigo-<id>.conf` | the file exists only while the site is started |
| Caddy | `/etc/caddy/iigo/iigo-<id>.caddy` | the file exists only while the site is started |

Caddy needs one line, `import iigo/*.caddy`, in its main Caddyfile. The Websites page offers to add it. Sites the panel didn't create are listed but not changed.

A site serves files from a folder, an app at an address, or PHP. A PHP site needs a PHP-FPM backend.

### One system user per site

Add Website has a checkbox, on by default, that gives the site its own system user. For a user named `example`, the panel:

- creates `example` with no password and no shell
- creates `/home/example/www` for the site's files. `example` owns both folders, and their mode is 750.
- adds the web server's account (`www-data` for nginx, `caddy` for Caddy) to the group `example`, so it can read the files
- adds a PHP-FPM backend named `example` that runs as `example`, for a PHP site

Add Backend has the same checkbox, for .NET, Node and other programs. A program's service then runs as its own user.

If one site is compromised, its code can't read or change the files of the others. Two things to know:

- Don't run backends as `www-data` or `caddy` next to these sites. That account is in every site's group, so code that runs as it can read every site's files. This includes PHP-FPM's own `www` pool, if something uses it.
- Caddy restarts when a user is created, because a running process doesn't pick up new groups. nginx only reloads.
- On nginx, a symbolic link in a site's folder is only followed when its owner also owns what it points to (`disable_symlinks if_not_owner`). So one site can't link to another site's files and have nginx serve them. A link made by a different account than the files it points to, such as one root made to files `www-data` owns, stops working: change the link's owner with `chown -h`. The site's root folder itself may still be a link.
- Caddy has no such setting. On Caddy, a compromised site can still link to another site's files and read them through the web server. Use nginx where sites must be kept apart.

Deleting a site or backend keeps its user and files. The panel never changes users that already exist. To use one, clear the checkbox.

## Certificates

An https binding uses PEM files you name, or an automatic certificate.

- **Caddy** gets automatic certificates itself. The site page shows what Caddy holds, read from its storage (`/var/lib/caddy/.local/share/caddy`; set `WebServer:CaddyDataDirectory` if yours is elsewhere).
- **nginx** gets them from certbot (`sudo apt install certbot`). Add an http binding on port 80 for the same host, save, then click Request certificate on the site page. Until certbot has the certificate, the site's https block is left out. Certificates go in `/etc/letsencrypt/live/iigo-<id>/`, and certbot's timer renews them and reloads nginx.

Settings > Certificates holds the email address Let's Encrypt uses for expiry notices, and a switch for its staging service, for testing. The HTTPS Monitor checks every running site's certificates and notifies before they expire.

## Backends

Backends take the place of app pools. Each is one of:

- **Program:** a .NET, Node, Python or other app, run as the systemd service `iigo-backend-<name>`. It runs as the account you choose, with optional memory and CPU limits and a sandbox. Environment variables are kept in `/etc/iigo-panel/backends/`, readable only by root.
- **PHP-FPM pool:** written to `/etc/php/<ver>/fpm/pool.d/iigo-<name>.conf`, with its own account and process limits. It listens on `/run/php/iigo-<name>.sock`, which only the web server can open. Recycle reloads PHP-FPM, which replaces the pool's processes gracefully.
- **External:** an app something else runs. The panel only watches it.
- **Adopted service:** a systemd service that was already on the server. See below.

The Backend Monitor starts backends that stop, records each start and restart, and notifies when one keeps stopping or an external one stops answering. The settings live under `Backends` in `/etc/iigo-panel/appsettings.json`; the defaults suit Debian and Ubuntu.

### Adopt a service

If an app already has a systemd service, use **Backends > Adopt Service**. The panel then starts, stops, restarts and watches it, and shows its log and unit file. It never changes the unit file.

- **A template**, such as `umbraco@.service`: choose **Adopt an instance** and enter the instance name. For `shop`, the panel enables and starts `umbraco@shop.service`. Adopt each instance as its own backend.
- **Services that came with packages** are hidden until you tick the box to show them.
- **Keep it running** starts the service now and with the server. A service that's already running isn't restarted. The Backend Monitor starts it again if it stops, so stop it in the panel, not with `systemctl`.
- **Release** takes it out of the panel. The service stays as it is.

The panel won't adopt its own service, the web server, PHP-FPM, services that keep the server reachable such as `ssh`, systemd's own services, or services that run once and exit.

In the API, create a backend with the kind `Service` and set `unit` in its settings.

## What users who aren't administrators can do

The panel runs as root, so some permissions would hand over the server if they had no limits. These actions need the Administrator role, or a full-access API key:

- **Scheduled tasks.** Adding or changing a task. A task runs any command as any account. The Edit Scheduled Tasks permission covers running, stopping, enabling, disabling and deleting.
- **Backends.** Running a backend as an account the panel didn't make for a site, setting its group, or changing a backend that already runs as such an account. Also giving a backend an address on another machine: others use `localhost` or a loopback address.
- **Websites.** Putting a site's files, or a folder location, outside `/home`, `/srv` and `/var/www`. Also passing requests to an address that isn't a backend's. Add the app as a backend first.

Values an administrator set stay as they are when someone else changes the rest of a site or backend. To allow more folders, list them in `WebServer:SiteFolders` in `/etc/iigo-panel/appsettings.json`.

## Plugins

Plugins reference IIGO.Core and target net10.0, and the same build loads on both editions.

Each plugin has its own folder in `/opt/iigo-panel/Plugins`, named the same as its assembly, including upper and lower case: `/opt/iigo-panel/Plugins/IIGO.Pro/IIGO.Pro.dll`. Create `Plugins` if it isn't there, copy in the plugin's whole folder, then run `sudo systemctl restart iigo-panel`. The panel runs as root, so only root should be able to write to these folders.

To keep a plugin somewhere else, list its folder under `Plugins:Paths` in `/etc/iigo-panel/appsettings.json`:

```json
"Plugins": { "Paths": [ "/srv/iigo-plugins/IIGO.Pro" ] }
```

A plugin that uses Windows-only APIs needs a Linux fallback for them.
