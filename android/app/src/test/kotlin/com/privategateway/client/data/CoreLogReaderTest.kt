package com.privategateway.client.data

import android.os.ParcelFileDescriptor
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.privategateway.client.waitForAsync
import com.privategateway.client.vpn.CoreLogDiagnostic
import com.privategateway.client.vpn.JournalLevel
import com.privategateway.client.vpn.TunnelJournal
import com.privategateway.client.vpn.recordCore
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import org.json.JSONObject
import org.junit.Test
import org.junit.runner.RunWith
import java.io.IOException
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue

@RunWith(AndroidJUnit4::class)
class CoreLogReaderTest {
    private val failure = "[Error] [42] app/proxyman/outbound: failed to process outbound traffic > dial tcp 192.0.2.1:443: i/o timeout"
    private val warning = "[Warning] [42] app/proxyman/inbound: connection ends > EOF"

    @Test
    fun `configure IO job consumes a preloaded private descriptor and records the classified event`() = waitForAsync {
        // В Robolectric createPipe использует два PFD временного файла, не kernel pipe.
        // Предзапись исключает гонку с немедленным EOF; тест проверяет реальную IO-ветку configure,
        // а не блокировку pipe, native Xray или запись в /proc/self/fd на телефоне.
        val pair = ParcelFileDescriptor.createPipe()
        val writer = ParcelFileDescriptor.AutoCloseOutputStream(pair[1])
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        val journal = TunnelJournal()
        val delivered = CompletableDeferred<Unit>()
        val access = BlockedAccess(BlockedSites(), scope, pipeFactory = { pair }) { diagnostic ->
            journal.recordCore(diagnostic)
            delivered.complete(Unit)
        }
        try {
            writer.write((failure + "\n").toByteArray(Charsets.UTF_8))
            writer.flush()
            val before = System.currentTimeMillis()
            val log = JSONObject(access.configure("""{"log":{"loglevel":"warning","access":"none"}}""", false)).getJSONObject("log")
            assertEquals("warning", log.getString("loglevel"), "Положительный путь не должен молча уйти в fail-closed")
            assertTrue(log.getString("error").startsWith("/proc/self/fd/"))
            delivered.await()
            val entry = journal.entries.value.single()
            assertEquals("core timeout  stage=outbound scope=request", entry.message)
            assertEquals(JournalLevel.Error, entry.level)
            assertTrue(entry.at in before..System.currentTimeMillis())
            assertFalse(entry.message.contains("192.0.2.1"))
        } finally {
            runCatching { writer.close() }
            access.close()
            scope.cancel()
        }
    }

    @Test
    fun `native reader keeps category through callback and shared journal with history disabled`() {
        val history = BlockedSites()
        val journal = TunnelJournal()
        val reader = CoreLogReader(history, history.begin(), false, "warning", journal::recordCore)
        reader.accept("[Info] [42] app/dispatcher: taking detour [block] for [tcp:example.com:443]")
        reader.accept(failure)
        reader.accept(warning)
        assertEquals(listOf(
            "core timeout  stage=outbound scope=request",
            "core closed  stage=inbound scope=request",
        ), journal.entries.value.map { it.message })
        assertEquals(listOf(JournalLevel.Error, JournalLevel.Warning), journal.entries.value.map { it.level })
        assertTrue(history.entries.value.isEmpty())
    }

    @Test
    fun `requested level gates warnings and errors independently of internal history info level`() {
        for ((level, count) in listOf("debug" to 2, "info" to 2, "warning" to 2, "error" to 1, "none" to 0, "unexpected" to 1)) {
            val events = mutableListOf<CoreLogDiagnostic>()
            val history = BlockedSites()
            val reader = CoreLogReader(history, history.begin(), true, level, events::add)
            reader.accept(failure)
            reader.accept(warning)
            assertEquals(count, events.size, level)
        }
    }

    @Test
    fun `blocking history and generation policy do not turn destinations or quoted errors into general journal entries`() {
        val history = BlockedSites()
        val events = mutableListOf<CoreLogDiagnostic>()
        val reader = CoreLogReader(history, history.begin(), true, "debug", events::add)
        reader.accept("[Info] [42] app/dispatcher: taking detour [block] for [tcp:example.com:443]")
        reader.accept("[Info] proxy/http: accepted tcp:private.example.com:443 [Error] not a native error")
        assertEquals(listOf("example.com"), history.entries.value.map { it.host })
        assertTrue(events.isEmpty())
        history.clear()
        reader.accept("[Info] [42] app/dispatcher: taking detour [block] for [tcp:late.example.com:443]")
        assertTrue(history.entries.value.isEmpty(), "Поздний журнал прежнего ядра не возвращает очищенную историю")
        reader.accept("[Error] future/plugin: secret p7! > connection refused")
        assertEquals("core unknown  stage=unknown scope=unknown", events.single().message)
        assertFalse(events.single().message.contains("p7!"))
    }

    @Test
    fun `failed private pipe creation closes every native logging destination instead of exposing console`() {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        val events = mutableListOf<CoreLogDiagnostic>()
        val access = BlockedAccess(BlockedSites(), scope, pipeFactory = { throw IOException("private p7!") }, warning = events::add)
        try {
            val json = access.configure("""{"log":{"loglevel":"debug","access":"stdout","error":"stderr","dnsLog":true}}""", true)
            val log = JSONObject(json).getJSONObject("log")
            assertEquals("none", log.getString("loglevel"))
            assertEquals("none", log.getString("error"))
            assertEquals("none", log.getString("access"))
            assertFalse(log.getBoolean("dnsLog"))
            assertFalse(json.contains("p7!"))
            assertTrue(events.isEmpty())
        } finally {
            access.close()
            scope.cancel()
        }
    }
}
