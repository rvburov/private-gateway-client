package com.privategateway.client.vpn

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.util.Log
import java.io.FileDescriptor
import com.privategateway.client.core.text.SecretMasker
import com.privategateway.client.core.servers.TransportParameterRules
import com.privategateway.client.core.servers.Latency
import com.privategateway.client.core.servers.LatencyFailure
import com.privategateway.client.core.settings.TunnelSettings
import com.privategateway.client.core.vpn.TunnelHealth
import com.privategateway.client.core.vpn.CoreDns
import com.privategateway.client.core.vpn.TunnelState
import com.privategateway.client.core.vpn.TunnelStatus
import com.privategateway.client.core.xray.PingBatch
import com.privategateway.client.core.xray.PingTarget
import com.privategateway.client.core.xray.XrayResponse
import com.privategateway.client.data.ServerRepository
import com.privategateway.client.data.SettingsRepository
import dagger.hilt.android.qualifiers.ApplicationContext
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.distinctUntilChangedBy
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlin.coroutines.resume
import javax.inject.Inject
import javax.inject.Singleton

/** DNS текущей сети телефона — для адресов серверов при замере (без туннеля); в тестах подделка. */
fun interface NetworkDns {
    fun current(): List<String>

    /** Идентичность физической сети, чтобы результат Wi-Fi не попал в список после перехода на мобильную сеть. */
    fun identity(): String = current().joinToString(",")
}

@Singleton
class SystemNetworkDns @Inject constructor(@param:ApplicationContext private val context: Context) : NetworkDns {
    override fun current(): List<String> {
        val connectivity = context.getSystemService(ConnectivityManager::class.java) ?: return emptyList()
        val properties = connectivity.getLinkProperties(ServerTcp.underlying(context)) ?: return emptyList()
        return properties.dnsServers.mapNotNull { it.hostAddress }
    }

    override fun identity(): String = ServerTcp.underlying(context)?.let(::identity) ?: NO_NETWORK

    private fun identity(network: Network): String {
        val connectivity = context.getSystemService(ConnectivityManager::class.java) ?: return NO_NETWORK
        val properties = connectivity.getLinkProperties(network)
        return "$network:${properties?.interfaceName}:${properties?.dnsServers}:${properties?.linkAddresses}"
    }

    /** После protect сокет привязывается к той же физической сети, чей DNS и идентичность указаны в замере. */
    fun bind(socket: FileDescriptor, expected: String): Boolean = runCatching {
        val network = ServerTcp.underlying(context) ?: return false
        if (identity(network) != expected) return false
        network.bindSocket(socket)
        identity() == expected
    }.getOrDefault(false)

    internal companion object {
        const val NO_NETWORK = "none"
    }
}

/**
 * Итог замера: все порции замерены; подключение меняется; замер уже идет; Android закрыл
 * сеть приложению без туннеля («Блокировать подключения без VPN») — серверы не мерятся, их прежние задержки остаются.
 */
enum class MeasureResult {
    Done,
    Busy,
    Running,
    Blocked,
}

data class LatencyProgress(val done: Int = 0, val total: Int = 0)

/**
 * Задержка серверов через настоящее ядро (решение 424): libXray `pingBatch` по 5 серверов, тот же выход, что у туннеля,
 * с текущими настройками. Ядро замера живет в отдельном процессе: DNS и сокеты действующего туннеля не меняются. Перед каждой
 * порцией состояние проверяется; порция, во время которой изменилось подключение, отбрасывается. Итоги пишутся порцией —
 * список обновляется по мере замера. Только по просьбе пользователя, как у десктопа.
 */
@Singleton
class LatencyMeter @Inject constructor(
    private val engine: LatencyWorker,
    private val servers: ServerRepository,
    private val settings: SettingsRepository,
    private val monitor: TunnelMonitor,
    private val network: NetworkDns,
) {
    private class PhysicalPath(val identity: String, val revision: Long) {
        val key = "$revision:$identity"
    }

    private var observed: PhysicalPath? = null
    private val running = Mutex()
    private val state = MutableStateFlow(false)
    private val workers = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val completed = MutableStateFlow(LatencyProgress())
    val progress = completed.asStateFlow()

    init {
        workers.launch {
            // Статистика трафика не должна заново разбирать и сортировать правила маршрутизации.
            monitor.status.distinctUntilChangedBy(::sessionIdentity)
                .combine(settings.tunnel.distinctUntilChanged()) { status, tunnel -> connectionIdentity(status, tunnel) }
                .distinctUntilChanged().collect { servers.markLatencyStale(connectionId = it) }
        }
    }

    /** Сообщение Android о смене сети: без фонового опроса и без запуска новых сетевых проб. */
    fun networkChanged() {
        physicalPath()
    }

    // За одну порцию телефон может успеть вернуться в ту же сеть. Старые пробы в ней уже недействительны.
    @Synchronized
    private fun physicalPath(): PhysicalPath {
        val identity = network.identity()
        val before = observed
        if (before != null && before.identity == identity) return before
        val path = PhysicalPath(identity, (before?.revision ?: 0L) + 1)
        observed = path
        servers.markLatencyStale(networkId = path.key)
        return path
    }

    /** Идет ли замер — для кнопки «Обновить». */
    val measuring: StateFlow<Boolean> = state.asStateFlow()

    suspend fun measure(): MeasureResult {
        val unchanged = monitor.trackSession()
        val session = monitor.status.value
        val path = physicalPath()
        if (!stable(session)) {
            return MeasureResult.Busy
        }

        if (monitor.blocked.value && session.state != TunnelState.Connected) {
            return MeasureResult.Blocked
        }

        if (!running.tryLock()) {
            return MeasureResult.Running
        }

        state.value = true
        try {
            val targets = servers.servers.first().mapNotNull { item -> servers.load(item.id)?.let { PingTarget(item.id, it) } }
            val sensitive = targets.flatMap { TransportParameterRules.sensitiveExtraValues(it.server) }
            val definitions = targets.associate { it.id to it.server }
            val tunnel = settings.tunnel.first()
            val timeout = (tunnel.connection.probeTimeoutMs / 1_000).toInt().coerceAtMost(30)
            val target = probeTarget(tunnel)
            val plan = PingBatch.plan(targets, tunnel.core(), url = target ?: PingBatch.TARGET, timeoutSeconds = timeout)
            val connectionId = connectionIdentity(session, tunnel)
            suspend fun interrupted(): MeasureResult? {
                val current = settings.tunnel.first()
                if (!unchanged() || !sameSession(session, path) || connectionIdentity(session, current) != connectionId) {
                    return MeasureResult.Busy
                }
                if (monitor.blocked.value && session.state != TunnelState.Connected) return MeasureResult.Blocked
                return null
            }

            interrupted()?.let { return it }
            completed.value = LatencyProgress(plan.unsupported.size, targets.size)
            // После прерванного обновления видно, какие числа остались от предыдущего прохода.
            servers.markLatencyStale()
            if (target == null || path.identity == SystemNetworkDns.NO_NETWORK) {
                // Запрос невозможен. Серверы не проверялись, и их нельзя объявлять недоступными.
                Log.w(TAG, if (target == null) "pingBatch: NoTunnelTarget" else "pingBatch: NoPhysicalNetwork")
                val skipped = targets.associate { it.id to Latency.failed(LatencyFailure.CoreFailed) }
                servers.setLatency(skipped + plan.unsupported, path.key, connectionId, definitions)
                completed.value = LatencyProgress(targets.size, targets.size)
                return MeasureResult.Done
            }
            servers.setLatency(plan.unsupported, path.key, connectionId, definitions)
            val dns = CoreDns.endpoint(network.current())
            for (chunk in plan.chunks) {
                interrupted()?.let { return it }
                // Отдельно учитываем время привязки к процессу. Зависший вызов Binder не удерживает весь список.
                val response = withTimeoutOrNull(timeout * 1_000L + LatencyProbeService.BIND_TIMEOUT_MS) {
                    request(chunk.request, dns, path.identity)
                }
                interrupted()?.let { return it }

                val failure = XrayResponse.parse(response)
                if (!failure.success) {
                    Log.w(TAG, "pingBatch: " + SecretMasker.mask(failure.error ?: "нет ответа", sensitive))
                }

                chunk.errors(response).forEach { (id, error) -> Log.i(TAG, "pingBatch $id: " + SecretMasker.mask(error, sensitive)) }

                servers.setLatency(chunk.results(response), path.key, connectionId, definitions)
                completed.value = completed.value.copy(done = completed.value.done + chunk.ids.size)
            }

            return MeasureResult.Done
        } finally {
            state.value = false
            running.unlock()
        }
    }

    private fun stable(status: TunnelStatus) = !status.offline && status.state in listOf(TunnelState.Off, TunnelState.Error, TunnelState.Connected)

    private suspend fun request(json: String, dns: String, networkId: String): String? = suspendCancellableCoroutine { continuation ->
        // Резервируем номер до передачи работы на IO. Поздняя отмена относится только к этой порции.
        val worker = engine.reserve(networkId) ?: engine
        val job = workers.launch {
            if (!continuation.isActive) return@launch
            val result = try {
                worker.ping(json, dns)
            } catch (cancelled: CancellationException) {
                continuation.cancel(cancelled)
                return@launch
            } catch (_: Exception) {
                null
            }
            if (continuation.isActive) continuation.resume(result)
        }
        continuation.invokeOnCancellation {
            job.cancel()
            worker.cancel()
        }
    }

    private fun sameSession(before: TunnelStatus, path: PhysicalPath): Boolean {
        val now = monitor.status.value
        return stable(now) && now.state == before.state && now.serverId == before.serverId && now.since == before.since && physicalPath() === path
    }

    private companion object {
        const val TAG = "PrivateGateway"

        fun probeTarget(tunnel: TunnelSettings): String? = TunnelHealth().targets(tunnel.routing, tunnel.recognizesDomains).firstOrNull()

        fun sessionIdentity(status: TunnelStatus): String = with(status) {
            listOf(state, serverId, since, offline, localOnly).joinToString(":")
        }

        // Только параметры, которые участвуют в построении выхода, выборе цели и сроке ручной пробы.
        fun connectionIdentity(status: TunnelStatus, tunnel: TunnelSettings): String = with(tunnel.connection) {
            listOf(sessionIdentity(status), mux, fingerprint, tlsFragment, probeTimeoutMs, probeTarget(tunnel)).joinToString(":")
        }
    }
}
