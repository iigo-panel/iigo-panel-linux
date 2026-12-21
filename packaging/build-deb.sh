#!/bin/bash
# Builds the .deb from a self-contained publish folder.
#
#   bash packaging/build-deb.sh <publish folder> <version> <amd64|arm64> [output folder]
#
# For example, after
#   dotnet publish IIGO.Linux -c Release -r linux-x64 --self-contained -o publish/amd64
# run
#   bash packaging/build-deb.sh publish/amd64 0.1.0 amd64 dist
#
# Needs dpkg-deb, so run it on Debian or Ubuntu (or in WSL). MAINTAINER overrides the Maintainer field.
set -euo pipefail

if [ $# -lt 3 ]; then
    sed -n '2,12p' "$0" | sed 's/^# \{0,1\}//'
    exit 2
fi

publish=$1 version=$2 arch=$3 out=${4:-.}
here=$(cd "$(dirname "$0")" && pwd)
maintainer=${MAINTAINER:-IIGO Panel <security@iigo.dev>}

# Debian versions: digits first, then letters, digits and . + ~ (~ sorts before the release, as in 0.2.0~ci.15)
if ! [[ $version =~ ^[0-9][A-Za-z0-9.+~]*$ ]]; then
    echo "'$version' isn't a Debian version, such as 0.1.0 or 0.2.0~ci.15." >&2
    exit 2
fi
case $arch in amd64|arm64) ;; *) echo "The architecture is amd64 or arm64, not '$arch'." >&2; exit 2 ;; esac
if [ ! -x "$publish/IIGO.Linux" ] && [ ! -f "$publish/IIGO.Linux" ]; then
    echo "$publish doesn't hold a published panel (no IIGO.Linux in it)." >&2
    exit 2
fi

root=$(mktemp -d)
trap 'rm -rf "$root"' EXIT

install -d "$root/opt/iigo-panel" "$root/usr/bin" "$root/usr/lib/systemd/system" "$root/usr/share/doc/iigo-panel" "$root/DEBIAN"
cp -a "$publish/." "$root/opt/iigo-panel/"
# Not used on a server: debug symbols, development settings and IIS's web.config
find "$root/opt/iigo-panel" \( -name '*.pdb' -o -name 'appsettings.Development.json' -o -name 'web.config' \) -delete

# The publish folder may come from Windows or a CI cache with any modes; set them here
find "$root" -type d -exec chmod 0755 {} +
find "$root/opt" -type f -exec chmod 0644 {} +
chmod 0755 "$root/opt/iigo-panel/IIGO.Linux"
if [ -f "$root/opt/iigo-panel/createdump" ]; then chmod 0755 "$root/opt/iigo-panel/createdump"; fi

install -m 0755 "$here/iigo-panel" "$root/usr/bin/iigo-panel"
install -m 0644 "$here/iigo-panel.service" "$root/usr/lib/systemd/system/iigo-panel.service"
install -m 0644 "$here/../LICENSE" "$root/usr/share/doc/iigo-panel/copyright"

size=$(du -sk --exclude=DEBIAN "$root" | cut -f1)
# .NET loads whichever ICU the system has, and each Debian and Ubuntu release names the package after its version
# (libicu70 on Ubuntu 22.04, libicu78 on 26.04). Any of them will do. The list runs a few versions past the newest
# release, since apt skips names it doesn't know; the install jobs in CI fail when a new release passes its end.
icu=$(for v in $(seq 84 -1 67); do printf 'libicu%s | ' "$v"; done)
icu=${icu% | }
sed -e "s/@VERSION@/$version/" -e "s/@ARCH@/$arch/" -e "s/@SIZE@/$size/" -e "s|@MAINTAINER@|$maintainer|" -e "s/@ICU@/$icu/" \
    "$here/deb/control" > "$root/DEBIAN/control"
for script in postinst prerm postrm; do
    install -m 0755 "$here/deb/$script" "$root/DEBIAN/$script"
done

mkdir -p "$out"
package="$out/iigo-panel_${version}_${arch}.deb"
dpkg-deb --root-owner-group -Zxz --build "$root" "$package" >/dev/null
echo "$package"
