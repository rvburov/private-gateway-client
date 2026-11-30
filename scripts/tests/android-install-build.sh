#!/usr/bin/env bash
# Два debug APK одного приложения и ключа для настоящей приемки обновления на одноразовом эмуляторе.
# Пакеты не публикуются как выпуск и не используют ключ подписи владельца.
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
cd "$root"
: "${SOURCE_SHA:?SOURCE_SHA must identify the checked-out source}"
python3 - "$SOURCE_SHA" <<'PY'
import importlib.util
from pathlib import Path
import sys

path = Path("scripts/tests/android-install-acceptance.py")
spec = importlib.util.spec_from_file_location("installer_acceptance", path)
driver = importlib.util.module_from_spec(spec)
spec.loader.exec_module(driver)
driver.checked_source(sys.argv[1])
print("Исходник приемки совпадает с SOURCE_SHA и не содержит незакоммиченных правок.")
PY
output="${1:-artifacts/android-install-apks}"
mkdir -p "$output"
[ ! -e "$output/metadata.json" ] || { echo "Каталог уже содержит предыдущую приемку: $output" >&2; exit 1; }

for item in 'baseline:0.4.6-test.1' 'candidate:0.4.6-test.2'; do
  label="${item%%:*}"
  version="${item#*:}"
  echo "Собирается debug APK $label ($version), исходник ${SOURCE_SHA:0:12}"
  if ! android/gradlew -p android :app:assembleDebug -PpgVersion="$version" --no-daemon > "$output/build-$label.log" 2>&1; then
    tail -n 80 "$output/build-$label.log" >&2
    exit 1
  fi
  cp android/app/build/outputs/apk/debug/app-debug.apk "$output/$label.apk"
done

pg_android_sdk="${ANDROID_HOME:-${ANDROID_SDK_ROOT:-}}"
[ -n "$pg_android_sdk" ] || { echo "Нужен Android SDK" >&2; exit 1; }
tools="$(find "$pg_android_sdk/build-tools" -mindepth 1 -maxdepth 1 -type d | sort -V | tail -n 1)"
[ -x "$tools/apksigner" ] && [ -x "$tools/aapt" ] || { echo "Нет apksigner/aapt в Android SDK" >&2; exit 1; }
python3 - "$output" "$tools" "$SOURCE_SHA" <<'PY'
from pathlib import Path
import hashlib
import json
import re
import subprocess
import sys

folder, tools = map(Path, sys.argv[1:3])
result = {"source_sha": sys.argv[3], "package": "com.privategateway.client", "debug_only": True}
for label, version in (("baseline", "0.4.6-test.1"), ("candidate", "0.4.6-test.2")):
    apk = folder / (label + ".apk")
    badging = subprocess.check_output([str(tools / "aapt"), "dump", "badging", str(apk)], text=True)
    package = re.search(r"^package: name='([^']+)' versionCode='([0-9]+)' versionName='([^']+)'", badging, re.M)
    if not package or package[1] != result["package"] or package[3] != version or "application-debuggable" not in badging:
        raise SystemExit("Unexpected package/version or non-debug APK: " + label)
    signers = subprocess.check_output([str(tools / "apksigner"), "verify", "--verbose", "--print-certs", str(apk)], text=True)
    certificates = sorted(set(re.findall(r"certificate SHA-256 digest: ([0-9a-fA-F]{64})", signers)))
    if len(certificates) != 1:
        raise SystemExit("Expected exactly one verified debug signing certificate: " + label)
    (folder / (label + "-signature.log")).write_text(signers)
    digest = hashlib.sha256()
    with apk.open("rb") as data:
        for block in iter(lambda: data.read(1024 * 1024), b""):
            digest.update(block)
    result[label] = {"file": apk.name, "version_name": version, "version_code": int(package[2]),
                     "sha256": digest.hexdigest(), "size": apk.stat().st_size,
                     "certificate_sha256": certificates[0].lower()}
if result["baseline"]["certificate_sha256"] != result["candidate"]["certificate_sha256"]:
    raise SystemExit("APK signing certificates differ")
if result["candidate"]["version_code"] <= result["baseline"]["version_code"]:
    raise SystemExit("Candidate version code did not increase")
(folder / "metadata.json").write_text(json.dumps(result, indent=2) + "\n")
print(json.dumps(result))
PY
