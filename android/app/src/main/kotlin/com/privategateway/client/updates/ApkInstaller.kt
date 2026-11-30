package com.privategateway.client.updates

import android.content.BroadcastReceiver
import android.content.ClipData
import android.content.Context
import android.content.Intent
import android.content.IntentSender
import android.content.pm.PackageInstaller
import android.content.pm.PackageManager
import android.os.Build
import androidx.core.app.PendingIntentCompat
import androidx.core.content.FileProvider
import androidx.core.content.IntentCompat
import com.privategateway.client.di.AppEntryPoint
import dagger.hilt.android.EntryPointAccessors
import dagger.hilt.android.qualifiers.ApplicationContext
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.security.MessageDigest
import java.util.Locale
import javax.inject.Inject

/** Установщик Android для APK обновления — шов для тестов (в приложении — сессия [PackageInstaller]). */
interface ApkInstaller {
    /** Новая сессия установки на [size] байт; номер сессии. Не вышло — исключение. */
    fun open(size: Long): Int

    /**
     * Записать [apk] в сессию [id] и передать ее Android. Итог — в [UpdateInstallReceiver]: сначала, как правило, «нужно
     * подтверждение пользователя». Не вышло — исключение, сессия брошена.
     */
    fun commit(id: Int, apk: File)

    /** Бросить сессию (повторное нажатие или ошибка); ее уже нет — ничего. */
    fun abandon(id: Int)

    /** Только собственная незавершенная сессия, предназначенная этому пакету. */
    fun owns(id: Int): Boolean

    /** Повторно запросить итог/подтверждение уже переданной сессии. APK не переписывается и не скачивается. */
    fun resume(id: Int)

    /** Открыть другой штатный путь Android для уже проверенного APK; само окно запускает только действие пользователя. */
    fun systemIntent(apk: File, sha256: String, size: Long): Intent = throw UnsupportedOperationException("No APK file handoff")

    /** Удалить временную выдаваемую копию только после подтвержденного обновления приложения. */
    fun clearSystemPackage() = Unit
}

/**
 * Установка обновления через сессию [PackageInstaller] (полная установка, только этот пакет): Android ставит APK поверх, только
 * если он подписан тем же ключом, и сам спрашивает пользователя. Итог сессии приходит изменяемым PendingIntent (Android
 * дописывает в него статус; неизменяемый у приложения с targetSdk 35+ он отвергает) в свой неэкспортируемый приемник.
 */
class PackageApkInstaller @Inject constructor(@param:ApplicationContext private val context: Context) : ApkInstaller {
    private val installer: PackageInstaller get() = context.packageManager.packageInstaller

    override fun open(size: Long): Int {
        val params = PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL).apply {
            setAppPackageName(context.packageName)
            setSize(size)
            setInstallReason(PackageManager.INSTALL_REASON_USER)
            // Android 12+: обновить себя без второго окна «Обновить?» можно, когда приложение само ставило свою прошлую версию
            // (со второго обновления); нельзя — Android спросит, как раньше (решение 731).
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                setRequireUserAction(PackageInstaller.SessionParams.USER_ACTION_NOT_REQUIRED)
            }
        }
        return installer.createSession(params)
    }

    override fun commit(id: Int, apk: File) {
        try {
            installer.openSession(id).use { session ->
                apk.inputStream().use { input ->
                    session.openWrite(APK_NAME, 0, apk.length()).use { output ->
                        input.copyTo(output)
                        session.fsync(output)
                    }
                }

                session.commit(statusReceiver(id))
            }
        } catch (e: Exception) {
            abandon(id)
            throw e
        }
    }

    override fun abandon(id: Int) {
        try {
            installer.abandonSession(id)
        } catch (_: SecurityException) {
            // Сессии уже нет (завершена или брошена) — бросать нечего.
        }
    }

    override fun owns(id: Int): Boolean = installer.mySessions.any { it.sessionId == id && it.appPackageName == context.packageName }

    override fun resume(id: Int) {
        check(owns(id)) { "Сессия установки больше не принадлежит приложению" }
        installer.openSession(id).use { it.commit(statusReceiver(id)) }
    }

    override fun systemIntent(apk: File, sha256: String, size: Long): Intent {
        require(size > 0 && sha256.matches(Regex("[0-9a-fA-F]{64}"))) { "Invalid signed APK identity" }
        val digest = sha256.lowercase(Locale.ROOT)
        val directory = File(context.cacheDir, SYSTEM_FOLDER)
        check(directory.isDirectory || directory.mkdirs()) { "Cannot prepare APK handoff directory" }
        // Имя привязано к сумме: новое обновление не переписывает файл, уже открытый другим установщиком.
        val staged = File(directory, "update-$digest.apk")
        if (!verified(staged, digest, size)) {
            require(apk.isFile && apk.length() == size) { "APK size differs from signed manifest" }
            val temporary = File.createTempFile("update-", ".part", directory)
            try {
                apk.inputStream().use { input ->
                    FileOutputStream(temporary).use { output ->
                        val buffer = ByteArray(DEFAULT_BUFFER_SIZE)
                        var copied = 0L
                        while (true) {
                            val count = input.read(buffer)
                            if (count < 0) break
                            if (count.toLong() > size - copied) throw IOException("APK grew during file handoff")
                            output.write(buffer, 0, count)
                            copied += count
                        }
                        output.fd.sync()
                    }
                }
                require(verified(temporary, digest, size)) { "APK differs from signed manifest" }
                if (!temporary.renameTo(staged)) throw IOException("Cannot finish verified APK handoff")
            } finally {
                temporary.delete()
            }
        }
        // Сессия ограничена своим appPackageName; путь через файл сохраняет то же ограничение.
        @Suppress("DEPRECATION") // Этот overload остается доступен на всем поддерживаемом диапазоне API 28+.
        val archive = context.packageManager.getPackageArchiveInfo(staged.absolutePath, 0)
        if (archive?.packageName != context.packageName) {
            staged.delete()
            throw IllegalArgumentException("APK is not an update for this application")
        }
        val uri = FileProvider.getUriForFile(context, context.packageName + PROVIDER_SUFFIX, staged)
        return Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, APK_MEDIA_TYPE)
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            clipData = ClipData.newRawUri("APK", uri)
        }
    }

    override fun clearSystemPackage() {
        val directory = File(context.cacheDir, SYSTEM_FOLDER)
        directory.listFiles()?.forEach { if (it.isFile) it.delete() }
        directory.delete()
    }

    private fun verified(file: File, sha256: String, size: Long): Boolean {
        if (!file.isFile || file.length() != size) return false
        val digest = MessageDigest.getInstance("SHA-256")
        file.inputStream().use { input ->
            val buffer = ByteArray(DEFAULT_BUFFER_SIZE)
            var read = 0L
            while (true) {
                val count = input.read(buffer)
                if (count < 0) break
                if (count.toLong() > size - read) return false
                digest.update(buffer, 0, count)
                read += count
            }
            if (read != size) return false
        }
        return digest.digest().joinToString("") { (it.toInt() and 0xff).toString(16).padStart(2, '0') } == sha256
    }

    private fun statusReceiver(id: Int): IntentSender {
        val status = Intent(context, UpdateInstallReceiver::class.java).setAction(UpdateInstallReceiver.ACTION_STATUS)
        // Изменяемый: Android дописывает в него статус сессии и новое окно подтверждения.
        val pending = PendingIntentCompat.getBroadcast(context, id, status, 0, true)
            ?: error("Нет PendingIntent для итога установки")
        return pending.intentSender
    }

    private companion object {
        const val APK_NAME = "base.apk"
        const val SYSTEM_FOLDER = "update-install"
        const val PROVIDER_SUFFIX = ".update-files"
        const val APK_MEDIA_TYPE = "application/vnd.android.package-archive"
    }
}

/**
 * Итог сессии установки обновления от Android: номер сессии, статус, окно подтверждения (у «нужно действие пользователя») и
 * текст ошибки — в [AppUpdates]. Приемник не экспортируется: присылает только PendingIntent приложения из [PackageApkInstaller].
 */
class UpdateInstallReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != ACTION_STATUS) {
            return
        }

        // При холодном запуске нужно прочитать сохраненную сессию. Android держит процесс, пока это не закончено.
        val pending = goAsync()
        try {
            EntryPointAccessors.fromApplication(context.applicationContext, AppEntryPoint::class.java).updates().installStatus(
                intent.getIntExtra(PackageInstaller.EXTRA_SESSION_ID, -1),
                intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE),
                IntentCompat.getParcelableExtra(intent, Intent.EXTRA_INTENT, Intent::class.java),
                intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE),
                if (intent.hasExtra(EXTRA_VERIFICATION_FAILURE_REASON)) intent.getIntExtra(EXTRA_VERIFICATION_FAILURE_REASON, 0) else null,
            ).invokeOnCompletion { pending.finish() }
        } catch (e: Exception) {
            pending.finish()
            throw e
        }
    }

    companion object {
        const val ACTION_STATUS = "com.privategateway.client.UPDATE_STATUS"
        // Публичное имя extra API 36.1; строка позволяет читать дополнительную причину и при compileSdk 36.
        private const val EXTRA_VERIFICATION_FAILURE_REASON = "android.content.pm.extra.DEVELOPER_VERIFICATION_FAILURE_REASON"
    }
}
