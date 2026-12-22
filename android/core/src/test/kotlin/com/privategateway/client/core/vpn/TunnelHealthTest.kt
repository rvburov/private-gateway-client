package com.privategateway.client.core.vpn

import com.privategateway.client.core.account.AccountApi
import com.privategateway.client.core.settings.RoutingMode
import com.privategateway.client.core.settings.RoutingSettings
import com.privategateway.client.core.settings.RuleAction
import com.privategateway.client.core.settings.SiteRule
import com.privategateway.client.core.xray.PingBatch
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.delay
import kotlinx.coroutines.test.runTest
import org.junit.jupiter.api.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue

@OptIn(ExperimentalCoroutinesApi::class)
class TunnelHealthTest {
    private val site = AccountApi.SITE.resolve("/").toString()

    @Test
    fun `an explicit IP works when the allow list cannot match names from TUN`() {
        val allowed = RoutingSettings(blockOthers = true, rules = listOf(SiteRule("1.1.1.1", RuleAction.Proxy)))
        val health = TunnelHealth()
        assertEquals(listOf(StartCheck.TARGET), health.targets(allowed, recognizesDomains = false))
        assertEquals(listOf(site), health.targets(allowed, recognizesDomains = true))
        assertTrue(health.targets(allowed.copy(rules = emptyList()), recognizesDomains = false).isEmpty())
    }

    @Test
    fun `an IP that works cannot mask a DNS failure on either ordinary route`() = runTest {
        val health = TunnelHealth()
        for (routing in listOf(RoutingSettings(), RoutingSettings(RoutingMode.Split))) {
            val calls = mutableListOf<String>()
            val ok = StartCheck.answers(2_000, 2_000, { testScheduler.currentTime }) {
                health.probe(routing, 2_000) {
                    calls += it
                    if (it == StartCheck.TARGET) TunnelProbeResult.ANSWERED else TunnelProbeResult("UnknownHostException")
                }
            }
            assertFalse(ok)
            assertEquals(setOf(PingBatch.TARGET, site), calls.toSet())
        }
    }

    @Test
    fun `only an explicitly usable IP can confirm a connection if domain checks are unsafe`() {
        val split = RoutingSettings(RoutingMode.Split, rules = listOf(SiteRule("192.0.2.0/24", RuleAction.Direct)))
        assertEquals(listOf(StartCheck.TARGET), TunnelHealth().targets(split))
        assertTrue(TunnelHealth().targets(split.copy(blockOthers = true)).isEmpty())
    }

    @Test
    fun `start and subsequent checks keep the working target and switch back on failure`() = runTest {
        val health = TunnelHealth()
        val calls = mutableListOf<String>()
        var working = site
        suspend fun check() = health.probe(RoutingSettings(), 10_000) { target ->
            calls += target
            if (target != working) delay(30_000)
            TunnelProbeResult.ANSWERED
        }

        assertTrue(StartCheck.answers(10_000, 10_000, { testScheduler.currentTime }) { check() })
        assertEquals(10_000L, testScheduler.currentTime)
        assertTrue(check().answered)
        working = PingBatch.TARGET
        assertEquals(StartCheck.TIMED_OUT, check().failure)
        assertTrue(check().answered)
        assertEquals(listOf(PingBatch.TARGET, site, site, site, PingBatch.TARGET), calls)
    }

    @Test
    fun `failures on both targets never confirm a connection or extend the startup budget`() = runTest {
        val health = TunnelHealth()
        val calls = mutableListOf<String>()
        val answered = StartCheck.answers(5_000, 5_000, { testScheduler.currentTime }) {
            health.probe(RoutingSettings(), 5_000) {
                calls += it
                delay(10_000)
                TunnelProbeResult.ANSWERED
            }
        }
        assertFalse(answered)
        assertEquals(listOf(PingBatch.TARGET, site), calls)
        assertEquals(10_000L, testScheduler.currentTime)
    }

    @Test
    fun `a direct route cannot confirm vpn health even when preferred or in a subnet`() = runTest {
        val health = TunnelHealth()
        val calls = mutableListOf<String>()
        val split = RoutingSettings(RoutingMode.Split, rules = listOf(SiteRule("cloudflare.com", RuleAction.Direct)))
        suspend fun check(routing: RoutingSettings) = health.probe(routing, 5_000) {
            calls += it
            TunnelProbeResult("Connection")
        }

        check(RoutingSettings())
        check(split)
        check(split)
        assertEquals(listOf(PingBatch.TARGET, site, site), calls)
        val direct = SiteRule("1.1.0.0/16", RuleAction.Direct)
        assertEquals("NoTunnelTarget", check(split.copy(rules = listOf(direct))).failure)
        assertEquals("NoTunnelTarget", check(split.copy(rules = listOf(SiteRule("1.1.1.1", RuleAction.Direct)))).failure)
        assertEquals("NoTunnelTarget", check(split.copy(rules = listOf(SiteRule("::ffff:101:101", RuleAction.Direct)))).failure)
        assertEquals(3, calls.size)
        check(split.copy(rules = listOf(direct, SiteRule("1.1.1.1", RuleAction.Proxy))))
        assertEquals(listOf(PingBatch.TARGET, site, site, StartCheck.TARGET), calls)
    }

    @Test
    fun `block others starts with the public site root and only falls back to an explicitly allowed target`() = runTest {
        val health = TunnelHealth()
        val calls = mutableListOf<String>()
        val restricted = RoutingSettings(blockOthers = true)
        suspend fun check(routing: RoutingSettings) = health.probe(routing, 5_000) {
            calls += it
            TunnelProbeResult("Connection")
        }

        check(restricted)
        check(restricted)
        assertEquals(listOf(site, site), calls)
        val withTargets = restricted.copy(rules = listOf(SiteRule("1.1.1.1", RuleAction.Proxy), SiteRule("cloudflare.com", RuleAction.Proxy)))
        repeat(3) { check(withTargets) }
        assertEquals(listOf(site, PingBatch.TARGET, site), calls.takeLast(3))
        assertEquals("NoTunnelTarget", check(restricted.copy(rules = listOf(SiteRule(AccountApi.SITE.host, RuleAction.Block)))).failure)
        assertEquals(5, calls.size)
    }

    @Test
    fun `split rules cannot send a health check directly but unrelated domains keep the fallback`() = runTest {
        val health = TunnelHealth()
        val calls = mutableListOf<String>()
        fun split(pattern: String, restricted: Boolean = true) = RoutingSettings(
            RoutingMode.Split, rules = listOf(SiteRule(pattern, RuleAction.Direct)), blockOthers = restricted,
        )
        suspend fun check(routing: RoutingSettings) = health.probe(routing, 5_000) {
            calls += it
            TunnelProbeResult("Connection")
        }

        check(split("example.org", restricted = false))
        check(split("example.org", restricted = false))
        assertEquals(listOf(PingBatch.TARGET, site), calls)
        check(split("example.org"))
        assertEquals(AccountApi.SITE.resolve("/").toString(), calls.last())
        assertEquals("NoTunnelTarget", check(split(AccountApi.SITE.host)).failure)
        assertEquals("NoTunnelTarget", check(split("*." + AccountApi.SITE.host.substringAfter('.'))).failure)
        assertEquals("NoTunnelTarget", check(split("192.0.2.0/24")).failure)
        assertEquals(3, calls.size)
    }
}
