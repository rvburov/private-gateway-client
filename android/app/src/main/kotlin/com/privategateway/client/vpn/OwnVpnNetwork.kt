package com.privategateway.client.vpn

import android.content.Context
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.VpnService
import android.os.Build
import android.os.Process
import com.privategateway.client.core.settings.RoutingSettings
import com.privategateway.client.core.subscriptions.DownloadFailure
import com.privategateway.client.core.subscriptions.SubscriptionDownloadException
import com.privategateway.client.core.subscriptions.SubscriptionRequest
import com.privategateway.client.core.vpn.StartCheck
import com.privategateway.client.core.vpn.TunPlan
import com.privategateway.client.core.vpn.TunnelProbe
import com.privategateway.client.core.vpn.TunnelProbeResult
import com.privategateway.client.core.vpn.VpnNetworkIdentity
import com.privategateway.client.core.vpn.VpnNetworkSelection
import com.privategateway.client.core.xray.SubscriptionProxy
import dagger.hilt.android.qualifiers.ApplicationContext
import java.io.IOException
import java.net.InetAddress
import java.net.Proxy
import javax.net.SocketFactory
import javax.inject.Inject
import javax.inject.Singleton
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.filterNotNull
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.withTimeoutOrNull

/**
 * Сеть и отдельный вход подписок данного запуска ядра. Ее handle закрепляет сокет к HTTP-прокси; имя подписки
 * разрешает сервер, не телефон. Исчезновение карты не переводит сокет на Wi-Fi/чужую VPN, а смена ядра отменяет запросы.
 */
@Singleton
class OwnVpnNetwork @Inject constructor(@param:ApplicationContext private val context: Context) {
    private val manager get() = context.getSystemService(ConnectivityManager::class.java)
    private val lock = Any()
    // Ссылка на подтверждение отличает даже два появления той же карты после отзыва или потери.
    private class Route(val network: Network, val name: String, val selection: VpnNetworkSelection, val routing: RoutingSettings, val recognizesDomains: Boolean)
    private class Candidate(var capabilities: NetworkCapabilities? = null, var properties: LinkProperties? = null)

    private val current = MutableStateFlow<Route?>(null)
    private var generation = 0L
    private var callback: ConnectivityManager.NetworkCallback? = null
    private var proxy: SubscriptionProxy? = null
    private var privateDns = false
    private val requests = HashSet<SubscriptionRequest>()

    data class Before(val networks: Set<Long>, val previousOwn: Long?)

    // Разовый снимок нужен для запрета старой чужой VPN до establish, а изменения после него ведет callback.
    @Suppress("DEPRECATION")
    private fun snapshotNetworks(): Array<Network> = manager.allNetworks

    fun beforeEstablish(): Before {
        val networks = snapshotNetworks().map { it.networkHandle }.toSet()
        return Before(networks, current.value?.takeIf(::active)?.network?.networkHandle)
    }

    fun established(before: Before, plan: TunPlan, endpoint: SubscriptionProxy, hasPrivateDns: Boolean, routing: RoutingSettings, recognizesDomains: Boolean) {
        val expectedGeneration = synchronized(lock) { generation }
        val applied = routing.copy(apps = routing.apps.toList(), rules = routing.rules.toList())
        val addresses = plan.addresses.map { InetAddress.getByName(it.address).hostAddress.orEmpty().substringBefore('%') }.toSet()
        val selection = VpnNetworkSelection(before.networks, before.previousOwn, Process.myUid(), addresses)
        val listener = object : ConnectivityManager.NetworkCallback() {
            // Android присылает свойства следом за onAvailable, включая уже существующие сети.
            // Синхронный запрос к менеджеру внутри callback может вернуть данные другой стадии передачи карты.
            private val candidates = mutableMapOf<Network, Candidate>()
            private var newNetworkSeen = false

            override fun onAvailable(network: Network) {
                candidates[network] = Candidate()
            }

            override fun onCapabilitiesChanged(network: Network, capabilities: NetworkCapabilities) {
                val candidate = candidates[network] ?: return
                candidate.capabilities = capabilities
                consider(network, candidate)
            }

            override fun onLinkPropertiesChanged(network: Network, properties: LinkProperties) {
                val candidate = candidates[network] ?: return
                candidate.properties = properties
                consider(network, candidate)
            }

            override fun onLost(network: Network) {
                candidates.remove(network)
                synchronized(lock) {
                    if (expectedGeneration == generation && current.value?.network == network) replace(null)
                }
            }

            private fun consider(network: Network, candidate: Candidate) {
                val capabilities = candidate.capabilities ?: return
                val properties = candidate.properties ?: return
                val name = confirmedInterface(selection, network, capabilities, properties)
                synchronized(lock) {
                    if (expectedGeneration != generation) return
                    val active = current.value
                    if (name == null) {
                        if (active?.network == network) replace(null)
                        return
                    }
                    // При передаче карты у старой и новой сети может совпадать UID владельца.
                    // После появления новой поздние события старой больше ее не подменяют.
                    if (network.networkHandle in before.networks) {
                        if (newNetworkSeen) return
                    } else {
                        newNetworkSeen = true
                    }
                    if (active != null && active.network != network) candidates.remove(active.network)
                    if (active == null || active.network != network || active.name != name) {
                        replace(Route(network, name, selection, applied, recognizesDomains))
                    }
                }
            }
        }
        val request = NetworkRequest.Builder().removeCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
            .addTransportType(NetworkCapabilities.TRANSPORT_VPN).build()
        // clear не должен успеть снять еще не зарегистрированный callback и оставить его висеть после уничтожения службы.
        synchronized(lock) {
            if (expectedGeneration != generation) return
            manager.registerNetworkCallback(request, listener)
            callback = listener
            proxy = endpoint
            privateDns = hasPrivateDns
        }
    }

    // Под lock. Смена владельца, интерфейса и адресов так же важна, как onLost.
    private fun replace(next: Route?) {
        val previous = requests.toList()
        requests.clear()
        current.value = next
        previous.forEach { it.cancel() }
    }

    private fun confirmedInterface(
        selection: VpnNetworkSelection,
        network: Network,
        capabilities: NetworkCapabilities,
        properties: LinkProperties,
    ): String? {
        val facts = VpnNetworkIdentity(
            network.networkHandle,
            capabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN),
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) capabilities.ownerUid else null,
            properties.interfaceName,
            properties.linkAddresses.map { it.address.hostAddress.orEmpty().substringBefore('%') }.toSet(),
        )
        val prepared = try {
            VpnService.prepare(context) == null
        } catch (_: RuntimeException) {
            false
        }
        return facts.interfaceName.takeIf { selection.accepts(facts, prepared) }
    }

    // Событие отзыва может еще ждать в очереди. Сверяем с ОС и саму карту, и то, что она не сменилась за время запроса.
    private fun active(route: Route): Boolean {
        if (current.value !== route) return false
        val name = try {
            val capabilities = manager.getNetworkCapabilities(route.network) ?: return false
            val properties = manager.getLinkProperties(route.network) ?: return false
            confirmedInterface(route.selection, route.network, capabilities, properties)
        } catch (_: RuntimeException) {
            return false
        }
        return name == route.name && current.value === route
    }

    fun clear() {
        val previous = synchronized(lock) {
            generation++
            proxy = null
            privateDns = false
            replace(null)
            callback.also { callback = null }
        }
        previous?.let { runCatching { manager.unregisterNetworkCallback(it) } }
    }

    internal class DelayNetwork(
        val routing: RoutingSettings,
        val recognizesDomains: Boolean,
        val sockets: SocketFactory,
        val resolve: (String) -> InetAddress,
        val active: () -> Boolean,
    )

    /** DNS и все сокеты одной серии замеров принадлежат одной подтвержденной карте. */
    internal fun captureDelay(): DelayNetwork? {
        val route = current.value?.takeIf(::active) ?: return null
        return DelayNetwork(route.routing, route.recognizesDomains, route.network.socketFactory, route.network::getByName) { active(route) }
    }

    class Captured(val proxy: SubscriptionProxy, val sockets: SocketFactory, val valid: () -> Unit)

    /** Проба только на нашей карте этого запуска. Ответ из обычной сети телефона не подтверждает работу туннеля. */
    suspend fun probe(target: String, timeoutMs: Int): TunnelProbeResult {
        val expectedGeneration = synchronized(lock) { generation }
        val route = withTimeoutOrNull(StartCheck.NETWORK_WAIT_MS) { current.filterNotNull().first() }
            ?: return TunnelProbeResult("VpnNotReady")
        if (synchronized(lock) { generation != expectedGeneration } || !active(route)) return TunnelProbeResult("VpnChanged")
        val result = TunnelProbe.probe(target, timeoutMs) { route.network.openConnection(it, Proxy.NO_PROXY) }
        return if (active(route)) result else TunnelProbeResult("VpnChanged")
    }

    /** Дождаться регистрации нашей карты. Ни чужая, ни прежняя неизвестная VPN запасным путем не становятся. */
    suspend fun capture(request: SubscriptionRequest): Captured {
        val expectedGeneration = synchronized(lock) {
            if (privateDns) throw SubscriptionDownloadException(DownloadFailure.PrivateDns)
            generation
        }
        val route = withTimeoutOrNull(5_000) { current.filterNotNull().first() } ?: throw IOException("Сеть VPN не готова")
        if (!active(route)) throw IOException("Сеть VPN изменилась")
        val endpoint = synchronized(lock) {
            if (expectedGeneration != generation || current.value !== route) throw IOException("Сеть VPN изменилась")
            if (privateDns) throw SubscriptionDownloadException(DownloadFailure.PrivateDns)
            val ready = proxy ?: throw IOException("Вход подписок не готов")
            requests.add(request)
            ready
        }
        return Captured(endpoint, route.network.socketFactory) {
            if (!active(route)) throw IOException("Сеть VPN изменилась")
        }
    }

    fun release(request: SubscriptionRequest) = synchronized(lock) { requests.remove(request) }
}
