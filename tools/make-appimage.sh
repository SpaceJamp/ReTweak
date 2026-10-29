#!/usr/bin/env bash
# Builds artifacts/appimage/ReTweak-x86_64.AppImage: one file with the window (Wayland) and the CLI.
#
#   tools/make-appimage.sh
#
#   ./ReTweak-x86_64.AppImage                  the window
#   ./ReTweak-x86_64.AppImage cli --fans       the CLI, as your user (monitoring)
#
# Never sudo the AppImage where it sits: anything running as you can replace a file you own, and sudo would run that as
# root. For fans and power, unpack it (--appimage-extract), copy squashfs-root/usr/bin to /opt/retweak as root, and run
# ReTweak.Cli from there, or the service in linux/retweak.service.
#
# Needs the .NET 10 SDK and appimagetool (https://github.com/AppImage/appimagetool/releases) on PATH, or in
# APPIMAGETOOL. With PUBLISHED=<folder> it packages builds already made there (app and CLI published together,
# linux-x64, self-contained) instead of running dotnet.
set -euo pipefail
repo="$(cd "$(dirname "$0")/.." && pwd)"
out="$repo/artifacts/appimage"
appdir="$out/ReTweak.AppDir"
tool="${APPIMAGETOOL:-appimagetool}"

rm -rf "$appdir"
mkdir -p "$appdir/usr/bin"
if [ -n "${PUBLISHED:-}" ]; then
    cp -a "$PUBLISHED/." "$appdir/usr/bin/"
else
    # Both into one folder: the .NET runtime files are the same, so they're stored once.
    for project in ReTweak.App ReTweak.Cli; do
        dotnet publish "$repo/src/$project" -c Release -r linux-x64 --self-contained -o "$appdir/usr/bin" -nologo
    done
fi
for exe in ReTweak ReTweak.Cli; do
    [ -x "$appdir/usr/bin/$exe" ] || { echo "No $exe in the build." >&2; exit 1; }
done

# "cli" as the first argument runs the CLI; anything else opens the window.
cat > "$appdir/AppRun" <<'EOF'
#!/bin/sh
here="$(dirname "$(readlink -f "$0")")"
if [ "$1" = cli ]; then shift; exec "$here/usr/bin/ReTweak.Cli" "$@"; fi
exec "$here/usr/bin/ReTweak" "$@"
EOF
chmod +x "$appdir/AppRun"

cat > "$appdir/retweak.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=ReTweak
Comment=GPU monitoring, connector safety and fan control
Exec=ReTweak
Icon=retweak
Categories=System;Monitor;
EOF
cp "$repo/docs/icon.png" "$appdir/retweak.png"

ARCH=x86_64 "$tool" "$appdir" "$out/ReTweak-x86_64.AppImage"
echo "Built $out/ReTweak-x86_64.AppImage"
