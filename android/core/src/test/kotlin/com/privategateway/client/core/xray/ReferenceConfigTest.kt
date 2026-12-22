package com.privategateway.client.core.xray

import com.privategateway.client.core.links.LinkParser
import com.privategateway.client.core.settings.CoreLogLevel
import com.privategateway.client.core.settings.RuleAction
import com.privategateway.client.core.settings.SiteRule
import org.junit.jupiter.api.Assumptions.assumeTrue
import org.junit.jupiter.api.DynamicTest
import org.junit.jupiter.api.TestFactory
import java.io.File
import java.util.concurrent.TimeUnit
import kotlin.test.assertEquals
import kotlin.test.assertTrue
import kotlin.test.fail

/**
 * Регрессия этапа 11: конфиг каждой эталонной ссылки shared/testdata/links читает само ядро телефона — Xray-core той
 * версии, что внутри libXray (`scripts/get-xray-mobile.sh`): `xray run -test` собирает обработчики, как `TestXray`
 * libXray, без запуска. Туннель, замер задержки, настройки по умолчанию и все включенное. Тесты конфига сверяют поля, а
 * это — что ядро закрепленной версии принимает их все: поле или значение, которых оно не знает, падает здесь, а не у
 * пользователя на «Подключении». Тот же тест у десктопа — `ReferenceConfigTests`, у iOS — `ReferenceConfigTests`.
 */
class ReferenceConfigTest {
    private val testData = File(System.getProperty("testdata") ?: error("Нет пути к shared/testdata"))

    /**
     * Все, что по умолчанию выключено и меняет конфиг: свой DNS в сети, IPv6, локальная сеть, Mux, отпечаток, журнал,
     * фрагментация TLS и правила для сайтов — домен, зона, адрес и подсеть IPv6 с каждым действием.
     */
    private val everything = CoreSettings(
        dns = "https://dns.quad9.net/dns-query",
        allowLan = true,
        ipv6 = true,
        mux = true,
        fingerprint = "random",
        sniffing = false,
        mtu = 1400,
        logLevel = CoreLogLevel.Debug,
        lanDns = "192.168.1.53",
        fragment = true,
        rules = listOf(
            SiteRule("example.com", RuleAction.Direct),
            SiteRule("*.local", RuleAction.Block),
            SiteRule("203.0.113.5", RuleAction.Proxy),
            SiteRule("2001:db8::/32", RuleAction.Direct),
        ),
    )

    /** С FakeDNS запрос к реальному DNS в локальной сети не должен требовать разрешения имени самого DNS. */
    private val fakeWithLan = everything.copy(dns = "192.168.1.53", fakeDns = true)

    /** «Информация» — третий уровень журнала: его имя ядро тоже должно принять. */
    private val info = CoreSettings(logLevel = CoreLogLevel.Info, fragment = true)

    @TestFactory
    fun `xray accepts local filtering with a numeric resolver when other sites are blocked`() =
        listOf(false, true).flatMap { ipv6 ->
            listOf(false, true).map { fakeDns ->
                val name = "локальный фильтр, IPv6=$ipv6, FakeDNS=$fakeDns"
                DynamicTest.dynamicTest(name) {
                    val xray = xray()
                    val anchor = requireNotNull(LinkParser.parse(testData.resolve("links/vless/reality-vision.txt").readText()).server)
                    val settings = CoreSettings(ipv6 = ipv6, fakeDns = fakeDns, allowLan = true, blockOthers = true)
                    accepted(xray, XrayConfig.build(anchor, settings, tunFd = 42, localOnly = true).json!!, name)
                    val byIp = settings.copy(rules = listOf(SiteRule("1.1.1.1", RuleAction.Proxy)))
                    accepted(xray, XrayConfig.build(anchor, byIp, tunFd = 42).json!!, name)
                }
            }
        }

    @TestFactory
    fun `xray of libXray accepts the config of each reference link`() = fixtures().map { (fixture, link) ->
        DynamicTest.dynamicTest(fixture) {
            val xray = xray()
            val server = LinkParser.parse(link).server ?: return@dynamicTest
            val tunnel = XrayConfig.build(server, CoreSettings(), tunFd = 42)
            // Протокол или транспорт, которых у ядра телефона нет, — отказ до ядра, и он должен быть единственной причиной.
            tunnel.rejection?.let { rejection ->
                assertTrue(rejection != CoreRejection.MissingCredentials, "$fixture: эталон с данными доступа отвергнут: $rejection")
                assertEquals(rejection, PingBatch.outbounds(server, CoreSettings()).rejection, fixture)
                return@dynamicTest
            }

            accepted(xray, tunnel.json!!, "$fixture, туннель")
            accepted(xray, XrayConfig.build(server, everything, tunFd = 42).json!!, "$fixture, туннель, все включено")
            accepted(xray, XrayConfig.build(server, fakeWithLan, tunFd = 42).json!!, "$fixture, FakeDNS и локальная сеть")
            accepted(xray, XrayConfig.build(server, everything, tunFd = 42, SubscriptionProxy(19999, "test-user", "test-password")).json!!, "$fixture, вход подписок")
            accepted(xray, PingBatch.outbounds(server, CoreSettings()).json!!, "$fixture, замер задержки")
            accepted(xray, PingBatch.outbounds(server, everything).json!!, "$fixture, замер задержки, все включено")
            accepted(xray, XrayConfig.build(server, info, tunFd = 42).json!!, "$fixture, туннель, журнал «Информация»")
        }
    }

    /**
     * Эталонные ссылки — файлы .txt в shared/testdata/links, текст целиком, как у `LinkParserTest`, — и то, чего в эталонах
     * нет, а в подписках бывает: TLS с allowInsecure (его Xray-core 26.x не принимает, решение 477).
     */
    private fun fixtures(): List<Pair<String, String>> =
        testData.resolve("links").walkTopDown().filter { it.isFile && it.name.endsWith(".txt") }
            .map { it.relativeTo(testData).invariantSeparatorsPath.removeSuffix(".txt") to it.readText() }
            .sortedBy { it.first }.toList() + extra

    private val extra = listOf(
        "extra/trojan-allow-insecure" to "trojan://pw-trojan-2@198.51.100.202:443?security=tls&sni=example.com&allowInsecure=1#T",
        "extra/vless-ws-insecure" to
            "vless://11111111-2222-3333-4444-555555555555@198.51.100.203:443?security=tls&sni=example.com&type=ws&path=%2Fws&insecure=1#V",
    )

    /**
     * Xray libXray: путь — свойство `xrayMobile` (его задает сборка, artifacts/cores/xray-mobile). Нет файла — тест
     * пропускается с причиной, а в CI (`PG_REQUIRE_XRAY_MOBILE=1`) падает: проверка не может тихо перестать идти.
     */
    private fun xray(): File {
        val file = File(System.getProperty("xrayMobile") ?: error("Нет пути к Xray libXray"))
        if (System.getenv("PG_REQUIRE_XRAY_MOBILE") == "1" && !file.isFile) {
            fail("Нет Xray libXray: ${file.path} — scripts/get-xray-mobile.sh")
        }

        assumeTrue(file.isFile, "нет Xray libXray — scripts/get-xray-mobile.sh")
        return file
    }

    private fun accepted(xray: File, config: String, what: String) {
        val file = File.createTempFile("xray-", ".json")
        try {
            file.writeText(config)
            val process = ProcessBuilder(xray.path, "run", "-test", "-c", file.path).redirectErrorStream(true).start()
            val output = process.inputStream.bufferedReader().readText()
            assertTrue(process.waitFor(60, TimeUnit.SECONDS), "$what: xray не ответил за минуту")
            assertEquals(0, process.exitValue(), "$what: ядро не приняло конфиг\n$output\n$config")
        } finally {
            file.delete()
        }
    }
}
