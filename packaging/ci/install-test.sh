#!/bin/bash
# Installs the package, starts the panel with a self-signed certificate, checks that it answers, then upgrades,
# removes and purges it, checking what each step leaves behind.
#
#   sudo bash packaging/ci/install-test.sh <iigo-panel_*.deb>
#
# Under systemd (a VM or the GitHub runner) the service runs the panel. In a container without systemd the script
# starts it itself. Only for throwaway machines: it purges the package at the end.
set -euo pipefail

deb=$(readlink -f "$1")
export DEBIAN_FRONTEND=noninteractive
log=$(mktemp)
pid=

step() { echo; echo "== $*"; }
die() {
    echo "FAIL: $*"
    if [ -n "$pid" ]; then cat "$log"; elif [ -d /run/systemd/system ]; then journalctl -u iigo-panel -n 50 --no-pager || true; fi
    exit 1
}
mode() { stat -c %a "$1"; }
answers() {
    for _ in $(seq 60); do
        if curl -skf -o "$log.page" https://localhost:8443/Account/Login; then return 0; fi
        if [ -n "$pid" ] && ! kill -0 "$pid" 2>/dev/null; then die "the panel stopped"; fi
        sleep 1
    done
    die "the panel didn't answer on https://localhost:8443"
}
systemd=0
if [ -d /run/systemd/system ]; then systemd=1; fi

step "Install $(basename "$deb") (systemd: $systemd)"
apt-get update -q
# curl only if it's missing, so the test doesn't upgrade what's already there
if ! command -v curl >/dev/null; then apt-get install -y -q curl; fi
apt-get install -y -q "$deb"

step "Files"
[ -x /opt/iigo-panel/IIGO.Linux ] || die "no /opt/iigo-panel/IIGO.Linux"
[ -x /usr/bin/iigo-panel ] || die "no /usr/bin/iigo-panel"
[ -f /usr/lib/systemd/system/iigo-panel.service ] || die "no unit file"
[ "$(mode /var/lib/iigo-panel)" = 700 ] || die "/var/lib/iigo-panel is $(mode /var/lib/iigo-panel), not 700"
[ ! -e /opt/iigo-panel/appsettings.Development.json ] || die "development settings were packaged"
iigo-panel config show
if [ $systemd -eq 1 ]; then
    systemctl is-enabled iigo-panel || die "the service isn't enabled"
    systemctl is-active iigo-panel || die "the service didn't start"
    # apt switches to its own account to download, so what the panel runs needs CAP_SETUID (bit 7)
    caps=$(awk '/^CapEff:/ { print $2 }' "/proc/$(systemctl show iigo-panel -p MainPID --value)/status")
    (( 0x$caps & 0x80 )) || die "the service runs without CAP_SETUID, so apt-get update fails in the panel"
fi

step "HTTPS"
if [ $systemd -eq 1 ]; then
    # Restarts the service and waits until the panel answers
    iigo-panel config https --self-signed --name panel.test
else
    iigo-panel config https --self-signed --name panel.test --no-restart
fi
[ "$(mode /etc/iigo-panel/certs/self-signed.key)" = 600 ] || die "the key is $(mode /etc/iigo-panel/certs/self-signed.key), not 600"
iigo-panel config https --self-signed --if-missing --no-restart | grep -q "already set" || die "--if-missing replaced the certificate"

step "Start"
if [ $systemd -eq 0 ]; then
    (cd /opt/iigo-panel && exec ./IIGO.Linux) >"$log" 2>&1 &
    pid=$!
fi
answers
grep -qi 'password' "$log.page" || die "the sign-in page has no password field"
[ -f /var/lib/iigo-panel/cpdata.db ] || die "no database in /var/lib/iigo-panel"
[ "$(mode /var/lib/iigo-panel/cpdata.db)" = 600 ] || echo "note: the database is $(mode /var/lib/iigo-panel/cpdata.db)"
if [ $systemd -eq 1 ]; then journalctl -u iigo-panel --no-pager > "$log"; fi
grep -q "Created the 'admin' user" "$log" || die "the log doesn't show the admin account being created"
password_file=/var/lib/iigo-panel/initial-passwords.txt
password=$(sed -n 's/^admin: //p' "$password_file" 2>/dev/null | tr -d '\r' | head -1)
[ -n "$password" ] || die "the admin account's first password wasn't written to $password_file"
[ "$(mode "$password_file")" = 600 ] || die "$password_file is $(mode "$password_file"), not 600"
if grep -qF -- "$password" "$log"; then die "the admin account's first password is in the log"; fi
if grep -q 'IIGOAdmin#10' "$log.page" "$log"; then die "the documented default password is mentioned"; fi
curl -sk -o /dev/null -w "  sign-in page: %{http_code}, %{ssl_verify_result} (self-signed)\n" https://localhost:8443/Account/Login

step "Upgrade (the same package again)"
if [ -n "$pid" ]; then kill "$pid"; wait "$pid" || true; pid=; fi
dpkg -i "$deb"
grep -q '"Https"' /etc/iigo-panel/appsettings.json || die "the upgrade lost the settings"
if [ $systemd -eq 1 ]; then systemctl is-active iigo-panel || die "the service isn't running after the upgrade"; answers; fi

step "Remove"
apt-get remove -y -q iigo-panel
[ ! -e /opt/iigo-panel/IIGO.Linux ] || die "the program is still there"
[ -f /var/lib/iigo-panel/cpdata.db ] || die "remove deleted the database"
[ -f /etc/iigo-panel/appsettings.json ] || die "remove deleted the settings"
if [ $systemd -eq 1 ] && systemctl is-active -q iigo-panel; then die "the service still runs"; fi

step "Purge"
apt-get purge -y -q iigo-panel
[ ! -e /var/lib/iigo-panel ] || die "purge left /var/lib/iigo-panel"
[ ! -e /etc/iigo-panel ] || die "purge left /etc/iigo-panel"

echo
echo "All install checks passed."
