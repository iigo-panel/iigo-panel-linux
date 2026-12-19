# IIGO Panel for Linux

A web control panel for Linux servers. It is the Linux edition of IIGO Panel and runs on the same core, so sign-in, users, roles, settings, notifications, the audit log and plugins work the same on both editions.

Status: early. The shared pages, a server dashboard and websites on nginx or Caddy work. Site backends, certificates, services, the firewall and updates come next. See [docs/PORT-PLAN.md](docs/PORT-PLAN.md).

## Building

You need the .NET 10 SDK and the iigo-panel source, which holds IIGO.Core. The build looks for it in this order:

1. `-p:IIGOPanelDir=<path>` on the command line.
2. The `iigo-panel` submodule in this folder.
3. A sibling checkout at `../iigo-panel`.

```
dotnet build IIGO.Linux.slnx
dotnet test --project IIGO.Linux.Tests
dotnet publish IIGO.Linux -c Release -r linux-x64 --self-contained -o publish
```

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

The Backend Monitor starts backends that stop, records each start and restart, and notifies when one keeps stopping or an external one stops answering. The settings live under `Backends` in `/etc/iigo-panel/appsettings.json`; the defaults suit Debian and Ubuntu.

## Plugins

Plugins reference IIGO.Core and target net10.0, and the same build loads on both editions. List plugin folders under `Plugins:Paths` in `/etc/iigo-panel/appsettings.json`, then restart the service.

A plugin that uses Windows-only APIs needs a Linux fallback for them.
