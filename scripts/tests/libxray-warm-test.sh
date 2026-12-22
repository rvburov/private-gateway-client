#!/usr/bin/env bash
# Настоящие HTTP-запросы к локальному серверу: два запроса, один сокет, первый не входит в пинг.
# Общий helper не зависит от Xray и проверяется без сети и загрузки Go-модулей.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
GOWORK=off go test "$root/scripts/native/libxray_warm_probe.go" "$root/scripts/native/libxray_warm_probe_test.go" -count=1
