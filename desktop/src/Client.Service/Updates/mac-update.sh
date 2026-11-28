#!/bin/sh
# Только проверенный службой образ. Параметры передаются отдельно, не подставляются в код shell.
set -eu
image=$1
application=$2
owner=$3
version=$4
pid_file=$5
label=$6
work=${pid_file%/*}
mount_point="$work/mount"
staging=''
replaced=0
committed=0
lock_dir="${application%/*}/.PrivateGateway-update.lock"
lock_owned=0

finish() {
    result=$?
    trap - EXIT HUP INT TERM
    if [ "$replaced" = 1 ] && [ "$committed" = 0 ]; then
        # ServiceSetup возвращает прежнюю службу сам; пакет окна возвращается здесь.
        if [ -e "$application" ]; then /bin/mv "$application" "$staging/failed.app"; fi
        /bin/mv "$staging/previous.app" "$application"
    fi
    /usr/bin/hdiutil detach -quiet "$mount_point" 2>/dev/null || true
    if [ -n "$staging" ]; then /bin/rm -rf "$staging"; fi
    if [ "$lock_owned" = 1 ]; then
        /bin/rm -f "$lock_dir/pid"
        /bin/rmdir "$lock_dir"
    fi
    /bin/rm -f "$pid_file"
    echo "macOS update: result=$result committed=$committed version=$version"
    # Задание отдельно от службы: переживает ее замену, затем удаляет собственную регистрацию.
    /bin/launchctl bootout "system/$label" 2>/dev/null || true
    exit "$result"
}
trap finish EXIT
trap 'exit 1' HUP INT TERM

[ "$(/usr/bin/id -u)" = 0 ]
[ -d "$application" ] && [ ! -L "$application" ]
[ -f "$image" ] && [ ! -L "$image" ]
case "$owner" in ''|*[!0-9]*|0) exit 1 ;; esac
if ! /bin/mkdir "$lock_dir" 2>/dev/null; then
    # После аварии разрешаем повтор; живую установку второй запрос не трогает.
    [ -f "$lock_dir/pid" ] || exit 1
    previous_pid=$(/bin/cat "$lock_dir/pid")
    case "$previous_pid" in ''|*[!0-9]*|0) exit 1 ;; esac
    if kill -0 "$previous_pid" 2>/dev/null; then exit 1; fi
    /bin/rm "$lock_dir/pid"
    /bin/rmdir "$lock_dir"
    /bin/mkdir "$lock_dir"
fi
lock_owned=1
echo $$ > "$lock_dir/pid"
echo $$ > "$pid_file"
# Окно получает PID помощника и закрывается до замены пакета.
/bin/sleep 2
/bin/mkdir "$mount_point"
/usr/bin/hdiutil attach -quiet -readonly -nobrowse -noautoopen -mountpoint "$mount_point" "$image"
source_app="$mount_point/Private Gateway.app"
/usr/bin/codesign --verify --deep --strict "$source_app"
[ "$(/usr/bin/plutil -extract CFBundleIdentifier raw "$source_app/Contents/Info.plist")" = 'io.github.rvburov.private-gateway' ]
[ "$(/usr/bin/plutil -extract CFBundleShortVersionString raw "$source_app/Contents/Info.plist")" = "${version%%-*}" ]
case "$("$source_app/Contents/MacOS/PrivateGatewayService" --version)" in
    "Private Gateway Service $version (IPC v"[0-9]*')') ;;
    *) exit 1 ;;
esac

staging=$(/usr/bin/mktemp -d "${application%/*}/.PrivateGateway-update.XXXXXX")
/usr/bin/ditto "$source_app" "$staging/Private Gateway.app"
/usr/sbin/chown -R root:wheel "$staging/Private Gateway.app"
/usr/bin/codesign --verify --deep --strict "$staging/Private Gateway.app"
/bin/mv "$application" "$staging/previous.app"
# С этого момента обработчик возвращает старый пакет при любом отказе.
replaced=1
/bin/mv "$staging/Private Gateway.app" "$application"
"$application/Contents/MacOS/PrivateGatewayService" --install --owner "$owner"
committed=1
