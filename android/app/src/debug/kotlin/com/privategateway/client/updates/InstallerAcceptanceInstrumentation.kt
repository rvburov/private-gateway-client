package com.privategateway.client.updates

import android.app.Activity
import android.app.Instrumentation
import android.content.Intent
import android.os.Bundle
import android.os.SystemClock
import android.util.Log
import com.privategateway.client.BuildConfig
import com.privategateway.client.MainActivity
import com.privategateway.client.data.UpdateInstallation
import com.privategateway.client.di.AppEntryPoint
import dagger.hilt.android.EntryPointAccessors
import java.io.File
import java.security.MessageDigest
import kotlinx.coroutines.runBlocking

/**
 * Только debug: вызывает настоящий установщик для заранее собранного APK того же приложения.
 * Успех определяет внешний ADB-стенд по версии, байтам установленного APK и сохраненным данным:
 * замена приложения штатно завершает этот процесс, что само по себе не считается успешным тестом.
 */
class InstallerAcceptanceInstrumentation : Instrumentation() {
    private lateinit var options: Bundle

    override fun onCreate(arguments: Bundle?) {
        super.onCreate(arguments)
        options = arguments ?: Bundle()
        start()
    }

    @Suppress("DEPRECATION") // Общий метод с int-флагами остается доступен на всем диапазоне API 28+.
    override fun onStart() {
        try {
            check(BuildConfig.DEBUG) { "Acceptance requires debug APK" }
            val context = targetContext.applicationContext
            val mode = options.getString("mode") ?: error("Missing install mode")
            require(mode == "session" || mode == "file") { "Unknown install mode" }
            val targetVersion = options.getString("version") ?: error("Missing target version")
            val expectedCode = options.getString("versionCode")?.toLong() ?: error("Missing target code")
            val expectedSize = options.getString("size")?.toLong() ?: error("Missing target size")
            val expectedSha = options.getString("sha256") ?: error("Missing target SHA-256")
            require(expectedSha.matches(Regex("[0-9a-f]{64}"))) { "Invalid APK SHA-256" }
            val apk = File(context.filesDir, "installer-acceptance/candidate.apk")
            Log.i(TAG, "staging expected=$expectedSize actual=${apk.length()} exists=${apk.isFile} path=${apk.absolutePath}")
            check(apk.isFile && apk.length() == expectedSize) {
                "Staged candidate size differs: expected=$expectedSize actual=${apk.length()} exists=${apk.isFile} path=${apk.absolutePath}"
            }
            val digest = MessageDigest.getInstance("SHA-256")
            apk.inputStream().use { input ->
                val buffer = ByteArray(DEFAULT_BUFFER_SIZE)
                while (true) {
                    val count = input.read(buffer)
                    if (count < 0) break
                    digest.update(buffer, 0, count)
                }
            }
            check(digest.digest().joinToString("") { "%02x".format(it) } == expectedSha) { "Staged candidate digest differs" }
            val archive = context.packageManager.getPackageArchiveInfo(apk.absolutePath, 0)
                ?: error("Candidate is not a readable APK")
            check(archive.packageName == context.packageName) { "Candidate package differs" }
            check(archive.versionName == targetVersion && archive.longVersionCode == expectedCode) { "Candidate version differs" }
            val baseline = context.packageManager.getPackageInfo(context.packageName, 0)
            check(baseline.versionName == BuildConfig.VERSION_NAME && baseline.longVersionCode == BuildConfig.VERSION_CODE.toLong()) {
                "Baseline manifest and compiled version differ"
            }
            check(expectedCode > baseline.longVersionCode) { "Candidate is not newer" }

            // Никаких аккаунтов или сервера. Окно нужно для настоящего foreground-показа подтверждения Android.
            val activity = startActivitySync(Intent(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
            check(activity is MainActivity) { "Own foreground activity did not start" }
            waitForIdleSync()
            val entry = EntryPointAccessors.fromApplication(context, AppEntryPoint::class.java)
            runBlocking { entry.updates().windowShown().join() }
            val bridge = PackageApkInstaller(context)
            when (mode) {
                "session" -> {
                    val id = bridge.open(expectedSize)
                    // Реальный приемник использует собственную сохраненную сессию, как после холодного запуска.
                    runBlocking { entry.settings().setUpdateInstallation(UpdateInstallation(id, targetVersion, committed = true)) }
                    Log.i(TAG, "handoff mode=session version=$targetVersion code=$expectedCode sha256=$expectedSha")
                    bridge.commit(id, apk)
                }
                "file" -> {
                    val screen = bridge.systemIntent(apk, expectedSha, expectedSize)
                    Log.i(TAG, "handoff mode=file version=$targetVersion code=$expectedCode sha256=$expectedSha")
                    runOnMainSync { context.startActivity(screen.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)) }
                }
            }
            // finish() может остановить целевой процесс и закрыть окно. Держим его до настоящей замены APK.
            // Печатаются только уже обезличенные события своей тестовой установки, без аккаунтов и серверов.
            val logged = mutableSetOf<Pair<Long, String>>()
            repeat(180) {
                for (event in entry.journal().entries.value) {
                    if (event.message.startsWith("update install") && logged.add(event.at to event.message)) {
                        Log.i(TAG, event.message)
                    }
                }
                SystemClock.sleep(1_000)
            }
            error("Host did not confirm replacement before deadline")
        } catch (failure: Exception) {
            Log.e(TAG, "handoff failed: " + failure.javaClass.simpleName + ": " + failure.message)
            finish(Activity.RESULT_CANCELED, Bundle().apply { putString("error", failure.javaClass.simpleName + ": " + failure.message) })
        }
    }

    private companion object {
        const val TAG = "PGInstallerAcceptance"
    }
}
