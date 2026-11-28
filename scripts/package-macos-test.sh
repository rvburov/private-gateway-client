#!/usr/bin/env bash
# Тестовый установщик: пакет окна и служба одной версии. Не публикует выпуск или файлы сайта.
set -euo pipefail
version=${1:?версия тестовой сборки}
cd "$(dirname "$0")/.."
[ "$(uname -s)" = Darwin ] || { echo 'Нужна macOS' >&2; exit 1; }
case "$(uname -m)" in arm64) rid=osx-arm64 ;; *) rid=osx-x64 ;; esac
work=$(mktemp -d)
trap 'hdiutil detach "$work/mount" -quiet 2>/dev/null || true; rm -rf "$work"' EXIT
mkdir -p "$work/mount" "$work/root/Applications" "$work/scripts"
hdiutil attach -quiet -readonly -nobrowse -mountpoint "$work/mount" "artifacts/release/PrivateGateway-$version-$rid.dmg"
ditto "$work/mount/Private Gateway.app" "$work/root/Applications/Private Gateway.app"
cat > "$work/scripts/postinstall" <<'POSTINSTALL'
#!/bin/sh
set -eu
plist=/Library/LaunchDaemons/io.github.rvburov.private-gateway.plist
if [ -f "$plist" ]; then
  owner=$(/usr/libexec/PlistBuddy -c 'Print :ProgramArguments:4' "$plist")
else
  owner=$(/usr/bin/stat -f %u /dev/console)
fi
case "$owner" in ''|*[!0-9]*|0) echo 'Не удалось определить пользователя приложения' >&2; exit 1 ;; esac
'/Applications/Private Gateway.app/Contents/MacOS/PrivateGatewayService' --install --owner "$owner"
POSTINSTALL
chmod 755 "$work/scripts/postinstall"
pkgbuild --analyze --root "$work/root" "$work/components.plist"
python3 - "$work/components.plist" <<'PY'
import pathlib, plistlib, sys
path = pathlib.Path(sys.argv[1])
components = plistlib.loads(path.read_bytes())
for component in components:
    component.update(BundleIsRelocatable=False, BundleIsVersionChecked=False, BundleOverwriteAction="upgrade")
path.write_bytes(plistlib.dumps(components))
PY
pkgbuild --root "$work/root" --component-plist "$work/components.plist" --scripts "$work/scripts" \
  --install-location / --identifier io.github.rvburov.private-gateway.test --version "${version%%-*}" \
  "artifacts/release/PrivateGateway-$version-$rid.pkg"
(cd artifacts/release && shasum -a 256 -- *.* > SHA256SUMS)
