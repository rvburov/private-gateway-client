package com.privategateway.client.vpn

import com.privategateway.client.core.vpn.TunnelState
import com.privategateway.client.core.vpn.TunnelStatus
import kotlin.test.assertEquals
import kotlin.test.assertNull
import org.junit.Test

class TunnelMonitorHistoryTest {
    @Test
    fun `report baseline records wall time without comparing the elapsed connection timer`() {
        var now = 1_700_000_000_000L
        val monitor = TunnelMonitor().apply { clock = { now } }
        val connected = TunnelStatus(TunnelState.Connected, serverId = "test", since = 42)
        monitor.set(connected)
        assertEquals(now, monitor.stateStartedAt(connected))

        now += 5_000
        monitor.update { it.copy(alwaysOn = true, lockdown = true, attempt = 2) }
        assertEquals(now - 5_000, monitor.stateStartedAt(monitor.status.value), "попытка и системные флаги не меняют границу состояния")

        monitor.update { it.copy(offline = true) }
        assertEquals(now, monitor.stateStartedAt(monitor.status.value))
        assertNull(monitor.stateStartedAt(connected), "старый снимок окна не получает границу нового состояния")
    }

    @Test
    fun `a new connection has a new baseline and a stale report snapshot has none`() {
        var now = 1_700_000_000_000L
        val monitor = TunnelMonitor().apply { clock = { now } }
        val first = TunnelStatus(TunnelState.Connected, serverId = "first", since = 50)
        monitor.set(first)
        now += 30_000
        monitor.set(TunnelStatus(TunnelState.Connected, serverId = "second", since = 90))
        assertEquals(now, monitor.stateStartedAt(monitor.status.value))
        assertNull(monitor.stateStartedAt(first))
    }

    @Test
    fun `an unobserved initial state does not invent a history baseline`() {
        val monitor = TunnelMonitor().apply { clock = { 1_700_000_000_000L } }
        assertNull(monitor.stateStartedAt(TunnelStatus()))
        monitor.set(TunnelStatus())
        assertNull(monitor.stateStartedAt(TunnelStatus()))
    }
}
