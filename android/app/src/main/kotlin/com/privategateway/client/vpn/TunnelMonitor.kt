package com.privategateway.client.vpn

import com.privategateway.client.core.vpn.TunnelStatus
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import javax.inject.Inject
import javax.inject.Singleton

/**
 * Общий для службы и окна (один процесс) поток состояния туннеля и того, закрыта ли сеть приложению самим Android
 * ([blocked], пишет `NetworkAccess`).
 */
@Singleton
class TunnelMonitor @Inject constructor() {
    private val current = MutableStateFlow(TunnelStatus())
    private val closed = MutableStateFlow(false)
    private data class Baseline(val status: TunnelStatus, val at: Long)
    @Volatile private var baseline: Baseline? = null
    internal var clock: () -> Long = System::currentTimeMillis

    val status: StateFlow<TunnelStatus> = current.asStateFlow()

    /** Android закрыл сеть приложению: «Блокировать подключения без VPN», а туннеля нет (Android 10+). */
    val blocked: StateFlow<Boolean> = closed.asStateFlow()

    /**
     * Пока шла проба, могли успеть пройти и запуск, и возврат в то же состояние (например, Ошибка → Ошибка).
     * Каждая такая граница получает свой объект даже при совпадении времени вплоть до миллисекунды.
     */
    internal fun trackSession(): () -> Boolean {
        val started = baseline
        return { baseline === started }
    }

    fun setBlocked(value: Boolean) {
        closed.value = value
    }

    fun set(status: TunnelStatus) {
        current.update { before -> recordState(before, status) }
    }

    fun update(change: (TunnelStatus) -> TunnelStatus) = current.update { before -> recordState(before, change(before)) }

    /**
     * Реальное время перехода для истории отчета. since остается elapsedRealtime и с журналом не сравнивается.
     * Если окно уже показывает другое состояние или граница неизвестна, историю не делим предположением.
     */
    fun stateStartedAt(expected: TunnelStatus): Long? {
        val saved = baseline ?: return null
        return saved.at.takeIf { sameState(saved.status, expected) && sameState(saved.status, current.value) }
    }

    private fun recordState(before: TunnelStatus, after: TunnelStatus): TunnelStatus {
        if (!sameState(before, after)) baseline = Baseline(after, clock())
        return after
    }

    private fun sameState(a: TunnelStatus, b: TunnelStatus): Boolean =
        a.state == b.state && a.serverId == b.serverId && a.since == b.since && a.error == b.error &&
            a.pausedUntil == b.pausedUntil && a.offline == b.offline && a.localOnly == b.localOnly
}
