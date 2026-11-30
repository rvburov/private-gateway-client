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
                device = mock.Mock()
                device.shell.side_effect = ["1", str(api), minor]
                with mock.patch.object(sys, "argv", arguments), \
                     mock.patch.dict(os.environ, {"PG_ANDROID_INSTALLER_ACCEPTANCE": "1"}), \
                     mock.patch.object(driver, "checked_source", return_value="a" * 40), \
                     mock.patch.object(driver, "validate_metadata"), \
                     mock.patch.object(driver, "Device", return_value=device), \
                     mock.patch.object(driver, "run_mode", side_effect=AssertionError("Device mutation reached before image validation")) as run:
                    with self.assertRaisesRegex(RuntimeError, "Android image"):
                        driver.main()
                    run.assert_not_called()
                    device.call.assert_called_once_with("wait-for-device", timeout=90)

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
