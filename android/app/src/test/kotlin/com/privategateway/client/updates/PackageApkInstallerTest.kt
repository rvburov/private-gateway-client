package com.privategateway.client.updates

import android.content.Context
import android.content.Intent
import android.content.pm.PackageInfo
import android.content.pm.PackageInstaller
import androidx.core.content.FileProvider
import androidx.test.core.app.ApplicationProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import org.junit.After
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config
import java.io.File
import java.io.FileNotFoundException
import java.security.MessageDigest
import kotlin.test.assertContentEquals
import kotlin.test.assertEquals
import kotlin.test.assertFailsWith
import kotlin.test.assertFalse
import kotlin.test.assertTrue

/** Восстановление опирается на собственные сессии PackageInstaller, а не только на число из настроек. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [28, 31, 34, 35, 36])
class PackageApkInstallerTest {
    private lateinit var context: Context
    private lateinit var bridge: PackageApkInstaller
    private lateinit var apk: File
    private val bytes = "verified update fixture".toByteArray()
    private val sha256 = MessageDigest.getInstance("SHA-256").digest(bytes)
        .joinToString("") { (it.toInt() and 0xff).toString(16).padStart(2, '0') }

    @Before
    fun prepare() {
        context = ApplicationProvider.getApplicationContext()
        bridge = PackageApkInstaller(context)
        bridge.clearSystemPackage()
        // У Robolectric каждый тест имеет новый dataDir при том же authority. Новый provider сбрасывает кеш корней.
        context.contentResolver.acquireContentProviderClient(context.packageName + ".update-files")!!.close()
        apk = File.createTempFile("update-source-", ".apk", context.noBackupFilesDir).apply { writeBytes(bytes) }
        // Проверка SHA использует настоящие байты; PackageManager теста задает сведения об APK отдельно.
        shadowOf(context.packageManager).setPackageArchiveInfo(stagedPath(), PackageInfo().apply { packageName = context.packageName })
    }

    @After
    fun clean() {
        bridge.clearSystemPackage()
        apk.delete()
    }

    @Test
    fun `only live own sessions targeting this app can be restored`() {
        val installer = context.packageManager.packageInstaller
        val own = bridge.open(128)
        val anotherPackage = installer.createSession(PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL).apply {
            setAppPackageName("com.example.another")
        })
        try {
            assertTrue(bridge.owns(own))
            assertFalse(bridge.owns(anotherPackage), "даже собственная сессия другого пакета не является обновлением клиента")
            assertFalse(bridge.owns(Int.MAX_VALUE))
            bridge.abandon(own)
            assertFalse(bridge.owns(own))
        } finally {
            installer.abandonSession(anotherPackage)
        }
    }

    @Test
    fun `system handoff exposes verified bytes with only a read grant and does not create a session`() {
        val sessions = context.packageManager.packageInstaller.mySessions.map { it.sessionId }
        val intent = bridge.systemIntent(apk, sha256, bytes.size.toLong())
        val uri = requireNotNull(intent.data)
        assertEquals(Intent.ACTION_VIEW, intent.action)
        assertEquals("content", uri.scheme)
        assertEquals(context.packageName + ".update-files", uri.authority)
        assertEquals("application/vnd.android.package-archive", intent.type)
        assertTrue(intent.flags and Intent.FLAG_GRANT_READ_URI_PERMISSION != 0)
        assertEquals(0, intent.flags and Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
        assertEquals(0, intent.flags and Intent.FLAG_GRANT_PREFIX_URI_PERMISSION)
        assertEquals(uri, intent.clipData?.getItemAt(0)?.uri)
        context.contentResolver.openInputStream(uri)!!.use { assertContentEquals(bytes, it.readBytes()) }
        assertContentEquals(bytes, apk.readBytes(), "сохраненный APK не переносится и не удаляется")
        assertEquals(sessions, context.packageManager.packageInstaller.mySessions.map { it.sessionId })
    }

    @Test
    fun `a valid handoff copy is reused and stays readable until confirmed cleanup`() {
        val first = bridge.systemIntent(apk, sha256, bytes.size.toLong())
        apk.delete()
        val again = bridge.systemIntent(apk, sha256, bytes.size.toLong())
        assertEquals(first.data, again.data)
        context.contentResolver.openInputStream(again.data!!)!!.use { assertContentEquals(bytes, it.readBytes()) }
        bridge.clearSystemPackage()
        assertFailsWith<FileNotFoundException> { context.contentResolver.openInputStream(first.data!!)?.close() }
    }

    @Test
    fun `corrupted handoff bytes are rebuilt from the authoritative verified package`() {
        val first = bridge.systemIntent(apk, sha256, bytes.size.toLong())
        val staged = File(context.cacheDir, "update-install").listFiles()!!.single()
        staged.writeBytes(bytes.map { (it + 1).toByte() }.toByteArray())
        val again = bridge.systemIntent(apk, sha256, bytes.size.toLong())
        assertEquals(first.data, again.data)
        context.contentResolver.openInputStream(again.data!!)!!.use { assertContentEquals(bytes, it.readBytes()) }
    }

    @Test
    fun `wrong digest and size do not expose an apk or leave partial staging files`() {
        shadowOf(context.packageManager).setPackageArchiveInfo(stagedPath("0".repeat(64)), PackageInfo().apply { packageName = context.packageName })
        assertFailsWith<IllegalArgumentException> { bridge.systemIntent(apk, "0".repeat(64), bytes.size.toLong()) }
        assertTrue(File(context.cacheDir, "update-install").listFiles().orEmpty().isEmpty())
        assertFailsWith<IllegalArgumentException> { bridge.systemIntent(apk, sha256, bytes.size.toLong() + 1) }
        assertTrue(File(context.cacheDir, "update-install").listFiles().orEmpty().isEmpty())
        assertContentEquals(bytes, apk.readBytes())
    }

    @Test
    fun `provider cannot issue a content uri for files outside the dedicated handoff directory`() {
        val private = File(context.filesDir, "provider-private.txt").apply { writeText("private fixture") }
        val unrelatedCache = File(context.cacheDir, "provider-unrelated.txt").apply { writeText("another cache fixture") }
        try {
            for (file in listOf(private, unrelatedCache)) {
                assertFailsWith<IllegalArgumentException> { FileProvider.getUriForFile(context, context.packageName + ".update-files", file) }
            }
        } finally {
            private.delete()
            unrelatedCache.delete()
        }
    }

    @Test
    fun `an archive for another app or an unreadable archive cannot be handed to android`() {
        shadowOf(context.packageManager).setPackageArchiveInfo(stagedPath(), PackageInfo().apply { packageName = "com.example.another" })
        assertFailsWith<IllegalArgumentException> { bridge.systemIntent(apk, sha256, bytes.size.toLong()) }
        shadowOf(context.packageManager).setPackageArchiveInfo(stagedPath(), null)
        assertFailsWith<IllegalArgumentException> { bridge.systemIntent(apk, sha256, bytes.size.toLong()) }
        assertContentEquals(bytes, apk.readBytes(), "отказ не удаляет сохраненный исходный пакет")
        assertTrue(File(context.cacheDir, "update-install").listFiles().orEmpty().isEmpty())
    }

    @Test
    fun `handoff provider rejects writes and deletion even from its own process`() {
        val uri = bridge.systemIntent(apk, sha256, bytes.size.toLong()).data!!
        for (mode in listOf("w", "rw", "rwt", "wa")) {
            assertFailsWith<FileNotFoundException> { context.contentResolver.openFileDescriptor(uri, mode)?.close() }
        }
        assertFailsWith<UnsupportedOperationException> { context.contentResolver.delete(uri, null, null) }
        context.contentResolver.openInputStream(uri)!!.use { assertContentEquals(bytes, it.readBytes()) }
    }

    private fun stagedPath(sha: String = sha256): String = File(File(context.cacheDir, "update-install"), "update-$sha.apk").absolutePath
}
