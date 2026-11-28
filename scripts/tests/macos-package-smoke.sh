#!/bin/bash
#
# Образ диска macOS на машине (CI, macOS, sudo без пароля): суммы сходятся, образ монтируется, в нем Private Gateway.app и
# ярлык на «Программы»; подпись пакета цела, в Info.plist — версия и исполняемый файл, значок на месте; окно, служба и ядра
# — внутри пакета, центр уведомлений отвечает окну из пакета. Служба ставится из пакета так, как ее ставит окно (от root,
# с владельцем — пользователем окна), работает под launchd, отвечает на сокете IPC, ее копия — без файлов окна; удаление
# убирает службу, ее описание и папки, а пакет после всего этого остается с целой подписью (служба в него не пишет). На
# компьютере пользователя не запускать — ставит службу:
#
#   scripts/tests/macos-package-smoke.sh <версия>
set -euo pipefail

version=${1:?версия выпуска}
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
case "$(uname -m)" in
  arm64) rid=osx-arm64 ;;
  *) rid=osx-x64 ;;
esac
dmg="artifacts/release/PrivateGateway-$version-$rid.dmg"
label=io.github.rvburov.private-gateway
plist="/Library/LaunchDaemons/$label.plist"
service="/Library/Application Support/Private Gateway/Service"
state="/Library/Application Support/Private Gateway/ServiceState"
mnt=$(mktemp -d)
# Launch Services не обязана регистрировать приложения из временных каталогов. В CI повторяем
# обычную установку в /Applications; существующий пакет никогда не заменяем.
app="/Applications/Private Gateway.app"
[ ! -e "$app" ] || { echo "В /Applications уже есть Private Gateway.app; проверка остановлена" >&2; exit 1; }
trap 'hdiutil detach "$mnt" -quiet 2> /dev/null || true; sudo rm -rf "$app"' EXIT

fail() {
  echo "НЕ ТАК: $*" >&2
  exit 1
}

[ -f "$dmg" ] || fail "нет $dmg"
(cd artifacts/release && shasum -a 256 -c SHA256SUMS) || fail "суммы SHA256SUMS"

hdiutil attach -nobrowse -readonly -mountpoint "$mnt" "$dmg" > /dev/null
[ -d "$mnt/Private Gateway.app" ] || fail "в образе нет Private Gateway.app"
[ "$(readlink "$mnt/Applications")" = /Applications ] || fail "в образе нет ярлыка на «Программы»"
codesign --verify --deep --strict "$mnt/Private Gateway.app" || fail "подпись пакета в образе не цела"
sudo ditto "$mnt/Private Gateway.app" "$app"
hdiutil detach "$mnt" -quiet

codesign --verify --deep --strict "$app" || fail "подпись пакета после копирования не цела"
[ "$(plutil -extract CFBundleShortVersionString raw "$app/Contents/Info.plist")" = "${version%%-*}" ] || fail "версия в Info.plist"
[ "$(plutil -extract CFBundleExecutable raw "$app/Contents/Info.plist")" = PrivateGateway ] || fail "исполняемый файл в Info.plist"
[ "$(plutil -extract LSMinimumSystemVersion raw "$app/Contents/Info.plist")" = 13.0 ] || fail "минимальная macOS в Info.plist"
python3 scripts/check-macos-binaries.py "$app/Contents/MacOS" "$rid" 13.0 || fail "архитектура или минимальная macOS встроенных компонентов"
[ -f "$app/Contents/Resources/PrivateGateway.icns" ] || fail "нет значка"
for file in PrivateGateway PrivateGatewayService cores/xray/xray cores/sing-box/sing-box; do
  [ -x "$app/Contents/MacOS/$file" ] || fail "в пакете нет $file или он без права на запуск"
done
for file in cores/xray/geosite.dat THIRD-PARTY-NOTICES.txt sbom.cdx.json; do
  [ -f "$app/Contents/MacOS/$file" ] || fail "в пакете нет $file"
done
[ "$("$app/Contents/MacOS/PrivateGatewayService" --version)" = "Private Gateway Service $version (IPC v1)" ] || fail "служба в пакете — не $version"

# Центр уведомлений отвечает окну из пакета: вызовы Objective-C из .NET работают в .app (показ уведомления на машине CI
# без пользователя не проверить — разрешение там некому дать).
notifications=$("$app/Contents/MacOS/PrivateGateway" --check-notifications) || fail "центр уведомлений: $notifications"
echo "$notifications"

# Настоящий значок переживает очистку памяти AppKit и обновления состояния в собранном пакете.
"$app/Contents/MacOS/PrivateGateway" --check-tray || fail "жизненный цикл значка macOS"

# Finder регистрирует пакет обычного пользователя. На одноразовой машине CI делаем это явно до launchd.
swift scripts/tests/macos-background-icon.swift "$app" --register

# Запрос прав из окна (osascript) передает установщику заблокированный SIGCHLD. Повторяем эту маску в CI.
sudo /usr/bin/perl -MPOSIX=SIG_BLOCK,SIGCHLD,sigprocmask \
  -e 'sigprocmask(SIG_BLOCK, POSIX::SigSet->new(SIGCHLD)) or die "sigprocmask: $!"; exec @ARGV or die "exec: $!"' \
  "$app/Contents/MacOS/PrivateGatewayService" --install --owner "$(id -u)"
[ -f "$plist" ] || fail "нет $plist"
[ "$(plutil -extract AssociatedBundleIdentifiers.0 raw "$plist")" = "$(plutil -extract CFBundleIdentifier raw "$app/Contents/Info.plist")" ] \
  || fail "фоновая служба не связана с пакетом приложения"
# Проверяется связь настоящей установленной службы и доступность иконки пакета через Launch Services.
swift scripts/tests/macos-background-icon.swift "$app" "$plist"
# BTM может не атрибутировать ad-hoc код без Team ID. Пишем отдельно фактический ответ системы,
# не выдавая проверку plist и иконки пакета за проверку оформления системного списка.
python3 - <<'BTM'
import re
import subprocess
result = subprocess.run(["/usr/bin/sudo", "-n", "/usr/bin/sfltool", "dumpbtm"], capture_output=True, text=True, timeout=20)
if result.returncode != 0:
    raise SystemExit("sfltool dumpbtm: не удалось прочитать системный список")
found = False
for block in result.stdout.split("\n\n"):
    if re.search(r"Identifier:\s+16\.io\.github\.rvburov\.private-gateway\s*$", block, re.M):
        found = True
        for line in block.splitlines():
            if re.match(r"\s*(Name|Type|Parent Identifier):", line):
                print("BTM " + line.strip())
if not found:
    print("BTM: запись недоступна; визуальная атрибуция этим прогоном не подтверждена")
BTM
sudo launchctl print "system/$label" | grep -q 'state = running' || fail "служба не работает: $(sudo launchctl print "system/$label" 2>&1 | head -20)"
[ "$("$service/PrivateGatewayService" --version)" = "Private Gateway Service $version (IPC v1)" ] || fail "поставлена служба не $version"
[ -x "$service/cores/xray/xray" ] && [ -x "$service/cores/sing-box/sing-box" ] || fail "ядра не скопированы к службе"
[ ! -e "$service/PrivateGateway" ] && [ ! -e "$service/libAvaloniaNative.dylib" ] || fail "служба возит с собой окно"
for _ in $(seq 1 50); do [ -S /var/run/private-gateway/ipc.sock ] && break; sleep 0.2; done
[ -S /var/run/private-gateway/ipc.sock ] || fail "служба не слушает /var/run/private-gateway/ipc.sock"
[ "$(sudo stat -f %Lp "$state")" = 700 ] || fail "папка состояния не только для root"

# Тот же помощник, что у обновления из окна: отдельное задание переживает замену службы.
# Проверяем реальный DMG и установленную службу, затем отказ версии без изменения рабочего пакета.
update_work=$(mktemp -d)
update_label="$label.update-smoke-$$"
sudo chown root:wheel "$update_work"
sudo chmod 700 "$update_work"
sudo cp desktop/src/Client.Service/Updates/mac-update.sh "$update_work/install.sh"
run_update() {
  local expected=$1
  local image=${2:-"$PWD/$dmg"}
  sudo launchctl submit -l "$update_label" -o "$update_work/install.log" -e "$update_work/install.log" -- \
    /bin/sh "$update_work/install.sh" "$image" "$app" "$(id -u)" "$expected" "$update_work/pid" "$update_label"
  for _ in $(seq 1 180); do
    if sudo grep -q 'macOS update: result=' "$update_work/install.log" 2>/dev/null; then
      ! sudo launchctl print "system/$update_label" > /dev/null 2>&1 && return 0
    fi
    sleep 0.5
  done
  sudo cat "$update_work/install.log" || true
  fail "помощник обновления macOS не завершился"
}
sudo touch "$app/Contents/Resources/updater-smoke.marker"
run_update "$version"
sudo grep -q 'result=0 committed=1' "$update_work/install.log" || { sudo cat "$update_work/install.log"; fail "обновление пакета и службы"; }
[ ! -e "$app/Contents/Resources/updater-smoke.marker" ] || fail "пакет окна не заменен"
[ "$("$service/PrivateGatewayService" --version)" = "Private Gateway Service $version (IPC v1)" ] || fail "служба не обновлена вместе с окном"
codesign --verify --deep --strict "$app" || fail "обновленный пакет поврежден"
sudo rm "$update_work/install.log"
sudo rmdir "$update_work/mount"
run_update '0.0.0'
sudo grep -q 'committed=0' "$update_work/install.log" || fail "чужая версия не отклонена"
codesign --verify --deep --strict "$app" || fail "отказ обновления изменил пакет"
[ -S /var/run/private-gateway/ipc.sock ] || fail "отказ обновления остановил службу"

# Корректно запечатанный образ с отказом установки службы: пакет окна должен вернуться назад.
failed_work=$(mktemp -d)
ditto "$app" "$failed_work/image/Private Gateway.app"
old_host_hash=$(shasum -a 256 "$app/Contents/MacOS/PrivateGatewayService" | cut -d ' ' -f 1)
cat > "$failed_work/image/Private Gateway.app/Contents/MacOS/PrivateGatewayService" <<EOF
#!/bin/sh
if [ "\$1" = '--version' ]; then echo 'Private Gateway Service $version (IPC v1)'; exit 0; fi
exit 1
EOF
chmod 755 "$failed_work/image/Private Gateway.app/Contents/MacOS/PrivateGatewayService"
codesign --force --sign - "$failed_work/image/Private Gateway.app/Contents/MacOS/PrivateGatewayService"
codesign --force --sign - "$failed_work/image/Private Gateway.app"
hdiutil create -quiet -srcfolder "$failed_work/image" -format UDZO "$failed_work/failed.dmg"
sudo rm "$update_work/install.log"
sudo rmdir "$update_work/mount"
run_update "$version" "$failed_work/failed.dmg"
sudo grep -q 'committed=0' "$update_work/install.log" || fail "отказ установки службы не замечен"
[ "$(shasum -a 256 "$app/Contents/MacOS/PrivateGatewayService" | cut -d ' ' -f 1)" = "$old_host_hash" ] || fail "прежний пакет не возвращен после отказа службы"
codesign --verify --deep --strict "$app" || fail "после возврата пакет поврежден"
[ -S /var/run/private-gateway/ipc.sock ] || fail "отказ установки заменил работающую службу"
rm -rf "$failed_work"
sudo rm -rf "$update_work"

# Перезапуск из пользовательского процесса после root-помощника: ожидание работает без права kill,
# а завершение процесса окна не снимает отдельное пользовательское задание launchd.
relaunch_work=$(mktemp -d)
relaunch_label="$label.relaunch-smoke-$$"
cat > "$relaunch_work/window" <<EOF
#!/bin/sh
/usr/bin/touch "$relaunch_work/opened"
EOF
chmod 755 "$relaunch_work/window"
sudo launchctl submit -l "$relaunch_label" -- /bin/sh -c \
  'echo $$ > "$1/pid"; while [ ! -e "$1/finish" ]; do sleep 0.1; done; /bin/launchctl remove "$2"' \
  sh "$relaunch_work" "$relaunch_label"
for _ in $(seq 1 100); do [ -f "$relaunch_work/pid" ] && break; sleep 0.1; done
[ -f "$relaunch_work/pid" ] || fail "нет PID root-помощника перезапуска"
dotnet run scripts/tests/macos-relaunch-smoke.cs -- "$(cat "$relaunch_work/pid")" "$relaunch_work/window"
sleep 1
[ ! -e "$relaunch_work/opened" ] || fail "окно запущено до завершения root-помощника"
touch "$relaunch_work/finish"
for _ in $(seq 1 150); do [ -e "$relaunch_work/opened" ] && break; sleep 0.1; done
[ -e "$relaunch_work/opened" ] || fail "перезапуск потерян после выхода процесса окна"
sudo rm -rf "$relaunch_work"

test_package="artifacts/release/PrivateGateway-$version-$rid.pkg"
if [ -f "$test_package" ]; then
  sudo installer -pkg "$test_package" -target / || fail "тестовый установщик PKG"
  [ "$("$service/PrivateGatewayService" --version)" = "Private Gateway Service $version (IPC v1)" ] || fail "PKG не обновил службу"
  codesign --verify --deep --strict "$app" || fail "PKG изменил подпись пакета"
fi

sudo "$app/Contents/MacOS/PrivateGatewayService" --uninstall
[ ! -e "$plist" ] || fail "после удаления остался $plist"
! sudo launchctl print "system/$label" > /dev/null 2>&1 || fail "после удаления служба загружена в launchd"
[ ! -e "$service" ] || fail "после удаления осталась папка службы"
[ ! -e "$state/journal.jsonl" ] || fail "после удаления остался журнал службы"
codesign --verify --deep --strict "$app" || fail "служба изменила файлы пакета"
echo "Пакет macOS $version: образ, подпись, установка службы из пакета и удаление — в порядке"
