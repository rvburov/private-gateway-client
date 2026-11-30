package com.privategateway.client.ui.settings

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.privategateway.client.core.settings.BlockPin
import com.privategateway.client.core.settings.BlockPinAttempts
import com.privategateway.client.core.settings.PinCheck
import com.privategateway.client.core.settings.TunnelSettings
import com.privategateway.client.core.vpn.SystemVpn
import com.privategateway.client.core.vpn.SystemVpnSource
import com.privategateway.client.core.vpn.SystemVpnView
import com.privategateway.client.data.PhoneApp
import com.privategateway.client.data.PhoneApps
import com.privategateway.client.data.SettingsRepository
import com.privategateway.client.data.BlockedSites
import com.privategateway.client.updates.AppUpdates
import com.privategateway.client.updates.UpdatesView
import com.privategateway.client.vpn.TunnelMonitor
import dagger.hilt.android.lifecycle.HiltViewModel
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.launch
import javax.inject.Inject

/** Настройки окна «Настройки». Под защитой их применяет служба сама (переподключение без окна утечки, решение 410). */
@HiltViewModel
class SettingsViewModel @Inject constructor(
    private val settings: SettingsRepository,
    monitor: TunnelMonitor,
    private val phoneApps: PhoneApps,
    private val appUpdates: AppUpdates,
    private val blockedSites: BlockedSites = BlockedSites(),
) : ViewModel() {
    val blockedHistory = blockedSites.entries

    fun refreshBlockedHistory() = blockedSites.prune()
    /**
     * «Обновления» в «О программе»: проверка, итог, загрузка и установка. Ведет их [AppUpdates] приложения, а не модель окна:
     * закрытое окно загрузку не обрывает, а итог установки от Android приходит туда же.
     */
    val updates: StateFlow<UpdatesView> = appUpdates.state

    /** «Проверить»: одна проверка за раз; итог остается до следующей. */
    fun checkUpdates() {
        appUpdates.check()
    }

    /** «Скачать и установить» найденное обновление. */
    fun installUpdate() {
        appUpdates.install()
    }

    /** Проверенный сохраненный APK — в штатный установщик Android по явному нажатию. */
    fun installUpdateWithSystem() {
        appUpdates.installWithSystem()
    }

    /** Открыта «О программе»: проверить, если пора (как при показе окна). */
    fun aboutShown() {
        appUpdates.windowShown()
    }

    val tunnel: StateFlow<TunnelSettings> = settings.tunnel.stateIn(viewModelScope, SharingStarted.Eagerly, TunnelSettings())

    /** PIN-код снятия блока сайтов (решение 742); null — не задан. */
    val blockPin: StateFlow<BlockPin?> = settings.blockPin.stateIn(viewModelScope, SharingStarted.Eagerly, null)

    /** Попытки ввода — на всю модель: уход с экрана паузу после пяти неверных не снимает. */
    private val pinAttempts = BlockPinAttempts()

    fun setBlockPin(pin: BlockPin?) {
        viewModelScope.launch { settings.setBlockPin(pin) }
    }

    fun checkPin(pin: String): PinCheck = pinAttempts.check(pin, blockPin.value)

    /** «Постоянная VPN» и блок без VPN: под защитой — что сообщил Android, без нее — запомненное (решение 445). */
    val systemVpn: StateFlow<SystemVpnView> = monitor.status.combine(settings.systemVpn) { status, remembered -> SystemVpnView.of(status, remembered) }
        .stateIn(viewModelScope, SharingStarted.Eagerly, SystemVpnView(SystemVpn(), SystemVpnSource.Unknown))

    /**
     * Уведомления, переподключение и «Подключаться при запуске»; новая политика переподключения действует со следующей
     * неудачи, подключение при запуске — со следующего открытия окна.
     */
    val behavior: StateFlow<Behavior> = combine(settings.notifications, settings.reconnect, settings.connectOnLaunch) { notifications, reconnect, launch ->
        Behavior(notifications, reconnect, launch)
    }.stateIn(viewModelScope, SharingStarted.Eagerly, Behavior())

    private val page = MutableStateFlow<SettingsPage?>(null)

    /** Страница, которую открыть сразу (кнопка уведомления о подписке), — до [pageShown]. */
    val requestedPage: StateFlow<SettingsPage?> = page.asStateFlow()

    fun setTunnel(next: TunnelSettings) {
        viewModelScope.launch { settings.setTunnel(next) }
    }

    fun setBehavior(next: Behavior) {
        val before = behavior.value
        viewModelScope.launch {
            if (next.notifications != before.notifications) {
                settings.setNotifications(next.notifications)
            }

            if (next.reconnect != before.reconnect) {
                settings.setReconnect(next.reconnect)
            }

            if (next.connectOnLaunch != before.connectOnLaunch) {
                settings.setConnectOnLaunch(next.connectOnLaunch)
            }
        }
    }

    /** Программы телефона для «Добавить программу» («Маршрутизация»): читаются, когда открыт выбор, — не заранее. */
    suspend fun installedApps(): List<PhoneApp> = phoneApps.launchable()

    /** Первый запуск пройден; null — еще не прочитано из DataStore (приветствие не мелькает у тех, кто его прошел). */
    val onboardingDone: StateFlow<Boolean?> = settings.onboardingDone.stateIn(viewModelScope, SharingStarted.Eagerly, null)

    fun finishOnboarding() {
        viewModelScope.launch { settings.setOnboardingDone() }
    }

    fun request(next: SettingsPage) {
        page.value = next
    }

    fun pageShown() {
        page.value = null
    }
}
