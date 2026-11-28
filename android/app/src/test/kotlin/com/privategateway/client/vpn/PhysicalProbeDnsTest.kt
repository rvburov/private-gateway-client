package com.privategateway.client.vpn

import android.content.Context
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkInfo
import androidx.test.core.app.ApplicationProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Shadows.shadowOf
import org.robolectric.shadows.ShadowNetwork
import org.robolectric.shadows.ShadowNetworkInfo
import java.net.InetAddress
import kotlin.test.assertEquals
import kotlin.test.assertNotEquals

@Suppress("DEPRECATION")
@RunWith(AndroidJUnit4::class)
class PhysicalProbeDnsTest {
    @Test
    fun `protected probe uses physical dns instead of the synthetic active vpn resolver`() {
        val context = ApplicationProvider.getApplicationContext<Context>()
        val manager = context.getSystemService(ConnectivityManager::class.java)
        val shadow = shadowOf(manager)
        shadow.clearAllNetworks()
        val vpn = ShadowNetwork.newInstance(ConnectivityManager.TYPE_VPN)
        val wifi = ShadowNetwork.newInstance(ConnectivityManager.TYPE_WIFI)
        val vpnInfo = ShadowNetworkInfo.newInstance(NetworkInfo.DetailedState.CONNECTED, ConnectivityManager.TYPE_VPN, 0, true, NetworkInfo.State.CONNECTED)
        val wifiInfo = ShadowNetworkInfo.newInstance(NetworkInfo.DetailedState.CONNECTED, ConnectivityManager.TYPE_WIFI, 0, true, NetworkInfo.State.CONNECTED)
        shadow.addNetwork(vpn, vpnInfo)
        shadow.addNetwork(wifi, wifiInfo)
        shadow.setActiveNetworkInfo(vpnInfo)
        shadow.setNetworkCapabilities(vpn, NetworkCapabilities().also { shadowOf(it).addTransportType(NetworkCapabilities.TRANSPORT_VPN); shadowOf(it).addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) })
        shadow.setNetworkCapabilities(wifi, NetworkCapabilities().also { shadowOf(it).addTransportType(NetworkCapabilities.TRANSPORT_WIFI); shadowOf(it).addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) })
        shadow.setLinkProperties(vpn, LinkProperties().apply { interfaceName = "tun0"; setDnsServers(listOf(InetAddress.getByName("172.19.0.2"))) })
        shadow.setLinkProperties(wifi, LinkProperties().apply { interfaceName = "wlan0"; setDnsServers(listOf(InetAddress.getByName("192.0.2.53"))) })
        assertEquals(vpn, manager.activeNetwork)
        val dns = SystemNetworkDns(context)
        assertEquals(listOf("192.0.2.53"), dns.current())
        val before = dns.identity()
        shadow.setLinkProperties(wifi, LinkProperties().apply { interfaceName = "wlan0"; setDnsServers(listOf(InetAddress.getByName("198.51.100.53"))) })
        assertNotEquals(before, dns.identity())

        // Порядок allNetworks не определяет рабочую сеть. В сбойном CI wlan0 шел первым,
        // но сервер был доступен через проверенный Android eth0.
        val mobile = ShadowNetwork.newInstance(ConnectivityManager.TYPE_MOBILE)
        val mobileInfo = ShadowNetworkInfo.newInstance(NetworkInfo.DetailedState.CONNECTED, ConnectivityManager.TYPE_MOBILE, 0, true, NetworkInfo.State.CONNECTED)
        shadow.addNetwork(mobile, mobileInfo)
        shadow.setNetworkCapabilities(mobile, NetworkCapabilities().also {
            shadowOf(it).addTransportType(NetworkCapabilities.TRANSPORT_CELLULAR)
            shadowOf(it).addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
        })
        shadow.setLinkProperties(mobile, LinkProperties().apply { interfaceName = "eth0"; setDnsServers(listOf(InetAddress.getByName("203.0.113.53"))) })
        // Robolectric тоже не обещает порядок allNetworks. Проверенной делаем вторую физическую
        // сеть, чтобы прежний выбор первой гарантированно воспроизводил ошибку независимо от порядка.
        val physical = manager.allNetworks.filter { it == wifi || it == mobile }
        val validated = physical.last()
        shadowOf(requireNotNull(manager.getNetworkCapabilities(validated))).addCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)
        assertEquals(validated, ServerTcp.underlying(context))
        assertEquals(listOf(if (validated == mobile) "203.0.113.53" else "198.51.100.53"), dns.current())
        assertNotEquals(before, dns.identity())

        // После выключения VPN предпочтение снова у активной сети ОС, даже если другая
        // физическая сеть еще хранит VALIDATED. Иначе замер мог незаметно уйти через мобильную сеть.
        val active = physical.first()
        shadow.setActiveNetworkInfo(if (active == wifi) wifiInfo else mobileInfo)
        assertEquals(active, manager.activeNetwork)
        assertEquals(active, ServerTcp.underlying(context))
        assertEquals(listOf(if (active == mobile) "203.0.113.53" else "198.51.100.53"), dns.current())
    }
}
