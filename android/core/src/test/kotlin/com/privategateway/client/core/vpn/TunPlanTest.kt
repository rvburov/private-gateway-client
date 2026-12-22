package com.privategateway.client.core.vpn

import com.privategateway.client.core.xray.CoreSettings
import com.privategateway.client.core.xray.XrayConfig
import org.junit.jupiter.api.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue

class TunPlanTest {
    @Test
    fun `all ipv4 goes into the tunnel and ipv6 stays closed by android`() {
        val plan = TunPlan.of(CoreSettings())
        assertEquals(listOf(Prefix("172.19.0.1", 30)), plan.addresses)
        assertEquals(listOf(Prefix("0.0.0.0", 0)), plan.routes)
        assertTrue(plan.addresses.none { it.address.contains(':') } && plan.routes.none { it.address.contains(':') })
        assertEquals(listOf("172.19.0.2"), plan.dnsServers)
        assertEquals(1500, plan.mtu)
    }

    @Test
    fun `ipv6 through the server adds an address and the whole ipv6 route`() {
        val plan = TunPlan.of(CoreSettings(ipv6 = true, mtu = 1400))
        assertEquals(listOf(Prefix("172.19.0.1", 30), Prefix("fd66:7067:6763::1", 126)), plan.addresses)
        assertEquals(listOf(Prefix("0.0.0.0", 0), Prefix("::", 0)), plan.routes)
        assertEquals(1400, plan.mtu)
    }

    @Test
    fun `by default no app bypasses the tunnel and apps cannot side step it`() {
        val plan = TunPlan.of(CoreSettings())
        assertEquals(emptyList(), plan.disallowedApps)
        assertFalse(plan.allowBypass, "строгие маршруты по умолчанию: allowBypass не вызывается")
    }

    @Test
    fun `split apps and relaxed routes go to the builder`() {
        val plan = TunPlan.of(CoreSettings(), listOf("org.example.game", "org.example.bank"), strictRoutes = false)
        assertEquals(listOf("org.example.game", "org.example.bank"), plan.disallowedApps)
        assertTrue(plan.allowBypass)
        assertEquals(TunPlan.of(CoreSettings()).routes, plan.routes, "маршруты карты те же: программы исключает сам Android")
    }

    @Test
    fun `dns of the tunnel lies inside its own network`() {
        // DNS туннеля — второй адрес той же /30: запросы к нему уходят в туннель, а ядро отвечает их через сервер.
        val plan = TunPlan.of(CoreSettings())
        val address = plan.addresses.first()
        fun number(ip: String) = ip.split('.').fold(0L) { acc, part -> acc * 256 + part.toLong() }
        val mask = (0xFFFFFFFFL shl (32 - address.length)) and 0xFFFFFFFFL
        assertEquals(number(address.address) and mask, number(XrayConfig.TUN_DNS) and mask)
        assertEquals(XrayConfig.TUN_DNS, plan.dnsServers.single())
    }

    @Test
    fun `core dns takes the network dns and prefers ipv4`() {
        assertEquals("192.0.2.53:53", CoreDns.endpoint(listOf("2001:db8::53", "192.0.2.53")))
        assertEquals("[2001:db8::53]:53", CoreDns.endpoint(listOf("2001:db8::53%wlan0")))
        assertEquals("[2001:db8::53]:53", CoreDns.endpoint(listOf("2001:db8::53")))
    }

    @Test
    fun `core dns never points into the tunnel or loopback`() {
        assertEquals(CoreDns.FALLBACK, CoreDns.endpoint(emptyList()))
        assertEquals(CoreDns.FALLBACK, CoreDns.endpoint(listOf("172.19.0.2", "127.0.0.53", "::1", "")))
        assertEquals(CoreDns.FALLBACK, CoreDns.endpoint(listOf("not-an-address", "300.1.1.1")))
        assertEquals("198.51.100.1:53", CoreDns.endpoint(listOf("172.19.0.2", "198.51.100.1")))
    }

    @Test
    fun `bootstrap rejects invalid loopback tunnel and fake addresses without a lookup`() {
        val invalid = listOf(
            "bad:dns", "0:0:0:0:0:0:0:1", "::ffff:127.0.0.1", "0.0.0.0", "::", "ff02::1", "224.0.0.1",
            "172.19.0.1", "::ffff:172.19.0.2", "fd66:7067:6763:0:0:0:0:1", "198.19.0.2", "fe80::1", "fe80::1%bad:zone",
        )
        for (value in invalid) assertEquals(CoreDns.FALLBACK, CoreDns.endpoint(listOf(value)), value)
        assertEquals("[fe80::1%wlan0]:53", CoreDns.endpoint(listOf("fe80::1%wlan0")))
        assertEquals("10.0.0.53:53", CoreDns.endpoint(invalid + "10.0.0.53"))
    }

    @Test
    fun `core dns retries a rejected handover and skips only confirmed addresses`() {
        val follower = CoreDnsFollower(listOf("192.168.1.1"))
        val changes = mutableListOf<String>()
        fun apply(vararg addresses: String) = follower.update(addresses.toList()) { changes.add(it) }
        assertTrue(apply("192.168.1.1", "fe80::1%wlan0"))
        assertTrue(changes.isEmpty())
        assertFalse(follower.update(listOf("10.0.0.53")) { false })
        assertEquals("192.168.1.1:53", follower.endpoint)
        assertTrue(apply("10.0.0.53"))
        assertEquals("10.0.0.53:53", follower.endpoint)
        assertTrue(apply())
        assertTrue(apply("192.168.1.1"))
        assertTrue(apply("192.168.1.1"))
        assertEquals(listOf("10.0.0.53:53", CoreDns.FALLBACK, "192.168.1.1:53"), changes)
    }
}
