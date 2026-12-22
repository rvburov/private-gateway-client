package com.privategateway.client.vpn

import android.content.Context
import android.content.Intent
import android.net.ConnectivityManager
import android.net.LinkAddress
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.os.Process
import androidx.test.core.app.ApplicationProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.privategateway.client.core.settings.RoutingSettings
import com.privategateway.client.core.settings.RuleAction
import com.privategateway.client.core.settings.SiteRule
import com.privategateway.client.core.subscriptions.SubscriptionRequest
import com.privategateway.client.core.vpn.Prefix
import com.privategateway.client.core.vpn.TunPlan
import com.privategateway.client.core.xray.SubscriptionProxy
import java.io.IOException
import java.io.InterruptedIOException
import java.net.HttpURLConnection
import java.net.InetAddress
import java.net.Proxy
import java.net.URL
import java.net.URLConnection
import javax.net.ssl.SSLSocketFactory
import kotlin.test.assertEquals
import kotlin.test.assertFailsWith
import kotlin.test.assertFalse
import kotlin.test.assertNotNull
import kotlin.test.assertNull
import kotlin.test.assertSame
import kotlin.test.assertTrue
import kotlinx.coroutines.test.runTest
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config
import org.robolectric.annotation.Implementation
import org.robolectric.annotation.Implements
import org.robolectric.shadows.ShadowNetwork
import org.robolectric.shadows.ShadowVpnService
import org.robolectric.util.ReflectionHelpers

@RunWith(AndroidJUnit4::class)
@Config(shadows = [OwnVpnNetworkTest.ProbeNetwork::class])
class OwnVpnNetworkTest {
    /** Соединений во внешнюю сеть нет. Смена карты моделируется перед получением ответа HTTP. */
    @Implements(Network::class)
    class ProbeNetwork : ShadowNetwork() {
        var opened = 0
        var replying: () -> Unit = {}

        @Implementation
        protected fun openConnection(url: URL, proxy: Proxy): URLConnection {
            assertSame(Proxy.NO_PROXY, proxy)
            opened++
            return object : HttpURLConnection(url) {
                override fun getResponseCode(): Int {
                    replying()
                    return 204
                }
                override fun connect() = Unit
                override fun disconnect() = Unit
                override fun usingProxy() = false
            }
        }
    }

    private val context = ApplicationProvider.getApplicationContext<Context>()
    private val manager = context.getSystemService(ConnectivityManager::class.java)
    private val shadow = shadowOf(manager)
    private val vpn = OwnVpnNetwork(context)
    private val network = ShadowNetwork.newInstance(101)
    private val proxy = SubscriptionProxy(8080, "test", "example")
    private val plan = TunPlan(listOf(Prefix("192.0.2.1", 30)), emptyList(), emptyList(), 1400)

    private fun start(
        before: OwnVpnNetwork.Before = OwnVpnNetwork.Before(emptySet(), null),
        routing: RoutingSettings = RoutingSettings(),
    ): ConnectivityManager.NetworkCallback {
        ShadowVpnService.setPrepareResult(null)
        val previous = shadow.networkCallbacks.toSet()
        vpn.established(before, plan, proxy, hasPrivateDns = false, routing = routing, recognizesDomains = true)
        return shadow.networkCallbacks.single { it !in previous }
    }

    private fun capabilities(owner: Int = Process.myUid()) = NetworkCapabilities().also {
        shadowOf(it).addTransportType(NetworkCapabilities.TRANSPORT_VPN)
        ReflectionHelpers.setField(it, "mOwnerUid", owner)
    }

    private fun properties(address: String = "192.0.2.1", name: String = "tun0") = LinkProperties().apply {
        interfaceName = name
        // Публичный SDK не экспортирует конструктор, но он есть у LinkAddress в Robolectric.
        val constructor = LinkAddress::class.java.getDeclaredConstructor(InetAddress::class.java, Int::class.javaPrimitiveType)
        constructor.isAccessible = true
        setLinkAddresses(listOf(constructor.newInstance(InetAddress.getByName(address), 30)))
    }

    private fun ConnectivityManager.NetworkCallback.available(card: Network = network) {
        val caps = capabilities()
        val link = properties()
        shadow.setNetworkCapabilities(card, caps)
        shadow.setLinkProperties(card, link)
        shadowOf(card).setSocketFactory(SSLSocketFactory.getDefault())
        onAvailable(card)
        onCapabilitiesChanged(card, caps)
        onLinkPropertiesChanged(card, link)
    }

    @Test
    fun `delay uses the routing applied when the tunnel was established`() {
        val rule = SiteRule("example.org", RuleAction.Block)
        val rules = mutableListOf(rule)
        val listener = start(routing = RoutingSettings(rules = rules, blockOthers = true))
        rules.clear()
        listener.available()
        val delay = assertNotNull(vpn.captureDelay())
        assertEquals(RoutingSettings(rules = listOf(rule), blockOthers = true), delay.routing)
    }

    @Test
    fun `the callback revokes a changed owner or a missing tun address even while the manager still has the old data`() = runTest {
        val listener = start()
        listener.available()
        val request = SubscriptionRequest()
        val captured = vpn.capture(request)
        val delay = assertNotNull(vpn.captureDelay())
        assertSame(network.socketFactory, captured.sockets)
        assertSame(network.socketFactory, delay.sockets)
        assertSame(proxy, captured.proxy)
        listener.onCapabilitiesChanged(network, capabilities())
        listener.onLinkPropertiesChanged(network, properties())
        captured.valid()
        assertTrue(delay.active())

        listener.onCapabilitiesChanged(network, capabilities(Process.myUid() + 1))
        assertFailsWith<InterruptedIOException> { request.check() }
        assertNull(vpn.captureDelay())
        listener.onCapabilitiesChanged(network, capabilities())
        assertNotNull(vpn.captureDelay())
        assertFailsWith<IOException> { captured.valid() }
        assertFalse(delay.active())

        val next = SubscriptionRequest()
        vpn.capture(next)
        listener.onLinkPropertiesChanged(network, properties("192.0.2.2"))
        assertFailsWith<InterruptedIOException> { next.check() }
        assertNull(vpn.captureDelay())
    }

    @Test
    fun `handover cancels old downloads and late events cannot select the previous network`() = runTest {
        val old = ShadowNetwork.newInstance(100)
        val listener = start(OwnVpnNetwork.Before(setOf(old.networkHandle), old.networkHandle))
        listener.available(old)
        val request = SubscriptionRequest()
        vpn.capture(request)
        listener.available()
        assertFailsWith<InterruptedIOException> { request.check() }
        val current = assertNotNull(vpn.captureDelay())
        listener.onLinkPropertiesChanged(old, properties())
        listener.onLost(old)
        assertTrue(current.active())

        vpn.clear()
        val latest = start()
        latest.available()
        listener.onLost(network)
        assertFalse(current.active())
        assertNotNull(vpn.captureDelay())
    }

    @Test
    fun `losing and regaining the same handle during an answer invalidates the old probe`() = runTest {
        val listener = start()
        listener.available()
        val simulated = shadowOf(network) as ProbeNetwork
        simulated.replying = {
            listener.onLost(network)
            listener.onCapabilitiesChanged(network, capabilities())
            listener.onLinkPropertiesChanged(network, properties())
            assertNull(vpn.captureDelay(), "события после onLost не возвращают сеть")
            listener.available()
        }
        assertEquals("VpnChanged", vpn.probe("https://example.org/", 500).failure)
        simulated.replying = {}
        assertTrue(vpn.probe("https://example.org/", 500).answered)
        assertEquals(2, simulated.opened)
    }

    @Test
    fun `the live card is checked before opening and after the answer even if no callback arrived`() = runTest {
        start().available()
        val simulated = shadowOf(network) as ProbeNetwork
        val captured = vpn.capture(SubscriptionRequest())
        shadow.setNetworkCapabilities(network, capabilities(Process.myUid() + 1))
        assertFailsWith<IOException> { captured.valid() }
        assertFailsWith<IOException> { vpn.capture(SubscriptionRequest()) }
        assertEquals("VpnChanged", vpn.probe("https://example.org/", 500).failure)
        assertEquals(0, simulated.opened)
        shadow.setNetworkCapabilities(network, capabilities())
        shadow.setLinkProperties(network, properties(name = "tun1"))
        assertNull(vpn.captureDelay())
        shadow.setLinkProperties(network, properties())
        simulated.replying = { ShadowVpnService.setPrepareResult(Intent()) }
        assertEquals("VpnChanged", vpn.probe("https://example.org/", 500).failure)
        assertEquals(1, simulated.opened)
        assertNull(vpn.captureDelay())
    }
}
