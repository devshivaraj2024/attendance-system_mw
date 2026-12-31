#!/usr/bin/env bash
#
# Builds attendance-agent_<version>_all.deb.
#
# Run on any Linux box with dpkg-deb (i.e. any Debian/Ubuntu). The package is
# Architecture: all -- pure Python, nothing to compile -- so one build serves
# every Ubuntu workstation regardless of arch.
#
#   ./build-deb.sh                # builds version from debian/control
#   ./build-deb.sh 1.2.0          # overrides the version
#
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$HERE"

VERSION="${1:-$(grep -oP '^Version:\s*\K.*' debian/control)}"
PKG="attendance-agent"
BUILD="$HERE/build/${PKG}_${VERSION}_all"
OUT="$HERE/dist"

command -v dpkg-deb >/dev/null 2>&1 || {
    echo "ERROR: dpkg-deb not found. Run this on a Debian/Ubuntu machine (or in WSL)." >&2
    exit 1
}

echo "==> Building ${PKG} ${VERSION}"

rm -rf "$BUILD"
mkdir -p "$OUT"

# --- Lay out the filesystem the package will install -------------------------

mkdir -p "$BUILD/DEBIAN"
mkdir -p "$BUILD/usr/lib/${PKG}/attendance_agent"
mkdir -p "$BUILD/usr/bin"
mkdir -p "$BUILD/lib/systemd/system"
mkdir -p "$BUILD/etc/attendance-agent"
mkdir -p "$BUILD/usr/share/doc/${PKG}"

# Python package. /usr/lib rather than dist-packages: this is a private
# application module, not a library for other software to import.
cp attendance_agent/*.py "$BUILD/usr/lib/${PKG}/attendance_agent/"

# --- Launcher ---------------------------------------------------------------

cat > "$BUILD/usr/bin/attendance-agent" <<'LAUNCHER'
#!/usr/bin/python3
"""Launcher for the attendance agent."""
import sys

# The agent ships as a private module tree, so put it on the path explicitly
# rather than installing into dist-packages where it could collide with, or be
# clobbered by, unrelated system packages.
sys.path.insert(0, "/usr/lib/attendance-agent")

from attendance_agent.main import main

if __name__ == "__main__":
    sys.exit(main())
LAUNCHER
chmod 755 "$BUILD/usr/bin/attendance-agent"

# --- Packaging metadata -----------------------------------------------------

sed "s/^Version:.*/Version: ${VERSION}/" debian/control > "$BUILD/DEBIAN/control"

cp debian/postinst "$BUILD/DEBIAN/postinst"
cp debian/prerm    "$BUILD/DEBIAN/prerm"
cp debian/postrm   "$BUILD/DEBIAN/postrm"
chmod 755 "$BUILD/DEBIAN/postinst" "$BUILD/DEBIAN/prerm" "$BUILD/DEBIAN/postrm"

# conffiles keeps dpkg from overwriting a live config on upgrade. Only the
# example is listed: config.json is created by postinst and is not shipped in
# the package, so dpkg must not own it.
cat > "$BUILD/DEBIAN/conffiles" <<'CONFFILES'
/etc/attendance-agent/config.json.example
CONFFILES

cp debian/attendance-agent.service "$BUILD/lib/systemd/system/"
cp debian/config.json.example "$BUILD/etc/attendance-agent/"

# Docs live next to this script (the script cd'd to $HERE above), in both the
# repo and the packaged source tarball. Reference them directly rather than by a
# repo-relative path that only resolves in one of those layouts.
cp "$HERE/AD-JOIN.md" "$BUILD/usr/share/doc/${PKG}/" 2>/dev/null || true
cp "$HERE/README.md"  "$BUILD/usr/share/doc/${PKG}/" 2>/dev/null || true

# --- Permissions ------------------------------------------------------------

find "$BUILD/usr/lib/${PKG}" -type f -name '*.py' -exec chmod 644 {} \;
chmod 644 "$BUILD/lib/systemd/system/attendance-agent.service"
chmod 640 "$BUILD/etc/attendance-agent/config.json.example"
chmod 755 "$BUILD/usr/bin/attendance-agent"

# dpkg-deb warns loudly about world-writable or oddly-owned files; normalise.
find "$BUILD" -type d -exec chmod 755 {} \;
chmod 750 "$BUILD/etc/attendance-agent"

# --- Build ------------------------------------------------------------------

# --root-owner-group avoids needing fakeroot: without it the package would carry
# the building user's uid and install files owned by a random account.
dpkg-deb --build --root-owner-group "$BUILD" "$OUT/${PKG}_${VERSION}_all.deb"

DEB="$OUT/${PKG}_${VERSION}_all.deb"

echo ""
echo "==> Built $DEB"
dpkg-deb --info "$DEB" | sed 's/^/    /'
echo ""
echo "    Contents:"
dpkg-deb --contents "$DEB" | awk '{print "    " $6, $7, $8}'
echo ""
echo "Install:"
echo "  sudo apt install ./$(basename "$DEB")"
echo "  sudo nano /etc/attendance-agent/config.json    # set ApiBaseUrl + InstallKey"
echo "  sudo systemctl restart attendance-agent"
echo "  sudo systemctl status attendance-agent"
echo "  journalctl -u attendance-agent -f"
