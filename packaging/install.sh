#!/bin/bash
# Installs or upgrades IIGO Panel on Debian or Ubuntu.
#
#   curl -fsSL https://github.com/iigo-panel/iigo-panel-linux/releases/latest/download/install.sh | sudo bash
#
# Options (after "bash -s --" when piped):
#   --web-server nginx|caddy  also install a web server (and certbot with nginx)
#   --version <x.y.z>         a release other than the latest
#   --file <package.deb>      install this package instead of downloading one
#   --no-https                don't set up a self-signed certificate on a first install
#   --no-firewall             don't add a ufw rule for the panel's port
#
# On a first install it gives the panel a self-signed certificate, so you can sign in straight away, and opens
# its port in ufw if ufw is on. Upgrades keep the settings and the database.
set -euo pipefail

repo=iigo-panel/iigo-panel-linux
port=8443
web_server= version= file= https=1 firewall=1

usage() { sed -n '2,15p' "$0" 2>/dev/null | sed 's/^# \{0,1\}//'; exit "${1:-0}"; }
fail() { echo "install.sh: $*" >&2; exit 1; }

while [ $# -gt 0 ]; do
    case $1 in
        --web-server) web_server=${2:-}; shift 2 ;;
        --version) version=${2:-}; shift 2 ;;
        --file) file=${2:-}; shift 2 ;;
        --no-https) https=0; shift ;;
        --no-firewall) firewall=0; shift ;;
        -h|--help) usage 0 ;;
        *) echo "Unknown option $1" >&2; usage 2 ;;
    esac
done

[ "$(id -u)" -eq 0 ] || fail "run this as root, for example with sudo."
case $web_server in ''|nginx|caddy) ;; *) fail "--web-server is nginx or caddy, not '$web_server'." ;; esac
if [ -n "$version" ] && ! [[ $version =~ ^[0-9][A-Za-z0-9.+~-]*$ ]]; then fail "'$version' isn't a version, such as 0.2.0."; fi

# Debian, Ubuntu and their derivatives only for now; RHEL and its family come later
. /etc/os-release 2>/dev/null || fail "can't tell which Linux this is (no /etc/os-release)."
case " $ID ${ID_LIKE:-} " in
    *" debian "*|*" ubuntu "*) ;;
    *) fail "this installer is for Debian and Ubuntu; this is ${PRETTY_NAME:-$ID}." ;;
esac
command -v systemctl >/dev/null || fail "the panel runs as a systemd service, and systemd isn't here."
arch=$(dpkg --print-architecture)
case $arch in amd64|arm64) ;; *) fail "there's no package for $arch; amd64 and arm64 are supported." ;; esac

upgrade=0
if dpkg-query -W -f='${Status}' iigo-panel 2>/dev/null | grep -q "install ok installed"; then upgrade=1; fi

export DEBIAN_FRONTEND=noninteractive
apt-get update -q

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

if [ -n "$file" ]; then
    [ -f "$file" ] || fail "$file doesn't exist."
    package=$(cd "$(dirname "$file")" && pwd)/$(basename "$file")
else
    command -v curl >/dev/null || apt-get install -y -q curl
    if [ -n "$version" ]; then
        release="https://api.github.com/repos/$repo/releases/tags/v$version"
    else
        release="https://api.github.com/repos/$repo/releases/latest"
    fi
    # The release lists each file's address and, before it, its SHA-256
    asset=$(curl -fsSL "$release" | awk -v suffix="_$arch.deb" '
        /"name":/ { digest = "" }
        /"digest": *"sha256:/ { digest = $0; sub(/.*"sha256:/, "", digest); sub(/".*/, "", digest) }
        /"browser_download_url":/ {
            url = $0; sub(/.*"browser_download_url": *"/, "", url); sub(/".*/, "", url)
            if (substr(url, length(url) - length(suffix) + 1) == suffix) { print url, digest; exit }
        }') || true
    url=${asset%% *}
    digest=${asset#* }
    [ -n "$url" ] || fail "couldn't find a package for $arch in ${version:+release v$version of }$repo."
    [[ $digest =~ ^[0-9a-f]{64}$ ]] || fail "the release doesn't give a checksum for $(basename "$url"), so it can't be checked. Download it yourself and use --file."
    package="$work/$(basename "$url")"
    echo "Downloading $url"
    curl -fsSL -o "$package" "$url"
    # A package changed or cut short on the way is refused before apt runs anything in it as root
    echo "$digest  $package" | sha256sum --check --status \
        || fail "$(basename "$url") doesn't match the checksum the release gives for it. Nothing was installed."
fi

# apt installs the package's dependencies too, which dpkg -i wouldn't
apt-get install -y -q "$package"

case $web_server in
    nginx) apt-get install -y -q nginx certbot ;;
    caddy) apt-get install -y -q caddy ;;
esac
if ! command -v nginx >/dev/null && ! command -v caddy >/dev/null; then
    echo "Note: neither nginx nor Caddy is installed. The panel's Websites page needs one: run this again with --web-server nginx or --web-server caddy."
fi

if [ "$upgrade" -eq 1 ]; then
    echo
    echo "IIGO Panel is upgraded to $(dpkg-query -W -f='${Version}' iigo-panel)."
    iigo-panel config show || true
    exit 0
fi

if [ "$https" -eq 1 ]; then
    # Keeps an endpoint that's already set, as from an earlier install whose settings were kept
    iigo-panel config https --self-signed --name "$(hostname -f 2>/dev/null || hostname)" --if-missing
fi

if [ "$firewall" -eq 1 ] && command -v ufw >/dev/null && ufw status | grep -q "^Status: active"; then
    ufw allow "$port/tcp" comment "IIGO Panel"
fi

# The panel makes a random first password for admin when it first starts, and keeps it in a file only root can
# read, as a line "admin: <password>"
password_file=/var/lib/iigo-panel/initial-passwords.txt
password=
for _ in $(seq 30); do
    password=$(sed -n 's/^admin: //p' "$password_file" 2>/dev/null | tr -d '\r' | head -1)
    [ -n "$password" ] && break
    sleep 1
done
if [ -n "$password" ]; then
    sign_in="sign in as admin with this password: $password"
else
    sign_in="sign in as admin. Its first password is in $password_file once the panel has started: sudo cat $password_file"
fi

address=$(hostname -I 2>/dev/null | awk '{print $1}')
cat <<MSG

IIGO Panel is installed.
  Open https://${address:-<this server>}:$port and $sign_in
  The panel asks for a new password at once, and deletes the file after that.
  The certificate is self-signed, so the browser warns about it. Replace it with a real one:
    sudo iigo-panel config https --cert <fullchain.pem> --key <privkey.pem>
  Logs: journalctl -u iigo-panel
MSG
