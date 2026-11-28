#!/usr/bin/env bash
# Только macOS CI: одноразовое системное задание и отдельный процесс перезапуска окна.
# Сеть, маршруты и службу приложения не меняет. При source только объявляет функции.
set -euo pipefail

bootstrap_root_job() {
  local definition=$1 job_label=$2 job_log=$3
  shift 3
  local python_program
  python_program=$(command -v python3)
  sudo "$python_program" - "$definition" "$job_label" "$job_log" "$@" <<'PY'
import pathlib, plistlib, sys
path, label, log, *command = sys.argv[1:]
job = dict(Label=label, ProgramArguments=command, RunAtLoad=True, KeepAlive=False,
           AssociatedBundleIdentifiers=["io.github.rvburov.private-gateway"], StandardOutPath=log, StandardErrorPath=log)
pathlib.Path(path).write_bytes(plistlib.dumps(job))
PY
  sudo chmod 644 "$definition"
  sudo launchctl bootstrap system "$definition"
}

macos_relaunch_smoke() (
# Перезапуск из пользовательского процесса после root-помощника: ожидание работает без права kill,
# а завершение процесса окна не снимает отдельное пользовательское задание launchd.
relaunch_work=$(mktemp -d /private/var/tmp/pg-relaunch-smoke.XXXXXX)
relaunch_label="io.github.rvburov.private-gateway.relaunch-smoke-$$-$RANDOM"
relaunch_failed() {
  echo "НЕ ТАК: $*" >&2
  sudo launchctl print "system/$relaunch_label" || true
  sudo cat "$relaunch_work/job.log" || true
  exit 1
}
cleanup_relaunch() {
  touch "$relaunch_work/finish"
  sudo launchctl bootout "system/$relaunch_label" 2>/dev/null || true
  sudo rm -rf "$relaunch_work"
}
trap cleanup_relaunch EXIT
cat > "$relaunch_work/window" <<EOF
#!/bin/sh
/usr/bin/touch "$relaunch_work/opened"
EOF
chmod 755 "$relaunch_work/window"
bootstrap_root_job "$relaunch_work/job.plist" "$relaunch_label" "$relaunch_work/job.log" /bin/sh -c \
  'id -u > "$1/uid"; echo $$ > "$1/pid"; while [ ! -e "$1/finish" ]; do sleep 0.1; done; /bin/launchctl bootout "system/$2"' \
  sh "$relaunch_work" "$relaunch_label"
for _ in $(seq 1 100); do [ -f "$relaunch_work/pid" ] && break; sleep 0.1; done
[ -f "$relaunch_work/pid" ] || relaunch_failed "нет PID root-помощника перезапуска"
[ "$(cat "$relaunch_work/uid")" = 0 ] || relaunch_failed "задание запущено не от root"
dotnet run scripts/tests/macos-relaunch-smoke.cs -- "$(cat "$relaunch_work/pid")" "$relaunch_work/window"
sleep 1
[ ! -e "$relaunch_work/opened" ] || relaunch_failed "окно запущено до завершения root-помощника"
touch "$relaunch_work/finish"
for _ in $(seq 1 150); do [ -e "$relaunch_work/opened" ] && break; sleep 0.1; done
[ -e "$relaunch_work/opened" ] || relaunch_failed "перезапуск потерян после выхода процесса окна"


echo "launchd: системный root-процесс и перезапуск после выхода вызывающего процесса — OK"
)

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  [ "$(uname -s)" = Darwin ] || { echo "Нужна macOS" >&2; exit 1; }
  cd "$(dirname "${BASH_SOURCE[0]}")/../.."
  macos_relaunch_smoke
fi
