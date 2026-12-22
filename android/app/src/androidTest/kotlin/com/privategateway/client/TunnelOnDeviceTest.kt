package com.privategateway.client

import android.Manifest
import android.app.Notification
import android.app.ActivityManager
import android.app.NotificationManager
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.VpnService
import android.os.Build
import android.os.ParcelFileDescriptor
import android.os.PowerManager
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.privategateway.client.core.links.LinkParser
import com.privategateway.client.core.vpn.TunnelErrors
import com.privategateway.client.core.vpn.TunnelState
import com.privategateway.client.core.vpn.TunnelStatus
import com.privategateway.client.core.settings.RoutingMode
import com.privategateway.client.core.settings.RoutingSettings
import com.privategateway.client.core.settings.RuleAction
import com.privategateway.client.core.settings.SiteRule
import com.privategateway.client.core.settings.TunnelSettings
import com.privategateway.client.core.settings.DnsChoice
import com.privategateway.client.core.text.SecretMasker
import com.privategateway.client.core.xray.XrayConfig
import com.privategateway.client.core.xray.PingBatch
import com.privategateway.client.core.xray.PingTarget
import com.privategateway.client.vpn.SystemNetworkDns
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import java.net.ServerSocket
import java.net.InetAddress
import java.net.URI
import com.privategateway.client.di.AppEntryPoint
import com.privategateway.client.vpn.GatewayVpnService
import dagger.hilt.android.EntryPointAccessors
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.After
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith
import java.io.IOException
import java.net.InetSocketAddress
import java.net.Socket
import kotlin.test.assertEquals
import kotlin.test.assertFailsWith
import kotlin.test.assertNotNull
import kotlin.test.assertNull
import kotlin.test.assertTrue
import kotlin.test.assertFalse

/**
 * Настоящий туннель на эмуляторе (пункт 9.4): VpnService, ядро libXray и сервер Xray на машине CI
 * (scripts/android-test-server.sh; эмулятор видит машину как 10.0.2.2). Проверочный адрес 1.1.1.1:18081 напрямую не
 * отвечает (на этом порту там ничего нет), а сервер отправляет соединения на порт 18081 на свой HTTP с ответом
 * «pg-tunnel-ok». Ответ пришел — трафик шел через туннель; после отключения адрес снова недоступен. Адрес публичный:
 * диапазоны документации клиент сам закрывает как особые сети (решение 446).
 */
@RunWith(AndroidJUnit4::class)
class TunnelOnDeviceTest {
    private val instrumentation = InstrumentationRegistry.getInstrumentation()
    private val context = instrumentation.targetContext
    private val app = EntryPointAccessors.fromApplication(context.applicationContext, AppEntryPoint::class.java)
    private val connectivity = context.getSystemService(ConnectivityManager::class.java)
    private var failureObserved = false

    @After
    fun disconnect() = runBlocking<Unit> {
        try {
            disconnectAndWait()
        } catch (failure: Throwable) {
            diagnostics("disconnect")
            throw failure
        }
        if (failureObserved) diagnostics("after-vpn-removed")
        app.settings().setTunnel(TunnelSettings())
    }

    @Test
    fun cancelling_the_probe_process_keeps_the_main_vpn_and_closes_probe_sockets() = networkTest {
        prepare()
        connect()
        val before = app.monitor().status.value
        val source = assertNotNull(LinkParser.parse(LINK).server)
        // Android getLoopbackAddress() возвращает ::1; слушатель и профиль должны использовать одну семью адресов.
        ServerSocket(0, 1, InetAddress.getByName("127.0.0.1")).use { sink ->
            sink.soTimeout = 10_000
            val stalled = source.copy(host = assertNotNull(sink.inetAddress.hostAddress), port = sink.localPort)
            val request = PingBatch.plan(listOf(PingTarget("stalled", stalled)), app.settings().tunnel.first().core(), timeoutSeconds = 30).chunks.single().request
            coroutineScope {
                val accepted = async(Dispatchers.IO) { sink.accept() }
                val measurement = async(Dispatchers.IO) { app.latencyWorker().ping(request, "1.1.1.1:53") }
                accepted.await().use { socket ->
                    app.latencyWorker().cancel()
                    assertFailsWith<kotlinx.coroutines.CancellationException> { withTimeout(5_000) { measurement.await() } }
                    socket.soTimeout = 5_000
                    val buffer = ByteArray(4096)
                    while (socket.getInputStream().read(buffer) >= 0) { /* После остановки отдельного процесса приходит EOF. */ }
                }
            }
        }
        assertEquals(before.since, app.monitor().status.value.since)
        assertEquals(TunnelState.Connected, app.monitor().status.value.state)
        assertEquals("pg-tunnel-ok", fetch().trim())
    }

    @Test
    fun local_filter_blocks_real_requests_records_history_and_is_not_a_protected_subscription_path() = networkTest {
        prepare()
        app.settings().setTunnel(TunnelSettings(fakeDns = true, routing = com.privategateway.client.core.settings.RoutingSettings(
            rules = listOf(
                com.privategateway.client.core.settings.SiteRule(HOST, com.privategateway.client.core.settings.RuleAction.Block),
                com.privategateway.client.core.settings.SiteRule("blocked.example.com", com.privategateway.client.core.settings.RuleAction.Block),
            ),
        )))
        app.blockedSites().clear()
        GatewayVpnService.filter(context)
        val status = withTimeout(15_000) { app.monitor().status.first { it.state == TunnelState.Connected || it.state == TunnelState.Error } }
        assertTrue(status.localOnly, "локальный фильтр не запустился: $status")
        assertNull(status.serverId, "фильтр не должен выдавать выбранный удаленный сервер за подключенный")
        assertFailsWith<IOException> { app.subscriptionTransport().download(URI("http://$HOST:18080/"), onlyViaVpn = true) }
        runCatching {
            Socket().use { socket ->
                socket.connect(InetSocketAddress(HOST, 18080), 3_000)
                socket.soTimeout = 3_000
                socket.getOutputStream().write("GET / HTTP/1.1\r\nHost: $HOST\r\nConnection: close\r\n\r\n".toByteArray())
                assertFalse(socket.getInputStream().bufferedReader().readText().contains("pg-tunnel-ok"))
            }
        }.onFailure { if (it !is IOException) throw it }
        withTimeout(5_000) { app.blockedSites().entries.first { entries -> entries.any { it.host == HOST } } }
        withTimeout(10_000) {
            while (connectivity.getNetworkCapabilities(connectivity.activeNetwork)?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) != true) delay(20)
        }
        // Имя не обязано существовать в публичном DNS: его выдал FakeDNS. История должна содержать восстановленный домен,
        // а не синтетический адрес 198.18/15 и не угадывание по реальному IP сервиса.
        withContext(Dispatchers.IO) {
            runCatching {
                Socket().use { socket ->
                    socket.connect(InetSocketAddress("blocked.example.com", 443), 3_000)
                    socket.soTimeout = 3_000
                    socket.getOutputStream().write("GET / HTTP/1.1\r\nHost: blocked.example.com\r\n\r\n".toByteArray())
                    socket.getInputStream().read()
                }
            }.onFailure { if (it !is IOException) throw it }
        }
        withTimeout(5_000) { app.blockedSites().entries.first { entries -> entries.any { it.host == "blocked.example.com" && it.canAllow } } }
        assertEquals("", app.subscriptionTransport().download(URI("https://cp.cloudflare.com/generate_204"), onlyViaVpn = false).text)
        disconnectAndWait(offOnly = true)
        assertFalse(app.monitor().status.value.localOnly)
    }

    @Test
    fun isolated_latency_core_protects_its_sockets_and_keeps_strict_vpn_running() = networkTest {
        prepare()
        app.settings().setTunnel(TunnelSettings(connection = com.privategateway.client.core.settings.ConnectionSettings(strictRoutes = true)))
        connect()
        val before = app.monitor().status.value
        assertEquals("pg-tunnel-ok", fetch().trim())
        val server = assertNotNull(LinkParser.parse(LINK).server)
        val plan = PingBatch.plan(listOf(PingTarget("isolated", server)), app.settings().tunnel.first().core(), url = "http://$PROBE:$PROBE_PORT/", timeoutSeconds = 10)
        var workerPid: Int? = null
        repeat(2) { index ->
            val response = withContext(Dispatchers.IO) {
                app.latencyWorker().ping(plan.chunks.single().request, com.privategateway.client.core.vpn.CoreDns.endpoint(SystemNetworkDns(context).current()))
            }
            val result = plan.chunks.single().results(response).getValue("isolated")
            assertNotNull(result.ms, "порция $index: отдельное ядро не прошло через сервер; основной VPN нельзя останавливать ради замера")
            val pid = assertNotNull(context.getSystemService(ActivityManager::class.java).runningAppProcesses
                ?.firstOrNull { it.processName == "${context.packageName}:latency" }?.pid)
            if (index == 0) workerPid = pid else assertEquals(workerPid, pid, "проверка пересоздания службы требует прежний Go-процесс")
            // Следующая порция создает новый экземпляр bound-службы в том же Go-процессе. Старый native-контроллер не
            // должен оставаться с пустым callback и отклонять ее сокеты.
            withTimeout(10_000) {
                while (shellOutput("dumpsys activity services ${context.packageName}").contains("LatencyProbeService")) delay(50)
            }
        }
        assertEquals(before.since, app.monitor().status.value.since, "замер перезапустил основной VPN")
        assertEquals(TunnelState.Connected, app.monitor().status.value.state)
        assertEquals("pg-tunnel-ok", fetch().trim())
    }

    // На стенде этот DNS намеренно не отвечает. Сам сервер VLESS доступен по IP.
    private val unavailableDns = TunnelSettings(dns = DnsChoice.Custom, customDns = "192.168.254.253", allowLan = true)

    @Test
    fun a_reachable_server_with_broken_dns_does_not_confirm_an_ordinary_tunnel() = networkTest {
        prepare()
        app.settings().setTunnel(unavailableDns)
        val status = startTunnel()
        assertEquals(TunnelState.Error, status.state, "ответ по IP скрыл отказ DNS")
        assertEquals(TunnelErrors.SERVER_NOT_RESPONDING, status.error)
        disconnectAndWait(offOnly = true)
    }

    @Test
    fun protected_subscriptions_use_authenticated_http_and_https_even_with_lan_and_private_dns() = networkTest {
        prepare()
        // Прямая подсеть ограничивает проверку связи адресом по IP. Теперь можно проверить
        // само обновление подписок при недоступном DNS и явном прямом правиле для адреса подписки.
        val split = RoutingSettings(RoutingMode.Split, rules = listOf(SiteRule("192.168.254.0/24", RuleAction.Direct)))
        app.settings().setTunnel(unavailableDns.copy(routing = split))
        connect()
        // Сервер стенда перенаправляет порт 18081 на свой HTTP. Прямой LAN-путь до этого адреса не отвечает.
        val http = app.subscriptionTransport().download(URI("http://192.168.254.254:18081/"), onlyViaVpn = true)
        assertEquals("pg-tunnel-ok", http.text.trim())
        // Настоящий TLS через authenticated CONNECT: локальный DNS не должен искать имя Cloudflare.
        val https = app.subscriptionTransport().download(URI("https://cp.cloudflare.com/generate_204"), onlyViaVpn = true)
        assertEquals("", https.text)
        disconnectAndWait(offOnly = true)
        assertFailsWith<IOException> { app.subscriptionTransport().download(URI("https://cp.cloudflare.com/generate_204"), onlyViaVpn = true) }
    }

    @Test
    fun without_an_account_sign_in_the_service_refuses_to_connect() = networkTest {
        prepare()
        app.account().signOutForTests()
        val server = assertNotNull(LinkParser.parse(LINK).server, "ссылка проверки не разобралась")
        app.servers().add(listOf(server))
        app.settings().select(app.servers().servers.first().first { it.port == PORT }.id)

        GatewayVpnService.connect(context)
        val status = withTimeout(30_000) {
            app.monitor().status.first { it.state == TunnelState.Connected || it.state == TunnelState.Error }
        }
        assertEquals(TunnelState.Error, status.state, "без входа туннель поднялся")
        assertEquals(TunnelErrors.NO_ACCESS, status.error)
        assertFailsWith<IOException>("без входа трафик через сервер не идет") { fetch() }
        TestAccount.seed(app)
    }

    @Test
    fun a_new_sign_in_waits_for_manual_connect_before_automatic_starts_are_allowed() = networkTest {
        prepare()
        val server = assertNotNull(LinkParser.parse(LINK).server)
        app.servers().add(listOf(server))
        app.settings().select(app.servers().servers.first().first { it.port == PORT }.id)
        // Та же сохраненная граница, которую ставит явный вход, без обращения теста к настоящему сайту.
        app.settings().resetAccountNetwork()
        val before = app.journal().entries.value.toSet()
        GatewayVpnService.connectAutomatically(context)
        withTimeout(15_000) {
            app.journal().entries.first { entries ->
                entries.any { it !in before && it.message == "connect waits for manual action after sign-in" }
            }
            app.monitor().status.first { it.state == TunnelState.Off }
        }
        assertTrue(ownVpnNetworks().isEmpty(), "автоматическая команда после нового входа не создает VPN")
        assertTrue(app.settings().manualConnectRequired.first())

        connect()
        assertEquals("pg-tunnel-ok", fetch().trim(), "явная команда включает настоящий туннель")
        disconnectAndWait(offOnly = true)
        GatewayVpnService.connectAutomatically(context)
        val restored = withTimeout(30_000) {
            app.monitor().status.first { it.state == TunnelState.Connected || it.state == TunnelState.Error }
        }
        assertEquals(TunnelState.Connected, restored.state, "после явного включения системное восстановление разрешено")
        assertEquals("pg-tunnel-ok", fetch().trim())
    }

    @Test
    fun sign_out_while_the_tunnel_comes_up_leaves_no_tunnel() = networkTest {
        prepare()
        val server = assertNotNull(LinkParser.parse(LINK).server, "ссылка проверки не разобралась")
        app.servers().add(listOf(server))
        app.settings().select(app.servers().servers.first().first { it.port == PORT }.id)

        GatewayVpnService.connect(context)
        // Вход проверен, туннель поднимается — и тут вход стерт без команды службе: так выглядит выход или отзыв, который
        // увидел монитор еще «Выключенным» (решение 646). Служба должна перепроверить вход в конце подключения.
        val coming = withTimeout(30_000) {
            app.monitor().status.first { it.state == TunnelState.Connecting || it.state == TunnelState.Connected || it.state == TunnelState.Error }
        }
        assertEquals(TunnelState.Connecting, coming.state, "подключение прошло, не дав стереть вход: ${coming.error}")
        app.account().signOutForTests()

        val status = withTimeout(30_000) {
            app.monitor().status.first { it.state == TunnelState.Connected || it.state == TunnelState.Error }
        }
        assertEquals(TunnelState.Error, status.state, "туннель поднялся без входа")
        assertEquals(TunnelErrors.NO_ACCESS, status.error)
        assertFailsWith<IOException>("без входа трафик через сервер не идет") { fetch() }
        TestAccount.seed(app)
    }

    @Test
    fun traffic_goes_through_the_server_and_only_while_connected() = networkTest {
        prepare()
        assertFailsWith<IOException>("проверочный адрес не должен быть доступен напрямую") { fetch() }

        connect()
        assertEquals("pg-tunnel-ok", fetch().trim())

        // На экране блокировки уведомление туннеля — без текста: в нем название сервера. Уведомление обновляется вслед за
        // состоянием — ждать, пока в нем появится сервер.
        val tunnel = withTimeout(10_000) {
            var found: Notification? = null
            while (found == null) {
                found = context.getSystemService(NotificationManager::class.java).activeNotifications
                    .map { it.notification }
                    .firstOrNull { it.channelId == PrivateGatewayApp.CHANNEL_TUNNEL && it.extras.getCharSequence(Notification.EXTRA_TEXT) != null }
                if (found == null) {
                    delay(200)
                }
            }

            checkNotNull(found)
        }
        assertEquals(Notification.VISIBILITY_PRIVATE, tunnel.visibility)
        assertNull(assertNotNull(tunnel.publicVersion, "нет версии для экрана блокировки").extras.getCharSequence(Notification.EXTRA_TEXT))

        // Проба связи службы (сразу после подключения, через туннель к cp.cloudflare.com) прошла — переподключения нет.
        delay(12_000)
        assertEquals(TunnelState.Connected, app.monitor().status.value.state, "служба сочла связь потерянной")

        disconnectAndWait(offOnly = true)
        assertFailsWith<IOException>("после отключения адрес снова недоступен") { fetch() }
    }

    @Test
    fun tunnel_survives_doze_sleep_and_app_standby() = networkTest {
        prepare()
        connect()
        assertEquals("pg-tunnel-ok", fetch().trim(), "путь через TUN работает до входа в Doze")
        // Doze без зарядки, экран выключен, приложение «неактивно»: служба переднего плана держит туннель.
        var primaryFailure: Throwable? = null
        try {
            shell("dumpsys battery unplug")
            shell("input keyevent KEYCODE_SLEEP")
            shell("dumpsys deviceidle force-idle")
            shell("am set-inactive ${context.packageName} true")
            delay(5_000)
            assertTrue(context.getSystemService(PowerManager::class.java).isDeviceIdleMode, "Android действительно вошел в Doze")
            assertEquals("pg-tunnel-ok", fetch().trim(), "в Doze трафик идет через туннель")
            assertEquals(TunnelState.Connected, app.monitor().status.value.state)
        } catch (failure: Throwable) {
            primaryFailure = failure
            diagnostics("in-doze-before-power-reset")
            throw failure
        } finally {
            val failures = listOf(
                "am set-inactive ${context.packageName} false",
                "dumpsys deviceidle unforce",
                "input keyevent KEYCODE_WAKEUP",
                "dumpsys battery reset",
            ).mapNotNull { command -> runCatching { shell(command) }.exceptionOrNull() }
            val report = primaryFailure ?: failures.firstOrNull()
            failures.forEach { if (it !== report) report?.addSuppressed(it) }
            if (primaryFailure == null && report != null) throw report
        }

        // Выход из Doze — проба сразу; связь та же, переподключения нет.
        delay(3_000)
        assertEquals(TunnelState.Connected, app.monitor().status.value.state, "после сна служба сочла связь потерянной")
        assertEquals("pg-tunnel-ok", fetch().trim())
    }

    @Test
    fun tunnel_follows_a_network_change() = networkTest {
        prepare()
        connect()
        // Wi-Fi выключен — сеть по умолчанию теперь мобильная: служба идет следом (DNS новой сети, проба сразу и, если
        // соединение с сервером оборвалось, переподключение к тому же серверу).
        shell("svc wifi disable")
        try {
            assertTrue(answersWithin(90_000), "после смены сети трафик через туннель не пошел: ${app.monitor().status.value}")
        } finally {
            shell("svc wifi enable")
        }

        assertTrue(answersWithin(90_000), "после возврата Wi-Fi трафик через туннель не пошел: ${app.monitor().status.value}")
        assertEquals(TunnelState.Connected, withTimeout(90_000) { app.monitor().status.first { it.state == TunnelState.Connected } }.state)
    }

    /**
     * Согласие на VPN и разрешение на уведомления (Android 13+) за пользователя: системные окна в проверке не нажать, а без
     * разрешения уведомление туннеля не показывается вовсе.
     */
    private suspend fun prepare() {
        // Вход в аккаунт сайта засеян: без него служба отказывает с PGC-ACC-001 (решения 619 и 623).
        TestAccount.seed(app)
        val ready = reachable(HOST, PORT)
        val message = "нет сервера проверки туннеля на машине (scripts/android-test-server.sh)"
        if (InstrumentationRegistry.getArguments().getString("requireTunnelServer").toBoolean()) assertTrue(ready, message)
        else assumeTrue(message, ready)
        shell("appops set ${context.packageName} ACTIVATE_VPN allow")
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            instrumentation.uiAutomation.grantRuntimePermission(context.packageName, Manifest.permission.POST_NOTIFICATIONS)
        }

        assertNull(VpnService.prepare(context), "разрешение на VPN не выдано")
    }

    private fun networkTest(block: suspend () -> Unit) = runBlocking<Unit> {
        try {
            block()
        } catch (failure: Throwable) {
            if (!failureObserved) diagnostics("failure-before-disconnect")
            throw failure
        }
    }

    /** Off в модели приходит раньше удаления маршрутов Android: следующий тест ждет тот же предел 15 с. */
    private suspend fun disconnectAndWait(offOnly: Boolean = false) {
        val previous = ownVpnNetworks()
        GatewayVpnService.disconnect(context)
        withTimeout(15_000) {
            app.monitor().status.first { it.state == TunnelState.Off || (!offOnly && it.state == TunnelState.Error) }
            while (previous.any { connectivity.getNetworkCapabilities(it) != null } || ownVpnNetworks().isNotEmpty()) delay(20)
        }
    }

    // Нужен разовый снимок именно в момент остановки или ошибки, без нового асинхронного слушателя фикстуры.
    @Suppress("DEPRECATION")
    private fun snapshotNetworks(): Array<Network> = connectivity.allNetworks

    private fun ownVpnNetworks(): Set<Network> = snapshotNetworks().filter { network ->
        val caps = connectivity.getNetworkCapabilities(network) ?: return@filter false
        caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN) && if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            caps.ownerUid == context.applicationInfo.uid
        } else {
            connectivity.getLinkProperties(network)?.linkAddresses?.any { it.address.hostAddress == XrayConfig.TUN_ADDRESS } == true
        }
    }.toSet()

    /** Только наблюдение и соединения к тестовому HOST; ошибки диагностики не подменяют исходную ошибку проверки. */
    private fun diagnostics(stage: String) {
        failureObserved = true
        runCatching {
            fun log(text: String) = System.err.println(SecretMasker.mask("NATIVE $stage $text"))
            log("status=${app.monitor().status.value} blocked=${app.monitor().blocked.value} active=${connectivity.activeNetwork}")
            val networks = snapshotNetworks()
            for (network in networks) {
                val caps = connectivity.getNetworkCapabilities(network)
                log("network=$network vpn=${caps?.hasTransport(NetworkCapabilities.TRANSPORT_VPN)} interface=${connectivity.getLinkProperties(network)?.interfaceName}")
            }
            // Сокет по умолчанию, в том числе shell UID, при живом VPN тоже может идти через TUN.
            log("app-default active=${connectivity.activeNetwork} host=$HOST:$PORT ${probeHost(null)}")
            for (network in networks) {
                val caps = connectivity.getNetworkCapabilities(network) ?: continue
                if (!caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN) && caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)) {
                    log("app-explicit-non-vpn network=$network host=$HOST:$PORT ${probeHost(network)}")
                }
            }
            log("shell-default " + shellHostProbe())
            val fields = listOf("mState=", "mLightState=", "mForceIdle=", "mScreenOn=", "mCharging=", "mDeviceIdleMode=", "Active default network", "NetworkAgentInfo")
            for (service in listOf("deviceidle", "netpolicy", "connectivity")) {
                val selected = shellOutput("dumpsys -t 2 $service").lineSequence()
                    .filter { line -> line.contains(context.applicationInfo.uid.toString()) || fields.any(line::contains) }
                    .take(120).joinToString("\n")
                log("$service\n$selected")
            }
        }
    }

    private fun probeHost(network: Network?): String = runCatching {
        (if (network == null) Socket() else network.socketFactory.createSocket()).use { it.connect(InetSocketAddress(HOST, PORT), 1_000) }
        "connected"
    }.getOrElse { it.javaClass.simpleName }

    private fun shellHostProbe(): String {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.S) return "unavailable: shell stdin requires API 31"
        // executeShellCommand передает строку в Runtime.exec, где кавычки sh -c не разбираются: сценарий идет в stdin.
        val pipes = instrumentation.uiAutomation.executeShellCommandRw("sh")
        return ParcelFileDescriptor.AutoCloseInputStream(pipes[0]).use { output ->
            ParcelFileDescriptor.AutoCloseOutputStream(pipes[1]).use { input ->
                input.write("toybox nc -w 1 $HOST $PORT < /dev/null; echo exit=\$?\n".toByteArray())
            }
            output.bufferedReader().readText()
        }
    }

    /** Сервер проверки выбран, защита включена и дошла до «Защищено». */
    private suspend fun connect() {
        val status = startTunnel()
        val probes = app.journal().entries.value.map { it.message }.filter { it.startsWith("start probe  try=") }.takeLast(4)
        assertEquals(TunnelState.Connected, status.state, "туннель не поднялся: ${status.error} $probes")
    }

    private suspend fun startTunnel(): TunnelStatus {
        val server = assertNotNull(LinkParser.parse(LINK).server, "ссылка проверки не разобралась")
        app.servers().add(listOf(server))
        val id = app.servers().servers.first().first { it.port == PORT }.id
        app.settings().select(id)

        GatewayVpnService.connect(context)
        return withTimeout(30_000) {
            app.monitor().status.first { it.state == TunnelState.Connected || it.state == TunnelState.Error }
        }
    }

    /** Страница проверочного адреса пришла через туннель за [timeoutMs] — пробы раз в 2 с. */
    private suspend fun answersWithin(timeoutMs: Long): Boolean {
        val deadline = System.currentTimeMillis() + timeoutMs
        while (System.currentTimeMillis() < deadline) {
            val answer = try {
                fetch().trim()
            } catch (_: IOException) {
                null
            }

            if (answer == "pg-tunnel-ok") {
                return true
            }

            delay(2_000)
        }

        return false
    }

    /**
     * Страница проверочного адреса — HTTP простым сокетом: запрет Android на открытый HTTP (HttpURLConnection) его не
     * касается, а с ним и проверка «напрямую недоступен» проходила бы сама — отказом политики, а не сети.
     */
    private fun fetch(): String = Socket().use { socket ->
        socket.connect(InetSocketAddress(PROBE, PROBE_PORT), 5_000)
        socket.soTimeout = 5_000
        socket.getOutputStream().write("GET / HTTP/1.1\r\nHost: $PROBE:$PROBE_PORT\r\nConnection: close\r\n\r\n".toByteArray())
        socket.getInputStream().bufferedReader().readText().substringAfter("\r\n\r\n")
    }

    private fun reachable(host: String, port: Int): Boolean = try {
        Socket().use { it.connect(InetSocketAddress(host, port), 3_000) }
        true
    } catch (_: IOException) {
        false
    }

    private fun shell(command: String) {
        shellOutput(command)
    }

    private fun shellOutput(command: String): String =
        ParcelFileDescriptor.AutoCloseInputStream(instrumentation.uiAutomation.executeShellCommand(command)).use { it.bufferedReader().readText() }

    private companion object {
        const val HOST = "10.0.2.2"
        const val PORT = 10086
        const val PROBE = "1.1.1.1"
        const val PROBE_PORT = 18081

        /** VLESS без TLS к серверу на машине CI; UUID — заведомо ненастоящий, из примеров. */
        const val LINK = "vless://11111111-2222-3333-4444-555555555555@$HOST:$PORT?encryption=none&security=none&type=tcp#Emulator"
    }
}
