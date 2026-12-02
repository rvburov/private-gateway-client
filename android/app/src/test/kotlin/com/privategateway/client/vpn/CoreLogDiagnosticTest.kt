package com.privategateway.client.vpn

import org.junit.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertNotNull
import kotlin.test.assertNull

class CoreLogDiagnosticTest {
    private fun outbound(cause: String) = "2026/12/02 17:16:21.123456 [Warning] [42] app/proxyman/outbound: failed to process outbound traffic > proxy/vless/outbound: failed to find an available destination > common/retry: [$cause] > common/retry: all retry attempts failed"

    @Test
    fun `actual go error chains retain distinct fixed causes and request scope`() {
        val cases = listOf(
            "dial tcp 192.0.2.1:443: i/o timeout" to CoreLogDiagnostic.Reason.Timeout,
            "context deadline exceeded" to CoreLogDiagnostic.Reason.Timeout,
            "dial tcp 192.0.2.1:443: connect: connection refused" to CoreLogDiagnostic.Reason.ConnectionRefused,
            "read tcp 192.0.2.2:45000->192.0.2.1:443: read: connection reset by peer" to CoreLogDiagnostic.Reason.ConnectionReset,
            "write tcp 192.0.2.2:45000->192.0.2.1:443: write: broken pipe" to CoreLogDiagnostic.Reason.ConnectionClosed,
            "unexpected EOF" to CoreLogDiagnostic.Reason.ConnectionClosed,
            "context canceled" to CoreLogDiagnostic.Reason.Cancelled,
            "dial tcp: lookup example.com on 192.0.2.53:53: no such host" to CoreLogDiagnostic.Reason.Dns,
            "tls: failed to verify certificate: x509: certificate signed by unknown authority" to CoreLogDiagnostic.Reason.Tls,
            "remote error: tls: handshake failure" to CoreLogDiagnostic.Reason.Tls,
            "REALITY: processed invalid connection" to CoreLogDiagnostic.Reason.Reality,
        )
        for ((source, reason) in cases) {
            val event = assertNotNull(CoreLogDiagnostic.parse(outbound(source)), source)
            assertEquals(reason, event.reason, source)
            assertEquals(CoreLogDiagnostic.Level.Warning, event.level)
            assertEquals(CoreLogDiagnostic.Stage.Outbound, event.stage)
            assertEquals(CoreLogDiagnostic.Scope.Request, event.scope)
        }
    }

    @Test
    fun `native level and module distinguish inbound dns and transport without inventing fatality`() {
        val inbound = assertNotNull(CoreLogDiagnostic.parse("[Error] [7] app/proxyman/inbound: connection ends > proxy/vless/inbound: failed to read request header > EOF"))
        assertEquals(CoreLogDiagnostic.Level.Error, inbound.level)
        assertEquals(CoreLogDiagnostic.Stage.Inbound, inbound.stage)
        assertEquals(CoreLogDiagnostic.Scope.Request, inbound.scope)
        assertEquals(CoreLogDiagnostic.Reason.ConnectionClosed, inbound.reason)
        val dns = assertNotNull(CoreLogDiagnostic.parse("[Warning] app/dns: failed to lookup ip for domain example.com > lookup example.com: server misbehaving"))
        assertEquals(CoreLogDiagnostic.Stage.Dns, dns.stage)
        assertEquals(CoreLogDiagnostic.Reason.Dns, dns.reason)
        assertEquals(CoreLogDiagnostic.Scope.Request, dns.scope)
        val transport = assertNotNull(CoreLogDiagnostic.parse("[Error] transport/internet/tls: failed to dial tcp: remote error: tls: bad certificate"))
        assertEquals(CoreLogDiagnostic.Stage.Transport, transport.stage)
        assertEquals(CoreLogDiagnostic.Reason.Tls, transport.reason)
        for (module in listOf("proxy/http", "proxy/socks", "proxy/trojan")) {
            val ambiguous = assertNotNull(CoreLogDiagnostic.parse("[Warning] $module: connection ends > EOF"))
            assertEquals(CoreLogDiagnostic.Stage.Unknown, ambiguous.stage, module)
            assertEquals(CoreLogDiagnostic.Reason.ConnectionClosed, ambiguous.reason, module)
            assertEquals(CoreLogDiagnostic.Scope.Request, ambiguous.scope, module)
        }
        assertFalse(inbound.message.contains("fatal"))
        assertFalse(transport.message.contains("fatal"))
    }

    @Test
    fun `unknown source remains unknown and quoted native markers do not become diagnostics`() {
        val unknown = assertNotNull(CoreLogDiagnostic.parse("[Error] future/plugin: TLS error with custom header p7!"))
        assertEquals("core unknown  stage=unknown scope=unknown", unknown.message)
        val unknownWithKnownWords = assertNotNull(CoreLogDiagnostic.parse("[Error] future/plugin: p7! > tls: handshake failure"))
        assertEquals(CoreLogDiagnostic.Reason.Unknown, unknownWithKnownWords.reason)
        assertEquals(CoreLogDiagnostic.Stage.Unknown, unknownWithKnownWords.stage)
        assertNull(CoreLogDiagnostic.parse("[Info] proxy/http: quoted [Error] connection refused"))
        assertNull(CoreLogDiagnostic.parse("custom header p7! [Warning] app/proxyman/outbound: i/o timeout"))
        assertNull(CoreLogDiagnostic.parse("native line without a severity marker"))
        val malformed = assertNotNull(CoreLogDiagnostic.parse("[Warning] p7!"))
        assertEquals("core unknown  stage=unknown scope=unknown", malformed.message)
        assertEquals(CoreLogDiagnostic.Reason.Unknown, assertNotNull(CoreLogDiagnostic.parse(outbound("unexpected native failure p7!"))).reason)
        val noKnownRequest = assertNotNull(CoreLogDiagnostic.parse("[Error] app/proxyman/outbound: initialization problem p7!"))
        assertEquals(CoreLogDiagnostic.Scope.Unknown, noKnownRequest.scope)
        assertEquals(CoreLogDiagnostic.Reason.Unknown, noKnownRequest.reason)
    }

    @Test
    fun `no raw credentials hosts sni headers paths or multiline payload can reach journal text`() {
        val secret = "p7!"
        val sources = listOf(
            outbound("dial tcp 192.0.2.1:443: i/o timeout") + " Authorization: Bearer $secret sni=private.example.com /private/$secret subscription=https://example.com/$secret",
            "[Error] transport/internet/tls: failed to dial https://name:$secret@example.com/$secret?token=$secret > tls: failed to verify certificate: x509: certificate is valid for private.example.com, not example.com",
            "[Error] future/plugin: short custom header $secret and TLS failure",
            "[Error] app/proxyman/outbound: connection secret=$secret\n[Warning] proxy/http: injected $secret",
            "[Error] app/proxyman/outbound: " + secret.repeat(20_000),
        )
        for (source in sources) {
            val journal = TunnelJournal()
            val before = System.currentTimeMillis()
            journal.recordCore(assertNotNull(CoreLogDiagnostic.parse(source)))
            val entry = journal.entries.value.single()
            assertFalse(entry.message.contains(secret))
            assertFalse(entry.message.contains("192.0.2."))
            assertFalse(entry.message.contains("example.com"))
            assertFalse(entry.message.contains("Authorization"))
            assertFalse(entry.message.contains("/private"))
            assertFalse(entry.message.contains("\n"))
            assertEquals(if (source.startsWith("2026")) JournalLevel.Warning else JournalLevel.Error, entry.level)
            kotlin.test.assertTrue(entry.at in before..System.currentTimeMillis())
            kotlin.test.assertTrue(entry.message.length < 110)
        }
    }
}
