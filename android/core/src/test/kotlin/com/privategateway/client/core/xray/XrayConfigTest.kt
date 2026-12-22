package com.privategateway.client.core.xray

import com.privategateway.client.core.links.LinkParser
import com.privategateway.client.core.servers.SecurityOptions
import com.privategateway.client.core.servers.TransportSecurity
import com.privategateway.client.core.settings.AlwaysAllowed
import com.privategateway.client.core.settings.ConnectionSettings
import com.privategateway.client.core.settings.CoreLogLevel
import com.privategateway.client.core.settings.DnsChoice
import com.privategateway.client.core.settings.RoutingMode
import com.privategateway.client.core.settings.RoutingSettings
import com.privategateway.client.core.settings.RuleAction
import com.privategateway.client.core.settings.ServiceSites
import com.privategateway.client.core.settings.SiteRule
import com.privategateway.client.core.settings.TlsFingerprint
import com.privategateway.client.core.settings.TunnelSettings
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.jupiter.api.Test
import org.junit.jupiter.params.ParameterizedTest
import org.junit.jupiter.params.provider.CsvSource
import java.io.File
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertNull
import kotlin.test.assertTrue

/**
 * Конфиг Xray на телефоне: выход сервера — те же поля, что у службы десктопа; вход — TUN с дескриптором от VpnService;
 * DNS из туннеля — через сервер; локальная сеть и IPv6 — по настройкам; журнал соединений выключен.
 */
class XrayConfigTest {
    @Test
    fun `subscription input is authenticated and always uses the proxy before lan and dns rules`() {
        val config = Json.parseToJsonElement(XrayConfig.build(reality, CoreSettings(allowLan = true, lanDns = "192.168.1.53"), 42, SubscriptionProxy(19000, "test-user", "test-password")).json!!).jsonObject
        val input = config["inbounds"]!!.jsonArray.last().jsonObject
        assertEquals("127.0.0.1", input["listen"]!!.jsonPrimitive.content)
        assertEquals("http", input["protocol"]!!.jsonPrimitive.content)
        val account = input["settings"]!!.jsonObject["accounts"]!!.jsonArray.single().jsonObject
        assertEquals("test-user", account["user"]!!.jsonPrimitive.content)
        assertEquals("test-password", account["pass"]!!.jsonPrimitive.content)
        val first = config["routing"]!!.jsonObject["rules"]!!.jsonArray.first().jsonObject
        assertEquals(listOf(XrayConfig.SUBSCRIPTION_TAG), first["inboundTag"]!!.jsonArray.map { it.jsonPrimitive.content })
        assertEquals(XrayConfig.PROXY_TAG, first["outboundTag"]!!.jsonPrimitive.content)
        assertTrue(SubscriptionProxy.hasPrivateDns(com.privategateway.client.core.servers.ProxyProtocol.WireGuard, CoreSettings(lanDns = "192.168.1.53")))
        assertFalse(SubscriptionProxy.hasPrivateDns(com.privategateway.client.core.servers.ProxyProtocol.Vless, CoreSettings(allowLan = true, lanDns = "192.168.1.53")))
        assertFalse(SubscriptionProxy.hasPrivateDns(com.privategateway.client.core.servers.ProxyProtocol.WireGuard, CoreSettings(allowLan = true)))
    }
    private val reality = server(
        "vless://11111111-2222-3333-4444-555555555555@203.0.113.24:443?type=tcp&security=reality&sni=www.example.com&fp=chrome" +
            "&pbk=bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb&sid=0123abcd&flow=xtls-rprx-vision#NL",
    )

    @Test
    fun `vless reality goes out through the server and the tunnel comes in with its fd`() {
        val config = build(reality, CoreSettings(), tunFd = 42)

        assertEquals("42", config["env"]!!.jsonObject["xray.tun.fd"]!!.jsonPrimitive.content)
        val tun = config["inbounds"]!!.jsonArray.single().jsonObject
        assertEquals("tun", tun["protocol"]!!.jsonPrimitive.content)
        assertEquals(1500, tun["settings"]!!.jsonObject["mtu"]!!.jsonPrimitive.int)
        assertEquals("none", config["log"]!!.jsonObject["access"]!!.jsonPrimitive.content, "адреса сайтов в журнал не попадают")

        val proxy = outbound(config, "proxy")
        val user = proxy["settings"]!!.jsonObject["vnext"]!!.jsonArray[0].jsonObject["users"]!!.jsonArray[0].jsonObject
        assertEquals("xtls-rprx-vision", user["flow"]!!.jsonPrimitive.content)
        val stream = proxy["streamSettings"]!!.jsonObject
        assertEquals("raw", stream["network"]!!.jsonPrimitive.content)
        val realitySettings = stream["realitySettings"]!!.jsonObject
        assertEquals("www.example.com", realitySettings["serverName"]!!.jsonPrimitive.content)
        assertEquals("chrome", realitySettings["fingerprint"]!!.jsonPrimitive.content)
        assertEquals(listOf("proxy", "direct", "block", "dns-out"), config["outbounds"]!!.jsonArray.map { it.jsonObject["tag"]!!.jsonPrimitive.content })
        // Выход DNS: A и AAAA отвечает DNS конфига, остальное — REFUSED; «nonIPQuery» Xray-core 26.x объявил к удалению.
        val dns = outbound(config, "dns-out")["settings"]!!.jsonObject
        assertEquals(null, dns["nonIPQuery"])
        val dnsRules = dns["rules"]!!.jsonArray.map { it.jsonObject }
        assertEquals(2, dnsRules.size)
        assertEquals(listOf("hijack", "1,28"), listOf(dnsRules[0]["action"]!!.jsonPrimitive.content, dnsRules[0]["qType"]!!.jsonPrimitive.content))
        assertEquals(listOf("return", "5"), listOf(dnsRules[1]["action"]!!.jsonPrimitive.content, dnsRules[1]["rCode"]!!.jsonPrimitive.content))
    }

    @Test
    fun `dns from the tunnel and local network and ipv6 follow the settings`() {
        val closed = rules(build(reality, CoreSettings(), 3))
        assertEquals("dns-out", closed[0]["outboundTag"]!!.jsonPrimitive.content)
        assertEquals("53", closed[0]["port"]!!.jsonPrimitive.content)
        assertEquals("block", closed[1]["outboundTag"]!!.jsonPrimitive.content, "локальная сеть по умолчанию закрыта")
        assertEquals(JsonArray(listOf(JsonPrimitive("::/0"))), closed[2]["ip"], "IPv6 без настройки — в блок")

        val open = build(reality, CoreSettings(allowLan = true, ipv6 = true), 3)
        assertEquals("direct", rules(open)[1]["outboundTag"]!!.jsonPrimitive.content)
        assertEquals(2, rules(open).size)
        assertEquals("UseIP", open["dns"]!!.jsonObject["queryStrategy"]!!.jsonPrimitive.content)
        assertEquals("UseIPv4", build(reality, CoreSettings(), 3)["dns"]!!.jsonObject["queryStrategy"]!!.jsonPrimitive.content)
    }

    @ParameterizedTest
    @CsvSource("192.168.1.53, true", "fd00::53, true", "9.9.9.9, false", "https://192.168.1.53/dns-query, false")
    fun `own dns in a private network is asked directly even with the lan closed`(custom: String, direct: Boolean) {
        val settings = TunnelSettings(dns = DnsChoice.Custom, customDns = custom)
        val rules = rules(build(reality, settings.core(), 3))
        val localBlock = rules.indexOfFirst { it["ip"] == JsonArray(XrayConfig.localNetworks.map(::JsonPrimitive)) }
        assertEquals("block", rules[localBlock]["outboundTag"]!!.jsonPrimitive.content)

        val own = rules.indexOfFirst { it["ip"] == JsonArray(listOf(JsonPrimitive(custom))) }
        if (direct) {
            assertEquals(localBlock - 1, own, "раньше закрытия локальной сети")
            assertEquals("direct", rules[own]["outboundTag"]!!.jsonPrimitive.content)
            assertEquals("53", rules[own]["port"]!!.jsonPrimitive.content)
            assertNull(rules[own]["inboundTag"], "это запросы самого Xray, не программ из туннеля")
            assertEquals(0, rules.indexOfFirst { it["outboundTag"]!!.jsonPrimitive.content == "dns-out" }, "DNS программ — по-прежнему выходом DNS")
            assertEquals(custom, build(reality, settings.core(), 3)["dns"]!!.jsonObject["servers"]!!.jsonArray.single().jsonPrimitive.content)
        } else {
            assertEquals(-1, own)
            assertTrue(rules.none { it["outboundTag"]!!.jsonPrimitive.content == "direct" })
        }
    }

    @Test
    fun `empty lan dns adds no rule`() {
        val plain = rules(build(reality, CoreSettings(), 3))
        assertEquals(plain, rules(build(reality, CoreSettings(lanDns = ""), 3)))
        assertEquals(plain.size + 1, rules(build(reality, CoreSettings(lanDns = "192.168.1.53"), 3)).size, "правило добавляется одно")
    }

    @Test
    fun `each protocol builds the same outbound as the desktop`() {
        val vmess = outbound(build(server("vmess://" + java.util.Base64.getEncoder().encodeToString(
            """{"v":"2","ps":"WS","add":"cdn.example.com","port":"443","id":"11111111-2222-3333-4444-555555555555","aid":"0","net":"ws","path":"/ws","host":"cdn.example.com","tls":"tls","sni":"cdn.example.com","alpn":"h2,http/1.1"}""".toByteArray())),
            CoreSettings(mux = true), 1), "proxy")
        assertEquals("vmess", vmess["protocol"]!!.jsonPrimitive.content)
        val ws = vmess["streamSettings"]!!.jsonObject
        assertEquals("/ws", ws["wsSettings"]!!.jsonObject["path"]!!.jsonPrimitive.content)
        assertEquals(JsonArray(listOf(JsonPrimitive("h2"), JsonPrimitive("http/1.1"))), ws["tlsSettings"]!!.jsonObject["alpn"])
        assertTrue(vmess["mux"]!!.jsonObject["enabled"]!!.jsonPrimitive.boolean, "mux без flow включается")
        assertNull(outbound(build(reality, CoreSettings(mux = true), 1), "proxy")["mux"], "mux несовместим с Vision")

        val trojan = outbound(build(server("trojan://pw@198.51.100.7:8443?type=grpc&serviceName=tunnel&sni=example.org#T"), CoreSettings(), 1), "proxy")
        assertEquals("tunnel", trojan["streamSettings"]!!.jsonObject["grpcSettings"]!!.jsonObject["serviceName"]!!.jsonPrimitive.content)
        assertEquals("pw", trojan["settings"]!!.jsonObject["servers"]!!.jsonArray[0].jsonObject["password"]!!.jsonPrimitive.content)

        val ss = outbound(build(server("ss://2022-blake3-aes-128-gcm:AAAAAAAAAAAAAAAAAAAAAA%3D%3D@[2001:db8::5]:8388#SS"), CoreSettings(), 1), "proxy")
        assertEquals("2022-blake3-aes-128-gcm", ss["settings"]!!.jsonObject["servers"]!!.jsonArray[0].jsonObject["method"]!!.jsonPrimitive.content)

        val wg = outbound(build(server("wireguard://aaaa%3D@192.0.2.33:51820?publickey=cccc%3D&address=10.0.0.2/32&mtu=1420#WG"), CoreSettings(), 1), "proxy")
        assertEquals("192.0.2.33:51820", wg["settings"]!!.jsonObject["peers"]!!.jsonArray[0].jsonObject["endpoint"]!!.jsonPrimitive.content)
        assertEquals(1420, wg["settings"]!!.jsonObject["mtu"]!!.jsonPrimitive.int)
        assertTrue(wg["settings"]!!.jsonObject["noKernelTun"]!!.jsonPrimitive.boolean, "свой стек Xray, а не адаптер wgN — как у десктопа")
    }

    @ParameterizedTest
    @CsvSource(
        "vless, 2001:db8::1, none, true",
        "vless, [2001:db8::1], none, true",
        "vless, vpn.example.com, none, true",
        "vless, vpn.example.com., none, true",
        "trojan, vpn.example.com, none, true",
        "vless, vpn.example.com, tls, false",
        "vless, vpn.example.com, reality, false",
        "vmess, vpn.example.com, none, false",
        "vless, 10.0.0.5, none, false",
        "vless, 192.0.2.1, none, false",
        "vless, ::ffff:192.168.1.5, none, false",
        "vless, fd00::5, none, false",
        "vless, [fd00::5], none, false",
        "vless, nas.lan, none, false",
        "vless, nas.lan., none, false",
        "vless, router.home.arpa, none, false",
        "vless, printer.local, none, false",
        "vless, NAS, none, false",
        "vless, lan.example.com, none, true",
        "vless, mylan, none, false",
        "vless, 010.0.0.1, none, true",
        "vless, 0177.0.0.1, none, true",
        "vless, 1:2:3, none, true",
    )
    fun `server without encryption on an open address is refused as libXray does`(protocol: String, host: String, security: String, refused: Boolean) {
        val base = when (protocol) {
            "trojan" -> server("trojan://pw@198.51.100.7:8443?sni=example.org#T")
            "vmess" -> server("vmess://" + java.util.Base64.getEncoder().encodeToString(
                """{"v":"2","ps":"V","add":"cdn.example.com","port":"443","id":"11111111-2222-3333-4444-555555555555","aid":"0","net":"tcp"}""".toByteArray()))
            else -> server("vless://11111111-2222-3333-4444-555555555555@203.0.113.24:443?security=none#V")
        }
        val tested = base.copy(
            host = host,
            security = when (security) {
                "tls" -> SecurityOptions(TransportSecurity.Tls, sni = "vpn.example.com")
                "reality" -> reality.security
                else -> SecurityOptions.None
            },
        )

        assertEquals(refused, XrayConfig.unencrypted(tested), host)
        val expected = if (refused) CoreRejection.Unencrypted else null
        assertEquals(expected, XrayConfig.build(tested, CoreSettings(), 1).rejection,
            "VLESS и Trojan без TLS к открытому адресу — трафик шел бы открытым; ядро libXray такой выход не строит")
        assertEquals(expected, PingBatch.outbounds(tested, CoreSettings()).rejection, "и замер задержки")
    }

    @Test
    fun `hysteria2 and tuic and missing transports are refused`() {
        assertEquals(CoreRejection.UnsupportedProtocol, XrayConfig.build(server("hy2://pw@192.0.2.1:443#H"), CoreSettings(), 1).rejection)
        assertEquals(
            CoreRejection.UnsupportedProtocol,
            XrayConfig.build(server("tuic://11111111-2222-3333-4444-555555555555:pw@192.0.2.1:443#T"), CoreSettings(), 1).rejection,
        )
        val noUuid = reality.copy(credentials = reality.credentials.copy(uuid = null))
        assertEquals(CoreRejection.MissingCredentials, XrayConfig.build(noUuid, CoreSettings(), 1).rejection)
        val quic = reality.copy(transport = com.privategateway.client.core.servers.TransportOptions.Quic)
        assertEquals(CoreRejection.UnsupportedTransport, XrayConfig.build(quic, CoreSettings(), 1).rejection)
    }

    @Test
    fun `pinned certificate goes to the core and allow insecure does not`() {
        val pinned = server(
            "vless://11111111-2222-3333-4444-555555555555@198.51.100.210:443?security=tls&sni=example.com" +
                "&pcs=A1B2C3D4E5F60718293A4B5C6D7E8F90A1B2C3D4E5F60718293A4B5C6D7E8F90%2C0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0&vcn=example.com%2Cexample.org#P",
        )
        val tls = outbound(build(pinned, CoreSettings(), 1), "proxy")["streamSettings"]!!.jsonObject["tlsSettings"]!!.jsonObject
        assertEquals("a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90,0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0", tls["pinnedPeerCertSha256"]!!.jsonPrimitive.content)
        assertEquals("example.com,example.org", tls["verifyPeerCertByName"]!!.jsonPrimitive.content)

        val insecure = server("trojan://pw@198.51.100.7:443?sni=example.org&allowInsecure=1#T")
        val plain = outbound(build(insecure, CoreSettings(), 1), "proxy")["streamSettings"]!!.jsonObject["tlsSettings"]!!.jsonObject
        assertFalse("allowInsecure" in plain, "Xray-core 26.x конфиг с allowInsecure не запускает (решение 477)")
        assertFalse("pinnedPeerCertSha256" in plain)
        assertFalse("verifyPeerCertByName" in plain)
    }

    @Test
    fun `fingerprint setting overrides the profile and requests and responses speak api 3`() {
        val tls = server("trojan://pw@198.51.100.7:443?sni=example.org&fp=firefox#T")
        val profile = outbound(build(tls, CoreSettings(), 1), "proxy")["streamSettings"]!!.jsonObject["tlsSettings"]!!.jsonObject
        assertEquals("firefox", profile["fingerprint"]!!.jsonPrimitive.content)
        val chosen = outbound(build(tls, CoreSettings(fingerprint = "safari"), 1), "proxy")["streamSettings"]!!.jsonObject["tlsSettings"]!!.jsonObject
        assertEquals("safari", chosen["fingerprint"]!!.jsonPrimitive.content)

        val request = Json.parseToJsonElement(XrayConfig.runRequest("{\"a\":1}")).jsonObject
        assertEquals(3, request["apiVersion"]!!.jsonPrimitive.int)
        assertEquals("runXray", request["method"]!!.jsonPrimitive.content)
        assertEquals("{\"a\":1}", request["payload"]!!.jsonObject["xrayJson"]!!.jsonPrimitive.content)
        assertEquals(XrayResponse(true, null), XrayResponse.parse("""{"success":true,"data":{},"error":""}"""))
        assertEquals(XrayResponse(false, "boom"), XrayResponse.parse("""{"success":false,"data":null,"error":"boom"}"""))
        assertFalse(XrayResponse.parse("not json").success)
    }

    @Test
    fun `core log level mtu and sniffing come from the settings`() {
        assertEquals("warning", build(reality, CoreSettings(), 1)["log"]!!.jsonObject["loglevel"]!!.jsonPrimitive.content)
        assertEquals("info", build(reality, CoreSettings(logLevel = CoreLogLevel.Info), 1)["log"]!!.jsonObject["loglevel"]!!.jsonPrimitive.content)
        val debug = build(reality, CoreSettings(logLevel = CoreLogLevel.Debug), 1)["log"]!!.jsonObject
        assertEquals("debug", debug["loglevel"]!!.jsonPrimitive.content)
        assertEquals("none", debug["access"]!!.jsonPrimitive.content, "журнал соединений выключен и при отладке")

        val tun = build(reality, TunnelSettings(connection = ConnectionSettings(mtu = 1280, sniffing = false)).core(), 1)["inbounds"]!!
            .jsonArray.single().jsonObject
        assertEquals(1280, tun["settings"]!!.jsonObject["mtu"]!!.jsonPrimitive.int)
        assertFalse(tun["sniffing"]!!.jsonObject["enabled"]!!.jsonPrimitive.boolean)
        assertTrue(build(reality, TunnelSettings().core(), 1)["inbounds"]!!.jsonArray.single().jsonObject["sniffing"]!!.jsonObject["enabled"]!!.jsonPrimitive.boolean)
    }

    @Test
    fun `tls fragmentation dials the server through its own outbound`() {
        val config = build(reality, CoreSettings(fragment = true), 1)
        assertEquals(listOf("proxy", "direct", "block", "fragment", "dns-out"), config["outbounds"]!!.jsonArray.map { it.jsonObject["tag"]!!.jsonPrimitive.content })
        val stream = outbound(config, "proxy")["streamSettings"]!!.jsonObject
        assertEquals("fragment", stream["sockopt"]!!.jsonObject["dialerProxy"]!!.jsonPrimitive.content)
        val fragment = outbound(config, "fragment")
        assertEquals("freedom", fragment["protocol"]!!.jsonPrimitive.content)
        val packets = fragment["settings"]!!.jsonObject["fragment"]!!.jsonObject
        assertEquals(listOf("tlshello", "100-200", "10-20"), listOf("packets", "length", "interval").map { packets[it]!!.jsonPrimitive.content })

        // Выключена — ни выхода, ни sockopt, как раньше.
        val plain = build(reality, CoreSettings(), 1)
        assertNull(outbound(plain, "proxy")["streamSettings"]!!.jsonObject["sockopt"])
        assertTrue(plain["outbounds"]!!.jsonArray.none { it.jsonObject["tag"]!!.jsonPrimitive.content == "fragment" })

        // Настройка доходит от «Подключения и ядра».
        val fromSettings = build(reality, TunnelSettings(connection = ConnectionSettings(tlsFragment = true)).core(), 1)
        assertEquals(config["outbounds"], fromSettings["outbounds"])
    }

    @Test
    fun `mux and fingerprint come from the connection settings`() {
        val tls = server("trojan://pw@198.51.100.7:443?sni=example.org&fp=firefox#T")
        val chosen = outbound(build(tls, TunnelSettings(connection = ConnectionSettings(fingerprint = TlsFingerprint.Chrome, mux = true)).core(), 1), "proxy")
        assertEquals("chrome", chosen["streamSettings"]!!.jsonObject["tlsSettings"]!!.jsonObject["fingerprint"]!!.jsonPrimitive.content)
        assertTrue(chosen["mux"]!!.jsonObject["enabled"]!!.jsonPrimitive.boolean)

        val profile = outbound(build(tls, TunnelSettings().core(), 1), "proxy")
        assertEquals("firefox", profile["streamSettings"]!!.jsonObject["tlsSettings"]!!.jsonObject["fingerprint"]!!.jsonPrimitive.content, "«Из профиля»")
        assertNull(profile["mux"])
    }

    @Test
    fun `site rules follow the service rules most precise first`() {
        val routing = RoutingSettings(
            RoutingMode.Split,
            rules = listOf(
                SiteRule("example.com", RuleAction.Direct),
                SiteRule("*.local", RuleAction.Block),
                SiteRule("203.0.113.0/24", RuleAction.Proxy),
                SiteRule("2001:db8::1", RuleAction.Direct),
            ),
        )
        val rules = rules(build(reality, TunnelSettings(routing = routing).core(), 1))
        val ipv6Block = rules.indexOfFirst { it["ip"] == JsonArray(listOf(JsonPrimitive("::/0"))) }
        val own = rules.drop(ipv6Block + 1)
        assertEquals(4, own.size, "правила пользователя — после служебных")
        assertEquals(JsonArray(listOf(JsonPrimitive("domain:example.com"))), own[0]["domain"])
        assertEquals("direct", own[0]["outboundTag"]!!.jsonPrimitive.content)
        assertEquals(JsonArray(listOf(JsonPrimitive("domain:local"))), own[1]["domain"], "«*.local» — зона целиком")
        assertEquals("block", own[1]["outboundTag"]!!.jsonPrimitive.content)
        // Точнее — раньше (решение 739): адрес раньше подсети, хотя в списке он ниже.
        assertEquals(JsonArray(listOf(JsonPrimitive("2001:db8::1"))), own[2]["ip"])
        assertEquals(JsonArray(listOf(JsonPrimitive("203.0.113.0/24"))), own[3]["ip"], "подсеть — условием IP")
        assertNull(own[3]["domain"])
        assertEquals("proxy", own[3]["outboundTag"]!!.jsonPrimitive.content)
        val tun = JsonArray(listOf(JsonPrimitive(XrayConfig.TUN_TAG)))
        assertEquals(listOf(tun, null, tun, null), own.map { it["inboundTag"] })
    }

    @Test
    fun `a direct subnet containing the public resolver is only a route for apps`() {
        val settings = CoreSettings(rules = listOf(SiteRule("1.1.1.0/24", RuleAction.Direct)), blockOthers = true)
        val config = build(reality, settings, 3)
        val routes = rules(config)
        val tun = JsonArray(listOf(JsonPrimitive(XrayConfig.TUN_TAG)))
        val dns = routes.single { it["outboundTag"] == JsonPrimitive(XrayConfig.DNS_TAG) }
        assertEquals(tun, dns["inboundTag"], "запросы ядра не должны снова попадать на вход DNS из TUN")
        assertEquals("53", dns["port"]!!.jsonPrimitive.content)
        val direct = routes.single { it["outboundTag"] == JsonPrimitive(XrayConfig.DIRECT_TAG) }
        assertEquals(JsonArray(listOf(JsonPrimitive("1.1.1.0/24"))), direct["ip"])
        assertEquals(tun, direct["inboundTag"], "DoH самого ядра остается на основном выходе")
        assertEquals(XrayConfig.PROXY_TAG, config["outbounds"]!!.jsonArray.first().jsonObject["tag"]!!.jsonPrimitive.content)
        assertEquals(tun, routes.last()["inboundTag"], "запрет остальных сайтов не должен заблокировать DNS ядра")
    }

    /** Решение 739: «Только этот адрес» — условием «full:», и точнее — раньше, как у десктопа. */
    @Test
    fun `exact address and more precise rules go first`() {
        val routing = RoutingSettings(
            rules = listOf(
                SiteRule("youtube.com", RuleAction.Block),
                SiteRule("music.youtube.com", RuleAction.Proxy),
                SiteRule("example.com", RuleAction.Block, exact = true),
                SiteRule("*.example.com", RuleAction.Proxy),
            ),
        )
        val rules = rules(build(reality, TunnelSettings(routing = routing).core(), 1))
        val own = rules.filter { it["domain"] != null }.map { it["domain"]!!.jsonArray.single().jsonPrimitive.content to it["outboundTag"]!!.jsonPrimitive.content }
        assertEquals(
            listOf("full:example.com" to "block", "domain:music.youtube.com" to "proxy", "domain:youtube.com" to "block", "domain:example.com" to "proxy"),
            own,
        )
    }

    @Test
    fun `direct site rules are idle outside the split mode`() {
        val rules = listOf(SiteRule("example.com", RuleAction.Direct), SiteRule("ads.example.org", RuleAction.Block))
        val all = rules(build(reality, TunnelSettings(routing = RoutingSettings(rules = rules)).core(), 1))
        assertTrue(all.none { it["domain"] == JsonArray(listOf(JsonPrimitive("domain:example.com"))) }, "«Напрямую» в режиме «Весь трафик» мимо VPN не ведет")
        assertEquals("block", all.single { it["domain"] == JsonArray(listOf(JsonPrimitive("domain:ads.example.org"))) }["outboundTag"]!!.jsonPrimitive.content)

        val split = rules(build(reality, TunnelSettings(routing = RoutingSettings(RoutingMode.Split, rules = rules)).core(), 1))
        assertEquals("direct", split.single { it["domain"] == JsonArray(listOf(JsonPrimitive("domain:example.com"))) }["outboundTag"]!!.jsonPrimitive.content)
    }

    /**
     * Решение 740: «Остальные сайты: Блокировать» — разрешенные сайты, затем «Пропускается всегда» через сервер (и сайт
     * Private Gateway), время по UDP-порту, остальное из туннеля — в блок. «Напрямую» в режиме «Весь трафик» — разрешение
     * через VPN, в раздельном — напрямую. Список совпадает с общим shared/specifications/routing/always-allowed.json.
     */
    @Test
    fun `block others lets through allowed sites and system services and blocks the rest`() {
        val list = listOf(SiteRule("youtube.com", RuleAction.Proxy), SiteRule("example.com", RuleAction.Direct), SiteRule("ads.youtube.com", RuleAction.Block))
        val all = rules(build(reality, TunnelSettings(routing = RoutingSettings(rules = list, blockOthers = true)).core(), 1))
        val tail = all.takeLast(6)
        assertEquals(
            listOf("domain:ads.youtube.com" to "block", "domain:youtube.com" to "proxy", "domain:example.com" to "proxy"),
            tail.take(3).map { it["domain"]!!.jsonArray.single().jsonPrimitive.content to it["outboundTag"]!!.jsonPrimitive.content },
        )
        assertEquals(
            (AlwaysAllowed.domains + "private-gateway.duckdns.org").map { "domain:$it" },
            tail[3]["domain"]!!.jsonArray.map { it.jsonPrimitive.content },
        )
        assertEquals("proxy", tail[3]["outboundTag"]!!.jsonPrimitive.content)
        assertEquals(listOf("udp", "123", "proxy"), listOf("network", "port", "outboundTag").map { tail[4][it]!!.jsonPrimitive.content }, "точное время (NTP)")
        assertEquals(JsonArray(listOf(JsonPrimitive(XrayConfig.TUN_TAG))), tail[5]["inboundTag"])
        assertEquals(listOf("tcp,udp", "block"), listOf("network", "outboundTag").map { tail[5][it]!!.jsonPrimitive.content })

        val split = rules(build(reality, TunnelSettings(routing = RoutingSettings(RoutingMode.Split, rules = list, blockOthers = true)).core(), 1))
        assertEquals("direct", split.single { it["domain"] == JsonArray(listOf(JsonPrimitive("domain:example.com"))) }["outboundTag"]!!.jsonPrimitive.content)
        assertEquals("block", split.last()["outboundTag"]!!.jsonPrimitive.content)
        val open = rules(build(reality, TunnelSettings(routing = RoutingSettings(rules = list)).core(), 1))
        assertTrue(open.none { it["network"] != null }, "по умолчанию остальное открывается")
    }

    /** Решение 741: «Все адреса сервиса» — домены сервиса из списка, базы geosite у ядра телефона нет. */
    @Test
    fun `all addresses of a service go to the core as its domains`() {
        val routing = RoutingSettings(rules = listOf(SiteRule("geosite:youtube", RuleAction.Proxy), SiteRule("music.youtube.com", RuleAction.Block)))
        val rules = rules(build(reality, TunnelSettings(routing = routing).core(), 1))
        val own = rules.filter { it["domain"] != null }
        assertEquals(listOf("domain:music.youtube.com"), own[0]["domain"]!!.jsonArray.map { it.jsonPrimitive.content }, "точнее — раньше")
        assertEquals(ServiceSites.ofPattern("geosite:youtube")!!.conditions, own[1]["domain"]!!.jsonArray.map { it.jsonPrimitive.content })
        assertEquals("proxy", own[1]["outboundTag"]!!.jsonPrimitive.content)
        assertFalse(rules.toString().contains("geosite"), "базы geosite у ядра телефона нет")
    }

    @Test
    fun `always allowed matches the shared list`() {
        val file = File(System.getProperty("testdata") ?: error("Нет пути к shared/testdata")).resolve("../specifications/routing/always-allowed.json")
        val shared = Json.parseToJsonElement(file.readText()).jsonObject
        val groups = shared["domains"]!!.jsonObject
        fun group(name: String) = groups[name]!!.jsonArray.map { it.jsonPrimitive.content }
        assertEquals(listOf("updates", "time", "network", "notifications", "certificates"), groups.keys.toList())
        assertEquals(group("updates"), AlwaysAllowed.updates)
        assertEquals(group("time"), AlwaysAllowed.time)
        assertEquals(group("network"), AlwaysAllowed.network)
        assertEquals(group("notifications"), AlwaysAllowed.notifications)
        assertEquals(group("certificates"), AlwaysAllowed.certificates)
        assertEquals(shared["udpPorts"]!!.jsonArray.map { it.jsonPrimitive.int }, AlwaysAllowed.udpPorts)
    }

    @Test
    fun `fake dns answers from its pool and keeps the real address for the server name`() {
        val plain = build(reality, CoreSettings(), 3)
        assertNull(plain["fakedns"], "FakeDNS по умолчанию выключен")
        assertFalse(plain["dns"]!!.jsonObject["disableFallbackIfMatch"]!!.jsonPrimitive.boolean)
        assertEquals(listOf("http", "tls", "quic"), sniffing(plain)["destOverride"]!!.jsonArray.map { it.jsonPrimitive.content })

        val byName = server(
            "vless://11111111-2222-3333-4444-555555555555@server.example.com:443?type=tcp&security=reality&sni=www.example.com&fp=chrome" +
                "&pbk=bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb&sid=0123abcd&flow=xtls-rprx-vision#NL",
        )
        val fake = build(byName, CoreSettings(fakeDns = true, ipv6 = true), 3)
        val pool = fake["fakedns"]!!.jsonArray.single().jsonObject
        assertEquals(XrayConfig.FAKE_DNS_POOL, pool["ipPool"]!!.jsonPrimitive.content)
        val servers = fake["dns"]!!.jsonObject["servers"]!!.jsonArray
        val real = servers[0].jsonObject
        assertEquals(listOf("full:server.example.com"), real["domains"]!!.jsonArray.map { it.jsonPrimitive.content }, "имя сервера — настоящим адресом")
        assertTrue(real["skipFallback"]!!.jsonPrimitive.boolean)
        assertTrue(fake["dns"]!!.jsonObject["disableFallbackIfMatch"]!!.jsonPrimitive.boolean)
        assertEquals(listOf("fakedns", XrayConfig.DEFAULT_DNS), servers.drop(1).map { it.jsonPrimitive.content })
        assertEquals(listOf("http", "tls", "quic", "fakedns"), sniffing(fake)["destOverride"]!!.jsonArray.map { it.jsonPrimitive.content })
        assertTrue(sniffing(fake)["routeOnly"]!!.jsonPrimitive.boolean)
        assertEquals("ForceIPv4v6", socketStrategy(outbound(fake, "direct")))
        assertEquals("AsIs", fake["routing"]!!.jsonObject["domainStrategy"]!!.jsonPrimitive.content)
        val poolRule = rules(fake)[1]
        assertEquals(JsonArray(listOf(JsonPrimitive(XrayConfig.FAKE_DNS_POOL))), poolRule["ip"], "остаток пула — в блок сразу после DNS")
        assertEquals("block", poolRule["outboundTag"]!!.jsonPrimitive.content)

        // Сервер по адресу — настоящий DNS ему не нужен; без распознавания — имя только из адреса пула.
        val byAddress = build(reality, CoreSettings(fakeDns = true, sniffing = false, allowLan = true), 3)
        assertEquals(listOf("fakedns", XrayConfig.DEFAULT_DNS), byAddress["dns"]!!.jsonObject["servers"]!!.jsonArray.map { it.jsonPrimitive.content })
        assertEquals(listOf("fakedns"), sniffing(byAddress)["destOverride"]!!.jsonArray.map { it.jsonPrimitive.content })
        assertTrue(sniffing(byAddress)["metadataOnly"]!!.jsonPrimitive.boolean)
        assertEquals("IPIfNonMatch", byAddress["routing"]!!.jsonObject["domainStrategy"]!!.jsonPrimitive.content, "локальной сети нужен адрес")
        assertEquals("ForceIPv4", socketStrategy(outbound(byAddress, "direct")))
    }

    @ParameterizedTest
    @CsvSource(
        "false, false, ForceIPv4, ForceIPv4",
        "false, true, ForceIPv4, ForceIPv4",
        "true, false, AsIs, ForceIPv4v6",
        "true, true, ForceIPv4v6, ForceIPv4v6",
    )
    fun `freedom uses socket dns policy without fallback to the physical resolver`(ipv6: Boolean, fake: Boolean, direct: String, local: String) {
        val settings = CoreSettings(ipv6 = ipv6, fakeDns = fake)
        val vpn = build(reality, settings, 3)
        val filter = Json.parseToJsonElement(XrayConfig.build(reality, settings, 3, localOnly = true).json!!).jsonObject
        assertEquals(direct, socketStrategy(outbound(vpn, XrayConfig.DIRECT_TAG)))
        assertEquals(local, socketStrategy(outbound(filter, XrayConfig.PROXY_TAG)))
        assertEquals("freedom", outbound(filter, XrayConfig.PROXY_TAG)["protocol"]!!.jsonPrimitive.content)
        assertEquals("vless", outbound(vpn, XrayConfig.PROXY_TAG)["protocol"]!!.jsonPrimitive.content)
    }

    @Test
    fun `private dns and local filtering do not send the resolver back to the tun dns input`() {
        val settings = CoreSettings(dns = "192.168.1.53", lanDns = "192.168.1.53", allowLan = true, blockOthers = true, fakeDns = true)
        val config = Json.parseToJsonElement(XrayConfig.build(reality, settings, 3, localOnly = true).json!!).jsonObject
        val routes = rules(config)
        val tun = JsonArray(listOf(JsonPrimitive(XrayConfig.TUN_TAG)))
        assertEquals(tun, routes.first()["inboundTag"])
        assertEquals(JsonPrimitive(XrayConfig.DNS_TAG), routes.first()["outboundTag"])
        assertEquals(JsonArray(listOf(JsonPrimitive(XrayConfig.FAKE_DNS_POOL))), routes[1]["ip"])
        assertEquals(JsonPrimitive(XrayConfig.BLOCK_TAG), routes[1]["outboundTag"])
        val resolver = routes.single { it["ip"] == JsonArray(listOf(JsonPrimitive(settings.dns))) }
        assertEquals(JsonPrimitive("53"), resolver["port"])
        assertNull(resolver["inboundTag"])
        assertEquals(JsonPrimitive(XrayConfig.DIRECT_TAG), resolver["outboundTag"])
        assertEquals(tun, routes.last()["inboundTag"])
        assertEquals(JsonPrimitive(XrayConfig.BLOCK_TAG), routes.last()["outboundTag"])
        assertEquals(listOf("fakedns", settings.dns), config["dns"]!!.jsonObject["servers"]!!.jsonArray.map { it.jsonPrimitive.content })
    }

    @Test
    fun `allowing IPs after FakeDNS keeps a failed lookup closed and explicit names ahead of resolution`() {
        val sites = listOf(SiteRule("denied.example.org", RuleAction.Block), SiteRule("1.1.1.1", RuleAction.Proxy))
        val settings = CoreSettings(fakeDns = true, blockOthers = true, rules = sites)
        val config = build(reality, settings, 3)
        val routes = rules(config)
        val resolver = JsonPrimitive("dns-core")
        assertEquals(JsonPrimitive("IPIfNonMatch"), config["routing"]!!.jsonObject["domainStrategy"])
        assertEquals(JsonPrimitive("block"), config["outbounds"]!!.jsonArray.first().jsonObject["tag"])
        assertEquals(resolver, config["dns"]!!.jsonObject["tag"])
        assertEquals(JsonArray(listOf(resolver)), routes.last()["inboundTag"])
        assertEquals(JsonPrimitive("proxy"), routes.last()["outboundTag"])
        assertTrue(routes.none { it["network"] == JsonPrimitive("tcp,udp") })
        val deny = routes.single { it["domain"] == JsonArray(listOf(JsonPrimitive("domain:denied.example.org"))) }
        assertEquals(JsonPrimitive("block"), deny["outboundTag"])
        val allow = routes.single { it["ip"] == JsonArray(listOf(JsonPrimitive("1.1.1.1"))) }
        assertEquals(JsonPrimitive("proxy"), allow["outboundTag"])
        assertTrue(routes.indexOf(deny) < routes.indexOf(allow))
        for (other in listOf(settings.copy(fakeDns = false), settings.copy(blockOthers = false), settings.copy(rules = sites.take(1)))) {
            val ordinary = build(reality, other, 3)
            assertEquals(JsonPrimitive("proxy"), ordinary["outbounds"]!!.jsonArray.first().jsonObject["tag"])
            assertNull(ordinary["dns"]!!.jsonObject["tag"])
        }
    }

    @Test
    fun `fake dns reserves real addresses for separate xhttp downloads without adding sni or headers`() {
        val profile = fixture("xhttp-extra").copy(host = "upload.example.org")
        val settings = CoreSettings(fakeDns = true)
        val dns = build(profile, settings, 3)["dns"]!!.jsonObject
        val first = dns["servers"]!!.jsonArray.first().jsonObject
        assertEquals(listOf("full:upload.example.org", "full:download.example.com"), first["domains"]!!.jsonArray.map { it.jsonPrimitive.content })
        assertTrue(dns["disableFallbackIfMatch"]!!.jsonPrimitive.boolean)
        assertTrue(first["skipFallback"]!!.jsonPrimitive.boolean)

        val address = build(fixture("xhttp-extra"), settings, 3)["dns"]!!.jsonObject
        val names = address["servers"]!!.jsonArray.first().jsonObject["domains"]!!.jsonArray
        assertEquals(listOf("full:download.example.com"), names.map { it.jsonPrimitive.content })
    }

    @ParameterizedTest
    @CsvSource("reality-vision, raw", "reality-xhttp-mode, xhttp", "xhttp-extra, xhttp")
    fun `vless probe and vpn preserve the same transport and optional fragment`(name: String, network: String) {
        val profile = fixture(name)
        val settings = CoreSettings(fakeDns = true, fingerprint = "firefox", fragment = name != "xhttp-extra")
        val tunnel = build(profile, settings, 3)
        val ping = Json.parseToJsonElement(PingBatch.outbounds(profile, settings).json!!).jsonObject
        val proxy = outbound(tunnel, XrayConfig.PROXY_TAG)
        assertEquals(network, proxy["streamSettings"]!!.jsonObject["network"]!!.jsonPrimitive.content)
        assertEquals(proxy, outbound(ping, XrayConfig.PROXY_TAG))
        if (settings.fragment) {
            assertEquals(outbound(tunnel, XrayConfig.FRAGMENT_TAG), outbound(ping, XrayConfig.FRAGMENT_TAG))
        }
    }

    private fun fixture(name: String) = server(File(System.getProperty("testdata"), "links/vless/$name.txt").readText())

    private fun socketStrategy(outbound: JsonObject): String {
        assertNull(outbound["settings"]?.jsonObject?.get("domainStrategy"), "устаревшее поле freedom больше не задаем")
        return outbound["streamSettings"]!!.jsonObject["sockopt"]!!.jsonObject["domainStrategy"]!!.jsonPrimitive.content
    }

    private fun sniffing(config: JsonObject) =
        config["inbounds"]!!.jsonArray.map { it.jsonObject }.single { it["tag"]!!.jsonPrimitive.content == XrayConfig.TUN_TAG }["sniffing"]!!.jsonObject

    private fun server(link: String) = LinkParser.parse(link).server ?: error("ссылка не разобралась: ${LinkParser.parse(link).error}")

    private fun build(server: com.privategateway.client.core.servers.ServerDefinition, settings: CoreSettings, tunFd: Int): JsonObject {
        val result = XrayConfig.build(server, settings, tunFd)
        return Json.parseToJsonElement(result.json ?: error("отказ: ${result.rejection}")).jsonObject
    }

    private fun outbound(config: JsonObject, tag: String) =
        config["outbounds"]!!.jsonArray.map { it.jsonObject }.single { it["tag"]!!.jsonPrimitive.content == tag }

    private fun rules(config: JsonObject) = config["routing"]!!.jsonObject["rules"]!!.jsonArray.map { it.jsonObject }
}
