package com.privategateway.client.vpn

import android.app.Notification
import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.VpnService
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.os.ParcelFileDescriptor
import android.os.PowerManager
import android.os.SystemClock
import android.util.Log
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat
import androidx.core.content.ContextCompat
import com.privategateway.client.MainActivity
import com.privategateway.client.PrivateGatewayApp
import com.privategateway.client.R
import com.privategateway.client.account.AccountRepository
import com.privategateway.client.core.servers.ServerFacts
import com.privategateway.client.core.servers.TransportParameterRules
import com.privategateway.client.core.settings.TunnelSettings
import com.privategateway.client.core.text.SecretMasker
import com.privategateway.client.core.vpn.CaptivePause
import com.privategateway.client.core.vpn.CoreDnsFollower
import com.privategateway.client.core.vpn.GuardEvents
import com.privategateway.client.core.vpn.OtherVpn
import com.privategateway.client.core.vpn.SystemVpn
import com.privategateway.client.core.vpn.TunPlan
import com.privategateway.client.core.vpn.TunnelErrors
import com.privategateway.client.core.vpn.TunnelGuard
import com.privategateway.client.core.vpn.StartCheck
import com.privategateway.client.core.vpn.TunnelHealth
import com.privategateway.client.core.vpn.TunnelProbeResult
import com.privategateway.client.core.vpn.TunnelState
import com.privategateway.client.core.vpn.TunnelStatus
import com.privategateway.client.core.xray.XrayConfig
import com.privategateway.client.core.xray.SubscriptionProxy
import java.net.ServerSocket
import java.net.InetAddress
import java.util.UUID
import com.privategateway.client.data.ServerRepository
import com.privategateway.client.data.SettingsRepository
import com.privategateway.client.data.BlockedSites
import com.privategateway.client.data.BlockedAccess
import com.privategateway.client.inspect.PhoneHintSource
import dagger.hilt.android.AndroidEntryPoint
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import javax.inject.Inject

/**
 * Туннель защиты: системный VPN Android. Весь трафик телефона идет в карту TUN ([TunPlan]), ее читает ядро Xray (вход
 * tun с дескриптором карты) и отправляет через выбранный сервер; сокеты ядра выведены из туннеля (protect). Сервер —
 * только выбранный пользователем: другой сам не выбирается. Запускают окно (кнопка включения), уведомление
 * («Отключить») и система — «Постоянная VPN». Поле [tun], ядро и слежение за сетью меняются только под [lock]. Пока
 * защита включена, [TunnelGuard] пробует связь через туннель и переподключает к тому же серверу; карта туннеля все это
 * время держит трафик.
 */
@AndroidEntryPoint
class GatewayVpnService : VpnService() {
    @Inject lateinit var servers: ServerRepository

    @Inject lateinit var settings: SettingsRepository

    @Inject lateinit var engine: CoreEngine

    @Inject lateinit var monitor: TunnelMonitor

    @Inject lateinit var subscriptionNetwork: OwnVpnNetwork

    @Inject lateinit var journal: TunnelJournal

    @Inject lateinit var hints: PhoneHintSource

    @Inject lateinit var account: AccountRepository

    @Inject lateinit var blockedSites: BlockedSites

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
    private val access by lazy { BlockedAccess(blockedSites, scope) { diagnostic -> journal.recordCore(diagnostic) } }
    private var work: Job? = null
    private var tun: ParcelFileDescriptor? = null
    private var coreRunning = false
    private var dns: CoreDnsFollower? = null
    private var underlying: ConnectivityManager.NetworkCallback? = null

    private val physical = PhysicalNetworkState()
    private val online: Boolean get() = physical.path.online

    /** Номер последнего запуска: остановка по старому не гасит службу, если после него пришел новый запуск. */
    @Volatile
    private var lastStart = 0

    /** Настройки туннеля, с которыми он поднят; null — туннеля нет. */
    private val applied = MutableStateFlow<TunnelSettings?>(null)

    /** Поднятый туннель: сервер, его название для уведомления, шифруется ли трафик. */
    private class Up(val id: String, val name: String, val encrypted: Boolean)

    @Volatile
    private var up: Up? = null

    /** Возврат защиты после паузы для входа в Wi-Fi (решение 557); null — паузы нет. */
    private var resume: Job? = null

    @Volatile
    private var guardian: TunnelGuard? = null

    /** Только явная кнопка локального фильтра; не сохраняется и не включается автоматически после нового запуска. */
    private var localOnly = false
    @Volatile private var requestedFilter = false

    /** Телефон вышел из глубокого сна (Doze) — проба связи сразу, а не через минуту. */
    private val wake = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) {
            if (getSystemService(PowerManager::class.java)?.isDeviceIdleMode == false) {
                account.checkNow()
                guardian?.nudge()
            }
        }
    }

    override fun onCreate() {
        super.onCreate()
        ContextCompat.registerReceiver(this, wake, IntentFilter(PowerManager.ACTION_DEVICE_IDLE_MODE_CHANGED), ContextCompat.RECEIVER_NOT_EXPORTED)
        // Настройки сменились под защитой — переподключение без окна утечки (как ProtectionSync десктопа): после тишины,
        // чтобы несколько нажатий подряд дали одно переподключение; то, что ядра не меняет, переподключения не требует.
        scope.launch {
            settings.tunnel.combine(applied) { wanted, running -> wanted to running }.collectLatest { (wanted, running) ->
                if (running != null && running.needsReconnect(wanted)) {
                    delay(SETTINGS_QUIET_MS)
                    connect(lastStart)
                }
            }
        }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        lastStart = startId
        if (intent?.action == ACTION_DISCONNECT) {
            disconnect(startId)
            return START_NOT_STICKY
        }

        if (intent?.action == ACTION_PAUSE) {
            pause()
            return START_NOT_STICKY
        }

        val filter = when (intent?.action) {
            ACTION_FILTER -> true
            ACTION_CONNECT, ACTION_CONNECT_AUTOMATIC -> false
            else -> localOnly
        }
        requestedFilter = filter

        // Только явные команды пользователя снимают ожидание после нового входа. Always-on и перезапуск ОС — нет.
        connect(startId, manual = intent?.action == ACTION_CONNECT || intent?.action == ACTION_FILTER, filter = filter)
        return if (filter) START_NOT_STICKY else START_STICKY
    }

    override fun onRevoke() {
        // Разрешение отозвано: VPN другой программы занял место или пользователь отключил нас в настройках Android.
        journal.warning("vpn revoked by Android")
        subscriptionNetwork.clear()
        revoked(lastStart)
    }

    override fun onDestroy() {
        subscriptionNetwork.clear()
        work?.cancel()
        stopGuard()
        unregisterReceiver(wake)
        // Отмена во время проверки может освободить замок уже после onDestroy. Ставим очистку
        // в очередь сразу, до отмены scope и до прихода следующего экземпляра службы.
        scope.launch(start = CoroutineStart.UNDISPATCHED) {
            withContext(NonCancellable) { lock.withLock { stopCore() } }
        }

        if (monitor.status.value.state != TunnelState.Error) {
            monitor.set(TunnelStatus())
        }

        scope.cancel()
        super.onDestroy()
    }

    private fun connect(startId: Int, manual: Boolean = false, filter: Boolean = requestedFilter) {
        foreground(notification(getString(R.string.status_connecting_title), null))
        resume?.cancel()
        resume = null
        work?.cancel()
        stopGuard()
        work = scope.launch {
            try {
                connectAndWatch(startId, manual, filter)
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                lock.withLock {
                    currentCoroutineContext().ensureActive()
                    journal.error("tunnel failed  " + e.javaClass.simpleName)
                    fail(TunnelErrors.CORE_FAILED, startId)
                }
            }
        }
    }

    private suspend fun connectAndWatch(startId: Int, manual: Boolean, filter: Boolean) {
        val health = TunnelHealth()
        val connectedId = lock.withLock {
            currentCoroutineContext().ensureActive()
            localOnly = filter
            // Без действующего входа в аккаунт сайта защита не поднимается ни одним путем: окно, плитка, уведомление,
            // «Постоянная VPN» и перезапуск системой приходят сюда (решение 619). Вход проверяется и в конце: выход или
            // отзыв, пришедший во время подключения, туннель не оставляет (решение 646).
            val signedIn = account.allowed()
            if (signedIn && !filter && !permitConnection(manual)) {
                stopCore()
                monitor.set(TunnelStatus())
                ServiceCompat.stopForeground(this@GatewayVpnService, ServiceCompat.STOP_FOREGROUND_REMOVE)
                stopSelfResult(startId)
                return@withLock null
            }
            if (signedIn && filter) settings.requireManualConnection()
            val error = if (!signedIn) refused() else attempt(0) ?: verify(health) ?: signedOutMeanwhile()
            currentCoroutineContext().ensureActive()
            if (error != null) {
                fail(error, startId)
                null
            } else {
                showProtected()
                up?.id?.takeUnless { filter }
            }
        }

        if (connectedId != null) runGuard(health, connectedId)
    }

    private suspend fun permitConnection(manual: Boolean): Boolean = try {
        settings.permitConnection(manual).also { if (!it) journal.info("connect waits for manual action after sign-in") }
    } catch (e: Exception) {
        if (e is CancellationException) throw e
        journal.warning("connect authorization storage failed " + e.javaClass.simpleName)
        false
    }

    /**
     * Подключение без входа в аккаунт: ядро не запускается, «Ошибка» с кодом «Нет доступа». Срок мог пройти при открытом
     * окне — проверка входа сразу, чтобы окно перешло на экран входа, а не ждало расписания.
     */
    private fun refused(): String {
        journal.error("connect refused  no account access")
        account.checkNow()
        return TunnelErrors.NO_ACCESS
    }

    /**
     * Туннель поднят, а вход за это время стерт: выход или отзыв пришел, пока монитор еще показывал «Выключено», и команда
     * выключить защиту не ушла. Вход стирается раньше, чем репозиторий смотрит на монитор, поэтому здесь он уже виден.
     */
    private suspend fun signedOutMeanwhile(): String? {
        if (account.allowed() && (localOnly || permitConnection(manual = false))) {
            return null
        }

        journal.error("connect refused  sign-in removed while connecting")
        return TunnelErrors.NO_ACCESS
    }

    /** Подключение (0) или попытка переподключения [number] под замком: удалось — null, иначе код ошибки. */
    private suspend fun attempt(number: Int, serverId: String? = null): String? = try {
        start(number, serverId)
    } catch (e: CancellationException) {
        throw e
    } catch (e: Exception) {
        // Неизвестный контекст исключения может содержать произвольный секрет из extra: остается только тип сбоя.
        Log.w(TAG, "connect: " + e.javaClass.simpleName)
        // В журнал «Проверки» — только вид сбоя: в тексте исключения бывает адрес сервера.
        journal.error("connect failed  " + e.javaClass.simpleName)
        TunnelErrors.CORE_FAILED
    }

    /**
     * Профиль должен ответить через туннель до «Защищено» (решение 556, `StartCheck`): иначе неверный ключ или неработающий
     * сервер подписки выглядели бы защитой, а потом бесконечным «Переподключением», пока «Блокировать подключения без VPN»
     * держит интернет закрытым. Не ответил — код «Сервер не отвечает»: «Ошибка» и уведомление с «Повторить» и «Выбрать сервер».
     * Пробы — до конца «Таймаута подключения», каждая — строкой в журнал «Проверки» (номер, вид отказа, мс).
     */
    private suspend fun verify(health: TunnelHealth): String? {
        if (localOnly) return null
        val timeout = settings.tunnel.first().connection.probeTimeoutMs
        journal.info("start check  network=vpn")
        val answered = StartCheck.answers(
            budgetMs = timeout,
            probeTimeoutMs = timeout,
            clock = SystemClock::elapsedRealtime,
            report = { probe -> if (probe.answered) journal.info(probe.line()) else journal.warning(probe.line()) },
        ) { probeTunnel(health, timeout, physical.path.also { followNetwork(it) }) }
        if (answered) {
            return null
        }

        journal.error("no answer through the tunnel before protected")
        if (!online) return TunnelErrors.NETWORK_UNAVAILABLE
        noteServerTcp(up?.id)
        return TunnelErrors.SERVER_NOT_RESPONDING
    }

    private suspend fun probeTunnel(health: TunnelHealth, timeout: Long, path: PhysicalNetworkState.Path): TunnelProbeResult {
        val tunnel = applied.value ?: return TunnelProbeResult("VpnNotReady")
        if (!physical.valid(path)) return TunnelProbeResult("NetworkChanged")
        return health.probe(tunnel.routing, timeout, tunnel.recognizesDomains) { target ->
            val result = subscriptionNetwork.probe(target, timeout.toInt())
            if (physical.valid(path)) result else TunnelProbeResult("NetworkChanged")
        }
    }

    /**
     * После отказа туннеля — пускает ли эта сеть к серверу по TCP мимо туннеля ([ServerTcp]): в журнал «Проверки» и отчет.
     * Отличает «мобильная сеть или провайдер не пускают к серверу» от «сервер отвечает, но профиль не принят» (отчет Android
     * 2026-11-05: сотовая сеть, PGC-NET-001 без причины), как служба десктопа (Gateway.Delay).
     */
    private suspend fun noteServerTcp(id: String?) {
        if (id == null) return
        try {
            val server = servers.load(id) ?: return
            journal.warning(withContext(Dispatchers.IO) { ServerTcp.verdict(this@GatewayVpnService, server) })
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            journal.warning("server tcp unavailable  " + e.javaClass.simpleName)
        }
    }

    /** Под замком: защита не включилась или переподключение сдалось — «Ошибка» с кодом, ядра и карты нет. */
    private fun fail(error: String, startId: Int) {
        journal.error("stopped  error=$error")
        stopCore()
        up = null
        monitor.set(TunnelStatus(state = TunnelState.Error, error = error, offline = !online))
        // Уведомление со сбоем дает ProtectionNotifier по смене состояния: запуск «Постоянной VPN» не виден в окне.
        ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
        stopSelfResult(startId)
    }

    /** «Защищено» (доска 26): «IP скрыт · сервер», шифруется ли трафик, «в сети» с таймером, «Отключить» и «Сменить сервер». */
    private fun showProtected() {
        val current = up ?: return
        val alwaysOn = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) isAlwaysOn else null
        val lockdown = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) isLockdownEnabled else null
        val since = SystemClock.elapsedRealtime()
        journal.info("tunnel up  lockdown=" + (lockdown?.toString() ?: "unknown"))
        monitor.set(TunnelStatus(state = TunnelState.Connected, serverId = current.id.takeUnless { localOnly }, since = since, alwaysOn = alwaysOn, lockdown = lockdown, offline = !online, localOnly = localOnly))
        // Без туннеля Android этих флагов не сообщает — окно покажет их «по последнему подключению» (решение 445).
        scope.launch { settings.setSystemVpn(SystemVpn(alwaysOn, lockdown)) }
        foreground(
            notification(
                if (localOnly) getString(R.string.block_local_title) else getString(R.string.status_connected_title) + " · " + current.name,
                if (localOnly) getString(R.string.block_local_active) else getString(if (current.encrypted) R.string.status_connected_sub else R.string.status_connected_subPlain),
                onlineSince = System.currentTimeMillis() - (SystemClock.elapsedRealtime() - since),
            ),
        )
    }

    /**
     * Наблюдение за связью (TunnelGuard): проба через туннель, переподключение к тому же серверу с паузами по политике
     * «Переподключение», при отказе — «Ошибка» с кодом. Сеть сменилась ([watchNetwork]) или телефон проснулся — сразу.
     * Ответа сервера проба ждет «Таймаут подключения» («Подключение и ядро»): новый срок — со следующей пробы.
     */
    private suspend fun runGuard(health: TunnelHealth, serverId: String) {
        val guardian = TunnelGuard(
            clock = SystemClock::elapsedRealtime,
            policy = { settings.reconnect.first() },
            probe = {
                val timeout = settings.tunnel.first().connection.probeTimeoutMs
                val path = lock.withLock { physical.path.also { followNetwork(it) } }
                val result = probeTunnel(health, timeout, path)
                if (!result.answered) journal.warning("guard probe failed  " + result.failure)
                result.answered
            },
            // Переподключение — тоже подключение: без входа туннель не поднимается, страж сдается с «Нет доступа».
            restart = { number -> lock.withLock { signedOutMeanwhile() ?: attempt(number, serverId) } },
            online = { online },
            events = object : GuardEvents {
                override suspend fun reconnecting(attempt: Int) {
                    journal.warning("no answer through the tunnel  reconnecting attempt=$attempt")
                    monitor.update { it.copy(state = TunnelState.Reconnecting, since = null, attempt = attempt) }
                    foreground(notification(getString(R.string.status_reconnecting_title), up?.name))
                    // Первый обрыв — проба сервера мимо туннеля в журнал, не задерживая переподключение.
                    if (attempt == 1 && online) {
                        val id = up?.id
                        scope.launch { noteServerTcp(id) }
                    }
                }

                override suspend fun protectedAgain() {
                    lock.withLock {
                        currentCoroutineContext().ensureActive()
                        val refused = signedOutMeanwhile()
                        if (refused != null) {
                            fail(refused, lastStart)
                            throw CancellationException("Account access revoked")
                        }
                        showProtected()
                    }
                }

                override suspend fun gaveUp(error: String) {
                    Log.w(TAG, "reconnect: $error")
                    lock.withLock {
                        currentCoroutineContext().ensureActive()
                        fail(error, lastStart)
                    }
                }
            },
        )
        // Наблюдение принадлежит той же команде, что и запуск. Отмена не оставляет отдельную задачу.
        lock.withLock {
            currentCoroutineContext().ensureActive()
            this.guardian = guardian
        }
        guardian.run()
    }

    private fun stopGuard() {
        guardian = null
    }

    /** Поднять туннель и ядро; [attempt] — номер попытки переподключения (0 — подключение). Удалось — null, иначе код ошибки. */
    private suspend fun start(attempt: Int, serverId: String?): String? {
        if (attempt == 0) {
            journal.info("connect  mode=vpn")
        } else {
            journal.info("reconnect  attempt=$attempt")
        }

        val id = if (localOnly) "local-site-filter" else serverId ?: settings.selectedServerId.first() ?: return TunnelErrors.NO_SERVER
        if (attempt == 0) {
            monitor.set(TunnelStatus(state = TunnelState.Connecting, serverId = id))
        }

        val server = if (localOnly) LOCAL_CONFIG_ANCHOR else servers.load(id) ?: return TunnelErrors.NO_SERVER
        // Название для уведомления — свое, если есть. Читается до карты и ядра: после них точек ожидания нет — отмена не
        // оставит туннель без хозяина.
        val name = servers.servers.first().firstOrNull { it.id == id }?.displayName ?: server.name
        val tunnel = settings.tunnel.first()
        if (localOnly && !tunnel.routing.blockOthers && tunnel.routing.rules.none { it.action == com.privategateway.client.core.settings.RuleAction.Block }) return TunnelErrors.UNSUPPORTED
        val core = tunnel.core()
        val plan = tunnel.plan()

        // DNS сети — до туннеля: потом сеть по умолчанию — уже он сам. Дальше DNS ведет слежение за сетью.
        val network = ServerTcp.underlying(this)
        val initialDns = network?.let { getSystemService(ConnectivityManager::class.java)?.getLinkProperties(it) }
            ?.dnsServers?.mapNotNull { it.hostAddress }.orEmpty()
        val follower = CoreDnsFollower(initialDns)
        val builder = Builder()
            .setSession(getString(R.string.app_title))
            .setMtu(plan.mtu)
            .setConfigureIntent(openApp())
        plan.addresses.forEach { builder.addAddress(it.address, it.length) }
        plan.routes.forEach { builder.addRoute(it.address, it.length) }
        plan.dnsServers.forEach { builder.addDnsServer(it) }
        // Раздельный режим («Маршрутизация»): программы мимо VPN Android в карту не пускает — их трафик идет к провайдеру
        // напрямую. Само приложение — всегда в туннеле: через него идут проба связи и подписки. Удаленная с телефона
        // программа пропускается: иначе отказ Android сорвал бы все подключение.
        plan.disallowedApps.filter { !localOnly && it != packageName }.forEach { app ->
            try {
                builder.addDisallowedApplication(app)
            } catch (_: PackageManager.NameNotFoundException) {
                journal.warning("bypass app is not installed")
            }
        }

        // Строгие маршруты выключены — программа может сама уйти мимо карты, привязавшись к Wi-Fi или мобильной сети.
        if (plan.allowBypass && !localOnly) {
            builder.allowBypass()
        }

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            // Платная ли сеть — как у сети под туннелем, а не «всегда платная», как считает Android для VPN по умолчанию.
            builder.setMetered(false)
        }

        // Переподключение без окна утечки: новая карта поднимается, пока прежняя еще держит трафик (Android меняет одну на
        // другую сам), и только потом останавливается прежнее ядро. Пока новое не запущено, пакеты ждут в карте, а не
        // уходят мимо туннеля.
        val networksBefore = subscriptionNetwork.beforeEstablish()
        val descriptor = establish(builder) ?: return TunnelErrors.OTHER_VPN
        stopCore()
        tun = descriptor

        // Порт резервируется только для выбора; endpoint публикуется после успешного bind самим ядром. Если порт успела
        // занять другая программа, runXray откажет, и запросы с секретами туда не отправятся.
        val proxy = SubscriptionProxy(ServerSocket(0, 1, InetAddress.getLoopbackAddress()).use { it.localPort }, UUID.randomUUID().toString(), UUID.randomUUID().toString())
        val config = XrayConfig.build(server, core, descriptor.fd, proxy, localOnly = localOnly)
        val raw = config.json ?: return TunnelErrors.UNSUPPORTED
        val json = access.configure(raw, tunnel.routing.blockOthers || tunnel.routing.rules.any { it.action == com.privategateway.client.core.settings.RuleAction.Block })
        // Ядро считается запущенным и при отказе: остановка снимет то, что успело запуститься (DNS, контроллер сокетов).
        coreRunning = true
        val failure = engine.start(json, { socket -> protect(socket) }, follower.endpoint)
        if (failure != null) {
            // Текст ядра — в журнал Android через SecretMasker: ссылок, UUID и ключей в журнале нет.
            Log.w(TAG, "core: " + SecretMasker.mask(failure, TransportParameterRules.sensitiveExtraValues(server)))
            // Текст ядра бывает с адресом сервера — в журнал «Проверки» он не идет.
            journal.error("core did not start")
            return TunnelErrors.CORE_FAILED
        }

        dns = follower
        applied.value = tunnel
        physical.seed(network?.networkHandle, initialDns)
        watchNetwork()
        // «Только через VPN» не получает этот вход: здесь выход прямой, хотя Android показывает свою карту VPN.
        if (!localOnly) subscriptionNetwork.established(networksBefore, plan, proxy, SubscriptionProxy.hasPrivateDns(server.protocol, core), tunnel.routing, tunnel.recognizesDomains)
        up = Up(id, name, ServerFacts.isEncrypted(server.protocol, server.security.kind))
        return null
    }

    /** Карта туннеля; null — Android не дал: нет разрешения (VPN другой программы занял место) или отказ системы. */
    private fun establish(builder: Builder): ParcelFileDescriptor? = try {
        builder.establish()
    } catch (e: IllegalStateException) {
        Log.w(TAG, "establish: " + e.javaClass.simpleName)
        journal.error("establish refused  " + e.javaClass.simpleName)
        null
    } catch (e: SecurityException) {
        Log.w(TAG, "establish: " + e.javaClass.simpleName)
        journal.error("establish refused  " + e.javaClass.simpleName)
        null
    }

    private fun disconnect(startId: Int) {
        resume?.cancel()
        resume = null
        work?.cancel()
        stopGuard()
        work = scope.launch {
            lock.withLock {
                monitor.update { it.copy(state = TunnelState.Stopping) }
                stopCore()
                up = null
                journal.info("tunnel down")
                monitor.set(TunnelStatus())
                ServiceCompat.stopForeground(this@GatewayVpnService, ServiceCompat.STOP_FOREGROUND_REMOVE)
                stopSelfResult(startId)
            }
        }
    }

    /**
     * Android отозвал VPN: туннель и ядро снимаются сразу, потом [OtherVpn] ждет VPN другого приложения. Он поднялся —
     * «Ошибка» PGC-NET-010: свое важное уведомление и страница «Работает другой VPN» в окне (DECISIONS.md, п. 4); нет —
     * пользователь выключил наш в настройках Android, это «Выключено».
     */
    private fun revoked(startId: Int) {
        resume?.cancel()
        resume = null
        work?.cancel()
        stopGuard()
        work = scope.launch {
            lock.withLock {
                monitor.update { it.copy(state = TunnelState.Stopping) }
                stopCore()
                up = null
            }

            val other = OtherVpn.tookOver { hints.read(tunnelUp = false).otherVpn }
            lock.withLock {
                if (other) {
                    journal.warning("another vpn took over")
                    fail(TunnelErrors.OTHER_VPN, startId)
                } else {
                    journal.info("tunnel down")
                    monitor.set(TunnelStatus())
                    ServiceCompat.stopForeground(this@GatewayVpnService, ServiceCompat.STOP_FOREGROUND_REMOVE)
                    stopSelfResult(startId)
                }
            }
        }
    }

    /**
     * Пауза для входа в Wi-Fi отеля или кафе (решение 557, доска 17): туннель и ядро опускаются, чтобы открылась страница
     * входа в сеть; через [CaptivePause.DURATION_MS] защита возвращается сама, раньше — «Вернуть защиту» (подключение). Служба
     * остается на переднем плане с отсчетом в уведомлении. При системной «Блокировать подключения без VPN» паузу окно не
     * предлагает: Android держит сеть закрытой и без туннеля.
     */
    private fun pause() {
        resume?.cancel()
        work?.cancel()
        stopGuard()
        val until = System.currentTimeMillis() + CaptivePause.DURATION_MS
        work = scope.launch {
            lock.withLock {
                val server = up?.id ?: monitor.status.value.serverId
                stopCore()
                up = null
                journal.info("paused for wi-fi sign-in")
                monitor.set(TunnelStatus(serverId = server, pausedUntil = until))
                foreground(paused(until))
            }
        }
        resume = scope.launch {
            delay(CaptivePause.DURATION_MS)
            journal.info("pause ended")
            connect(lastStart)
        }
    }

    /** Уведомление паузы: «Защита на паузе», «Интернет без VPN для входа в Wi-Fi», обратный отсчет и «Вернуть защиту». */
    private fun paused(until: Long): Notification = NotificationCompat.Builder(this, PrivateGatewayApp.CHANNEL_TUNNEL)
        .setSmallIcon(R.drawable.pg_notification)
        .setContentTitle(getString(R.string.status_paused_title))
        .setContentText(getString(R.string.pause_banner))
        .setContentIntent(openApp())
        .setOngoing(true)
        .setOnlyAlertOnce(true)
        .setCategory(NotificationCompat.CATEGORY_SERVICE)
        .setWhen(until)
        .setShowWhen(true)
        .setUsesChronometer(true)
        .setChronometerCountDown(true)
        .addAction(0, getString(R.string.power_action_resume), connectIntent(this))
        .addAction(0, getString(R.string.android_notify_disconnect), disconnectIntent(this))
        .build()

    /** Ядро — до карты: ядро читает свою копию дескриптора, а карту закрывает только приложение. */
    private fun stopCore() {
        subscriptionNetwork.clear()
        physical.observe(null)
        underlying?.let { callback -> runCatching { getSystemService(ConnectivityManager::class.java)?.unregisterNetworkCallback(callback) } }
        underlying = null
        applied.value = null
        dns = null
        if (coreRunning) {
            coreRunning = false
            cleanup("core") { engine.stop() }
        }
        cleanup("access") { access.close() }
        cleanup("tun") { tun?.close() }
        tun = null
    }

    private inline fun cleanup(part: String, release: () -> Unit) {
        try {
            release()
        } catch (e: Exception) {
            journal.warning("stop $part failed  " + e.javaClass.simpleName)
        }
    }

    /**
     * Следить за сетью под туннелем: лучшая сеть с интернетом, кроме VPN, — та, по которой уходит трафик ядра. Сменилась
     * (Wi-Fi ↔ мобильная) или сменила DNS — ядру DNS новой сети. Сеть под туннелем Android выбирает сам (сеть по умолчанию).
     */
    private fun watchNetwork() {
        val connectivity = getSystemService(ConnectivityManager::class.java) ?: return
        val request = NetworkRequest.Builder()
            .addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
            .addCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
            .build()
        val callback = object : ConnectivityManager.NetworkCallback() {
            private var switched = false

            override fun onAvailable(network: Network) {
                switched = physical.available(this, network.networkHandle)
            }

            override fun onLinkPropertiesChanged(network: Network, linkProperties: LinkProperties) {
                val previous = physical.path
                val path = physical.properties(this, network.networkHandle, linkProperties.dnsServers.mapNotNull { it.hostAddress }) ?: return
                val changed = switched
                switched = false
                val restored = !previous.online
                if (restored) {
                    journal.info("network back")
                    monitor.update { it.copy(offline = false) }
                }
                if (changed) {
                    journal.info("network changed")
                    account.checkNow()
                }
                val check = changed || restored || previous.dns != null && path !== previous
                val owner = this
                scope.launch {
                    // Проба не должна обгонять обновление DNS. Поздний повтор работает только со своей картой.
                    for (pause in listOf(0L, 1_000L, 3_000L)) {
                        if (pause > 0) delay(pause)
                        val applied = lock.withLock {
                            if (underlying !== owner || !physical.valid(path)) return@launch
                            followNetwork(path)
                        }
                        if (applied) {
                            if (check) guardian?.nudge()
                            return@launch
                        }
                    }
                    guardian?.nudge()
                }
            }

            override fun onLost(network: Network) {
                if (physical.lost(this, network.networkHandle)) {
                    journal.info("network lost")
                    monitor.update { it.copy(offline = true) }
                    guardian?.nudge()
                }
            }
        }

        physical.observe(callback)
        underlying = callback
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                connectivity.registerBestMatchingNetworkCallback(request, callback, Handler(Looper.getMainLooper()))
            } else {
                // До Android 12 лучшую подходящую сеть дает запрос сети: ее же Android делает сетью по умолчанию.
                connectivity.requestNetwork(request, callback)
            }
        } catch (e: RuntimeException) {
            underlying = null
            physical.observe(null)
            Log.w(TAG, "network callback: " + e.javaClass.simpleName)
            journal.warning("network callback refused  " + e.javaClass.simpleName)
        }
    }

    /** Под замком. Во время начальной проверки он уже занят, поэтому обновляем DNS и перед каждой пробой. */
    private fun followNetwork(path: PhysicalNetworkState.Path): Boolean {
        val follower = dns ?: return true
        val servers = path.dns ?: return true
        if (!physical.valid(path)) return false
        return follower.update(servers) { endpoint ->
            val changed = engine.changeDns(endpoint) == null
            if (!changed) journal.warning("core dns change failed")
            changed
        }
    }

    private fun foreground(notification: Notification) {
        val type = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE else 0
        ServiceCompat.startForeground(this, NOTIFICATION_ID, notification, type)
    }

    /**
     * Постоянное уведомление туннеля; [onlineSince] — когда защита включилась (время эпохи): «в сети» с таймером. На экране
     * блокировки — только состояние: в тексте название сервера, а какими серверами пользуется человек, видеть не нужно
     * никому, кто взял телефон (модель угроз), — как у остальных уведомлений.
     */
    private fun notification(title: String, text: String?, onlineSince: Long? = null): Notification {
        val lockScreen = NotificationCompat.Builder(this, PrivateGatewayApp.CHANNEL_TUNNEL)
            .setSmallIcon(R.drawable.pg_notification)
            .setContentTitle(if (onlineSince != null) getString(R.string.status_connected_title) else title)
            .build()
        val builder = NotificationCompat.Builder(this, PrivateGatewayApp.CHANNEL_TUNNEL)
            .setSmallIcon(R.drawable.pg_notification)
            .setContentTitle(title)
            .setContentText(text)
            .setContentIntent(openApp())
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setCategory(NotificationCompat.CATEGORY_SERVICE)
            .setVisibility(NotificationCompat.VISIBILITY_PRIVATE)
            .setPublicVersion(lockScreen)
        if (localOnly) {
            // Остановка фильтра с PIN подтверждается в окне; уведомление не обходит эту проверку.
            builder.addAction(0, getString(R.string.block_local_title), openApp())
        } else {
            builder.addAction(0, getString(R.string.android_notify_disconnect), disconnectIntent(this))
        }
        if (onlineSince != null) {
            builder.setSubText(getString(R.string.status_online))
                .setWhen(onlineSince)
                .setShowWhen(true)
                .setUsesChronometer(true)
                .addAction(0, getString(R.string.notify_action_changeServer), openApp(MainActivity.TAB_SERVERS))
        }

        return builder.build()
    }

    /** Открыть окно; [tab] — сразу на разделе (MainActivity.TAB_*). У каждого раздела свой PendingIntent. */
    private fun openApp(tab: String? = null): PendingIntent = PendingIntent.getActivity(
        this,
        if (tab == null) 0 else 1,
        Intent(this, MainActivity::class.java)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
            .apply { tab?.let { putExtra(MainActivity.EXTRA_TAB, it) } },
        PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
    )

    companion object {
        // Xray и привязка к VPN общие на процесс. Новый экземпляр ждет завершения предыдущего.
        private val lock = Mutex()
        private const val TAG = "PrivateGateway"
        private const val NOTIFICATION_ID = 1
        private const val SETTINGS_QUIET_MS = 700L
        const val ACTION_CONNECT = "com.privategateway.client.CONNECT"
        private const val ACTION_CONNECT_AUTOMATIC = "com.privategateway.client.CONNECT_AUTOMATIC"
        const val ACTION_DISCONNECT = "com.privategateway.client.DISCONNECT"
        const val ACTION_PAUSE = "com.privategateway.client.PAUSE"
        const val ACTION_FILTER = "com.privategateway.client.LOCAL_FILTER"

        // Только опора общего построителя DNS; при localOnly этот протокол и реквизиты не входят в конфигурацию выхода.
        private val LOCAL_CONFIG_ANCHOR = com.privategateway.client.core.servers.ServerDefinition(
            "local-site-filter", "", com.privategateway.client.core.servers.ProxyProtocol.Vless, "127.0.0.1", 1,
            com.privategateway.client.core.servers.TransportOptions.Tcp, com.privategateway.client.core.servers.SecurityOptions.None,
            com.privategateway.client.core.servers.ProtocolOptions.Empty, com.privategateway.client.core.servers.ServerCredentials(),
        )

        fun filter(context: Context) {
            ContextCompat.startForegroundService(context, Intent(context, GatewayVpnService::class.java).setAction(ACTION_FILTER))
        }

        /** Подключить: разрешение на VPN (VpnService.prepare) окно уже получило. */
        fun connect(context: Context) {
            ContextCompat.startForegroundService(context, Intent(context, GatewayVpnService::class.java).setAction(ACTION_CONNECT))
        }

        fun connectAutomatically(context: Context) {
            ContextCompat.startForegroundService(context, Intent(context, GatewayVpnService::class.java).setAction(ACTION_CONNECT_AUTOMATIC))
        }

        /** Пауза для входа в Wi-Fi (решение 557): служба уже на переднем плане — защита включена. */
        fun pause(context: Context) {
            context.startService(Intent(context, GatewayVpnService::class.java).setAction(ACTION_PAUSE))
        }

        private fun connectIntent(context: Context): PendingIntent = PendingIntent.getForegroundService(
            context,
            2,
            Intent(context, GatewayVpnService::class.java).setAction(ACTION_CONNECT),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )

        fun disconnect(context: Context) {
            context.startService(Intent(context, GatewayVpnService::class.java).setAction(ACTION_DISCONNECT))
        }

        private fun disconnectIntent(context: Context): PendingIntent = PendingIntent.getService(
            context,
            1,
            Intent(context, GatewayVpnService::class.java).setAction(ACTION_DISCONNECT),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
    }
}
