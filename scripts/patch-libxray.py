#!/usr/bin/env python3
"""Закрепленная сборочная правка прогретого пинга libXray, общая для Android и iOS."""

import argparse
import hashlib
from pathlib import Path
import shutil
import subprocess

ROOT = Path(__file__).resolve().parent.parent
PIN = "756ef80f41903eaf7bbeeb38a0a1f802ec204464"
SOURCE_SHA256 = "091253e572f2af6a0641bbed43b62cc8ada84242ac0bea3fa29b7ce8d4b1ceb1"
NATIVE = ROOT / "scripts/native"


def identity():
    """Отпечаток исходника, правки и ее проверок; старое ядро не подходит новому приложению."""
    digest = hashlib.sha256()
    for path in [ROOT / "android/libxray.version", Path(__file__), *sorted(NATIVE.glob("libxray_warm_*.go"))]:
        digest.update(path.name.encode())
        digest.update(b"\0")
        digest.update(path.read_bytes())
    return PIN + ":" + digest.hexdigest()


def apply(source):
    expected = (ROOT / "android/libxray.version").read_text().strip()
    actual = subprocess.check_output(["git", "-C", str(source), "rev-parse", "HEAD"], text=True).strip()
    if expected != PIN or actual != PIN:
        raise SystemExit("Коммит libXray изменился: сначала проверить совместимость правки пинга")
    path = source / "xray/ping_batch.go"
    original = path.read_bytes()
    if hashlib.sha256(original).hexdigest() != SOURCE_SHA256:
        raise SystemExit("Исходник ping_batch.go изменен: правка не применяется")
    text = original.decode()
    before = "\tdelay, err := nodep.PingHTTPRequest(client, targetURL, timeout)"
    after = "\tdelay, err := privateGatewayWarmProbe(client, targetURL, httpTimeout)\n\tif errors.Is(err, context.DeadlineExceeded) {\n\t\tdelay = nodep.PingDelayTimeout\n\t}"
    if text.count("DisableKeepAlives: true,") != 1 or text.count(before) != 1:
        raise SystemExit("Не найдена точная граница правки libXray")
    text = text.replace("DisableKeepAlives: true,", "DisableKeepAlives: false,").replace(before, after)
    path.write_text(text)
    for item in NATIVE.glob("libxray_warm_*.go"):
        shutil.copyfile(item, source / "xray" / item.name)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path, nargs="?")
    parser.add_argument("--identity", action="store_true")
    args = parser.parse_args()
    if args.identity:
        print(identity())
    elif args.source is not None:
        apply(args.source)
    else:
        parser.error("Укажите исходник libXray или --identity")


if __name__ == "__main__":
    main()
