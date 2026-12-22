package com.privategateway.client.vpn

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import com.privategateway.client.core.servers.ProxyProtocol
import com.privategateway.client.core.servers.ServerDefinition
import com.privategateway.client.core.servers.TransportKind
import com.privategateway.client.core.vpn.TunnelHealth
import com.privategateway.client.core.vpn.TunnelProbe
import com.privategateway.client.core.vpn.TunnelState
import com.privategateway.client.data.ServerRepository
import dagger.hilt.android.qualifiers.ApplicationContext
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.isActive
import kotlinx.coroutines.withContext
import java.io.IOException
import java.io.InputStream
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.URI
import javax.inject.Inject
import javax.net.ssl.HttpsURLConnection
import javax.net.ssl.SSLSocket
import javax.net.ssl.SSLSocketFactory
import kotlin.math.roundToInt

/**
 * «Задержка» на «Проверке» (решение 509, DelayBreakdown десктопа): до сервера, через сервер по открытому соединению и новое
 * соединение — медианы замеров, мс; не измерено — null. [measuredAt] — когда замер кончился (мс от эпохи).
 */
data class DelayBreakdown(val toServerMs: Int?, val throughServerMs: Int?, val newConnectionMs: Int?, val measuredAt: Long) {
    /** Сколько кругов до сервера уходит на новое соединение — по замерам, с одним знаком после запятой; не измерено — null. */
    val rounds: Double?
        get() {
            val one = toServerMs ?: return null
            val fresh = newConnectionMs ?: return null
            return if (one > 0) (fresh * 10.0 / one).roundToInt() / 10.0 else null
        }

    companion object {
        /** Медиана: середина по порядку, у четного числа — среднее двух средних (с округлением вверх); замеров нет — null. */
        fun median(samples: List<Int>): Int? {
            if (samples.isEmpty()) {
                return null
            }

            val sorted = samples.sorted()
            val middle = sorted.size / 2
            return if (sorted.size % 2 == 1) sorted[middle] else ((sorted[middle - 1] + sorted[middle]) / 2.0).roundToInt()
        }
    }
}

/** Замер задержки под защитой; защиты нет — null. В тестах — подделка. */
fun interface TunnelDelay {
    suspend fun measure(): DelayBreakdown?
}

/**
 * Задержка, как у десктопа (Gateway.Delay): «До сервера» — прямое соединение TCP с адресом сервера мимо туннеля (сокет на
 * сети под туннелем: владельцу VPN Android это разрешает), один круг по сети; «Через сервер» — запрос к проверочному адресу
 * через туннель и сервер по уже открытому соединению (первый запрос — прогрев, не в счет); «Новое соединение» — тот же запрос
 * каждый раз по новому соединению: соединение с сервером, его рукопожатие, TLS до сайта и сам запрос. Каждое — медиана трех.
 * Сервер по UDP (Hysteria2, TUIC, WireGuard, QUIC) — «До сервера» не меряется. Адрес сервера никуда не пишется.
 */
class DeviceTunnelDelay @Inject constructor(
    @param:ApplicationContext private val context: Context,
    private val servers: ServerRepository,
    private val monitor: TunnelMonitor,
    private val vpn: OwnVpnNetwork,
) : TunnelDelay {
    override suspend fun measure(): DelayBreakdown? = withContext(Dispatchers.IO) {
        val unchanged = monitor.trackSession()
        val status = monitor.status.value
        val id = status.serverId
        if (status.state != TunnelState.Connected || id == null || status.offline || status.localOnly) return@withContext null
        val network = vpn.captureDelay() ?: return@withContext null
        val physical = SystemNetworkDns(context)
        val networkId = physical.identity()
        val target = TunnelHealth().targets(network.routing, network.recognizesDomains).firstOrNull()?.let(::URI) ?: return@withContext null
        val server = servers.load(id) ?: return@withContext null
        fun current() = isActive && unchanged() && network.active() && physical.identity() == networkId

        val result = delaySeries(::current, {
            if (ServerTcp.measurable(server)) toServer(server.host.trim('[', ']'), server.port, ::current) else null
        }) { warm -> through(target, network, warm, ::current) }
        result?.takeIf { servers.load(id) == server && current() }
    }

    /** Соединение TCP с сервером через сеть под туннелем ([ServerTcp]), медиана [SAMPLES] замеров. */
    private fun toServer(host: String, port: Int, current: () -> Boolean): Int? {
        val network = ServerTcp.underlying(context) ?: return null
        val address = ServerTcp.resolve(network, host) ?: return null
        return DelayBreakdown.median((1..SAMPLES).mapNotNull {
            if (!current()) return null
            ServerTcp.connectMs(network, address, port, TIMEOUT_MS)
        })
    }

    /** Запрос к проверочному адресу через туннель: [warm] — по одному соединению, иначе каждый раз по новому. */
    private fun through(target: URI, network: OwnVpnNetwork.DelayNetwork, warm: Boolean, current: () -> Boolean): Int? {
        val host = target.host ?: return null
        val method = TunnelProbe.method(target.toString())
        val path = target.rawPath?.takeIf { it.isNotEmpty() } ?: "/"
        val address = try {
            network.resolve(host)
        } catch (_: IOException) {
            return null
        }

        val samples = mutableListOf<Int>()
        try {
            if (!current()) return null
            if (warm) {
                open(network, address, host).use { socket ->
                    if (!exchange(socket, host, path, method)) {
                        return null
                    }

                    repeat(SAMPLES) {
                        if (!current()) return null
                        val started = System.nanoTime()
                        if (!exchange(socket, host, path, method)) return null
                        samples += millis(started)
                    }
                }
            } else {
                repeat(SAMPLES) {
                    if (!current()) return null
                    try {
                        val started = System.nanoTime()
                        open(network, address, host).use { socket ->
                            if (exchange(socket, host, path, method)) {
                                samples += millis(started)
                            }
                        }
                    } catch (_: IOException) {
                        // Не ответил — замер не в счет.
                    }
                }
            }
        } catch (_: IOException) {
            // Соединение оборвалось — в счет только то, что успели.
        }

        return DelayBreakdown.median(samples)
    }

    /** Соединение TLS с проверочным адресом; сертификат и имя проверяются, как у любой программы. */
    private fun open(network: OwnVpnNetwork.DelayNetwork, address: InetAddress, host: String): SSLSocket {
        val plain = network.sockets.createSocket()
        try {
            plain.tcpNoDelay = true
            plain.soTimeout = TIMEOUT_MS
            plain.connect(InetSocketAddress(address, HTTPS_PORT), TIMEOUT_MS)
            val tls = (SSLSocketFactory.getDefault() as SSLSocketFactory).createSocket(plain, host, HTTPS_PORT, true) as SSLSocket
            tls.soTimeout = TIMEOUT_MS
            tls.startHandshake()
            if (!HttpsURLConnection.getDefaultHostnameVerifier().verify(host, tls.session)) {
                tls.close()
                throw IOException("hostname")
            }

            return tls
        } catch (e: IOException) {
            plain.close()
            throw e
        }
    }

    /** Запрашиваем ту же цель тем же методом, что и при запуске VPN. Перенаправления запрещены. */
    private fun exchange(socket: SSLSocket, host: String, path: String, method: String): Boolean {
        val request = "$method $path HTTP/1.1\r\nHost: $host\r\nUser-Agent: PrivateGateway\r\nAccept: */*\r\nConnection: keep-alive\r\n\r\n"
        val output = socket.getOutputStream()
        output.write(request.toByteArray(Charsets.US_ASCII))
        output.flush()
        return delayReplySucceeded(socket.getInputStream(), method == "GET")
    }

    private fun millis(started: Long): Int = ((System.nanoTime() - started) / 1_000_000.0).roundToInt().coerceAtLeast(1)

    private companion object {
        /** Сколько замеров на каждое число; на экране — медиана. */
        const val SAMPLES = 3
        const val TIMEOUT_MS = 5_000
        const val HTTPS_PORT = 443
    }
}

/** У HEAD нет тела. Для GET нужно дочитать ровно один ответ перед повторным запросом в том же сокете. */
internal fun delayReplySucceeded(input: InputStream, get: Boolean): Boolean {
    var headerBudget = 16 * 1024
    fun line(): String? {
        val text = StringBuilder()
        while (headerBudget-- > 0) {
            val next = input.read()
            if (next < 0) return null
            if (next == 13) return if (headerBudget-- > 0 && input.read() == 10) text.toString() else null
            if (next == 10) return null
            text.append(next.toChar())
        }
        return null
    }

    val status = line() ?: return false
    if (!status.matches(Regex("""HTTP/1\.[01] 2[0-9]{2}(?: .*)?"""))) return false
    var length: Int? = null
    var chunked = false
    while (true) {
        val header = line() ?: return false
        if (header.isEmpty()) break
        if (!get) continue
        val value = header.substringAfter(':', "").trim()
        when (header.substringBefore(':').lowercase()) {
            "content-length" -> {
                if (length != null || chunked || !value.all { it in '0'..'9' }) return false
                length = value.toIntOrNull() ?: return false
            }
            "transfer-encoding" -> {
                if (length != null || chunked || !value.equals("chunked", ignoreCase = true)) return false
                chunked = true
            }
        }
    }
    if (!get || status.substring(9, 12) == "204") return true

    // Ответ trace содержит сетевые данные. Ничего не сохраняем и не выводим в журнал.
    var left = 4096
    fun discard(count: Int): Boolean {
        if (count !in 0..left) return false
        left -= count
        repeat(count) { if (input.read() < 0) return false }
        return true
    }
    if (!chunked) return discard(length ?: return false)
    while (true) {
        val size = line()?.substringBefore(';') ?: return false
        if (!size.matches(Regex("[0-9a-fA-F]+"))) return false
        val count = size.toIntOrNull(16) ?: return false
        if (count == 0) {
            while (true) {
                val trailer = line() ?: return false
                if (trailer.isEmpty()) return true
            }
        }
        if (!discard(count) || line() != "") return false
    }
}

/** Смена карты или попытки между сериями исключает весь результат, включая уже полученные числа. */
internal fun delaySeries(current: () -> Boolean, direct: () -> Int?, through: (Boolean) -> Int?): DelayBreakdown? {
    if (!current()) return null
    val tcp = direct()
    if (!current()) return null
    val warm = through(true)
    if (!current()) return null
    val fresh = through(false)
    return if (current()) DelayBreakdown(tcp, warm, fresh, System.currentTimeMillis()) else null
}

/**
 * Отвечает ли сервер по TCP мимо туннеля — через сеть под ним (сокет на этой сети владельцу VPN Android разрешает), адрес —
 * через DNS этой же сети, а не туннеля (там FakeDNS). Нужна, чтобы различать «сеть не пускает к серверу» и «сервер принимает
 * соединение, но связи через него нет» (отчет Android 2026-11-05: мобильная сеть, PGC-NET-001), как служба десктопа
 * (Gateway.Delay). Адрес сервера никуда не пишется.
 */
object ServerTcp {
    private val UDP_PROTOCOLS = setOf(ProxyProtocol.Hysteria2, ProxyProtocol.Tuic, ProxyProtocol.WireGuard)
    private val UDP_TRANSPORTS = setOf(TransportKind.Quic, TransportKind.Udp)
    private const val PROBE_TIMEOUT_MS = 5_000

    /** По TCP сервер мерить можно: не UDP-протокол (Hysteria2, TUIC, WireGuard) и не QUIC. */
    fun measurable(server: ServerDefinition): Boolean = server.protocol !in UDP_PROTOCOLS && server.transport.kind !in UDP_TRANSPORTS

    /**
     * Строка журнала после отказа туннеля: сервер ответил по TCP (сколько мс) или молчит. Порт — да, адрес — нет. Мерить
     * нечем (UDP, нет сети под туннелем, имя не нашлось) — так и сказано, без вердикта.
     */
    fun verdict(context: Context, server: ServerDefinition): String {
        if (!measurable(server)) return "server tcp not checked  udp protocol"
        val network = underlying(context) ?: return "server tcp not checked  no network under the tunnel"
        val address = resolve(network, server.host.trim('[', ']')) ?: return "server tcp not checked  name not found in this network"
        val ms = connectMs(network, address, server.port, PROBE_TIMEOUT_MS)
        return if (ms != null) {
            "server answers on tcp  port=${server.port} ms=$ms  profile not accepted or no internet through the server"
        } else {
            "server silent on tcp  port=${server.port}  this network does not reach it or the server is off"
        }
    }

    /** Одно соединение TCP с сервером через [network]; не открылось — null. */
    fun connectMs(network: Network, address: InetAddress, port: Int, timeoutMs: Int): Int? = try {
        network.socketFactory.createSocket().use { socket ->
            socket.tcpNoDelay = true
            val started = System.nanoTime()
            socket.connect(InetSocketAddress(address, port), timeoutMs)
            ((System.nanoTime() - started) / 1_000_000.0).roundToInt().coerceAtLeast(1)
        }
    } catch (_: IOException) {
        null
    } catch (_: SecurityException) {
        // Android не дал сокет мимо туннеля — не измерено.
        null
    }

    /** Адрес сервера через DNS сети под туннелем; не нашелся — null. */
    fun resolve(network: Network, host: String): InetAddress? = try {
        network.getAllByName(host).firstOrNull()
    } catch (_: IOException) {
        null
    } catch (_: SecurityException) {
        null
    }

    /** Вне VPN — активная сеть Android; под туннелем проверенная физическая сеть раньше непроверенной. */
    fun underlying(context: Context): Network? {
        val manager = context.getSystemService(ConnectivityManager::class.java) ?: return null
        val active = manager.activeNetwork
        if (active != null && manager.getNetworkCapabilities(active)?.let {
            !it.hasTransport(NetworkCapabilities.TRANSPORT_VPN) && it.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
        } == true) return active
        @Suppress("DEPRECATION")
        val all = manager.allNetworks
        val physical = all.mapNotNull { network ->
            manager.getNetworkCapabilities(network)
                ?.takeIf { !it.hasTransport(NetworkCapabilities.TRANSPORT_VPN) && it.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) }
                ?.let { network to it.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED) }
        }

        return (physical.firstOrNull { it.second } ?: physical.firstOrNull())?.first
    }
}
