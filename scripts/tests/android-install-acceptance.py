#!/usr/bin/env python3
"""Настоящее самообновление через PackageInstaller и передача проверенного файла на одноразовом эмуляторе Android.

Замена или завершение процесса instrumentation не считается успешной проверкой. Внешний скрипт
должен увидеть новую установленную версию, точные байты APK и сохраненные данные приложения.
Учетная запись сайта, постоянный ключ подписи, телефон и обход предупреждений защиты не используются.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shlex
import subprocess
import time
import xml.etree.ElementTree as ET

PACKAGE = "com.privategateway.client"
HARNESS = PACKAGE + "/" + PACKAGE + ".updates.InstallerAcceptanceInstrumentation"
PRIVATE_FOLDER = "files/installer-acceptance"
UI_FILE = "/sdcard/pg-installer-acceptance.xml"
INSTALLERS = {"com.android.packageinstaller", "com.google.android.packageinstaller",
              "com.android.permissioncontroller", "com.google.android.permissioncontroller"}
SOURCE_PATHS = ("android", "shared", "scripts/tests/android-install-*", ".github/workflows/native-macos.yml")
SUPPORTED_IMAGES = {**{str(api): (api, 0) for api in range(28, 37)}, "36.1": (36, 1), "37.0": (37, 0)}


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def checked_source(expected: str, root: Path | None = None):
    """Привязать доказательство к исходникам коммита. Игнорируемые результаты Gradle не считаются правками кода."""
    require(re.fullmatch(r"[0-9a-f]{40}", expected), "Expected full source SHA")
    actual = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
    require(actual == expected, "Source checkout differs from expected source SHA")
    dirty = subprocess.check_output(["git", "status", "--porcelain", "--untracked-files=normal", "--", *SOURCE_PATHS],
                                    cwd=root, text=True)
    require(not dirty.strip(), "Installer acceptance requires clean committed Android/shared/acceptance source")
    return actual


def checked_android_api(actual: int, expected: int):
    require(actual == expected and 28 <= actual <= 37, f"Unexpected Android API: actual={actual}, expected={expected}")
    return actual


def checked_android_image(api: int, minor_property: str, image: str, full_property: str = ""):
    observed = f"image={image!r}, runtime_api={api}, raw_sdk_minor={minor_property!r}, raw_sdk_full={full_property!r}"
    require(image in SUPPORTED_IMAGES, "Unsupported Android system image: " + observed)
    image_api, image_minor = SUPPORTED_IMAGES[image]
    identity = observed + f", expected_api={image_api}, expected_minor={image_minor}"
    require(api == image_api, "Android image and runtime API differ: " + identity)
    # Android 16 QPR читает sdk_full, а новая ветка AOSP читает sdk и sdk_minor.
    # Проверяем оба формата; явные свойства не должны противоречить друг другу или образу.
    require(not minor_property or re.fullmatch(r"\d+", minor_property), "Invalid Android SDK minor property: " + identity)
    minor = int(minor_property) if minor_property else None
    full = re.fullmatch(r"(\d+)(?:\.(\d+))?", full_property) if full_property else None
    require(not full_property or full is not None, "Invalid Android SDK full property: " + identity)
    full_api = int(full[1]) if full else None
    full_minor = int(full[2] or "0") if full else None
    require(full_api is None or full_api == api, "Android image and runtime full API differ: " + identity)
    require((minor is None or minor == image_minor) and (full_minor is None or full_minor == image_minor)
            and (minor is not None or full_minor is not None or image_minor == 0),
            "Android image and runtime SDK minor differ: " + identity)
    return {"requested_image": image, "requested_package": f"system-images;android-{image};google_apis;x86_64",
            "runtime_api": api, "runtime_sdk_minor": minor, "runtime_sdk_full": full_property or None,
            "runtime_full_api": full_api, "runtime_full_minor": full_minor}


def digest(path: Path) -> str:
    result = hashlib.sha256()
    with path.open("rb") as data:
        for block in iter(lambda: data.read(1024 * 1024), b""):
            result.update(block)
    return result.hexdigest()


def validate_metadata(folder: Path, metadata: dict, source: str):
    require(metadata["source_sha"] == source, "APK provenance differs from checked-out source")
    require(metadata["package"] == PACKAGE and metadata["debug_only"] is True, "Expected own debug-only APKs")
    for label in ("baseline", "candidate"):
        item = metadata[label]
        require(item["file"] == label + ".apk", "Unexpected APK path")
        apk = folder / item["file"]
        require(apk.stat().st_size == item["size"] and digest(apk) == item["sha256"], "APK identity mismatch: " + label)
    require(metadata["baseline"]["certificate_sha256"] == metadata["candidate"]["certificate_sha256"], "Signing certificates differ")
    require(metadata["candidate"]["version_code"] > metadata["baseline"]["version_code"], "Candidate must be newer")


def confirmation(xml: str):
    """Выбрать только обычное согласие на установку или обновление; предупреждения проверки и защиты не обходить."""
    tree = ET.fromstring(xml)
    forbidden = ("install anyway", "unsafe", "harmful", "blocked", "unverified", "restricted",
                 "not verified", "not been verified", "verification failed", "developer verification",
                 "can't verify", "cannot verify", "couldn't verify", "doesn't recognize", "does not recognize")
    combined = " ".join(node.get("text", "") + " " + node.get("content-desc", "") for node in tree.iter("node")).casefold()
    require(not any(text in combined for text in forbidden), "Installer displayed a security/verification warning; no automatic override")
    for node in tree.iter("node"):
        text = node.get("text", "").strip()
        if text.casefold() not in {"install", "update"} or node.get("package") not in INSTALLERS:
            continue
        if node.get("enabled") != "true" or node.get("clickable") != "true":
            continue
        bounds = re.fullmatch(r"\[(\d+),(\d+)\]\[(\d+),(\d+)\]", node.get("bounds", ""))
        if bounds:
            x1, y1, x2, y2 = map(int, bounds.groups())
            require(x2 > x1 and y2 > y1, "Invalid consent bounds")
            return ((x1 + x2) // 2, (y1 + y2) // 2, text, node.get("package"))
    return None


class Device:
    def __init__(self, output: Path):
        self.output = output

    def call(self, *args, timeout=45, check=True, stdin=None, input_data=None):
        result = subprocess.run(["adb", *args], stdin=stdin, input=input_data, capture_output=True, timeout=timeout)
        if check and result.returncode != 0:
            raise RuntimeError("adb failed: " + " ".join(args[:5]) + ": " + result.stderr.decode(errors="replace")[-1500:])
        return result

    def shell(self, *args, timeout=45, check=True):
        return self.call("shell", shlex.join(args), timeout=timeout, check=check).stdout.decode(errors="replace").strip()

    def version(self):
        text = self.shell("dumpsys", "package", PACKAGE)
        code = re.search(r"\bversionCode=(\d+)\b", text)
        name = re.search(r"\bversionName=([^\s]+)", text)
        return {"code": int(code[1]) if code else None, "name": name[1] if name else None}

    def write_private(self, path: str, *, proof_path: Path, data: bytes | None = None, source: Path | None = None):
        require((data is None) != (source is None), "Expected exactly one private-file source")
        expected_size = source.stat().st_size if source is not None else len(data)
        expected_sha = digest(source) if source is not None else hashlib.sha256(data).hexdigest()
        # shell v2 ожидает завершения dd и передает его код выхода. PTY и escape-последовательности
        # отключены, чтобы APK и маркер передавались побайтно без преждевременного закрытия exec-in.
        command = ["shell", "-T", "-e", "none", shlex.join(["run-as", PACKAGE, "dd", "of=" + path])]
        proof = {"private_path": path, "expected_size": expected_size, "expected_sha256": expected_sha,
                 "transport": "adb shell -T -e none run-as dd; shell v2 remote exit and exact remote size/hash"}
        try:
            if source is not None:
                with source.open("rb") as stream:
                    result = self.call(*command, timeout=180, stdin=stream, check=False)
            else:
                result = self.call(*command, timeout=180, input_data=data, check=False)
            proof["transfer_exit_code"] = result.returncode
            require(result.returncode == 0, "Private-file transfer failed before verification: " + str(result.returncode))
            raw_size = self.shell("run-as", PACKAGE, "stat", "-c", "%s", path)
            proof["actual_size_raw"] = raw_size
            require(re.fullmatch(r"\d+", raw_size), "Invalid staged private-file size: " + repr(raw_size))
            actual_size = int(raw_size)
            proof["actual_size"] = actual_size
            raw_sha = self.shell("run-as", PACKAGE, "sha256sum", path)
            proof["actual_sha256_raw"] = raw_sha
            actual_sha = raw_sha.split()[0] if raw_sha.split() else ""
            proof["actual_sha256"] = actual_sha
            require(actual_size == expected_size,
                    f"Staged private-file size differs: {path}, actual={actual_size}, expected={expected_size}")
            require(actual_sha == expected_sha,
                    f"Staged private-file hash differs: {path}, actual={actual_sha}, expected={expected_sha}")
            proof["verified"] = True
            return proof
        except Exception as failure:
            proof.update({"verified": False, "error": str(failure)})
            raise
        finally:
            proof_path.write_text(json.dumps(proof, indent=2) + "\n")

    def hierarchy(self):
        self.shell("uiautomator", "dump", UI_FILE, timeout=15)
        return self.shell("cat", UI_FILE)


def capture_android_environment(device: Device, image: str):
    """Сохранить свойства Android и файлы образа до проверки версии и любых изменений приложения."""
    properties = {key: device.shell("getprop", key) for key in (
        "ro.build.version.sdk", "ro.build.version.sdk_minor", "ro.build.version.sdk_full",
        "ro.build.version.release", "ro.build.version.release_or_codename", "ro.build.version.codename",
        "ro.build.version.preview_sdk", "ro.build.fingerprint", "ro.product.cpu.abi")}
    report = {"requested_image": image, "properties": properties, "snapshots": {}, "diagnostic_errors": []}
    report_file = device.output / "android-environment.json"
    report_file.write_text(json.dumps(report, indent=2) + "\n")
    try:
        avd = device.call("emu", "avd", "name", timeout=15, check=False)
        avd_name = avd.stdout.decode(errors="replace").splitlines()[0] if avd.returncode == 0 else ""
        require(re.fullmatch(r"[A-Za-z0-9_.-]+", avd_name), "Could not read the emulator AVD name")
        report["avd_name"] = avd_name
        avd_homes = [Path(os.environ[key]) for key in ("ANDROID_AVD_HOME",) if os.environ.get(key)]
        avd_homes += [Path(os.environ[key]) / "avd" for key in ("ANDROID_USER_HOME", "ANDROID_EMULATOR_HOME") if os.environ.get(key)]
        avd_homes.append(Path.home() / ".android/avd")
        config = next((home / (avd_name + ".avd/config.ini") for home in avd_homes
                       if (home / (avd_name + ".avd/config.ini")).is_file()), None)
        require(config is not None, "AVD config.ini is unavailable")
        config_text = config.read_text()
        (device.output / "avd-config.ini").write_text(config_text)
        report["snapshots"]["avd_config"] = str(config)
        values = dict(line.split("=", 1) for line in config_text.splitlines() if "=" in line)
        image_dir = values.get("image.sysdir.1", "").strip()
        require(bool(image_dir), "AVD image.sysdir.1 is unavailable")
        report["avd_image_sysdir"] = image_dir
        image_path = Path(image_dir)
        roots = [Path(os.environ[key]) for key in ("ANDROID_SDK_ROOT", "ANDROID_HOME") if os.environ.get(key)]
        packages = [image_path / "package.xml"] if image_path.is_absolute() else [root / image_path / "package.xml" for root in roots]
        package = next((path for path in packages if path.is_file()), None)
        require(package is not None, "Installed system-image package.xml is unavailable")
        (device.output / "system-image-package.xml").write_bytes(package.read_bytes())
        report["snapshots"]["system_image_package"] = str(package)
    except (OSError, RuntimeError, subprocess.TimeoutExpired, IndexError) as failure:
        report["diagnostic_errors"].append(str(failure))
    report_file.write_text(json.dumps(report, indent=2) + "\n")
    return report


def installed_identity(device: Device, expected: dict, marker: bytes):
    version = device.version()
    require(version == {"code": expected["version_code"], "name": expected["version_name"]}, "Installed version is not the candidate")
    paths = [line.removeprefix("package:") for line in device.shell("pm", "path", PACKAGE).splitlines() if line.startswith("package:")]
    require(len(paths) == 1, "Expected one installed universal APK")
    actual = device.shell("run-as", PACKAGE, "sha256sum", paths[0]).split()[0]
    require(actual == expected["sha256"], "Installed APK bytes differ from the candidate")
    kept = device.call("exec-out", "run-as", PACKAGE, "cat", PRIVATE_FOLDER + "/marker.txt").stdout
    require(kept == marker, "Self-update lost or changed app data")
    return {"version": version, "installed_apk_sha256": actual, "app_data_preserved": True}


def run_mode(device: Device, folder: Path, metadata: dict, mode: str):
    output = device.output / mode
    output.mkdir(parents=True, exist_ok=True)
    device.call("uninstall", PACKAGE, check=False)
    device.call("install", str(folder / "baseline.apk"), timeout=180)
    require(device.version() == {"code": metadata["baseline"]["version_code"], "name": metadata["baseline"]["version_name"]}, "Baseline did not install")
    # Обычное разрешение пользователя для одного приложения, только на этом одноразовом тестовом эмуляторе.
    device.shell("appops", "set", PACKAGE, "REQUEST_INSTALL_PACKAGES", "allow")
    device.shell("run-as", PACKAGE, "mkdir", "-p", PRIVATE_FOLDER)
    marker = ("preserved:" + metadata["candidate"]["sha256"]).encode()
    device.write_private(PRIVATE_FOLDER + "/marker.txt", data=marker, proof_path=output / "marker-staging.json")
    device.write_private(PRIVATE_FOLDER + "/candidate.apk", source=folder / "candidate.apk", proof_path=output / "candidate-staging.json")
    device.call("logcat", "-c")
    target = metadata["candidate"]
    command = ["adb", "shell", "am", "instrument", "-w", "-e", "mode", mode, "-e", "version", target["version_name"],
               "-e", "versionCode", str(target["version_code"]), "-e", "size", str(target["size"]),
               "-e", "sha256", target["sha256"], HARNESS]
    clicked = []
    last_xml = ""
    with (output / "instrumentation.log").open("wb") as log:
        process = subprocess.Popen(command, stdout=log, stderr=subprocess.STDOUT)
        try:
            deadline = time.monotonic() + 150
            while time.monotonic() < deadline:
                if device.version()["code"] == target["version_code"]:
                    break
                if process.poll() is not None:
                    explicit_error = re.search(r"^INSTRUMENTATION_RESULT: error=(.*)$",
                                               (output / "instrumentation.log").read_text(errors="replace"), re.MULTILINE)
                    require(explicit_error is None,
                            "Instrumentation rejected staged update: " + (explicit_error[1] if explicit_error else ""))
                try:
                    last_xml = device.hierarchy()
                    (output / "last-window.xml").write_text(last_xml)
                    button = confirmation(last_xml)
                    if button is not None and not clicked:
                        x, y, text, owner = button
                        device.shell("input", "tap", str(x), str(y))
                        clicked.append({"text": text, "package": owner})
                except (subprocess.TimeoutExpired, ET.ParseError):
                    pass
                # Android может завершить старый процесс до окончания замены пакета. Продолжаем наблюдение
                # до внешнего срока даже после выхода instrumentation: выход или завершение не доказывают успех.
                time.sleep(1)
            result = installed_identity(device, target, marker)
            try:
                process.wait(timeout=15)
            except subprocess.TimeoutExpired:
                # Внешние проверки байтов и данных уже доказали замену; останавливаем только клиент adb.
                process.terminate()
                process.wait(timeout=10)
            result.update({"mode": mode, "success": True, "normal_consents": clicked,
                           "instrumentation_exit_code": process.returncode,
                           "success_basis": "External package version, installed APK hash and preserved private data; not instrumentation exit"})
            (output / "proof.json").write_text(json.dumps(result, indent=2) + "\n")
            return result
        finally:
            if process.poll() is None:
                process.terminate()
                process.wait(timeout=10)
            logs = device.call("logcat", "-d", "-s", "PGInstallerAcceptance:I", "*:S", check=False).stdout
            (output / "handoff.log").write_bytes(logs)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--apks", type=Path, required=True)
    parser.add_argument("--api", type=int, required=True)
    parser.add_argument("--image", required=True)
    parser.add_argument("--expected-source", required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    require(os.environ.get("PG_ANDROID_INSTALLER_ACCEPTANCE") == "1", "Explicit disposable-emulator opt-in is required")
    source = checked_source(args.expected_source)
    metadata = json.loads((args.apks / "metadata.json").read_text())
    validate_metadata(args.apks, metadata, source)
    args.output.mkdir(parents=True, exist_ok=True)
    device = Device(args.output)
    proof = {"source_sha": source, "requested_api": args.api, "requested_image": args.image,
             "debug_only": True, "physical_device": None, "modes": []}
    try:
        device.call("wait-for-device", timeout=90)
        require(device.shell("getprop", "ro.kernel.qemu") == "1", "Refusing to replace an application on a physical phone")
        proof["physical_device"] = False
        proof["android_environment"] = capture_android_environment(device, args.image)
        properties = proof["android_environment"]["properties"]
        api = checked_android_api(int(properties["ro.build.version.sdk"]), args.api)
        image = checked_android_image(api, properties["ro.build.version.sdk_minor"], args.image,
                                      properties["ro.build.version.sdk_full"])
        proof.update({"api": api, "system_image": image})
        for mode in ("session", "file"):
            proof["modes"].append(run_mode(device, args.apks, metadata, mode))
            (args.output / "proof.json").write_text(json.dumps(proof, indent=2) + "\n")
        proof["success"] = True
    except Exception as failure:
        proof.update({"success": False, "error": str(failure)})
        raise
    finally:
        (args.output / "proof.json").write_text(json.dumps(proof, indent=2) + "\n")
    print(json.dumps(proof))


if __name__ == "__main__":
    main()
