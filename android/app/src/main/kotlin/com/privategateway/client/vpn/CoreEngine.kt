package com.privategateway.client.vpn

import com.privategateway.client.core.xray.XrayConfig
import com.privategateway.client.core.xray.XrayResponse
import libXray.DialerController
import libXray.LibXray
import org.json.JSONException
import org.json.JSONObject
import javax.inject.Inject

/** Ядро в процессе приложения: запуск с готовым конфигом, остановка, версия. */
interface CoreEngine : LatencyWorker {
    /**
     * Запустить ядро. [protect] выводит сокет ядра из туннеля (VpnService.protect), [dns] — сервер DNS для адреса самого
     * сервера («ip:53»). Запустилось — null, иначе текст ошибки ядра (в журнал, не пользователю).
     */
    fun start(configJson: String, protect: (Int) -> Boolean, dns: String): String?

    /** Сеть телефона сменилась: адрес сервера ядро ищет через DNS новой сети. Удалось — null, иначе текст ошибки. */
    fun changeDns(dns: String): String?

    fun stop()

    /**
     * Замер задержки (`pingBatch` libXray) — только без туннеля: сокеты замера идут напрямую, [dns] — DNS сети для адресов
     * серверов. Ответ libXray как есть (разбирает PingBatch); сбой вызова — null.
     */
    override fun ping(request: String, dns: String): String?

    /** Дескриптор отдельного процесса замера: защищает только действующая служба VPN. */
    fun protectSocket(fd: Int): Boolean = false

    fun version(): String?
}

/**
 * Xray-core через libXray (XTLS, MIT; gomobile): Invoke с JSON, apiVersion 3. Сокеты ядра защищаются от туннеля
 * контроллером — иначе соединение с сервером ушло бы в сам туннель. Один рантайм Go на процесс: других библиотек Go в
 * приложении нет.
 */
class LibXrayEngine @Inject constructor() : CoreEngine {
    /** Запуск, остановка и замер — по одному: замер ставит свой DNS и свой режим сокетов, ядро туннеля — свои. */
    private val lock = Any()

    override fun start(configJson: String, protect: (Int) -> Boolean, dns: String): String? = synchronized(lock) {
        Dialer.attach(protect)
        changeDns(dns)?.let { return it }
        val response = XrayResponse.parse(LibXray.invoke(XrayConfig.runRequest(configJson)))
        if (response.success) null else response.error ?: "runXray"
    }

    override fun changeDns(dns: String): String? = try {
        LibXray.setDNS(Dialer, dns)
        null
    } catch (e: Exception) {
        "setDNS: ${e.message}"
    }

    override fun stop(): Unit = synchronized(lock) {
        try {
            LibXray.invoke(XrayConfig.invoke("stopXray"))
        } finally {
            resetDialer()
        }
    }

    // Туннеля нет — защищать сокет не от чего: контроллер пропускает каждый (иначе замер не вышел бы в сеть). После замера
    // контроллер снова закрыт, пока служба не подключит свой.
    override fun ping(request: String, dns: String): String? = synchronized(lock) {
        // Туннель успел подняться — его контроллер не трогать: пропуск всех сокетов увел бы соединения ядра в туннель.
        if (Dialer.attached) {
            return null
        }

        try {
            Dialer.attach { true }
            if (changeDns(dns) == null) LibXray.invoke(request) else null
        } catch (_: Exception) {
            null
        } finally {
            resetDialer()
        }
    }

    private fun resetDialer() {
        try {
            LibXray.resetDNS()
        } finally {
            Dialer.detach()
        }
    }

    override fun version(): String? = try {
        JSONObject(LibXray.invoke(XrayConfig.invoke("xrayVersion"))).optJSONObject("data")?.optString("version")?.takeIf { it.isNotEmpty() }
    } catch (_: JSONException) {
        null
    }

    override fun protectSocket(fd: Int): Boolean = Dialer.protectFd(fd.toLong())

    /**
     * Контроллер сокетов — один на процесс: Xray хранит каждый зарегистрированный до конца процесса и снять его не дает.
     * Новый на каждое подключение копил бы контроллеры (и службы за ними), а каждое соединение ядра звало бы их все.
     * Меняется только служба за ним; без службы сокет не защищается — соединение не идет, мимо туннеля ничего не уходит.
     */
    private object Dialer : DialerController {
        @Volatile
        private var protect: ((Int) -> Boolean)? = null
        private var registered = false

        override fun protectFd(fd: Long): Boolean = protect?.invoke(fd.toInt()) ?: false

        @Synchronized
        fun attach(protect: (Int) -> Boolean) {
            if (!registered) {
                LibXray.registerDialerController(this)
                registered = true
            }
            this.protect = protect
        }

        fun detach() {
            protect = null
        }

        /** Служба подключила свой контроллер — ядро туннеля работает. */
        val attached: Boolean get() = protect != null
    }
}
