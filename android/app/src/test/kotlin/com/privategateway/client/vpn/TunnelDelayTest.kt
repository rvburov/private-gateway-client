package com.privategateway.client.vpn

import org.junit.Test
import kotlin.test.assertEquals
import kotlin.test.assertNull
import kotlin.test.assertFalse
import kotlin.test.assertTrue

/** Числа «Задержки»: медиана трех замеров и сколько кругов до сервера уходит на новое соединение (как у десктопа). */
class TunnelDelayTest {
    @Test
    fun `only a complete successful HEAD counts and its content length does not consume the next reply`() {
        val pair = "HTTP/1.1 200 OK\r\nContent-Length: 500\r\n\r\nHTTP/1.1 204 No Content\r\n\r\n".byteInputStream()
        assertTrue(delayReplySucceeded(pair, get = false))
        assertTrue(delayReplySucceeded(pair, get = false))
        for (status in listOf("HTTP/1.1 103 Hints", "HTTP/1.1 302 Found", "HTTP/1.1 503 Error", "broken 204", "HTTP/1.1 2000")) {
            assertFalse(delayReplySucceeded("$status\r\n\r\n".byteInputStream(), get = false), status)
        }
        assertFalse(delayReplySucceeded("HTTP/1.1 200 OK\r\n".byteInputStream(), get = false))
    }

    @Test
    fun `trace GET drains one bounded reply before the warmed request`() {
        for (part in listOf(
            "Content-Length: 4\r\n\r\nabcd",
            "Transfer-Encoding: chunked\r\n\r\n2\r\nab\r\n2;extension=x\r\ncd\r\n0\r\nX-Trace: done\r\n\r\n",
        )) {
            val stream = "HTTP/1.1 200 OK\r\n${part}HTTP/1.1 204 No Content\r\n\r\n".byteInputStream()
            assertTrue(delayReplySucceeded(stream, get = true))
            assertTrue(delayReplySucceeded(stream, get = true))
        }
    }

    @Test
    fun `GET rejects redirects truncation oversized bodies and ambiguous framing`() {
        for (part in listOf(
            "302 Found\r\nContent-Length: 0\r\n\r\n",
            "200 OK\r\nContent-Length: 4\r\n\r\nabc",
            "200 OK\r\nContent-Length: 4097\r\n\r\n" + "x".repeat(4097),
            "200 OK\r\nTransfer-Encoding: chunked\r\n\r\n1\r\na\r\n",
            "200 OK\r\nTransfer-Encoding: chunked\r\nContent-Length: 0\r\n\r\n0\r\n\r\n",
            "200 OK\r\nTransfer-Encoding: chunked\r\n\r\n1001\r\n" + "x".repeat(4097) + "\r\n0\r\n\r\n",
        )) assertFalse(delayReplySucceeded("HTTP/1.1 $part".byteInputStream(), get = true))
    }

    @Test
    fun `a change during either tunnel series invalidates all samples and stops further requests`() {
        for (changedOnWarm in listOf(true, false)) {
            var active = true
            val calls = mutableListOf<Boolean>()
            val result = delaySeries({ active }, { 18 }) { warm ->
                calls += warm
                if (warm == changedOnWarm) active = false
                42
            }
            assertNull(result)
            assertEquals(if (changedOnWarm) listOf(true) else listOf(true, false), calls)
        }
        val measured = delaySeries({ true }, { 10 }) { warm -> if (warm) 30 else 80 }
        assertEquals(listOf(10, 30, 80), listOf(measured?.toServerMs, measured?.throughServerMs, measured?.newConnectionMs))
    }

    @Test
    fun `median is the middle of the samples`() {
        assertEquals(42, DelayBreakdown.median(listOf(160, 38, 42)))
        assertEquals(12, DelayBreakdown.median(listOf(13, 10)))
        assertEquals(7, DelayBreakdown.median(listOf(7)))
        assertNull(DelayBreakdown.median(emptyList()))
    }

    @Test
    fun `rounds come from the measured numbers`() {
        assertEquals(4.2, DelayBreakdown(38, 42, 160, 0L).rounds)
        assertNull(DelayBreakdown(null, 42, 160, 0L).rounds, "до сервера не мерили (сервер по UDP)")
        assertNull(DelayBreakdown(38, 42, null, 0L).rounds)
        assertNull(DelayBreakdown(0, 42, 160, 0L).rounds)
    }
}
