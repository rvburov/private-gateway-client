package com.privategateway.client.vpn

/**
 * Сеть под VPN. Android может прислать потерю старой сети после выбора новой, а после снятия
 * наблюдения в очереди остаются события. Проверка связи действительна только в своей сети.
 */
internal class PhysicalNetworkState {
    class Path(val handle: Long? = null, val dns: List<String>? = null, val online: Boolean = true)

    @Volatile
    var path = Path()
        private set

    private var observer: Any? = null
    private var available: Long? = null

    /** Первая выдача тех же свойств после establish не отменяет начатую проверку. */
    @Synchronized
    fun seed(handle: Long?, dns: List<String>) {
        path = Path(handle, dns.toList())
    }

    @Synchronized
    fun observe(owner: Any?) {
        observer = owner
        available = null
    }

    @Synchronized
    fun available(owner: Any, handle: Long): Boolean {
        if (owner !== observer) return false
        // Первая выдача лучшей сети уточняет предварительный выбор из allNetworks.
        // Повтор этой синхронизации при каждом запуске не отменяет паузу переподключения.
        val changed = available != null && available != handle
        available = handle
        if (handle != path.handle) path = Path(handle, online = path.online)
        return changed
    }

    /** null — устаревшее событие. Не меняем поколение для повтора тех же свойств. */
    @Synchronized
    fun properties(owner: Any, handle: Long, dns: List<String>): Path? {
        if (owner !== observer || available != handle) return null
        if (path.handle != handle || path.dns != dns || !path.online) path = Path(handle, dns.toList())
        return path
    }

    @Synchronized
    fun lost(owner: Any, handle: Long): Boolean {
        if (owner !== observer || available != handle) return false
        available = null
        path = Path(online = false)
        return true
    }

    fun valid(start: Path): Boolean = start.online && path === start
}
