package com.privategateway.client.updates

import android.content.Context
import android.content.Intent
import android.content.pm.PackageInstaller
import android.provider.Settings
import androidx.datastore.core.DataStore
import androidx.datastore.preferences.core.PreferenceDataStoreFactory
import androidx.datastore.preferences.core.Preferences
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.intPreferencesKey
import androidx.datastore.preferences.core.longPreferencesKey
import androidx.test.core.app.ApplicationProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.privategateway.client.account.UpdatesFeedSource
import com.privategateway.client.core.account.UpdatesFeed
import com.privategateway.client.core.updates.ApkDownload
import com.privategateway.client.data.SettingsRepository
import com.privategateway.client.data.UpdateInstallation
import com.privategateway.client.vpn.TunnelJournal
import com.privategateway.client.waitForAsync
import com.sun.net.httpserver.HttpServer
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.job
import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import org.junit.runner.RunWith
import java.io.File
import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.Signature
import java.security.spec.ECGenParameterSpec
import java.util.Base64
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.CopyOnWriteArraySet
import java.util.concurrent.atomic.AtomicInteger
import kotlin.test.assertContentEquals
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertNull
import kotlin.test.assertTrue

/**
 * Обновление приложения: проверка по ленте сайта (подпись тестовым ключом), не чаще раза в 12 часов при показе окна, загрузка
 * по билету с локального сервера 127.0.0.1 со сверкой размера и SHA-256, разрешение «Установка неизвестных приложений» и сессия
 * установщика Android — без сети и устройства.
 */
@RunWith(AndroidJUnit4::class)
class AppUpdatesTest {
    @get:Rule
    val folder = TemporaryFolder()

    private val context = ApplicationProvider.getApplicationContext<Context>()
    private val scope = CoroutineScope(Dispatchers.IO + SupervisorJob())
    private val server = HttpServer.create(InetSocketAddress(InetAddress.getLoopbackAddress(), 0), 0).apply { start() }
    private val files = "http://127.0.0.1:${server.address.port}/api/app/updates/files/"
    private val key: KeyPair = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair()
    private val pem = "-----BEGIN PUBLIC KEY-----\n" + Base64.getEncoder().encodeToString(key.public.encoded) + "\n-----END PUBLIC KEY-----\n"
    private val apk = ByteArray(300 * 1024) { (it * 7 + 3).toByte() }
    private val journal = TunnelJournal()
    private val site = Site()
    private val installer = Installer()
    private val instances = mutableListOf<AppUpdates>()
    private lateinit var store: DataStore<Preferences>
    private lateinit var settings: SettingsRepository

    /** Сервер файлов: что он отдает по билету, сколько раз спросили и какие билеты уже истекли. */
    @Volatile
    private var served: ByteArray = apk
    private val downloads = AtomicInteger()
    private val expired = CopyOnWriteArraySet<String>()
    private val tickets = AtomicInteger()

    @Volatile
    private var allowed = true

    @Volatile
    private var now = 1_800_000_000_000L

    /** Лента сайта без сети: ответ задает тест, что спросили (канал) — в [channels]. */
    private class Site : UpdatesFeedSource {
        @Volatile
        var answer: suspend () -> UpdatesFeed = { UpdatesFeed.Unreachable }
        val channels = CopyOnWriteArrayList<String>()

        override suspend fun updates(channel: String): UpdatesFeed {
            channels += channel
            return answer()
        }
    }

    /** Установщик Android без Android: номера сессий, записанные APK и брошенные сессии. */
    private class Installer : ApkInstaller {
        val sessions = CopyOnWriteArrayList<Int>()
        val committed = CopyOnWriteArrayList<ByteArray>()
        val abandoned = CopyOnWriteArrayList<Int>()
        val active = CopyOnWriteArraySet<Int>()
        val resumed = CopyOnWriteArrayList<Int>()
        val systemRequests = CopyOnWriteArrayList<Triple<ByteArray, String, Long>>()
        val systemCleanups = AtomicInteger()

        @Volatile
        var systemFailure: Exception? = null

        @Volatile
        var cleanupFailure: Exception? = null

        @Volatile
        var resumeFailure: Exception? = null

        @Volatile
        var failure: Exception? = null

        override fun open(size: Long): Int = (41 + sessions.size).also { sessions += it; active += it }

        override fun commit(id: Int, apk: File) {
            failure?.let { throw it }
            committed += apk.readBytes()
        }

        override fun abandon(id: Int) {
            abandoned += id
            active -= id
        }

        override fun owns(id: Int): Boolean = id in active

        override fun resume(id: Int) {
            check(owns(id))
            resumeFailure?.let { throw it }
            resumed += id
        }

        override fun systemIntent(apk: File, sha256: String, size: Long): Intent {
            systemFailure?.let { throw it }
            systemRequests += Triple(apk.readBytes(), sha256, size)
            return Intent("test.verified.system.installer")
        }

        override fun clearSystemPackage() {
            systemCleanups.incrementAndGet()
            cleanupFailure?.let { throw it }
        }
    }

    @Before
    fun create() {
        File(context.noBackupFilesDir, "updates").deleteRecursively()
        store = PreferenceDataStoreFactory.create(scope = scope) { folder.root.resolve("settings.preferences_pb") }
        settings = SettingsRepository(store)
        server.createContext("/api/app/updates/files/") { exchange ->
            downloads.incrementAndGet()
            val ticket = exchange.requestURI.path.substringAfterLast('/')
            val (status, body) = if (ticket in expired) 403 to """{"error":{"code":"ticket_expired"}}""".toByteArray() else 200 to served
            exchange.sendResponseHeaders(status, body.size.toLong())
            exchange.responseBody.use { it.write(body) }
        }
    }

    @After
    fun close() {
        instances.forEach { it.close() }
        server.stop(0)
        runBlocking { scope.coroutineContext.job.cancelAndJoin() }
    }

    /** Что фоновая проверка сказала уведомлением. */
    private val alerted = CopyOnWriteArrayList<String>()

    /** Обновления «процесса» на общих настройках: новый вызов — перезапуск приложения. */
    private fun updates(repository: SettingsRepository = settings): AppUpdates = AppUpdates(
        context,
        site,
        repository,
        installer,
        journal,
        object : UpdateAlerts {
            override suspend fun available(version: String) {
                alerted += version
            }
        },
    ).also {
        it.clock = { now }
        it.installed = "0.2.1"
        it.packageVersion = { it.installed }
        it.keys = { listOf(pem) }
        it.files = files
        it.canInstall = { allowed }
        it.download = ApkDownload(timeoutMs = 5_000, pause = {})
        it.retryPause = {}
        instances += it
    }

    private fun sha256(bytes: ByteArray) = MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }

    /** Лента с одним выпуском: манифест подписан тестовым ключом, у каждого запроса — новый билет на APK. */
    private fun feed(version: String = "0.3.0", rollout: Int = 100, revision: Long = 1): UpdatesFeed {
        val manifest = ("""{"version":"$version","channel":"stable","rollout":$rollout,"revision":$revision,"published":"2026-11-13T00:00:00Z",""" +
            """"notes":"https://private-gateway.duckdns.org/downloads","highlights":["Обновления с сайта"],""" +
            """"assets":{"android-apk":{"file":"PrivateGateway-$version-android.apk","sha256":"${sha256(apk)}","size":${apk.size}}}}""").toByteArray()
        val signature = Base64.getEncoder().encodeToString(Signature.getInstance("SHA256withECDSA").run { initSign(key.private); update(manifest); sign() })
        val ticket = "ticket-" + tickets.incrementAndGet()
        return UpdatesFeed.Ok(
            """{"releases":[{"version":"$version","channel":"stable","manifest":"${Base64.getEncoder().encodeToString(manifest)}",""" +
                """"signature":"$signature","files":{"android-apk":{"url":"$files$ticket","expires_at":"2026-11-13T10:30:00Z"}}}]}""",
        )
    }

    private fun <T> wait(block: suspend () -> T): T = waitForAsync(block)

    private val cached: File get() = File(context.noBackupFilesDir, "updates/update.apk")

    @Test
    fun `background check finds a new version when due and says so, and nothing newer is silent`() {
        site.answer = { feed() }
        val updates = updates()
        wait { updates.backgroundCheck() }
        assertEquals(1, site.channels.size, "в фоне — та же лента сайта")
        assertEquals(listOf("0.3.0"), alerted, "найдено новее установленного — уведомление")
        assertEquals(UpdateStatus.Available, updates.state.value.status)

        // Не пора (12 часов не прошли) — сайт не спрашивается, но найденное раньше снова передается: повтор отсекает уведомитель.
        wait { updates.backgroundCheck() }
        assertEquals(1, site.channels.size)
        assertEquals(listOf("0.3.0", "0.3.0"), alerted)

        // Новее нет — молчит.
        alerted.clear()
        now += 12 * 60 * 60_000L
        site.answer = { feed("0.2.1") }
        wait { updates.backgroundCheck() }
        assertEquals(2, site.channels.size)
        assertEquals(emptyList(), alerted)
    }

    @Test
    fun `download checked against the signed manifest goes to the android installer`() {
        site.answer = { feed() }
        val updates = updates()
        wait { updates.check()!!.join() }
        val offer = updates.state.value
        assertEquals(UpdateStatus.Available, offer.status)
        assertEquals("0.3.0", offer.version)
        assertEquals(listOf("Обновления с сайта"), offer.highlights)
        assertEquals("https://private-gateway.duckdns.org/downloads", offer.notes)

        wait { updates.install()!!.join() }
        val view = updates.state.value
        assertEquals(InstallStep.Installing, view.step)
        assertEquals(apk.size.toLong(), view.total)
        assertContentEquals(apk, installer.committed.single())
        assertEquals(2, site.channels.size, "перед загрузкой — свежая лента: билет живет 30 минут")
        assertContentEquals(apk, cached.readBytes(), "APK сохранен до подтвержденного успеха Android")
        assertFalse(journal.entries.value.any { "ticket-" in it.message }, "билетов в журнале нет")

        // Android просит подтверждения — его откроет окно, когда оно на экране.
        val confirm = Intent("android.content.pm.action.CONFIRM_INSTALL")
        val session = installer.sessions.single()
        wait { updates.installStatus(session, PackageInstaller.STATUS_PENDING_USER_ACTION, confirm, null).join() }
        assertEquals(confirm, updates.prompts.value)
        updates.prompted(confirm)
        assertNull(updates.prompts.value)

        // ABORTED не доказывает отказ пользователя: файл сохранен, но карточка должна показать прерывание.
        wait { updates.installStatus(session, PackageInstaller.STATUS_FAILURE_ABORTED, null, null).join() }
        assertEquals(InstallStep.Ready, updates.state.value.step)
        assertEquals(UpdateStatus.Available, updates.state.value.status)
        assertEquals(InstallProblem.Interrupted, updates.state.value.installProblem)
    }

    @Test
    fun `android abort keeps a visible failure and the sanitized platform reason`() {
        site.answer = { feed() }
        val updates = updates()
        wait { updates.install()!!.join() }
        val id = installer.sessions.single()
        wait { updates.installStatus(id, PackageInstaller.STATUS_FAILURE_ABORTED, null,
            "INSTALL_FAILED_ABORTED: https://example.com/private?token=never-export-this\nverification refused", 7).join() }
        assertEquals(InstallStep.Ready, updates.state.value.step)
        assertEquals(InstallProblem.Interrupted, updates.state.value.installProblem)
        assertTrue(File(context.noBackupFilesDir, "updates/update.apk").isFile)
        assertTrue(journal.entries.value.any { "interrupted status=3 verification=7" in it.message && "INSTALL_FAILED_ABORTED" in it.message })
        assertFalse(journal.entries.value.any { "never-export-this" in it.message || "update install  cancelled" in it.message })
        assertFalse(installer.owns(id), "терминальная сессия не остается параллельно запасному способу")
    }

    @Test
    fun `system installer uses the same verified apk offline without another session or download`() {
        site.answer = { feed() }
        val updates = updates()
        wait { updates.install()!!.join() }
        wait { updates.installStatus(installer.sessions.single(), PackageInstaller.STATUS_FAILURE_ABORTED, null, "interrupted").join() }
        val beforeRequests = site.channels.size
        site.answer = { UpdatesFeed.Unreachable }
        wait { updates.installWithSystem()!!.join() }
        val request = installer.systemRequests.single()
        assertContentEquals(apk, request.first)
        assertEquals(sha256(apk), request.second)
        assertEquals(apk.size.toLong(), request.third)
        assertEquals(beforeRequests, site.channels.size)
        assertEquals(1, downloads.get())
        assertEquals(1, installer.sessions.size)
        assertTrue(installer.resumed.isEmpty())
        assertEquals("test.verified.system.installer", updates.prompts.value?.action)
        assertEquals(InstallStep.Ready, updates.state.value.step, "внешний установщик не выдает себя за собственную сессию")
        assertEquals(InstallProblem.Interrupted, updates.state.value.installProblem)
    }

    @Test
    fun `system installer never receives a cached apk altered after its first verification`() {
        site.answer = { feed() }
        val updates = updates()
        wait { updates.install()!!.join() }
        wait { updates.installStatus(installer.sessions.single(), PackageInstaller.STATUS_FAILURE_ABORTED, null, null).join() }
        val cached = File(context.noBackupFilesDir, "updates/update.apk")
        cached.writeBytes(apk.copyOf().also { it[123] = (it[123] + 1).toByte() })
        wait { updates.installWithSystem()!!.join() }
        assertEquals(InstallStep.BadFile, updates.state.value.step)
        assertTrue(installer.systemRequests.isEmpty())
        assertNull(updates.prompts.value)
        assertEquals(1, downloads.get())
    }

    @Test
    fun `system installer cannot bypass installation permission or repeat a queued prompt`() {
        site.answer = { feed() }
        val updates = updates()
        assertNull(updates.installWithSystem())
        wait { updates.install()!!.join() }
        assertNull(updates.installWithSystem(), "живая первая сессия не запускает второй установщик")
        wait { updates.installStatus(installer.sessions.single(), PackageInstaller.STATUS_FAILURE_ABORTED, null, null).join() }
        allowed = false
        wait { updates.installWithSystem()!!.join() }
        val permission = updates.prompts.value!!
        assertEquals(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, permission.action)
        assertTrue(installer.systemRequests.isEmpty())
        assertNull(updates.installWithSystem(), "поставленный в очередь системный экран не дублируется")
        updates.prompted(permission)
        allowed = true
        wait { updates.installWithSystem()!!.join() }
        assertEquals(1, installer.systemRequests.size)
    }

    @Test
    fun `a session retry cannot displace the chosen file installer while Android checks permission`() {
        site.answer = { feed() }
        val updates = updates()
        wait { updates.install()!!.join() }
        wait { updates.installStatus(installer.sessions.single(), PackageInstaller.STATUS_FAILURE_ABORTED, null, null).join() }
        val entered = CompletableDeferred<Unit>()
        val release = CompletableDeferred<Unit>()
        val calls = AtomicInteger()
        updates.canInstall = {
            if (calls.incrementAndGet() == 1) {
                entered.complete(Unit)
                runBlocking { release.await() }
            }
            true
        }
        val pending = updates.installWithSystem()!!
        try {
            wait { entered.await() }
            assertNull(updates.install(), "повтор через сессию не сбрасывает выбранную файловую установку")
            assertNull(updates.installWithSystem(), "ожидание Android не открывает второе окно")
        } finally {
            release.complete(Unit)
            wait { pending.join() }
        }
        assertEquals(1, installer.sessions.size)
        assertEquals(1, installer.systemRequests.size)
        assertEquals(1, downloads.get())
    }

    @Test
    fun `returning from the system window is not success until Android reports the installed version`() {
        site.answer = { feed() }
        val updates = updates()
        wait { updates.install()!!.join() }
        wait { updates.installStatus(installer.sessions.single(), PackageInstaller.STATUS_FAILURE_ABORTED, null, null).join() }
        wait { updates.installWithSystem()!!.join() }
        updates.prompted(updates.prompts.value!!)
        val cached = File(context.noBackupFilesDir, "updates/update.apk")
        wait { updates.windowShown().join() }
        assertEquals(UpdateStatus.Available, updates.state.value.status)
        assertEquals(InstallProblem.Interrupted, updates.state.value.installProblem)
        assertTrue(cached.exists(), "закрытие окна Android не удаляет файл")
        assertEquals(0, installer.systemCleanups.get())
        updates.packageVersion = { "0.3.0" }
        wait { updates.windowShown().join() }
        assertEquals(UpdateStatus.UpToDate, updates.state.value.status)
        assertNull(updates.state.value.installProblem)
        assertFalse(cached.exists())
        assertEquals(1, installer.systemCleanups.get())
    }

    @Test
    fun `failed system handoff preserves the authoritative apk and known success ignores staging cleanup errors`() {
        site.answer = { feed() }
        val updates = updates()
        wait { updates.install()!!.join() }
        val id = installer.sessions.single()
        wait { updates.installStatus(id, PackageInstaller.STATUS_FAILURE, null, "platform rejected").join() }
        assertEquals(InstallProblem.Rejected, updates.state.value.installProblem)
        installer.systemFailure = IOException("staging unavailable")
        wait { updates.installWithSystem()!!.join() }
        assertEquals(InstallStep.Failed, updates.state.value.step)
        assertEquals(InstallProblem.Rejected, updates.state.value.installProblem)
        assertTrue(File(context.noBackupFilesDir, "updates/update.apk").exists())
        installer.systemFailure = null
        wait { updates.installWithSystem()!!.join() }
        updates.prompted(updates.prompts.value!!)
        installer.cleanupFailure = IOException("busy cache")
        updates.packageVersion = { "0.3.0" }
        wait { updates.windowShown().join() }
        assertEquals(UpdateStatus.UpToDate, updates.state.value.status)
        assertEquals(InstallStep.None, updates.state.value.step)
    }

    @Test
    fun `session commit rejection still offers the same verified file to the system installer`() {
        site.answer = { feed() }
        installer.failure = SecurityException("session rejected")
        val updates = updates()
        wait { updates.install()!!.join() }
        assertEquals(InstallProblem.Rejected, updates.state.value.installProblem)
        assertEquals(InstallStep.Failed, updates.state.value.step)
        wait { updates.installWithSystem()!!.join() }
        assertEquals(1, installer.systemRequests.size)
        assertContentEquals(apk, installer.systemRequests.single().first)
        assertEquals(1, downloads.get())
    }

    @Test
    fun `cold session resume rejection restores the verified bytes for the system installer`() {
        site.answer = { feed() }
        val first = updates()
        wait { first.install()!!.join() }
        first.close()
        installer.resumeFailure = SecurityException("resume rejected")
        val again = updates()
        wait { again.windowShown().join() }
        assertEquals(InstallProblem.Rejected, again.state.value.installProblem)
        assertEquals(InstallStep.Ready, again.state.value.step)
        assertEquals(apk.size.toLong(), again.state.value.received)
        wait { again.installWithSystem()!!.join() }
        assertEquals(1, installer.systemRequests.size)
        assertEquals(1, downloads.get())
        assertEquals(installer.sessions.toList(), installer.abandoned.toList())
    }

    @Test
    fun `a file that does not match the manifest is deleted and never installed`() {
        site.answer = { feed() }
        served = apk.copyOf().also { it[100] = (it[100] + 1).toByte() }
        val updates = updates()
        wait { updates.check()!!.join() }
        wait { updates.install()!!.join() }
        assertEquals(InstallStep.BadFile, updates.state.value.step)
        assertEquals(emptyList(), installer.committed.toList())
        assertFalse(cached.exists())
        assertTrue(journal.entries.value.any { "file does not match the manifest: sha256" in it.message })
    }

    @Test
    fun `network failure retains partial progress and a fresh process resumes only on request`() {
        val split = apk.size / 3
        var interrupted = true
        val ranges = CopyOnWriteArrayList<String>()
        server.removeContext("/api/app/updates/files/")
        server.createContext("/api/app/updates/files/") { exchange ->
            downloads.incrementAndGet()
            if (interrupted) {
                exchange.sendResponseHeaders(200, 0)
                exchange.responseBody.use { it.write(apk, 0, split) }
            } else {
                ranges += exchange.requestHeaders.getFirst("Range").orEmpty()
                exchange.responseHeaders.add("Content-Range", "bytes $split-${apk.size - 1}/${apk.size}")
                exchange.sendResponseHeaders(206, (apk.size - split).toLong())
                exchange.responseBody.use { it.write(apk, split, apk.size - split) }
            }
        }
        site.answer = { feed() }
        val first = updates()
        val pauses = mutableListOf<Long>()
        first.download = ApkDownload(timeoutMs = 5_000, pause = {
            pauses += it
            assertEquals(InstallStep.Waiting, first.state.value.step)
            assertEquals(split.toLong(), first.state.value.received)
        })
        wait { first.check()!!.join() }
        wait { first.install()!!.join() }
        assertEquals(InstallStep.Failed, first.state.value.step)
        assertEquals(6, downloads.get())
        assertEquals(listOf(5_000L, 15_000L, 30_000L, 60_000L, 60_000L), pauses)
        assertEquals(split.toLong(), cached.length())
        assertEquals(emptyList(), installer.committed.toList())
        first.close()

        val again = updates()
        val checks = site.channels.size
        wait { again.windowShown().join() }
        assertEquals(InstallStep.Failed, again.state.value.step)
        assertEquals(split.toLong(), again.state.value.received)
        assertEquals(checks, site.channels.size, "восстановление не начинает загрузку само")
        assertEquals(6, downloads.get())
        interrupted = false
        wait { again.install()!!.join() }
        assertEquals(InstallStep.Installing, again.state.value.step)
        assertEquals(listOf("bytes=$split-"), ranges.toList())
        assertContentEquals(apk, installer.committed.single())
    }

    @Test
    fun `verified apk survives an installer refusal and is restored offline for explicit installation`() {
        site.answer = { feed() }
        installer.failure = IOException("test refusal")
        val first = updates()
        wait { first.check()!!.join() }
        wait { first.install()!!.join() }
        assertEquals(InstallStep.Failed, first.state.value.step)
        assertContentEquals(apk, cached.readBytes())
        assertEquals(emptyList(), installer.committed.toList())
        first.close()
        site.answer = { UpdatesFeed.Unreachable }
        val again = updates()
        val checks = site.channels.size
        wait { again.windowShown().join() }
        assertEquals(InstallStep.Ready, again.state.value.step)
        assertEquals(checks, site.channels.size)
        assertEquals(1, downloads.get())
        assertEquals(emptyList(), installer.committed.toList(), "восстановление готовности не устанавливает APK")
        wait { again.check()!!.join() }
        assertEquals(InstallStep.Ready, again.state.value.step, "недоступная лента не отменяет готовность проверенного APK")
        assertEquals(UpdateStatus.Available, again.state.value.status)
        assertEquals(1, downloads.get())
        site.answer = { UpdatesFeed.Revoked }
        wait { again.check()!!.join() }
        assertEquals(UpdateStatus.SignedOut, again.state.value.status, "отзыв входа не маскируется готовым пакетом")
        assertEquals(InstallStep.None, again.state.value.step)
        site.answer = { feed() }
        wait { again.check()!!.join() }
        assertEquals(InstallStep.Ready, again.state.value.step)
        val afterChecks = site.channels.size
        site.answer = { UpdatesFeed.Unreachable }
        installer.failure = null
        wait { again.install()!!.join() }
        assertEquals(InstallStep.Installing, again.state.value.step)
        assertContentEquals(apk, installer.committed.single())
        assertEquals(afterChecks, site.channels.size, "готовый подписанный пакет ставится без сети")
        assertEquals(1, downloads.get())
    }

    @Test
    fun `a modified cached apk is rejected during cold restoration`() {
        site.answer = { feed() }
        installer.failure = IOException("test refusal")
        val first = updates()
        wait { first.check()!!.join() }
        wait { first.install()!!.join() }
        first.close()
        cached.writeBytes(apk.copyOf().also { it[0] = (it[0] + 1).toByte() })
        val again = updates()
        wait { again.windowShown().join() }
        assertEquals(InstallStep.BadFile, again.state.value.step)
        assertFalse(cached.exists())
        assertEquals(emptyList(), installer.committed.toList())
    }

    @Test
    fun `a remembered rollout stop cannot restore a formerly verified apk`() {
        site.answer = { feed(revision = 1) }
        installer.failure = IOException("test refusal")
        val first = updates()
        wait { first.check()!!.join() }
        wait { first.install()!!.join() }
        assertTrue(cached.exists())
        site.answer = { feed(rollout = 0, revision = 2) }
        wait { first.check()!!.join() }
        assertEquals(UpdateStatus.UpToDate, first.state.value.status)
        first.close()
        site.answer = { UpdatesFeed.Unreachable }
        val again = updates()
        wait { again.windowShown().join() }
        assertEquals(UpdateStatus.UpToDate, again.state.value.status)
        assertEquals(InstallStep.None, again.state.value.step)
        assertEquals(emptyList(), installer.committed.toList())
    }

    @Test
    fun `android system failure keeps the verified apk until a confirmed successful retry`() {
        site.answer = { feed() }
        val first = updates()
        wait { first.check()!!.join() }
        wait { first.install()!!.join() }
        val id = installer.sessions.single()
        wait { first.installStatus(id, PackageInstaller.STATUS_FAILURE_STORAGE, null, "storage").join() }
        assertEquals(InstallStep.Failed, first.state.value.step)
        assertContentEquals(apk, cached.readBytes())
        assertEquals(apk.size.toLong(), first.state.value.received)
        first.close()
        site.answer = { UpdatesFeed.Unreachable }
        val again = updates()
        val checks = site.channels.size
        wait { again.windowShown().join() }
        assertEquals(InstallStep.Ready, again.state.value.step)
        wait { again.install()!!.join() }
        assertEquals(1, downloads.get())
        assertEquals(checks, site.channels.size)
        assertEquals(2, installer.committed.size)
        val retried = installer.sessions.last()
        wait { again.installStatus(retried, PackageInstaller.STATUS_SUCCESS, null, null).join() }
        assertEquals(UpdateStatus.UpToDate, again.state.value.status)
        assertFalse(cached.exists(), "подтвержденный успех очищает сохраненный пакет")
        assertFalse(File(cached.parentFile, "pending.properties").exists())
    }

    @Test
    fun `invalid signed or malformed manifests are not retried as missing connectivity`() {
        site.answer = { feed() }
        val updates = updates()
        wait { updates.check()!!.join() }
        val invalid = (feed() as UpdatesFeed.Ok).json.replace(Regex("\"signature\":\"[^\"]+\""), "\"signature\":\"invalid\"")
        val pauses = mutableListOf<Long>()
        updates.retryPause = { pauses += it }
        for (body in listOf(invalid, "{}")) {
            site.answer = { UpdatesFeed.Ok(body) }
            wait { updates.install()!!.join() }
            assertEquals(InstallStep.Failed, updates.state.value.step)
        }
        assertEquals(3, site.channels.size)
        assertTrue(pauses.isEmpty())
        assertEquals(0, downloads.get())
    }

    @Test
    fun `without the install permission android settings open and nothing is downloaded`() {
        site.answer = { feed() }
        allowed = false
        val updates = updates()
        wait { updates.check()!!.join() }
        assertNull(updates.install(), "без разрешения загрузка не начинается")
        assertEquals(InstallStep.Allow, updates.state.value.step)
        val screen = updates.prompts.value!!
        assertEquals(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, screen.action)
        assertEquals("package:" + context.packageName, screen.dataString)
        assertEquals(0, downloads.get())
        assertEquals(1, site.channels.size)

        // Пользователь разрешил в настройках Android и нажал «Скачать и установить» еще раз.
        updates.prompted(screen)
        allowed = true
        wait { updates.install()!!.join() }
        assertEquals(InstallStep.Installing, updates.state.value.step)
        assertEquals(1, downloads.get())
    }

    @Test
    fun `window shown checks at most once in 12 hours and the result survives a restart`() {
        site.answer = { feed() }
        val first = updates()
        wait { first.windowShown().join() }
        assertEquals(UpdateStatus.Available, first.state.value.status)
        assertEquals(listOf("stable"), site.channels.toList())

        now += 11 * HOUR
        wait { first.windowShown().join() }
        assertEquals(1, site.channels.size, "через 11 часов — без запроса")

        // Новый процесс: прошлый итог из настроек — сразу и без запроса.
        first.close()
        val again = updates()
        wait { again.windowShown().join() }
        assertEquals(1, site.channels.size)
        assertEquals(UpdateStatus.Available, again.state.value.status)
        assertEquals("0.3.0", again.state.value.version)

        now += 2 * HOUR
        wait { again.windowShown().join() }
        assertEquals(2, site.channels.size, "прошло 13 часов — проверка снова")

        wait { again.check()!!.join() }
        assertEquals(3, site.channels.size, "«Проверить» — сразу")
    }

    @Test
    fun `a failed check waits 30 minutes, a check without a sign-in waits for nothing`() {
        site.answer = { UpdatesFeed.Unreachable }
        val updates = updates()
        wait { updates.windowShown().join() }
        assertEquals(UpdateStatus.Failed, updates.state.value.status)
        now += 10 * MINUTE
        wait { updates.windowShown().join() }
        assertEquals(1, site.channels.size, "после неудачи — не на каждом показе окна")

        now += 25 * MINUTE
        site.answer = { UpdatesFeed.SignedOut }
        wait { updates.windowShown().join() }
        assertEquals(2, site.channels.size)
        assertEquals(UpdateStatus.SignedOut, updates.state.value.status, "после отзыва доступа карточка просит войти")

        site.answer = { feed() }
        wait { updates.windowShown().join() }
        assertEquals(3, site.channels.size, "без входа сайт не спрашивали — вошли, и проверка сразу")
        assertEquals(UpdateStatus.Available, updates.state.value.status)
    }

    @Test
    fun `the check by itself follows the rollout, the button does not`() {
        runBlocking { store.edit { it[intPreferencesKey("update_bucket")] = 50 } }
        site.answer = { feed(rollout = 50) }
        val updates = updates()
        wait { updates.windowShown().join() }
        assertEquals(UpdateStatus.UpToDate, updates.state.value.status, "раскатка 50 % до номера 50 еще не дошла")
        wait { updates.check()!!.join() }
        assertEquals(UpdateStatus.Available, updates.state.value.status, "по кнопке — видно")

        site.answer = { feed(rollout = 51, revision = 2) }
        now += 13 * HOUR
        wait { updates.windowShown().join() }
        assertEquals(UpdateStatus.Available, updates.state.value.status)
        assertEquals(3, site.channels.size)
    }

    @Test
    fun `rollout stopped right before the download installs nothing`() {
        site.answer = { feed() }
        val updates = updates()
        wait { updates.check()!!.join() }
        site.answer = { feed(rollout = 0, revision = 2) }
        wait { updates.install()!!.join() }
        assertEquals(UpdateStatus.UpToDate, updates.state.value.status)
        assertEquals(InstallStep.None, updates.state.value.step)
        assertEquals(0, downloads.get())
        assertEquals(emptyList(), installer.committed.toList())
    }

    @Test
    fun `an expired ticket takes the feed again once`() {
        site.answer = { feed() }
        val updates = updates()
        wait { updates.check()!!.join() }
        // Билет второй ленты (перед загрузкой) истек — третья лента дает новый.
        expired += "ticket-2"
        wait { updates.install()!!.join() }
        assertEquals(InstallStep.Installing, updates.state.value.step)
        assertEquals(2, downloads.get())
        assertEquals(3, site.channels.size)
        assertContentEquals(apk, installer.committed.single())
    }

    @Test
    fun `expired tickets cannot exceed six file attempts`() {
        site.answer = { feed() }
        val updates = updates()
        wait { updates.check()!!.join() }
        expired += (2..7).map { "ticket-$it" }
        wait { updates.install()!!.join() }
        assertEquals(InstallStep.Failed, updates.state.value.step)
        assertEquals(6, downloads.get())
        assertEquals(emptyList(), installer.committed.toList())
    }

    @Test
    fun `android refusing the session retains a verified file for an offline retry`() {
        site.answer = { feed() }
        installer.failure = IOException("нет места")
        val updates = updates()
        wait { updates.check()!!.join() }
        wait { updates.install()!!.join() }
        assertEquals(InstallStep.Failed, updates.state.value.step)
        assertContentEquals(apk, cached.readBytes())
        assertTrue(journal.entries.value.any { "update install  failed IOException" in it.message })
        installer.failure = null
        site.answer = { UpdatesFeed.Unreachable }
        wait { updates.install()!!.join() }
        assertEquals(InstallStep.Installing, updates.state.value.step)
        assertEquals(1, downloads.get(), "отказ установщика не требует повторной загрузки")
    }

    @Test
    fun `continuing a completed download resumes android without a second download or abandoning its session`() {
        site.answer = { feed() }
        val updates = updates()
        wait { updates.install()!!.join() }
        val id = installer.sessions.single()
        val firstConfirmation = Intent("first confirmation")
        wait { updates.installStatus(id, PackageInstaller.STATUS_PENDING_USER_ACTION, firstConfirmation, null).join() }
        updates.prompted(firstConfirmation)

        wait { updates.install()!!.join() }
        assertEquals(1, downloads.get(), "APK уже у Android — повторного запроса файла нет")
        assertEquals(listOf(id), installer.sessions.toList())
        assertEquals(listOf(id), installer.resumed.toList())
        assertTrue(installer.abandoned.isEmpty())
        assertNull(updates.prompts.value, "повторно нужен свежий Intent от Android")
        val fresh = Intent("fresh confirmation")
        wait { updates.installStatus(id, PackageInstaller.STATUS_PENDING_USER_ACTION, fresh, null).join() }
        assertEquals(fresh, updates.prompts.value)
        wait { updates.installStatus(id, PackageInstaller.STATUS_FAILURE_CONFLICT, null, "INSTALL_FAILED_UPDATE_INCOMPATIBLE").join() }
        assertEquals(InstallStep.Failed, updates.state.value.step)
        assertTrue(journal.entries.value.any { "INSTALL_FAILED_UPDATE_INCOMPATIBLE" in it.message })
    }

    @Test
    fun `a stale install callback finishes without waiting for a new download`() {
        site.answer = { feed() }
        val updates = updates()
        wait { updates.install()!!.join() }
        val old = installer.sessions.single()
        wait { updates.installStatus(old, PackageInstaller.STATUS_FAILURE_ABORTED, null, null).join() }
        // Проверяем именно новую загрузку: при сохраненном полном APK повтор штатно прошел бы без сети.
        assertTrue(cached.delete())
        val started = CompletableDeferred<Unit>()
        val release = CompletableDeferred<Unit>()
        site.answer = {
            started.complete(Unit)
            release.await()
            feed()
        }
        val retry = updates.install()!!
        try {
            wait { started.await() }
            val callback = updates.installStatus(old, PackageInstaller.STATUS_PENDING_USER_ACTION, Intent("old confirmation"), null)
            // Общий mutex занят новой загрузкой. Старый BroadcastReceiver должен завершиться до ее разблокировки.
            wait { callback.join() }
            assertFalse(retry.isCompleted)
            assertNull(updates.prompts.value)
        } finally {
            release.complete(Unit)
            wait { retry.join() }
        }
    }

    @Test
    fun `cold receiver restores the committed session before showing a new system confirmation`() {
        site.answer = { feed() }
        val first = updates()
        wait { first.install()!!.join() }
        val id = installer.sessions.single()
        assertEquals(UpdateInstallation(id, "0.3.0", committed = true), wait { settings.updateInstallation.first() })
        first.close()

        // Процесс создан приемником, до показа Activity и windowShown.
        val again = updates()
        val confirm = Intent("android.content.pm.action.CONFIRM_INSTALL")
        wait { again.installStatus(id, PackageInstaller.STATUS_PENDING_USER_ACTION, confirm, null).join() }
        assertEquals(confirm, again.prompts.value)
        assertEquals(InstallStep.Installing, again.state.value.step)
        assertEquals("0.3.0", again.state.value.version)
        wait { again.windowShown().join() }
        assertEquals(1, site.channels.size, "показ окна не сбрасывает восстанавливаемую установку новой проверкой")

        again.prompted(confirm)
        wait { again.installStatus(id, PackageInstaller.STATUS_PENDING_USER_ACTION, Intent("duplicate confirmation"), null).join() }
        assertNull(again.prompts.value, "повтор callback не открывает подтверждение второй раз")
        wait { again.installStatus(id, PackageInstaller.STATUS_FAILURE_ABORTED, null, null).join() }
        assertNull(wait { settings.updateInstallation.first() })
        assertNull(again.prompts.value)
        assertEquals(InstallStep.Ready, again.state.value.step)
    }

    @Test
    fun `startup restores own session without reusing an old confirmation intent`() {
        site.answer = { feed() }
        val first = updates()
        wait { first.install()!!.join() }
        val id = installer.sessions.single()
        val confirm = Intent("android.content.pm.action.CONFIRM_INSTALL")
        wait { first.installStatus(id, PackageInstaller.STATUS_PENDING_USER_ACTION, confirm, null).join() }
        first.close()

        val again = updates()
        wait { again.windowShown().join() }
        assertEquals(InstallStep.Installing, again.state.value.step)
        assertNull(again.prompts.value, "старый Intent не сериализуется и не воспроизводится")
        assertEquals(listOf(id), installer.resumed.toList(), "система должна заново прислать подтверждение той же сессии")
        val fresh = Intent("fresh system confirmation")
        wait { again.installStatus(id, PackageInstaller.STATUS_PENDING_USER_ACTION, fresh, null).join() }
        assertEquals(fresh, again.prompts.value)
        wait { again.install()!!.join() }
        assertTrue(installer.abandoned.isEmpty(), "продолжение сохраняет APK в той же сессии Android")
        assertEquals(listOf(id, id), installer.resumed.toList())
        val another = Intent("another fresh confirmation")
        wait { again.installStatus(id, PackageInstaller.STATUS_PENDING_USER_ACTION, another, null).join() }
        assertEquals(another, again.prompts.value)
    }

    @Test
    fun `process death before commit leaves a retry instead of pretending the package is ready`() {
        val id = installer.open(apk.size.toLong())
        wait { settings.setUpdateInstallation(UpdateInstallation(id, "0.3.0", committed = false)) }
        val again = updates()
        wait { again.windowShown().join() }
        assertEquals(InstallStep.Failed, again.state.value.step)
        assertEquals(listOf(id), installer.abandoned.toList())
        assertTrue(installer.resumed.isEmpty(), "недописанный APK нельзя передавать Android как готовый")
        assertTrue(installer.committed.isEmpty())
        assertNull(wait { settings.updateInstallation.first() })
    }

    @Test
    fun `a new pending action proves commit after death before committed phase was saved`() {
        val id = installer.open(apk.size.toLong())
        wait { settings.setUpdateInstallation(UpdateInstallation(id, "0.3.0", committed = false)) }
        val again = updates()
        val confirmation = Intent("system confirmation")
        wait { again.installStatus(id, PackageInstaller.STATUS_PENDING_USER_ACTION, confirmation, null).join() }
        assertEquals(confirmation, again.prompts.value)
        assertEquals(UpdateInstallation(id, "0.3.0", committed = true), wait { settings.updateInstallation.first() })
        assertEquals(InstallStep.Installing, again.state.value.step)
    }

    @Test
    fun `a missing session restores the saved package until the target is already installed`() {
        site.answer = { feed() }
        val first = updates()
        wait { first.install()!!.join() }
        first.close()
        installer.active.clear()
        val again = updates()
        wait { again.windowShown().join() }
        assertEquals(InstallStep.Ready, again.state.value.step)
        assertEquals("0.3.0", again.state.value.version)
        assertNull(wait { settings.updateInstallation.first() })

        again.close()
        val upgraded = updates().also { it.installed = "0.3.0" }
        wait { upgraded.windowShown().join() }
        assertEquals(UpdateStatus.UpToDate, upgraded.state.value.status)
        assertEquals(InstallStep.None, upgraded.state.value.step)
        assertNull(wait { settings.updateInstallation.first() })
        assertFalse(cached.exists(), "уже установленная версия очищает пакет даже без сессии Android")
        assertFalse(File(cached.parentFile, "pending.properties").exists())

        wait { settings.setUpdateInstallation(UpdateInstallation(987, "0.3.0")) }
        upgraded.close()
        val recognized = updates().also { it.installed = "0.3.0" }
        wait { recognized.windowShown().join() }
        assertEquals(UpdateStatus.UpToDate, recognized.state.value.status)
        assertEquals(InstallStep.None, recognized.state.value.step)
        assertNull(wait { settings.updateInstallation.first() })
    }

    @Test
    fun `a saved session that is no longer owned cannot open a pending confirmation`() {
        site.answer = { feed() }
        val first = updates()
        wait { first.install()!!.join() }
        val id = installer.sessions.single()
        first.close()
        installer.active.clear()
        val again = updates()
        wait { again.installStatus(id, PackageInstaller.STATUS_PENDING_USER_ACTION, Intent("confirmation"), null).join() }
        assertNull(again.prompts.value)
        assertEquals(InstallStep.Failed, again.state.value.step)
        assertNull(wait { settings.updateInstallation.first() })
    }

    @Test
    fun `terminal success after process death clears the durable session and repeated callbacks are ignored`() {
        site.answer = { feed() }
        val first = updates()
        wait { first.install()!!.join() }
        val id = installer.sessions.single()
        first.close()
        installer.active.clear()
        val again = updates()
        wait { again.installStatus(id, PackageInstaller.STATUS_SUCCESS, null, null).join() }
        assertEquals(UpdateStatus.UpToDate, again.state.value.status)
        assertNull(wait { settings.updateInstallation.first() })
        wait { again.installStatus(id, PackageInstaller.STATUS_FAILURE_ABORTED, null, null).join() }
        assertEquals(UpdateStatus.UpToDate, again.state.value.status)
    }

    @Test
    fun `session storage failure prevents commit and abandons the newly opened session`() {
        val failing = object : DataStore<Preferences> {
            override val data: Flow<Preferences> get() = store.data
            override suspend fun updateData(transform: suspend (t: Preferences) -> Preferences): Preferences = store.updateData { before ->
                val after = transform(before)
                if (after[intPreferencesKey("update_session")] != before[intPreferencesKey("update_session")]) throw IOException("запись недоступна")
                after
            }
        }
        site.answer = { feed() }
        val updates = updates(SettingsRepository(failing))
        wait { updates.install()!!.join() }
        assertEquals(InstallStep.Failed, updates.state.value.step)
        assertTrue(installer.committed.isEmpty())
        assertEquals(installer.sessions.toList(), installer.abandoned.toList())
        assertTrue(installer.active.isEmpty())
    }

    @Test
    fun `signed stop survives restart and an old valid signature cannot restore the offer`() {
        val old = feed(revision = 1)
        site.answer = { old }
        val first = updates()
        wait { first.check()!!.join() }
        site.answer = { feed(rollout = 0, revision = 2) }
        wait { first.check()!!.join() }
        assertEquals(UpdateStatus.UpToDate, first.state.value.status)
        first.close()

        site.answer = { old }
        val again = updates()
        wait { again.check()!!.join() }
        assertEquals(UpdateStatus.Failed, again.state.value.status)
        assertNull(wait { settings.updateMemo.first().checkedAt }, "ошибка не оставляет успешный кеш на 12 часов")
        wait { again.install()!!.join() }
        assertTrue(installer.committed.isEmpty())
        assertEquals(0, downloads.get())

        site.answer = { feed(revision = 3) }
        wait { again.install()!!.join() }
        assertEquals(InstallStep.Installing, again.state.value.step)
    }

    @Test
    fun `bad signature is a failure and replaces a previously successful cached check`() {
        site.answer = { UpdatesFeed.Ok("""{"releases":[]}""") }
        val first = updates()
        wait { first.check()!!.join() }
        assertEquals(UpdateStatus.UpToDate, first.state.value.status)

        val valid = (feed() as UpdatesFeed.Ok).json
        site.answer = { UpdatesFeed.Ok(valid.replace(Regex("\"signature\":\"[^\"]+\""), "\"signature\":\"invalid\"")) }
        wait { first.check()!!.join() }
        assertEquals(UpdateStatus.Failed, first.state.value.status)
        assertTrue(journal.entries.value.any { "manifest or signature rejected" in it.message })
        assertEquals(null, wait { settings.updateMemo.first().checkedAt })
        first.close()
        val again = updates()
        wait { again.windowShown().join() }
        assertEquals(UpdateStatus.Failed, again.state.value.status, "после перезапуска ошибка не превращается в последнюю версию")
    }

    @Test
    fun `revoked access is shown even when clearing the old successful memo fails`() {
        val faulty = object : DataStore<Preferences> {
            override val data: Flow<Preferences> get() = store.data
            override suspend fun updateData(transform: suspend (t: Preferences) -> Preferences): Preferences = store.updateData { before ->
                val after = transform(before)
                val key = longPreferencesKey("update_checked_at")
                if (before[key] != null && after[key] == null) throw IOException("очистка кеша недоступна")
                after
            }
        }
        val updates = updates(SettingsRepository(faulty))
        site.answer = { feed() }
        wait { updates.check()!!.join() }
        site.answer = { UpdatesFeed.Revoked }
        wait { updates.check()!!.join() }
        assertEquals(UpdateStatus.SignedOut, updates.state.value.status)
        assertNull(updates.state.value.version)
        assertTrue(journal.entries.value.any { "memo not cleared IOException" in it.message })
        wait { updates.install()!!.join() }
        assertEquals(UpdateStatus.SignedOut, updates.state.value.status)
        assertEquals(0, downloads.get())

        site.answer = { feed() }
        wait { updates.windowShown().join() }
        assertEquals(UpdateStatus.Available, updates.state.value.status, "после нового входа старый неочищенный кеш не задерживает проверку")
        assertEquals(0, downloads.get(), "показ окна проверяет ленту, но не устанавливает обновление")
    }

    @Test
    fun `without keys in the app the site is not asked`() {
        site.answer = { feed() }
        val updates = updates().also { it.keys = { emptyList() } }
        wait { updates.check()!!.join() }
        assertEquals(UpdateStatus.NotSigned, updates.state.value.status)
        assertEquals(emptyList(), site.channels.toList())
    }

    private companion object {
        const val MINUTE = 60_000L
        const val HOUR = 60 * MINUTE
    }
}
