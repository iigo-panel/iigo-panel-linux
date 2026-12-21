#!/bin/bash
# Checks the golden files with the real tools: nginx -t, caddy validate, systemd-analyze verify and php-fpm -t.
# The goldens are what the panel writes, so a version of nginx or Caddy that rejects them would break real sites.
#
#   bash packaging/ci/validate-golden.sh [golden folder]
#
# Runs as root in a throwaway container or VM: it adds the test accounts the files name (shop, wordpress). Tools that
# aren't installed are skipped, unless REQUIRE lists them (for example REQUIRE="nginx caddy").
set -uo pipefail

golden=$(cd "${1:-$(dirname "$0")/../../IIGO.Linux.Tests/Golden}" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
failures=0

pass() { echo "  ok    $1"; }
fail() { echo "  FAIL  $1"; sed 's/^/        /' "$work/out"; failures=$((failures + 1)); }
check() { local name=$1; shift; if "$@" >"$work/out" 2>&1; then pass "$name"; else fail "$name"; fi; }
have() {
    if command -v "$1" >/dev/null; then return 0; fi
    if [[ " ${REQUIRE:-} " == *" $1 "* ]]; then echo "  FAIL  $1 is required but not installed"; failures=$((failures + 1)); else echo "  skip  $1 isn't installed"; fi
    return 1
}
version_at_least() { [ "$(printf '%s\n%s\n' "$2" "$1" | sort -V | head -1)" = "$2" ]; }

# Real paths in the goldens become files in $work: certificates, log and ACME folders, test addresses
mkdir -p "$work/certs" "$work/logs" "$work/acme" "$work/nginx" "$work/caddy" "$work/units" "$work/php" "$work/srv"
openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj /CN=test -keyout "$work/certs/key.pem" -out "$work/certs/cert.pem" 2>/dev/null
localize() {
    sed -E -e "s#/etc/(letsencrypt/live/[^/]+|ssl/[^/]+)/(fullchain|cert)\.pem#$work/certs/cert.pem#g" \
           -e "s#/etc/(letsencrypt/live/[^/]+|ssl/[^/]+)/(privkey|key)\.pem#$work/certs/key.pem#g" \
           -e "s#10\.0\.0\.5#127.0.0.1#g; s#2001:db8::10#::1#g" \
           -e "s#/var/log/(nginx|caddy)#$work/logs#g; s#/var/lib/iigo-panel/acme|/var/www/iigo-acme#$work/acme#g" "$1"
}

echo "== nginx"
if have nginx; then
    nginx_version=$(nginx -v 2>&1 | sed 's#.*nginx/\([0-9.]*\).*#\1#')
    echo "  nginx $nginx_version"
    # relative includes such as fastcgi_params resolve next to the config being tested
    cp /etc/nginx/fastcgi_params "$work/nginx/"
    for file in "$golden"/*.nginx*.conf; do
        name=$(basename "$file")
        if [[ $name == *nginx-1.25* ]] && ! version_at_least "$nginx_version" 1.25.1; then echo "  skip  $name (needs nginx 1.25.1 or later)"; continue; fi
        if [[ $name != *nginx-1.25* ]] && [[ $name == full.* ]] && version_at_least "$nginx_version" 1.25.1; then
            echo "  note  $name uses the http2 listen form, which nginx $nginx_version warns about"
        fi
        localize "$file" > "$work/nginx/site.conf"
        printf 'pid %s/nginx.pid;\nerror_log %s/logs/error.log;\nevents {}\nhttp {\n    include /etc/nginx/mime.types;\n    include %s/nginx/site.conf;\n}\n' "$work" "$work" "$work" > "$work/nginx/nginx.conf"
        check "$name" nginx -t -c "$work/nginx/nginx.conf"
    done
fi

echo "== Caddy"
if have caddy; then
    echo "  $(caddy version | cut -d' ' -f1)"
    for file in "$golden"/*.caddy; do
        localize "$file" > "$work/caddy/$(basename "$file")"
        check "$(basename "$file")" caddy validate --config "$work/caddy/$(basename "$file")" --adapter caddyfile
    done
    # The main Caddyfile imports the panel's folder, which is empty until the first site starts
    mkdir -p "$work/caddy-empty/iigo"
    printf ':8099 {\n\trespond ok\n}\nimport iigo/*.caddy\n' > "$work/caddy-empty/Caddyfile"
    check "empty import folder" caddy validate --config "$work/caddy-empty/Caddyfile" --adapter caddyfile
fi

echo "== systemd units"
if have systemd-analyze; then
    echo "  $(systemd-analyze --version | head -1)"
    id shop >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin shop
    # verify needs the programs and folders to exist; dotnet isn't installed, so a program that is stands in
    sed -e "s#^ExecStart=/usr/bin/dotnet#ExecStart=/bin/sleep 1 #" -e "s#^WorkingDirectory=.*#WorkingDirectory=$work/srv#" \
        -e "s#^EnvironmentFile=.*#EnvironmentFile=$work/units/backend.env#" "$golden/shop-api.service" > "$work/units/iigo-backend-shop-api.service"
    cp "$golden/shop-api.env" "$work/units/backend.env"
    check "shop-api.service" systemd-analyze verify "$work/units/iigo-backend-shop-api.service"
    sed -e "s#^WorkingDirectory=.*#WorkingDirectory=$work/srv#" -e "s#^EnvironmentFile=.*#EnvironmentFile=$work/units/task.env#" \
        "$golden/nightly-backup.service" > "$work/units/iigo-task-nightly-backup.service"
    cp "$golden/nightly-backup.timer" "$work/units/iigo-task-nightly-backup.timer"
    cp "$golden/nightly-backup.env" "$work/units/task.env"
    check "nightly-backup.service and .timer" systemd-analyze verify "$work/units/iigo-task-nightly-backup.service" "$work/units/iigo-task-nightly-backup.timer"
    # The forms the task schedules produce
    check "task calendars" systemd-analyze calendar 'Wed,Sun *-*-* 02:30:00' '*-*-* *:00/05:00' '*-*~01 23:00:00' '*-*-15 04:00:00' '*-*-* *:17:00'
fi

echo "== PHP-FPM"
fpm=$(compgen -c php-fpm | sort -V | tail -1)
if [ -n "$fpm" ] || have php-fpm; then
    echo "  $($fpm -v | head -1)"
    id wordpress >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin wordpress
    sed -e "s#/run/php/#$work/php/#" "$golden/wordpress.pool.conf" > "$work/php/pool.conf"
    printf '[global]\npid = %s/php/fpm.pid\nerror_log = %s/php/fpm.log\ninclude = %s/php/pool.conf\n' "$work" "$work" "$work" > "$work/php/php-fpm.conf"
    check "wordpress.pool.conf" "$fpm" -t -y "$work/php/php-fpm.conf"
fi

echo
if [ "$failures" -gt 0 ]; then echo "$failures check(s) failed."; exit 1; fi
echo "All checks passed."
