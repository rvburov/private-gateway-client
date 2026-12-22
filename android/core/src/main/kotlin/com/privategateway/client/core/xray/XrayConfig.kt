package com.privategateway.client.core.xray

import com.privategateway.client.core.account.AccountApi
import com.privategateway.client.core.links.JsonText
import com.privategateway.client.core.servers.ProxyProtocol
import com.privategateway.client.core.servers.ServerDefinition
import com.privategateway.client.core.servers.TransportKind
import com.privategateway.client.core.servers.TransportSecurity
import com.privategateway.client.core.servers.TransportParameterRules
import com.privategateway.client.core.settings.AlwaysAllowed
import com.privategateway.client.core.settings.CoreLogLevel
import com.privategateway.client.core.settings.IpAddress
import com.privategateway.client.core.settings.RuleAction
import com.privategateway.client.core.settings.ServiceSites
import com.privategateway.client.core.settings.SiteRule
import com.privategateway.client.core.settings.SitePattern
import java.util.Locale

/** Почему ядро Xray не возьмется за сервер — как у десктопа (`CoreRejection`). */
enum class CoreRejection {
    /** Hysteria2 и TUIC — для второго ядра, на Android его пока нет. */
    UnsupportedProtocol,

    /** Нет данных доступа: UUID, пароля или ключа. */
    MissingCredentials,

    /** Транспорт, которого у протокола в Xray нет (например, QUIC у VLESS). */
    UnsupportedTransport,

    /**
     * VLESS или Trojan без TLS и REALITY на открытом адресе ([XrayConfig.unencrypted]): трафик шел бы к серверу открытым.
     * Ядро libXray такой выход не строит («vless without TLS … is prohibited»).
     */
    Unencrypted,
}

/** Конфиг Xray (текст JSON) или причина отказа. */
data class XrayConfigResult(val json: String?, val rejection: CoreRejection?) {
    val isOk: Boolean get() = json != null
}

/**
 * Настройки подключения на телефоне — то, что из настроек десктопа имеет смысл на Android.
 *
 * @property dns DNS ядра: адрес DoH или IP; запросы к нему идут через сервер.
 * @property allowLan локальная сеть мимо туннеля (принтер, телевизор); иначе — блок.
 * @property ipv6 IPv6 через сервер; иначе адреса IPv6 закрыты, а DNS отвечает только IPv4.
 * @property mux мультиплексирование соединений (не с XTLS Vision).
 * @property fingerprint отпечаток TLS (uTLS): null — из профиля сервера.
 * @property sniffing распознавание имени сайта в TLS, HTTP и QUIC — только для правил.
 * @property mtu MTU туннеля.
 * @property logLevel внутренняя подробность ядра; журнал соединений выключен. Приложение направляет ошибки в частный
 *   очищаемый канал, события правил не передает в системный журнал; изолированные пробы закрывают сырую консоль.
 * @property lanDns свой DNS в частной сети (`TunnelSettings.lanDns`): запросы самого Xray к нему идут напрямую.
 * @property fragment фрагментация TLS ClientHello против DPI: выход сервера дозванивается через выход фрагментации.
 * @property rules правила для сайтов, которые сейчас действуют (`RoutingSettings.coreRules`): точнее — раньше (решение 739).
 * @property blockOthers «Остальные сайты: Блокировать» (решение 740): после правил — «Пропускается всегда», остальное — блок.
 * @property fakeDns FakeDNS, как у десктопа (решение 749): DNS отвечает адресами пула [XrayConfig.FAKE_DNS_POOL], ядро по ним
 *   знает имя сайта; настоящий адрес нужен только имени самого сервера.
 */
data class CoreSettings(
    val dns: String = XrayConfig.DEFAULT_DNS,
    val allowLan: Boolean = false,
    val ipv6: Boolean = false,
    val mux: Boolean = false,
    val fingerprint: String? = null,
    val sniffing: Boolean = true,
    val mtu: Int = 1500,
    val logLevel: CoreLogLevel = CoreLogLevel.Warning,
    val lanDns: String? = null,
    val fragment: Boolean = false,
    val rules: List<SiteRule> = emptyList(),
    val blockOthers: Boolean = false,
    val fakeDns: Boolean = false,
)

/**
 * Конфиг Xray-core для телефона: приложение собирает его само — из описания сервера и настроек, а не из готового текста
 * (модель угроз, как у службы десктопа). Вход — TUN: дескриптор дает VpnService, Xray получает его через `env`
 * (`xray.tun.fd`); выход — выбранный сервер (тот же, что собирает десктоп, `XrayConfigBuilder`), прямой, блок и DNS.
 * Запросы DNS из туннеля отвечает DNS ядра через сервер. Журнал соединений выключен: адреса сайтов в журнал не попадают.
 */
object XrayConfig {
    const val TUN_TAG = "tun-in"
    const val PROXY_TAG = "proxy"
    const val DIRECT_TAG = "direct"
    const val BLOCK_TAG = "block"
    const val DNS_TAG = "dns-out"
    private const val RESOLVER_TAG = "dns-core"
    const val SUBSCRIPTION_TAG = "subscriptions-in"
    const val FRAGMENT_TAG = "fragment"

    /**
     * Выход DNS: A и AAAA (типы 1 и 28) отвечает сам, остальное — отказ REFUSED (код 5). Правилами `rules`: прежний
     * «nonIPQuery» Xray-core 26.x объявил к удалению. Как у десктопа.
     */
    private val DNS_RULES = listOf(
        linkedMapOf("action" to "hijack", "qType" to "1,28"),
        linkedMapOf("action" to "return", "rCode" to 5),
    )

    /** Адрес TUN телефона и адрес, на который ОС шлет DNS: тот же план, что у десктопа. */
    const val TUN_ADDRESS = "172.19.0.1"
    const val TUN_PREFIX = 30
    const val TUN_DNS = "172.19.0.2"

    /** DNS по умолчанию: DoH через туннель. */
    const val DEFAULT_DNS = "https://1.1.1.1/dns-query"

    /** Пул адресов FakeDNS — как у десктопа (198.18.0.0/15, адреса для испытаний сетей): в локальной сети его нет. */
    const val FAKE_DNS_POOL = "198.18.0.0/15"

    /** Локальные и особые адреса — тот же список, что у десктопа (`LocalNetworks`). */
    val localNetworks = listOf(
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24",
        "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/4", "240.0.0.0/4",
        "255.255.255.255/32", "::/128", "::1/128", "fc00::/7", "fe80::/10", "ff00::/8",
    )

    /** Тот же список, который правила ядра открывают напрямую при allowLan; null — имя, без поиска DNS. */
    internal fun localAddress(address: String): Boolean? =
        literal(address.trim('[', ']'))?.let { ip -> localNetworks.any { inNetwork(ip, it) } }

    /**
     * @param server выбранный сервер.
     * @param settings настройки подключения.
     * @param tunFd дескриптор TUN от VpnService.
     */
    fun build(server: ServerDefinition, settings: CoreSettings, tunFd: Int, subscriptionProxy: SubscriptionProxy? = null, localOnly: Boolean = false): XrayConfigResult {
        val outbound = if (localOnly) Outbound(freedom(PROXY_TAG, settings), null) else outbound(server, settings)
        outbound.rejection?.let { return XrayConfigResult(null, it) }

        // Для восстановленного имени Xray проверяет разрешенные IP на втором проходе IPIfNonMatch.
        // Безусловный запрет TUN в конце первого прохода до него не допускает. В таком режиме
        // выбираем блок как выход по умолчанию, чтобы отказ DNS тоже не давал доступа.
        val blockByDefault = settings.fakeDns && settings.blockOthers && settings.rules.any {
            it.action != RuleAction.Block && SitePattern.isAddress(it.pattern)
        }
        val block = linkedMapOf("tag" to BLOCK_TAG, "protocol" to "blackhole")
        val config = linkedMapOf<String, Any?>(
            "log" to linkedMapOf("loglevel" to settings.logLevel.xray, "access" to "none", "dnsLog" to false),
            "env" to linkedMapOf("xray.tun.fd" to tunFd.toString()),
            "dns" to linkedMapOf(
                "servers" to dnsServers(server, settings),
                "queryStrategy" to if (settings.ipv6) "UseIP" else "UseIPv4",
                // Отказ DNS для самого узла не должен отправить его имя в пул FakeDNS.
                "disableFallbackIfMatch" to settings.fakeDns,
            ).apply {
                if (blockByDefault) put("tag", RESOLVER_TAG)
            },
            "inbounds" to listOfNotNull(
                linkedMapOf(
                    "tag" to TUN_TAG,
                    "protocol" to "tun",
                    "settings" to linkedMapOf("name" to "xray0", "mtu" to settings.mtu),
                    "sniffing" to sniffing(settings),
                ),
                subscriptionProxy?.let {
                    linkedMapOf(
                        "tag" to SUBSCRIPTION_TAG,
                        "listen" to "127.0.0.1",
                        "port" to it.port,
                        "protocol" to "http",
                        "settings" to linkedMapOf("accounts" to listOf(linkedMapOf("user" to it.user, "pass" to it.password))),
                    )
                },
            ),
            "outbounds" to listOfNotNull(
                block.takeIf { blockByDefault },
                outbound.json,
                freedom(DIRECT_TAG, settings),
                block.takeUnless { blockByDefault },
                fragment().takeIf { outbound.json?.let { usesFragment(it) } == true },
                // Запросы не A и AAAA — сразу отказ REFUSED, как раньше «nonIPQuery: reject» (DNS_RULES); без правил Xray 26 — пустой NOERROR.
                linkedMapOf("tag" to DNS_TAG, "protocol" to "dns", "settings" to linkedMapOf("rules" to DNS_RULES)),
            ),
            "routing" to linkedMapOf("domainStrategy" to routingStrategy(settings), "rules" to rules(settings, subscriptionProxy != null, blockByDefault)),
        )
        if (settings.fakeDns) {
            config["fakedns"] = listOf(linkedMapOf("ipPool" to FAKE_DNS_POOL, "poolSize" to 65535))
        }

        return XrayConfigResult(JsonText.value(config), null)
    }

    /**
     * В libXray сокеты ядра защищены от входа в TUN. При отказе DNS ядра UseIPv* может повторить запрос
     * через DNS физической сети. Для имени из FakeDNS и режима «Только IPv4» такой повтор недопустим.
     * В локальном фильтре роль основного выхода выполняет freedom, для него тоже нужен настоящий адрес.
     */
    private fun freedom(tag: String, settings: CoreSettings): Map<String, Any?> {
        val strategy = when {
            !settings.ipv6 -> "ForceIPv4"
            settings.fakeDns || tag == PROXY_TAG -> "ForceIPv4v6"
            else -> "AsIs"
        }
        return linkedMapOf<String, Any?>(
            "tag" to tag,
            "protocol" to "freedom",
            "streamSettings" to linkedMapOf("sockopt" to linkedMapOf("domainStrategy" to strategy)),
        ).apply {
            if (tag == PROXY_TAG) put("settings", linkedMapOf("finalRules" to listOf(linkedMapOf("action" to "allow"))))
        }
    }

    /**
     * Распознавание в TUN: домен из HTTP, TLS и QUIC — только для правил, соединение идет туда, куда просили. С FakeDNS — еще
     * имя по адресу из пула, и с ним соединение идет уже к имени (ядро меняет цель для адресов FakeDNS и при routeOnly); без
     * распознавания HTTP и TLS имя берется только из адреса, без чтения данных. Как у десктопа.
     */
    private fun sniffing(settings: CoreSettings): Map<String, Any?> = if (!settings.fakeDns) {
        linkedMapOf("enabled" to settings.sniffing, "destOverride" to listOf("http", "tls", "quic"), "routeOnly" to true)
    } else {
        linkedMapOf(
            "enabled" to true,
            "destOverride" to if (settings.sniffing) listOf("http", "tls", "quic", "fakedns") else listOf("fakedns"),
            "metadataOnly" to !settings.sniffing,
            "routeOnly" to true,
        )
    }

    /**
     * Серверы DNS ядра. С FakeDNS — сначала настоящий DNS для имени самого сервера (иначе ядро дозванивалось бы до адреса
     * пула), затем FakeDNS, затем настоящий DNS для запросов, которые FakeDNS не отвечает (AAAA: пул только IPv4).
     */
    private fun dnsServers(server: ServerDefinition, settings: CoreSettings): List<Any> {
        if (!settings.fakeDns) {
            return listOf(settings.dns)
        }

        val names = linkedSetOf<String>()
        fun include(address: String?) {
            val host = address?.trim('[', ']')?.trimEnd('.')?.lowercase(Locale.ROOT) ?: return
            if (host.isNotEmpty() && literal(host) == null) names.add("full:$host")
        }

        // У XHTTP прием может идти с другого сервера. SNI и заголовок Host адресами подключения не являются.
        fun includeDownloads(extra: Map<*, *>?) {
            val download = extra?.get("downloadSettings") as? Map<*, *> ?: return
            include(download["address"] as? String)
            for (key in listOf("xhttpSettings", "splithttpSettings")) {
                val nested = download[key] as? Map<*, *> ?: continue
                includeDownloads(nested["extra"] as? Map<*, *> ?: nested)
            }
        }
        include(server.host)
        if (server.transport.kind == TransportKind.Xhttp) includeDownloads(TransportParameterRules.extraForServer(server))
        val real = if (names.isNotEmpty()) {
            listOf(linkedMapOf("address" to settings.dns, "domains" to names.toList(), "skipFallback" to true))
        } else {
            emptyList()
        }

        return real + listOf("fakedns", settings.dns)
    }

    /**
     * Как сравнивать правила с адресом: с FakeDNS у соединения имя, и поиск адреса нужен только правилам-адресам и локальной
     * сети (разрешена — иначе локальная сеть блокируется и без имени). Без FakeDNS — как раньше.
     */
    private fun routingStrategy(settings: CoreSettings): String {
        val needsAddress = settings.allowLan || settings.rules.any { SitePattern.isAddress(it.pattern) }
        return if (settings.fakeDns && !needsAddress) "AsIs" else "IPIfNonMatch"
    }

    private fun rules(settings: CoreSettings, subscriptionProxy: Boolean, blockByDefault: Boolean): List<Map<String, Any?>> {
        val rules = mutableListOf<Map<String, Any?>>()
        if (subscriptionProxy) {
            // Раньше LAN/DNS: даже подписка по частному адресу идет к выбранному серверу, без прямого выхода.
            rules.add(linkedMapOf("type" to "field", "inboundTag" to listOf(SUBSCRIPTION_TAG), "outboundTag" to PROXY_TAG))
        }
        rules.add(
            // DNS из туннеля — к любому адресу: отвечает выход DNS по настройкам этого конфига, через сервер.
            linkedMapOf("type" to "field", "inboundTag" to listOf(TUN_TAG), "port" to "53", "outboundTag" to DNS_TAG),
        )
        if (settings.fakeDns) {
            // Адрес из пула уже стал именем при распознавании. Оставшийся (запись пула забыта) назначения не имеет: в блок и при
            // открытой локальной сети, иначе прямой выход отправил бы его снова в туннель. Как у десктопа.
            rules.add(linkedMapOf("type" to "field", "inboundTag" to listOf(TUN_TAG), "ip" to listOf(FAKE_DNS_POOL), "outboundTag" to BLOCK_TAG))
        }
        // Свой DNS в частной сети (Pi-hole): запросы самого Xray к нему — напрямую, и при закрытой локальной сети: через
        // сервер частный адрес не достать. Раньше блока локальной сети, иначе DNS ядра уходит в блок целиком.
        settings.lanDns?.takeIf { it.isNotEmpty() }?.let {
            rules.add(linkedMapOf("type" to "field", "ip" to listOf(it), "port" to "53", "outboundTag" to DIRECT_TAG))
        }

        // Локальная сеть: разрешена — напрямую, иначе — блок (по умолчанию запрещена, модель угроз).
        rules.add(linkedMapOf("type" to "field", "ip" to localNetworks, "outboundTag" to if (settings.allowLan) DIRECT_TAG else BLOCK_TAG))
        if (!settings.ipv6) {
            // «Только IPv4»: адреса IPv6 из туннеля — в блок: мимо сервера им не уйти, а через сервер — не просили.
            rules.add(linkedMapOf("type" to "field", "inboundTag" to listOf(TUN_TAG), "ip" to listOf("::/0"), "outboundTag" to BLOCK_TAG))
        }

        // Правила для сайтов — точнее раньше (решение 739, порядок дает coreRules), после служебных (как у десктопа). Адрес и подсеть — условием IP: с ним
        // сравнивается адрес соединения; имя — условием домена: его ядро узнает из sniffing. «Напрямую» — через сокет ядра,
        // выведенный из туннеля (protect), к провайдеру.
        for (rule in settings.rules) {
            val address = SitePattern.isAddress(rule.pattern)
            // «Все адреса сервиса» (решение 741) — домены сервиса из списка: базы geosite у ядра телефона нет.
            val service = ServiceSites.ofPattern(rule.pattern)
            rules.add(
                linkedMapOf<String, Any?>(
                    "type" to "field",
                    (if (address) "ip" else "domain") to when {
                        address -> listOf(rule.pattern)
                        service != null -> service.conditions
                        else -> listOf(SitePattern.domainCondition(rule.pattern, rule.isExact))
                    },
                    "outboundTag" to when (rule.action) {
                        RuleAction.Direct -> DIRECT_TAG
                        RuleAction.Block -> BLOCK_TAG
                        RuleAction.Proxy -> PROXY_TAG
                    },
                ).apply {
                    // Прямое правило для подсети приложения не должно выводить из VPN запросы DNS самого Xray.
                    if (rule.action == RuleAction.Direct) put("inboundTag", listOf(TUN_TAG))
                },
            )
        }

        if (settings.blockOthers) {
            // «Остальные сайты: Блокировать» (решение 740): «Пропускается всегда» (обновления, время, проверка сети,
            // уведомления, сертификаты и сайт Private Gateway) — через сервер, время (NTP) — по UDP-порту, остальное из
            // туннеля — в блок. Подписка и DNS сюда не доходят: их правила стоят раньше.
            val allowed = (AlwaysAllowed.domains + AccountApi.SITE.host).map { "domain:$it" }
            rules.add(linkedMapOf("type" to "field", "domain" to allowed, "outboundTag" to PROXY_TAG))
            rules.add(linkedMapOf("type" to "field", "network" to "udp", "port" to AlwaysAllowed.udpPorts.joinToString(","), "outboundTag" to PROXY_TAG))
            if (blockByDefault) {
                // Только встроенный DNS. Запросы программ с этим тегом прийти не могут.
                // Явный локальный резолвер и ограничения адресов уже проверены выше.
                rules.add(linkedMapOf("type" to "field", "inboundTag" to listOf(RESOLVER_TAG), "outboundTag" to PROXY_TAG))
            } else {
                rules.add(linkedMapOf("type" to "field", "inboundTag" to listOf(TUN_TAG), "network" to "tcp,udp", "outboundTag" to BLOCK_TAG))
            }
        }

        return rules
    }

    /** Выход фрагментации TLS ClientHello против DPI — как у десктопа: выход сервера дозванивается через него. */
    internal fun fragment(): Map<String, Any?> = linkedMapOf(
        "tag" to FRAGMENT_TAG,
        "protocol" to "freedom",
        "settings" to linkedMapOf("fragment" to linkedMapOf("packets" to "tlshello", "length" to "100-200", "interval" to "10-20")),
    )

    /** Выход сервера дозванивается через выход фрагментации — тогда тот нужен в конфиге рядом с ним. */
    internal fun usesFragment(outbound: Map<String, Any?>): Boolean =
        ((outbound["streamSettings"] as? Map<*, *>)?.get("sockopt") as? Map<*, *>)?.get("dialerProxy") == FRAGMENT_TAG

    /** Выход сервера (словарь для JSON) или причина отказа. */
    internal class Outbound(val json: Map<String, Any?>?, val rejection: CoreRejection?)

    /** Выход сервера — те же поля, что собирает десктоп; метка — [PROXY_TAG]. Его же меряет [PingBatch]. */
    internal fun outbound(server: ServerDefinition, settings: CoreSettings): Outbound {
        if (!TransportParameterRules.validEncryption(server.options.encryption) ||
            server.transport.extraJson != null && (server.transport.kind != TransportKind.Xhttp || TransportParameterRules.extraObject(server.transport.extraJson) == null)
        ) return Outbound(null, CoreRejection.UnsupportedTransport)
        val credentials = server.credentials
        val protocolSettings: Map<String, Any?> = when {
            server.protocol == ProxyProtocol.Vless && !credentials.uuid.isNullOrEmpty() -> {
                val user = linkedMapOf<String, Any?>("id" to credentials.uuid, "encryption" to (server.options.encryption ?: "none"))
                server.options.flow?.takeIf { it.isNotEmpty() }?.let { user["flow"] = it }
                vnext(server, user)
            }

            server.protocol == ProxyProtocol.Vmess && !credentials.uuid.isNullOrEmpty() ->
                vnext(server, linkedMapOf("id" to credentials.uuid, "security" to (server.options.cipher ?: "auto")))

            server.protocol == ProxyProtocol.Trojan && !credentials.password.isNullOrEmpty() ->
                servers(linkedMapOf("address" to server.host, "port" to server.port, "password" to credentials.password))

            server.protocol == ProxyProtocol.Shadowsocks && !credentials.password.isNullOrEmpty() && !server.options.cipher.isNullOrEmpty() ->
                servers(linkedMapOf("address" to server.host, "port" to server.port, "method" to server.options.cipher, "password" to credentials.password))

            server.protocol == ProxyProtocol.WireGuard && !credentials.privateKey.isNullOrEmpty() && !server.options.peerPublicKey.isNullOrEmpty() ->
                return Outbound(wireGuard(server), null)

            server.protocol == ProxyProtocol.Hysteria2 || server.protocol == ProxyProtocol.Tuic ->
                return Outbound(null, CoreRejection.UnsupportedProtocol)

            else -> return Outbound(null, CoreRejection.MissingCredentials)
        }

        val stream = stream(server, settings) ?: return Outbound(null, CoreRejection.UnsupportedTransport)
        if (unencrypted(server)) {
            return Outbound(null, CoreRejection.Unencrypted)
        }

        val outbound = linkedMapOf(
            "tag" to PROXY_TAG,
            "protocol" to when (server.protocol) {
                ProxyProtocol.Vless -> "vless"
                ProxyProtocol.Vmess -> "vmess"
                ProxyProtocol.Trojan -> "trojan"
                else -> "shadowsocks"
            },
            "settings" to protocolSettings,
            "streamSettings" to stream,
        )

        // Mux несовместим с XTLS Vision (flow) — с ним не включается.
        if (settings.mux && server.options.flow.isNullOrEmpty()) {
            outbound["mux"] = linkedMapOf("enabled" to true, "concurrency" to 8)
        }

        return Outbound(outbound, null)
    }

    /** Частные зоны имен — те же, что у Xray-core (`geodata.GetPrivateDomainMatcher`). */
    private val privateZones = listOf("lan", "localdomain", "example", "invalid", "localhost", "test", "local", "home.arpa", "internal")

    private val dotless = Regex("^[a-z]([a-z0-9-]{0,61}[a-z0-9])?$")

    /**
     * Сервер без шифрования до него: VLESS (шифрование «none») или Trojan без TLS и REALITY, а адрес сервера — не частный: ни
     * адрес из [localNetworks], ни имя в частной зоне (lan, local, internal, home.arpa и другие) или без точки. То же
     * правило, что у Xray-core в libXray (`validateOutboundTransportSecurity`) и у десктопа (`XrayConfigBuilder.Unencrypted`).
     */
    fun unencrypted(server: ServerDefinition): Boolean {
        if (server.protocol != ProxyProtocol.Vless && server.protocol != ProxyProtocol.Trojan || server.security.kind != TransportSecurity.None ||
            server.protocol == ProxyProtocol.Vless && server.options.encryption != null && server.options.encryption != "none"
        ) {
            return false
        }

        val address = server.host.trim('[', ']')
        literal(address)?.let { ip -> return localNetworks.none { inNetwork(ip, it) } }
        val name = address.trimEnd('.').lowercase(Locale.ROOT)
        return privateZones.none { name == it || name.endsWith(".$it") } && !dotless.matches(name)
    }

    // Адрес-литерал — строгий разбор без DNS (IpAddress), как net.ParseIP у Xray: «010.0.0.1» — имя, а не адрес;
    // IPv4 внутри IPv6 (::ffff:a.b.c.d) — как IPv4. Имя — null.
    private fun literal(text: String): ByteArray? {
        val bytes = IpAddress.parse(text) ?: return null
        val mapped = bytes.size == 16 && (0 until 10).all { bytes[it] == 0.toByte() } && bytes[10] == 0xFF.toByte() && bytes[11] == 0xFF.toByte()
        return if (mapped) bytes.copyOfRange(12, 16) else bytes
    }

    private fun inNetwork(address: ByteArray, cidr: String): Boolean {
        val (base, bits) = cidr.split('/').let { (literal(it[0]) ?: return false) to it[1].toInt() }
        return base.size == address.size && (0 until bits).all { bit ->
            val mask = 0x80 ushr (bit % 8)
            (address[bit / 8].toInt() and mask) == (base[bit / 8].toInt() and mask)
        }
    }

    private fun vnext(server: ServerDefinition, user: Map<String, Any?>) =
        linkedMapOf("vnext" to listOf(linkedMapOf("address" to server.host, "port" to server.port, "users" to listOf(user))))

    private fun servers(server: Map<String, Any?>) = linkedMapOf("servers" to listOf(server))

    private fun wireGuard(server: ServerDefinition): Map<String, Any?> {
        val endpoint = if (server.host.contains(':')) "[${server.host}]:${server.port}" else "${server.host}:${server.port}"
        val peer = linkedMapOf<String, Any?>("publicKey" to server.options.peerPublicKey, "endpoint" to endpoint)
        server.credentials.presharedKey?.takeIf { it.isNotEmpty() }?.let { peer["preSharedKey"] = it }
        // Свой стек TCP/IP Xray, а не адаптер wgN: у приложения прав на него нет, а так конфиг тот же, что у десктопа.
        val settings = linkedMapOf<String, Any?>("secretKey" to server.credentials.privateKey, "peers" to listOf(peer), "noKernelTun" to true)
        server.options.addresses?.takeIf { it.isNotEmpty() }?.let { settings["address"] = it }
        server.options.mtu?.let { settings["mtu"] = it }
        return linkedMapOf("tag" to PROXY_TAG, "protocol" to "wireguard", "settings" to settings)
    }

    private fun stream(server: ServerDefinition, settings: CoreSettings): Map<String, Any?>? {
        val transport = server.transport
        val network = when (transport.kind) {
            TransportKind.Tcp -> "raw"
            TransportKind.WebSocket -> "ws"
            TransportKind.Grpc -> "grpc"
            TransportKind.HttpUpgrade -> "httpupgrade"
            TransportKind.Xhttp -> "xhttp"
            else -> return null
        }

        val stream = linkedMapOf<String, Any?>("network" to network)
        when (transport.kind) {
            TransportKind.WebSocket, TransportKind.HttpUpgrade, TransportKind.Xhttp -> {
                val path = linkedMapOf<String, Any?>("path" to (transport.path ?: "/"))
                transport.host?.takeIf { it.isNotEmpty() }?.let { path["host"] = it }
                transport.mode?.takeIf { transport.kind == TransportKind.Xhttp && it.isNotEmpty() }?.let { path["mode"] = it }
                if (transport.kind == TransportKind.Xhttp) TransportParameterRules.extraForServer(server)?.let { path["extra"] = it }
                stream[network + "Settings"] = path
            }

            TransportKind.Grpc -> stream["grpcSettings"] = linkedMapOf("serviceName" to (transport.serviceName ?: ""))
            else -> Unit
        }

        val security = server.security
        val fingerprint = settings.fingerprint ?: security.fingerprint
        when (security.kind) {
            TransportSecurity.Tls -> {
                val tls = linkedMapOf<String, Any?>("serverName" to (security.sni ?: server.host))
                fingerprint?.takeIf { it.isNotEmpty() }?.let { tls["fingerprint"] = it }
                security.alpn?.takeIf { it.isNotEmpty() }?.let { tls["alpn"] = it }
                // Сертификат проверяется всегда: allowInsecure из ссылки ядро libXray (Xray-core 26.x) не принимает вовсе —
                // конфиг с ним не запускается, — а без проверки подключение можно перехватить (решение 477). Самоподписанный
                // сертификат сервера закрепляется в ссылке — «pcs» и «vcn» (решение 480).
                security.pinnedPeerCertSha256?.takeIf { it.isNotEmpty() }?.let { tls["pinnedPeerCertSha256"] = it.joinToString(",") }
                security.verifyPeerCertByName?.takeIf { it.isNotEmpty() }?.let { tls["verifyPeerCertByName"] = it.joinToString(",") }

                stream["security"] = "tls"
                stream["tlsSettings"] = tls
            }

            TransportSecurity.Reality -> {
                stream["security"] = "reality"
                stream["realitySettings"] = linkedMapOf(
                    "serverName" to (security.sni ?: ""),
                    // REALITY без отпечатка не работает: из профиля или настройки, иначе — chrome.
                    "fingerprint" to (fingerprint?.takeIf { it.isNotEmpty() } ?: "chrome"),
                    "publicKey" to (security.realityPublicKey ?: ""),
                    "shortId" to (security.realityShortId ?: ""),
                    "spiderX" to (security.realitySpiderX ?: ""),
                )
            }

            TransportSecurity.None -> stream["security"] = "none"
        }

        if (settings.fragment) {
            stream["sockopt"] = linkedMapOf("dialerProxy" to FRAGMENT_TAG)
        }

        return stream
    }

    /** Запрос к libXray (`LibXray.invoke`): версия API 3, метод и данные. */
    fun invoke(method: String, payload: Map<String, Any?> = emptyMap()): String =
        JsonText.value(linkedMapOf("apiVersion" to 3, "method" to method, "payload" to payload))

    /** Запуск ядра: конфиг передается текстом, файла с секретами на диске нет. */
    fun runRequest(configJson: String): String = invoke("runXray", linkedMapOf("xrayJson" to configJson))

    /** Название протокола строчными — для подписей и журнала. */
    fun protocolName(protocol: ProxyProtocol): String = protocol.name.lowercase(Locale.ROOT)
}

/** Ответ libXray: `{"success": …, "data": …, "error": "…"}` — удалось ли и текст ошибки. */
data class XrayResponse(val success: Boolean, val error: String?) {
    companion object {
        fun parse(text: String?): XrayResponse {
            val root = try {
                com.privategateway.client.core.links.JsonTree.parse(text ?: "").value as? Map<*, *>
            } catch (_: com.privategateway.client.core.links.JsonTree.SyntaxError) {
                null
            } ?: return XrayResponse(false, "Ответ ядра — не JSON")

            return XrayResponse(root["success"] == true, (root["error"] as? String)?.takeIf { it.isNotEmpty() })
        }
    }
}
