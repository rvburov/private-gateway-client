#!/usr/bin/env python3
"""Локальные тесты проверок подлинности и согласия во внешнем приемочном скрипте; без обращения к устройствам Android."""
import importlib.util
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest import mock

source = Path(__file__).with_name("android-install-acceptance.py")
spec = importlib.util.spec_from_file_location("installer_acceptance", source)
driver = importlib.util.module_from_spec(spec)
spec.loader.exec_module(driver)


def git(folder, *args):
    return subprocess.check_output(["git", *args], cwd=folder, stderr=subprocess.STDOUT, text=True).strip()


def source_fixture(folder):
    """Одноразовое дерево исходников коммита; заглушка Gradle не должна запускаться при отклоненных исходниках."""
    files = {
        ".gitignore": "android/build/\nandroid/.gradle/\nartifacts/\n__pycache__/\n",
        "android/source.kt": "// committed synthetic source\n",
        "shared/specification.json": "{}\n",
        ".github/workflows/native-macos.yml": "name: Fixture\n",
        "android/gradlew": "#!/bin/sh\nprintf called > gradle-was-called\nexit 99\n",
    }
    for name, content in files.items():
        path = folder / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content)
    for name in ("android-install-build.sh", "android-install-acceptance.py"):
        target = folder / "scripts/tests" / name
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(source.with_name(name), target)
    (folder / "android/gradlew").chmod(0o755)
    git(folder, "init", "--quiet")
    git(folder, "add", ".")
    git(folder, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.org", "-c", "commit.gpgsign=false",
        "-c", "core.hooksPath=/dev/null", "commit", "--quiet", "-m", "Synthetic source fixture")
    return git(folder, "rev-parse", "HEAD")


class SourceGuards(unittest.TestCase):
    def test_clean_source_accepts_ignored_gradle_outputs(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            sha = source_fixture(folder)
            for name in ("android/build/output.apk", "android/.gradle/cache.bin", "artifacts/result.json"):
                path = folder / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text("ignored generated output")
            self.assertEqual(sha, driver.checked_source(sha, folder))

    def test_wrong_source_sha_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            source_fixture(folder)
            with self.assertRaisesRegex(RuntimeError, "differs"):
                driver.checked_source("0" * 40, folder)

    def test_tracked_android_shared_and_acceptance_changes_are_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            sha = source_fixture(folder)
            for name in ("android/source.kt", "shared/specification.json", "scripts/tests/android-install-acceptance.py",
                         ".github/workflows/native-macos.yml"):
                path = folder / name
                original = path.read_bytes()
                try:
                    path.write_bytes(original + b"\n# dirty synthetic fixture\n")
                    with self.subTest(name=name), self.assertRaisesRegex(RuntimeError, "clean committed"):
                        driver.checked_source(sha, folder)
                finally:
                    path.write_bytes(original)

    def test_untracked_inputs_are_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            sha = source_fixture(folder)
            for name in ("android/new-source.kt", "shared/new-specification.json", "scripts/tests/android-install-untracked.py"):
                path = folder / name
                try:
                    path.write_text("untracked synthetic source")
                    with self.subTest(name=name), self.assertRaisesRegex(RuntimeError, "clean committed"):
                        driver.checked_source(sha, folder)
                finally:
                    path.unlink()

    def test_builder_rejects_dirty_source_before_gradle_or_output_creation(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            sha = source_fixture(folder)
            (folder / "android/source.kt").write_text("dirty synthetic source")
            environment = dict(os.environ, SOURCE_SHA=sha)
            run = subprocess.run(["bash", str(folder / "scripts/tests/android-install-build.sh")], cwd=folder,
                                 env=environment, capture_output=True, text=True)
            self.assertNotEqual(0, run.returncode)
            self.assertIn("clean committed", run.stderr)
            self.assertFalse((folder / "gradle-was-called").exists())
            self.assertFalse((folder / "artifacts").exists())

    def test_driver_rejects_wrong_or_dirty_source_before_metadata_and_device(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            sha = source_fixture(folder)
            apks = folder / "artifacts/apks"
            apks.mkdir(parents=True)
            (apks / "metadata.json").write_text(json.dumps({}))
            check_source = driver.checked_source
            for dirty in (False, True):
                expected = sha if dirty else "0" * 40
                if dirty:
                    (folder / "android/source.kt").write_text("dirty synthetic source")
                arguments = [str(source), "--apks", str(apks), "--api", "34", "--image", "34", "--expected-source", expected,
                             "--output", str(folder / "artifacts/proof")]
                with self.subTest(dirty=dirty), mock.patch.object(sys, "argv", arguments), \
                     mock.patch.dict(os.environ, {"PG_ANDROID_INSTALLER_ACCEPTANCE": "1"}), \
                     mock.patch.object(driver, "checked_source", lambda value: check_source(value, folder)), \
                     mock.patch.object(driver, "validate_metadata", side_effect=AssertionError("Metadata reached before source validation")) as metadata, \
                     mock.patch.object(driver, "Device", side_effect=AssertionError("Device reached before source validation")) as device:
                    with self.assertRaisesRegex(RuntimeError, "clean committed" if dirty else "differs"):
                        driver.main()
                    metadata.assert_not_called()
                    device.assert_not_called()


def node(text="Update", owner="com.android.packageinstaller", enabled="true", clickable="true", bounds="[10,20][110,80]"):
    return f'<hierarchy><node package="{owner}" text="{text}" enabled="{enabled}" clickable="{clickable}" bounds="{bounds}" /></hierarchy>'


class PrivateFileStaging(unittest.TestCase):
    def test_apk_binary_stream_uses_waiting_shell_without_pty_or_escape_translation(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            payload = bytes(range(256)) * 4 + b"\x00~.\r\n"
            apk = folder / "candidate.apk"
            apk.write_bytes(payload)
            device = driver.Device(folder)
            remote = driver.PRIVATE_FOLDER + "/candidate.apk"
            sha = driver.digest(apk)
            transfers = []

            def transfer(argv, **kwargs):
                transfers.append((argv, kwargs["stdin"].read() if kwargs["stdin"] is not None else b"", kwargs))
                return SimpleNamespace(returncode=0, stdout=b"", stderr=b"")

            with mock.patch.object(driver.subprocess, "run", side_effect=transfer), \
                 mock.patch.object(device, "shell", side_effect=[str(len(payload)), sha + "  " + remote]) as shell:
                proof = device.write_private(remote, source=apk, proof_path=folder / "staging.json")
            self.assertEqual(["adb", "shell", "-T", "-e", "none", "run-as " + driver.PACKAGE + " dd of=" + remote], transfers[0][0])
            self.assertEqual(payload, transfers[0][1])
            self.assertIsNone(transfers[0][2]["input"])
            self.assertEqual(180, transfers[0][2]["timeout"])
            self.assertEqual([mock.call("run-as", driver.PACKAGE, "stat", "-c", "%s", remote),
                              mock.call("run-as", driver.PACKAGE, "sha256sum", remote)], shell.call_args_list)
            self.assertTrue(proof["verified"])
            self.assertEqual(len(payload), proof["actual_size"])
            self.assertEqual(sha, proof["actual_sha256"])
            self.assertEqual(proof, json.loads((folder / "staging.json").read_text()))

    def test_marker_bytes_use_same_binary_transport_and_exact_remote_verification(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            marker = b"preserved\x00~.\r\n"
            sha = driver.hashlib.sha256(marker).hexdigest()
            remote = driver.PRIVATE_FOLDER + "/marker.txt"
            device = driver.Device(folder)
            with mock.patch.object(driver.subprocess, "run", return_value=SimpleNamespace(returncode=0, stdout=b"", stderr=b"")) as transfer, \
                 mock.patch.object(device, "shell", side_effect=[str(len(marker)), sha + "  " + remote]):
                proof = device.write_private(remote, data=marker, proof_path=folder / "marker-staging.json")
            self.assertEqual(["adb", "shell", "-T", "-e", "none", "run-as " + driver.PACKAGE + " dd of=" + remote], transfer.call_args.args[0])
            self.assertEqual(marker, transfer.call_args.kwargs["input"])
            self.assertIsNone(transfer.call_args.kwargs["stdin"])
            self.assertTrue(proof["verified"])

    def test_remote_transfer_failure_is_preserved_and_prevents_verification(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            device = driver.Device(folder)
            with mock.patch.object(device, "call", return_value=SimpleNamespace(returncode=7)), \
                 mock.patch.object(device, "shell", side_effect=AssertionError("Verification reached after transfer failure")) as shell:
                with self.assertRaisesRegex(RuntimeError, "transfer failed"):
                    device.write_private(driver.PRIVATE_FOLDER + "/marker.txt", data=b"marker", proof_path=folder / "staging.json")
            shell.assert_not_called()
            proof = json.loads((folder / "staging.json").read_text())
            self.assertEqual(7, proof["transfer_exit_code"])
            self.assertFalse(proof["verified"])

    def test_truncated_or_modified_remote_apk_blocks_instrumentation_and_records_observation(self):
        for failure in ("size", "hash"):
            with tempfile.TemporaryDirectory() as directory, self.subTest(failure=failure):
                folder = Path(directory)
                apk = folder / "candidate.apk"
                apk.write_bytes(b"synthetic binary APK\x00~\r\n")
                sha = driver.digest(apk)
                marker = ("preserved:" + sha).encode()
                metadata = {"baseline": {"version_code": 1, "version_name": "test.1"}, "candidate": {"sha256": sha}}
                device = driver.Device(folder / "output")

                def remote_value(*args):
                    if args[0] == "appops" or args[2] == "mkdir":
                        return ""
                    is_apk = args[-1].endswith("candidate.apk")
                    if args[2] == "stat":
                        return "0" if is_apk and failure == "size" else str(apk.stat().st_size if is_apk else len(marker))
                    if args[2] == "sha256sum":
                        actual = "0" * 64 if is_apk and failure == "hash" else sha if is_apk else driver.hashlib.sha256(marker).hexdigest()
                        return actual + "  " + args[-1]
                    raise AssertionError("Unexpected staging command: " + repr(args))

                with mock.patch.object(device, "call", return_value=SimpleNamespace(returncode=0, stdout=b"", stderr=b"")), \
                     mock.patch.object(device, "version", return_value={"code": 1, "name": "test.1"}), \
                     mock.patch.object(device, "shell", side_effect=remote_value), \
                     mock.patch.object(driver.subprocess, "Popen", side_effect=AssertionError("Instrumentation launched before remote byte verification")) as launch:
                    with self.assertRaisesRegex(RuntimeError, "Staged private-file " + failure + " differs"):
                        driver.run_mode(device, folder, metadata, "session")
                launch.assert_not_called()
                proof = json.loads((folder / "output/session/candidate-staging.json").read_text())
                self.assertFalse(proof["verified"])
                self.assertEqual(0 if failure == "size" else apk.stat().st_size, proof["actual_size"])
                self.assertEqual("0" * 64 if failure == "hash" else sha, proof["actual_sha256"])
                self.assertTrue(json.loads((folder / "output/session/marker-staging.json").read_text())["verified"])

    def test_marker_size_and_hash_are_also_strict_before_installation(self):
        for size, sha in (("0", driver.hashlib.sha256(b"marker").hexdigest()), ("6", "0" * 64)):
            with tempfile.TemporaryDirectory() as directory, self.subTest(size=size, sha=sha):
                folder = Path(directory)
                device = driver.Device(folder)
                with mock.patch.object(device, "call", return_value=SimpleNamespace(returncode=0)), \
                     mock.patch.object(device, "shell", side_effect=[size, sha + "  marker.txt"]):
                    with self.assertRaisesRegex(RuntimeError, "Staged private-file"):
                        device.write_private(driver.PRIVATE_FOLDER + "/marker.txt", data=b"marker", proof_path=folder / "staging.json")
                self.assertFalse(json.loads((folder / "staging.json").read_text())["verified"])

    def test_explicit_instrumentation_rejection_fails_early_after_process_exit(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            metadata = {"baseline": {"version_code": 1, "version_name": "test.1"},
                        "candidate": {"sha256": "a" * 64, "version_code": 2, "version_name": "test.2", "size": 5}}
            device = mock.Mock(output=folder / "output")
            device.version.return_value = {"code": 1, "name": "test.1"}
            device.hierarchy.return_value = "<hierarchy />"
            device.call.return_value = SimpleNamespace(stdout=b"")
            process = mock.Mock(returncode=1)
            process.poll.return_value = 1

            def launch(*args, **kwargs):
                kwargs["stdout"].write(b"INSTRUMENTATION_RESULT: error=Staged candidate size differs\n")
                kwargs["stdout"].flush()
                return process

            with mock.patch.object(driver.subprocess, "Popen", side_effect=launch), \
                 mock.patch.object(driver.time, "monotonic", side_effect=[0, 1, 151]) as clock, \
                 mock.patch.object(driver, "installed_identity", side_effect=AssertionError("External deadline reached after explicit fixture rejection")) as identity:
                with self.assertRaisesRegex(RuntimeError, "Instrumentation rejected staged update: Staged candidate size differs"):
                    driver.run_mode(device, folder, metadata, "session")
            identity.assert_not_called()
            self.assertEqual(2, clock.call_count)

    def test_plain_instrumentation_exit_or_process_death_keeps_external_deadline(self):
        for exit_code in (0, -9):
            with tempfile.TemporaryDirectory() as directory, self.subTest(exit_code=exit_code):
                folder = Path(directory)
                metadata = {"baseline": {"version_code": 1, "version_name": "test.1"},
                            "candidate": {"sha256": "a" * 64, "version_code": 2, "version_name": "test.2", "size": 5}}
                device = mock.Mock(output=folder / "output")
                device.version.return_value = {"code": 1, "name": "test.1"}
                device.hierarchy.return_value = "<hierarchy />"
                device.call.return_value = SimpleNamespace(stdout=b"")
                process = mock.Mock(returncode=exit_code)
                process.poll.return_value = exit_code
                with mock.patch.object(driver.subprocess, "Popen", return_value=process), \
                     mock.patch.object(driver.time, "monotonic", side_effect=[0, 1, 151]) as clock, \
                     mock.patch.object(driver.time, "sleep"), \
                     mock.patch.object(driver, "installed_identity", side_effect=RuntimeError("External installed-byte assertion reached")) as identity:
                    with self.assertRaisesRegex(RuntimeError, "External installed-byte assertion reached"):
                        driver.run_mode(device, folder, metadata, "session")
                self.assertEqual(3, clock.call_count)
                identity.assert_called_once()


class Guards(unittest.TestCase):
    def test_every_supported_android_api_including_intermediate_releases_is_accepted(self):
        for api in range(28, 38):
            with self.subTest(api=api):
                try:
                    actual = driver.checked_android_api(api, api)
                except RuntimeError as failure:
                    self.fail("Supported Android API was rejected: " + str(api) + ": " + str(failure))
                self.assertEqual(api, actual)

    def test_android_api_outside_supported_range_is_rejected(self):
        for api in (27, 38):
            with self.subTest(api=api), self.assertRaisesRegex(RuntimeError, "Android API"):
                driver.checked_android_api(api, api)

    def test_actual_android_api_must_match_the_requested_matrix_entry(self):
        with self.assertRaisesRegex(RuntimeError, "Android API"):
            driver.checked_android_api(34, 35)

    def test_base_android_images_accept_observed_zero_or_unavailable_old_minor(self):
        for api in range(28, 37):
            for minor in ("", "0"):
                with self.subTest(api=api, minor=minor):
                    result = driver.checked_android_image(api, minor, str(api))
                    self.assertEqual(api, result["runtime_api"])
                    self.assertEqual(None if minor == "" else 0, result["runtime_sdk_minor"])
                    self.assertEqual(f"system-images;android-{api};google_apis;x86_64", result["requested_package"])

    def test_android_16_qpr_and_android_17_use_exact_official_image_paths(self):
        for image, api, minor in (("36.1", 36, "1"), ("37.0", 37, "0")):
            with self.subTest(image=image):
                try:
                    result = driver.checked_android_image(api, minor, image)
                except RuntimeError as failure:
                    self.fail("Supported Android system image was rejected: " + image + ": " + str(failure))
                self.assertEqual(image, result["requested_image"])
                self.assertEqual(f"system-images;android-{image};google_apis;x86_64", result["requested_package"])
                self.assertEqual(int(minor), result["runtime_sdk_minor"])

    def test_unsupported_image_names_and_image_runtime_mismatch_are_rejected(self):
        for image in ("27", "37", "36.0", "38.0", "36-ext99"):
            with self.subTest(image=image), self.assertRaisesRegex(RuntimeError, "Unsupported"):
                driver.checked_android_image(36, "0", image)
        for api, image in ((36, "37.0"), (37, "36.1"), (31, "32")):
            with self.subTest(api=api, image=image), self.assertRaisesRegex(RuntimeError, "runtime API"):
                driver.checked_android_image(api, "0", image)

    def test_qpr_image_cannot_be_mislabeled_base_android_16_or_missing_minor(self):
        for minor in ("", "0", "2"):
            with self.subTest(minor=minor), self.assertRaisesRegex(RuntimeError, "SDK minor"):
                driver.checked_android_image(36, minor, "36.1")

    def test_image_mismatch_error_reports_requested_and_observed_major_and_minor(self):
        with self.assertRaises(RuntimeError) as failure:
            driver.checked_android_image(36, "0", "36.1")
        for detail in ("image='36.1'", "runtime_api=36", "raw_sdk_minor='0'", "raw_sdk_full=''", "expected_api=36", "expected_minor=1"):
            self.assertIn(detail, str(failure.exception))

    def test_real_android_16_qpr_format_uses_full_version_without_minor_property(self):
        try:
            result = driver.checked_android_image(36, "", "36.1", "36.1")
        except RuntimeError as failure:
            self.fail("Official Android 16 QPR runtime identity was rejected: " + str(failure))
        self.assertIsNone(result["runtime_sdk_minor"])
        self.assertEqual("36.1", result["runtime_sdk_full"])
        self.assertEqual(36, result["runtime_full_api"])
        self.assertEqual(1, result["runtime_full_minor"])

    def test_base_images_accept_explicit_full_version_and_consistent_minor(self):
        for api, image, minor, full in ((36, "36", "", "36"), (36, "36", "", "36.0"),
                                        (37, "37.0", "0", "37.0"), (36, "36.1", "1", "36.1")):
            with self.subTest(image=image, minor=minor, full=full):
                try:
                    result = driver.checked_android_image(api, minor, image, full)
                except RuntimeError as failure:
                    self.fail("Consistent Android runtime identity was rejected: " + str(failure))
                self.assertEqual(full, result["runtime_sdk_full"])

    def test_base_or_missing_full_version_cannot_masquerade_as_qpr(self):
        for full in ("", "36", "36.0"):
            with self.subTest(full=full), self.assertRaisesRegex(RuntimeError, "SDK minor"):
                driver.checked_android_image(36, "", "36.1", full)

    def test_conflicting_full_and_minor_properties_fail_closed(self):
        for minor, full in (("0", "36.1"), ("1", "36.0"), ("1", "36.2")):
            with self.subTest(minor=minor, full=full), self.assertRaisesRegex(RuntimeError, "SDK minor"):
                driver.checked_android_image(36, minor, "36.1", full)
        with self.assertRaisesRegex(RuntimeError, "full API"):
            driver.checked_android_image(36, "1", "36.1", "37.1")

    def test_malformed_full_version_is_rejected_even_if_minor_matches(self):
        for full in ("unknown", "36.x", "36.1.0", "-36.1", " 36.1"):
            with self.subTest(full=full), self.assertRaisesRegex(RuntimeError, "SDK full property"):
                driver.checked_android_image(36, "1", "36.1", full)

    def test_environment_snapshot_preserves_raw_properties_and_actual_avd_package(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            avd_home, sdk_root = folder / "avd", folder / "sdk"
            config = avd_home / "pg-install-36-1.avd/config.ini"
            config.parent.mkdir(parents=True)
            config.write_text("AvdId=pg-install-36-1\nimage.sysdir.1=system-images/android-36.1/google_apis/x86_64/\n")
            package = sdk_root / "system-images/android-36.1/google_apis/x86_64/package.xml"
            package.parent.mkdir(parents=True)
            package.write_text('<localPackage path="system-images;android-36.1;google_apis;x86_64" />\n')
            output = folder / "proof"
            output.mkdir()
            device = mock.Mock(output=output)
            device.shell.side_effect = lambda command, key: {"ro.build.version.sdk": "36", "ro.build.version.sdk_minor": "0"}.get(key, "")
            device.call.return_value = SimpleNamespace(returncode=0, stdout=b"pg-install-36-1\nOK\n")
            with mock.patch.dict(os.environ, {"ANDROID_AVD_HOME": str(avd_home), "ANDROID_SDK_ROOT": str(sdk_root)}):
                result = driver.capture_android_environment(device, "36.1")
            self.assertEqual("0", result["properties"]["ro.build.version.sdk_minor"])
            self.assertEqual("", result["properties"]["ro.build.version.sdk_full"])
            self.assertEqual(str(package), result["snapshots"]["system_image_package"])
            self.assertEqual([], result["diagnostic_errors"])
            self.assertEqual(config.read_bytes(), (output / "avd-config.ini").read_bytes())
            self.assertEqual(package.read_bytes(), (output / "system-image-package.xml").read_bytes())
            self.assertEqual(result, json.loads((output / "android-environment.json").read_text()))

    def test_wrong_or_malformed_runtime_minor_is_not_silently_accepted(self):
        for api, image in ((34, "34"), (37, "37.0")):
            with self.subTest(image=image), self.assertRaisesRegex(RuntimeError, "SDK minor"):
                driver.checked_android_image(api, "1", image)
        for minor in ("-1", "unknown", "0.1"):
            with self.subTest(minor=minor), self.assertRaisesRegex(RuntimeError, "minor property"):
                driver.checked_android_image(37, minor, "37.0")

    def test_wrong_runtime_image_is_rejected_before_install_or_uninstall(self):
        for api, minor, image in ((36, "0", "36.1"), (36, "0", "37.0")):
            with tempfile.TemporaryDirectory() as directory, self.subTest(image=image):
                folder = Path(directory)
                (folder / "metadata.json").write_text("{}")
                arguments = [str(source), "--apks", str(folder), "--api", str(api), "--image", image,
                             "--expected-source", "a" * 40, "--output", str(folder / "proof")]
                device = mock.Mock(output=folder / "proof")
                device.shell.side_effect = lambda command, key: {"ro.kernel.qemu": "1", "ro.build.version.sdk": str(api),
                                                               "ro.build.version.sdk_minor": minor}.get(key, "")
                device.call.return_value = SimpleNamespace(returncode=0, stdout=b"pg-install-fixture\nOK\n")
                with mock.patch.object(sys, "argv", arguments), \
                     mock.patch.dict(os.environ, {"PG_ANDROID_INSTALLER_ACCEPTANCE": "1"}), \
                     mock.patch.object(driver, "checked_source", return_value="a" * 40), \
                     mock.patch.object(driver, "validate_metadata"), \
                     mock.patch.object(driver, "Device", return_value=device), \
                     mock.patch.object(driver, "run_mode", side_effect=AssertionError("Device mutation reached before image validation")) as run:
                    with self.assertRaisesRegex(RuntimeError, "Android image"):
                        driver.main()
                    run.assert_not_called()
                    self.assertEqual([mock.call("wait-for-device", timeout=90),
                                      mock.call("emu", "avd", "name", timeout=15, check=False)], device.call.call_args_list)
                    environment = json.loads((folder / "proof/android-environment.json").read_text())
                    self.assertEqual(minor, environment["properties"]["ro.build.version.sdk_minor"])
                    proof = json.loads((folder / "proof/proof.json").read_text())
                    self.assertFalse(proof["success"])
                    self.assertEqual([], proof["modes"])
                    self.assertEqual(environment, proof["android_environment"])
                    self.assertIn("raw_sdk_minor=" + repr(minor), proof["error"])

    def test_ci_matrix_covers_eleven_official_images_with_unique_avd_and_artifact_labels(self):
        workflow = (source.parents[2] / ".github/workflows/native-macos.yml").read_text()
        entries = re.findall(r"- \{api: (\d+), platform: (\d+), image: '([^']+)', label: '([^']+)'\}", workflow)
        expected = {(str(api), str(api), str(api), str(api)) for api in range(28, 37)}
        expected.update({("36", "36", "36.1", "36-1"), ("37", "36", "37.0", "37-0")})
        self.assertEqual(expected, set(entries))
        self.assertEqual(11, len(entries))
        self.assertEqual(11, len({entry[3] for entry in entries}))
        for setting in ("api-level: ${{ matrix.platform }}", "system-image-api-level: ${{ matrix.image }}",
                        "avd-name: pg-install-${{ matrix.label }}", "--image '${{ matrix.image }}'",
                        "--output artifacts/android-install-results/image-${{ matrix.label }}",
                        "name: android-install-image-${{ matrix.label }}-${{ github.run_attempt }}"):
            self.assertIn(setting, workflow)

    def test_normal_update_and_install_consent_only(self):
        self.assertEqual((60, 50, "Update", "com.android.packageinstaller"), driver.confirmation(node()))
        self.assertEqual("INSTALL", driver.confirmation(node(text="INSTALL"))[2])

    def test_cancel_and_other_application_buttons_are_not_tapped(self):
        self.assertIsNone(driver.confirmation(node(text="Cancel")))
        self.assertIsNone(driver.confirmation(node(owner="com.privategateway.client")))
        self.assertIsNone(driver.confirmation(node(enabled="false")))
        self.assertIsNone(driver.confirmation(node(clickable="false")))

    def test_security_warning_is_not_overridden_even_with_normal_install_button(self):
        for warning in ("Install anyway", "App blocked", "Developer verification failed", "This app has not been verified"):
            xml = node(text="Install").replace("</hierarchy>", '<node text="' + warning + '" /></hierarchy>')
            with self.subTest(warning=warning), self.assertRaisesRegex(RuntimeError, "no automatic override"):
                driver.confirmation(xml)

    def test_bad_consent_geometry_fails_closed(self):
        with self.assertRaisesRegex(RuntimeError, "bounds"):
            driver.confirmation(node(bounds="[10,20][10,80]"))

    def metadata(self, folder):
        result = {"source_sha": "a" * 40, "package": driver.PACKAGE, "debug_only": True}
        for code, label in enumerate(("baseline", "candidate"), start=1):
            file = folder / (label + ".apk")
            file.write_bytes((label + " synthetic fixture").encode())
            result[label] = {"file": file.name, "size": file.stat().st_size, "sha256": driver.digest(file),
                             "version_code": code, "version_name": "1.0.0-test." + str(code),
                             "certificate_sha256": "b" * 64}
        return result

    def test_correct_metadata_binds_both_actual_files(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            metadata = self.metadata(folder)
            driver.validate_metadata(folder, metadata, "a" * 40)

    def test_modified_apk_or_source_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            metadata = self.metadata(folder)
            with self.assertRaisesRegex(RuntimeError, "provenance"):
                driver.validate_metadata(folder, metadata, "c" * 40)
            (folder / "candidate.apk").write_bytes(b"different")
            with self.assertRaisesRegex(RuntimeError, "identity mismatch"):
                driver.validate_metadata(folder, metadata, "a" * 40)

    def test_different_signers_and_nonincreasing_code_are_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            metadata = self.metadata(folder)
            metadata["candidate"]["certificate_sha256"] = "c" * 64
            with self.assertRaisesRegex(RuntimeError, "certificates"):
                driver.validate_metadata(folder, metadata, "a" * 40)
            metadata["candidate"]["certificate_sha256"] = "b" * 64
            metadata["candidate"]["version_code"] = metadata["baseline"]["version_code"]
            with self.assertRaisesRegex(RuntimeError, "newer"):
                driver.validate_metadata(folder, metadata, "a" * 40)

    def test_metadata_cannot_name_a_different_file(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            metadata = self.metadata(folder)
            metadata["candidate"]["file"] = "../outside.apk"
            with self.assertRaisesRegex(RuntimeError, "path"):
                driver.validate_metadata(folder, metadata, "a" * 40)

    def test_only_observed_new_version_hash_and_preserved_data_can_succeed(self):
        class Device:
            code, name, sha, marker = 2, "1.0.0-test.2", "d" * 64, b"preserved"

            def version(self):
                return {"code": self.code, "name": self.name}

            def shell(self, *args):
                return "package:/data/app/test/base.apk" if args[0] == "pm" else self.sha + "  /data/app/test/base.apk"

            def call(self, *args):
                return SimpleNamespace(stdout=self.marker)

        expected = {"version_code": 2, "version_name": "1.0.0-test.2", "sha256": "d" * 64}
        device = Device()
        self.assertTrue(driver.installed_identity(device, expected, b"preserved")["app_data_preserved"])
        for field, wrong, message in (("code", 1, "version"), ("sha", "e" * 64, "bytes"), ("marker", b"lost", "app data")):
            previous = getattr(device, field)
            setattr(device, field, wrong)
            with self.subTest(field=field), self.assertRaisesRegex(RuntimeError, message):
                driver.installed_identity(device, expected, b"preserved")
            setattr(device, field, previous)


if __name__ == "__main__":
    unittest.main()
