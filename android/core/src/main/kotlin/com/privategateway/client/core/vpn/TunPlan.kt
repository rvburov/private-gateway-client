package com.privategateway.client.core.vpn

import com.privategateway.client.core.settings.IpAddress
import com.privategateway.client.core.xray.CoreSettings
import java.net.InetAddress
import com.privategateway.client.core.xray.XrayConfig

/** Адрес с длиной префикса: «172.19.0.1/30». */
data class Prefix(val address: String, val length: Int) {
    override fun toString() = "$address/$length"
}

/**
 * Что получает VpnService.Builder перед establish(): адреса карты туннеля, маршруты, DNS и MTU. Весь интернет — в
 * туннель (0.0.0.0/0); DNS — адрес внутри туннеля, его запросы ядро отвечает через сервер (XrayConfig: порт 53 → выход
 * DNS). IPv6 — только с настройкой «IPv6 через сервер»: без адреса и маршрута IPv6 Android сам закрывает IPv6 для всех
 * программ (allowFamily не вызывается) — программа сразу получает «сеть недоступна» и уходит на IPv4, мимо туннеля IPv6
 * не идет.
 *
 * [disallowedApps] — программы мимо VPN раздельного режима (addDisallowedApplication): их трафик Android в карту не пускает.
 * [allowBypass] — строгие маршруты выключены (allowBypass): программа может сама уйти мимо карты, привязавшись к другой сети.
 */
data class TunPlan(
    val addresses: List<Prefix>,
    val routes: List<Prefix>,
    val dnsServers: List<String>,
    val mtu: Int,
    val disallowedApps: List<String> = emptyList(),
    val allowBypass: Boolean = false,
) {
    companion object {
        /** Свой адрес IPv6 туннеля — из частного диапазона fd00::/8 (ULA), в интернете его нет. */
        const val TUN_ADDRESS6 = "fd66:7067:6763::1"
        const val TUN_PREFIX6 = 126

        fun of(settings: CoreSettings, disallowedApps: List<String> = emptyList(), strictRoutes: Boolean = true): TunPlan {
            val addresses = mutableListOf(Prefix(XrayConfig.TUN_ADDRESS, XrayConfig.TUN_PREFIX))
            val routes = mutableListOf(Prefix("0.0.0.0", 0))
            if (settings.ipv6) {
                addresses.add(Prefix(TUN_ADDRESS6, TUN_PREFIX6))
                routes.add(Prefix("::", 0))
            }

            return TunPlan(addresses, routes, listOf(XrayConfig.TUN_DNS), settings.mtu, disallowedApps, !strictRoutes)
        }
    }
}

/**
 * DNS для ядра до туннеля (libXray setDNS): им ядро находит адрес самого сервера, сокет защищен от туннеля. Берется DNS
 * текущей сети телефона (как у десктопа — разрешитель системы); IPv4 — первым; сети без DNS — запасной [FALLBACK].
 * Адреса туннеля и петли (127.0.0.0/8, ::1) не годятся: запрос ушел бы в туннель, которого еще нет, — круг.
 */
object CoreDns {
    const val FALLBACK = "1.1.1.1:53"

    fun endpoint(networkDns: List<String>): String {
        val usable = networkDns.mapNotNull(::usable)
        usable.firstOrNull { ':' !in it }?.let { return "$it:53" }
        usable.firstOrNull()?.let { return "[$it]:53" }
        return FALLBACK
    }

    private val zone = Regex("[a-zA-Z0-9_.-]+")
    private val own6 = IpAddress.parse(TunPlan.TUN_ADDRESS6)!!

    private fun usable(raw: String): String? {
        val text = raw.substringBefore('%')
        val ip = InetAddress.getByAddress(IpAddress.parse(text) ?: return null)
        if (ip.isAnyLocalAddress || ip.isLoopbackAddress || ip.isMulticastAddress || ip.address.contentEquals(own6)) return null
        if (ip.address.size == 4) {
            // Включая IPv4 в записи ::ffff:a.b.c.d. getByAddress не делает запроса DNS.
            val address = ip.hostAddress ?: return null
            if (address == XrayConfig.TUN_DNS || address == XrayConfig.TUN_ADDRESS ||
                address.startsWith("198.18.") || address.startsWith("198.19.") || address == "255.255.255.255"
            ) return null
            return address
        }
        // link-local IPv6 без интерфейса недостижим. Для глобального адреса зона не требуется.
        if (!ip.isLinkLocalAddress) return text
        return raw.takeIf { zone.matches(it.substringAfter('%', "")) }
    }
}

/**
 * DNS ядра вслед за сетью телефона. Ядро находит адрес сервера через DNS сети под туннелем, а DNS прежней сети (роутер
 * Wi-Fi, DNS оператора) из новой обычно недоступен: после смены Wi-Fi ↔ мобильная сервер по имени не находился бы, и
 * новые соединения ждали бы до таймаута. Служба передает сюда DNS каждой новой сети; ядру — только то, что изменилось.
 */
class CoreDnsFollower(networkDns: List<String>) {
    /** Адрес, который сейчас у ядра. */
    var endpoint: String = CoreDns.endpoint(networkDns)
        private set

    /** Запоминаем DNS только после подтверждения ядром. Повтор той же сети после сбоя снова вызовет change. */
    fun update(networkDns: List<String>, change: (String) -> Boolean): Boolean {
        val next = CoreDns.endpoint(networkDns)
        if (next == endpoint) return true
        if (!change(next)) return false
        endpoint = next
        return true
    }
}
