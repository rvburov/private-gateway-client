package com.privategateway.client.vpn

import org.junit.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertNull
import kotlin.test.assertTrue

class PhysicalNetworkStateTest {
    @Test
    fun `initial synchronization with the best network never skips a reconnect pause`() {
        val state = PhysicalNetworkState()
        repeat(3) {
            val owner = Any()
            state.seed(1, listOf("192.168.1.1"))
            state.observe(owner)
            assertFalse(state.available(owner, 2))
            assertTrue(state.available(owner, 1))
        }
    }

    @Test
    fun `late events cannot restore old DNS or validate a response after handover`() {
        val state = PhysicalNetworkState()
        val first = Any()
        val next = Any()
        val router = listOf("192.168.1.1")
        val mobile = listOf("10.0.0.53")
        state.seed(1, router)
        val wifi = state.path
        state.observe(first)
        assertFalse(state.available(first, 1))
        state.properties(first, 1, router)
        assertTrue(state.valid(wifi))
        state.properties(first, 1, router)
        assertTrue(state.valid(wifi))
        assertTrue(state.available(first, 2))
        assertFalse(state.valid(wifi))
        assertNull(state.path.dns)
        val cell = requireNotNull(state.properties(first, 2, mobile))
        assertNull(state.properties(first, 1, router))
        assertFalse(state.lost(first, 1))
        state.observe(next)
        state.available(next, 2)
        state.available(first, 1)
        assertNull(state.properties(first, 1, router))
        assertFalse(state.lost(first, 2))
        assertTrue(state.valid(cell))
        assertEquals(mobile, state.path.dns)
        assertTrue(state.lost(next, 2))
        assertFalse(state.valid(cell))
        assertFalse(state.path.online)
        assertNull(state.properties(next, 2, mobile))
        state.available(next, 2)
        val back = requireNotNull(state.properties(next, 2, mobile))
        assertTrue(state.valid(back))
        assertFalse(state.valid(cell))
        state.properties(next, 2, router)
        assertFalse(state.valid(back))
    }
}
