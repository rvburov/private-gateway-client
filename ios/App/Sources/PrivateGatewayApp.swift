import PrivateGatewayCore
import PrivateGatewayTheme
import SwiftUI
import UIKit
import UserNotifications

/// Приложение iOS (этап 10): окно — главная по доске 25; туннель — расширение PacketTunnel (NEPacketTunnelProvider), им
/// управляет профиль VPN в настройках iOS (`TunnelController`).
@main
struct PrivateGatewayApp: App {
    @StateObject private var model = AppModel()

    init() {
        // До конца запуска: нажатие на уведомление, которое запустило приложение, приходит сразу.
        UNUserNotificationCenter.current().delegate = AppNotifications.shared
    }

    var body: some Scene {
        WindowGroup {
            RootView(model: model)
                .dynamicTypeSize(...PgTextStyle.largestSize)
        }
        .backgroundTask(.appRefresh(BackgroundRefresh.task)) {
            await BackgroundRefresh.run()
        }
    }
}

/// Окно — как `AppScreen` Android: разделы островка (главная, серверы, проверка, настройки), карточка сервера нижним листом поверх
/// списка, «Добавить» поверх всего. Вернулись в приложение — серверы, настройки и состояние перечитываются: их мог поменять «Пункт управления» или
/// расширение туннеля.
struct RootView: View {
    @ObservedObject var model: AppModel
    /// Вход в аккаунт сайта (решение 621): без него — только экран входа.
    @StateObject private var account: AccountModel
    /// PIN-код блока сайтов (решение 742): «Маршрутизация» и восстановление копии.
    @StateObject private var blockPin: BlockPinModel
    @StateObject private var importing: ImportModel
    @StateObject private var inspector = InspectorModel()
    /// Скорость туннеля для главной — по счетчикам интерфейса туннеля, пока главная на экране под защитой.
    @StateObject private var speed = SpeedMeter()
    /// Пинг главной — через активное открытое соединение, отдельно от ручного списка.
    @StateObject private var activeLatency = ActiveLatencyMeter()
    /// Слои окна: диалог подтверждения, меню у кнопки и подсказка сверху — их зовут блоки любого экрана.
    @StateObject private var layers = PgLayers()
    @State private var tab = AppTab.home
    @State private var adding = false
    /// Карточка сервера (доска 11) — нижний лист поверх списка серверов: какой сервер и открыт ли лист. Сервер остается, пока
    /// лист уезжает вниз, — лист не пустеет на ходу.
    @State private var card: String?
    @State private var cardOpen = false
    @State private var query = ServerListQuery()
    /// Открытая страница «Настроек».
    @State private var settingsPage = SettingsPage.main
    /// «Проверка»: прокси системы, задержка, идет ли проверка; открытая страница и прокрутка к «Задержке» с плитки «Пинг».
    @StateObject private var check = CheckModel()
    @State private var checkPage = CheckPage.main
    @State private var focusDelay = false
    @State private var powerPin: PinStep?
    @Environment(\.scenePhase) private var phase

    /// Первое «Защищено» — вопрос об уведомлениях с пояснением (DECISIONS.md, п. 7), а не системный запрос до VPN.
    private func askNotifications() {
        Task {
            guard await model.notificationsUnasked() else { return }
            layers.ask(NotificationsLook.dialog(model.texts)) { choice in
                Task { await model.answerNotifications(allow: choice == .primary) }
            }
        }
    }

    init(model: AppModel) {
        self.model = model
        _account = StateObject(wrappedValue: AccountModel(container: model.container))
        _blockPin = StateObject(wrappedValue: BlockPinModel(container: model.container))
        _importing = StateObject(wrappedValue: ImportModel(container: model.container))
    }

    var body: some View {
        ZStack(alignment: .bottom) {
            PgBackground()
            if account.state == nil {
                // Вход еще не прочитан: только фон — экран входа не мелькает у тех, кто вошел.
            } else if account.state?.signedIn != true {
                LoginView(texts: model.texts, account: account)
            } else if adding {
                ImportView(model: importing, texts: model.texts, onClose: closeImport)
            } else if model.welcome {
                WelcomeView(texts: model.texts, onAdd: { adding = true }, onDone: { model.finishOnboarding() })
            } else {
                page
                Island(
                    texts: model.texts, tab: tab, state: model.home.status.state, hasServer: model.home.inUse != nil, blocked: model.blocked,
                    leak: homeFacts.leak(model.home.status.state), paused: model.paused != nil, localSiteFilter: model.home.status.localSiteFilter,
                    onTab: { next in
                        tab = next
                        cardOpen = false
                        settingsPage = .main
                        checkPage = .main
                        layers.closeMenu()
                    },
                    onPower: power
                )
            }
        }
        .pgLayers(layers)
        .pgSheet(isPresented: Binding(get: { powerPin != nil }, set: { if !$0 { powerPin = nil } })) {
            BlockPinSheet(texts: model.texts, control: pinControl, step: $powerPin)
        }
        .task {
            importing.onAdded = { result, existing in
                Task { await model.reload() }
                imported(result, existing: existing)
            }
            account.onLost = { await model.accessLost() }
            await account.load()
            // Сеть телефона — для строки сети главной и «Проверки»; следим, пока окно живо.
            inspector.start()
            await model.start()
            // «Подключаться при запуске» — когда приложение открыли, а не iOS разбудила его в фоне обновить подписки.
            if UIApplication.shared.applicationState != .background, account.allowed {
                await model.connectOnLaunch()
            }

            measureWebIp()
        }
        .onChange(of: model.home.status.state) { state in
            check.invalidate()
            // Внешний IP главной: подключились — адрес выхода, выключились — реальный; прежний адрес выхода больше не тот.
            if state != .connected {
                inspector.forgetExit()
            } else {
                askNotifications()
            }

            // «Проверка» на экране — проверить заново: на экране не остается устаревший «OK» (внешний IP меряет она же).
            if tab == .check {
                runChecks()
            } else {
                measureWebIp()
            }
        }
        .onChange(of: inspector.web.exit) { exit in
            // Выход через сервер — для его карточки (решение 583): замер этого подключения, не утечка и не пауза.
            let state = model.home.status
            if let seen = ServerExit.remembered(
                state: state.state, serverId: state.serverId, exit: exit, direct: inspector.web.direct, paused: model.paused != nil
            ) {
                Task { await model.rememberExit(seen.id, ip: seen.ip) }
            }
        }
        .onChange(of: model.home.status.serverId) { _ in
            check.invalidate()
            // Под защитой сменили сервер, туннель не опускался: у нового сервера — свой адрес выхода.
            if model.home.status.state == .connected {
                if tab == .check { runChecks() } else { measureWebIp() }
            }
        }
        .onChange(of: inspector.networkKey) { _ in
            check.invalidate()
            // Другая сеть — другой реальный IP (и под защитой — повод проверить выход заново).
            model.invalidateLatency()
            if tab == .check { runChecks() } else { measureWebIp() }
        }
        .task(id: journalWanted) {
            // Журнал туннеля обновляется сам, пока «Проверка» на экране: расширение пишет его в общую папку.
            guard journalWanted else {
                return
            }

            while !Task.isCancelled {
                model.refreshLog()
                try? await Task.sleep(nanoseconds: 2_000_000_000)
            }
        }
        .task(id: speedWanted) {
            guard speedWanted else {
                speed.stop()
                return
            }

            await speed.run()
        }
        .task(id: activeLatencyContext) {
            await activeLatency.watch(context: activeLatencyContext)
        }
        .onChange(of: model.home.servers) { _ in
            // Список серверов изменился, пока открыт предпросмотр «Добавить» (обновление подписки, удаление): дубли и «уже
            // добавлена» — заново, иначе кнопка обещала бы не то, что сделает добавление.
            if adding {
                Task { await importing.recount() }
            }
        }
        .onChange(of: model.message) { message in
            // Сообщение модели — подсказкой сверху окна (доска 19): итог действия — 1,8 с, событие (выбранный сервер пропал из
            // подписки или изменился) — 6 с. Модель сразу освобождается для следующего, в том числе такого же.
            guard let message else {
                return
            }

            layers.show(message, for: model.messageIsEvent ? PgToastDuration.event : PgToastDuration.action)
            model.message = nil
        }
        .task(id: [phase == .active, account.state != nil]) {
            // Пока окно на экране — доступ к аккаунту: сайт при возврате в приложение и раз в 30 минут, срок — по часам.
            guard phase == .active, account.state != nil else {
                return
            }

            await account.watch()
        }
        .task(id: phase) {
            // Пока окно на экране — не пора ли обновить подписки: сразу и раз в 10 минут.
            guard phase == .active else {
                return
            }

            while !Task.isCancelled {
                await model.checkSubscriptions()
                try? await Task.sleep(nanoseconds: UInt64(SubscriptionUpdater.checkEvery * 1_000_000_000))
            }
        }
        .onChange(of: model.route) { route in
            // Нажали уведомление: «Серверы» или «Профили и подписки».
            guard let route else {
                return
            }

            adding = false
            cardOpen = false
            switch route {
            case .servers:
                tab = .servers
            case .subscriptions:
                tab = .settings
                settingsPage = .subscriptions
            }

            model.route = nil
        }
        .onChange(of: phase) { phase in
            if phase == .active {
                Task { await model.reload() }
            } else if phase == .background {
                BackgroundRefresh.schedule()
            }
        }
    }

    @ViewBuilder
    private var page: some View {
        switch tab {
        case .home where model.home.status.state == .error && model.home.status.error == TunnelErrors.otherVpn:
            // VPN телефона занят другим приложением (PGC-NET-010) — страница проблемы вместо главной (DECISIONS.md, п. 4).
            OtherVpnView(
                texts: model.texts,
                onRetry: {
                    // Свой туннель опущен: интерфейс VPN в настройках сетей системы — чужой.
                    if SystemProxy.read().vpn.isEmpty {
                        Task { await model.retry() }
                    } else {
                        layers.show(model.texts.problemConflictStillMobile, for: PgToastDuration.event)
                    }
                },
                onDetails: {
                    checkPage = .main
                    tab = .check
                }
            )
        case .home:
            HomeView(
                texts: model.texts, home: model.home, killSwitch: model.settings.killSwitch, facts: homeFacts, onAdd: { adding = true },
                onServers: { tab = .servers }, onSelect: { id in Task { await model.select(id) } },
                onRefresh: {
                    // «Обновить серверы»: задержка серверов (без защиты) и внешний IP заново.
                    Task { await model.refreshLatency() }
                    measureWebIp(asked: true)
                },
                onCheck: {
                    // «Пинг» — подробности на «Проверке»: экран прокручивается к «Задержке», замер идет вместе с проверкой.
                    focusDelay = true
                    checkPage = .main
                    tab = .check
                },
                onCheckNow: { measureWebIp(asked: true) }, onRetry: { Task { await model.retry() } }, onCaptive: askPause,
                onResume: { Task { await model.endPause() } }
            )
        case .servers:
            ServersView(
                texts: model.texts, home: model.home, query: $query, latencyUpdated: model.latencyUpdated, latencyViaVpn: model.latencyViaVpn,
                onSelect: { id in Task { await model.select(id) } },
                onOpen: { id in
                    card = id
                    cardOpen = true
                },
                onAdd: { adding = true }, onRefresh: { Task { await model.refreshLatency() } }
            )
            .pgSheet(isPresented: $cardOpen) {
                if let card {
                    ServerCardView(texts: model.texts, home: model.home, id: card, actions: cardActions)
                }
            }
        case .check:
            CheckView(
                texts: model.texts, input: checkInput, findings: check.findings, server: model.home.inUse, networks: inspector.networks, log: model.log,
                about: model.about, settings: model.settings, page: $checkPage, probe: $inspector.probe, focusDelay: focusDelay, onRun: runChecks,
                onDelay: {
                    Task {
                        await check.measureDelay(connected: model.home.status.state == .connected && !model.home.status.localSiteFilter,
                                                 toServer: { await model.serverDelay() })
                    }
                },
                onFocused: { focusDelay = false },
                onMeasure: { Task { await inspector.measureIp(protected: model.home.status.state == .connected && !model.home.status.localSiteFilter) } },
                onDescribe: { Task { await inspector.describe() } }, onProbe: { Task { await inspector.runProbe() } }
            )
            .onAppear {
                inspector.start()
                // Экран открыли — проверить сразу: проверки только читают состояние.
                runChecks()
            }
        case .settings:
            SettingsView(
                texts: model.texts, settings: model.settings, about: model.about, page: $settingsPage,
                onTunnel: { next in Task { await model.setTunnel(next) } }, onKillSwitch: { on in Task { await model.setKillSwitch(on) } },
                onAlwaysOn: { on in Task { await model.setAlwaysOn(on) } }, onConnectOnLaunch: { on in Task { await model.setConnectOnLaunch(on) } },
                onNotifications: { level in Task { await model.setNotifications(level) } }, onReconnect: { policy in Task { await model.setReconnect(policy) } },
                onConnection: { next in Task { await model.setConnection(next) } }, onRouting: { next in Task { await model.setRouting(next) } },
                onCheck: {
                    checkPage = .main
                    tab = .check
                },
                onCaptive: askPause,
                backup: { onBack in AnyView(BackupView(texts: model.texts, model: model, onBack: onBack, pinControl: pinControl.withoutReset)) },
                account: account.state?.record, onSignOut: { Task { await account.signOut() } }, pinControl: pinControl,
                blockedSites: model.blockedSites, historyAvailable: model.blockedHistoryAvailable, localSiteFilter: model.home.status.localSiteFilter,
                onRefreshBlocked: { await model.refreshBlockedSites() }, onLocalSiteFilter: { on in Task { await model.setLocalSiteFilter(on) } }
            ) { onBack in
                SubscriptionsView(
                    texts: model.texts, settings: model.settings.subscriptions, groups: model.groups, manualCount: model.manualCount,
                    updating: model.updating, home: model.home, actions: subscriptionActions, onBack: onBack
                )
            }
        }
    }

    /// PIN-код блока сайтов для экранов: забыли — сброс входом тем же аккаунтом (защита остается).
    private var pinControl: BlockPinControl {
        let account = account
        let blockPin = blockPin
        return BlockPinControl(
            pin: blockPin.pin, set: { blockPin.set($0) }, check: { blockPin.check($0) },
            reset: account.state?.record == nil ? nil : { email, password, code in await account.confirm(email: email, password: password, code: code) },
            email: account.state?.record?.email ?? ""
        )
    }

    private var subscriptionActions: SubscriptionsActions {
        SubscriptionsActions(
            settings: { next in Task { await model.setSubscriptionSettings(next) } },
            add: { adding = true },
            update: { group in Task { await model.updateSubscription(group) } },
            edit: { group, name, url in await model.editSubscription(group, name: name, url: url) },
            remove: { id, name, inUse in Task { await model.removeGroup(id, name: name, inUse: inUse) } }
        )
    }

    private var cardActions: CardActions {
        CardActions(
            back: { cardOpen = false },
            connect: { id in
                // «Подключиться» закрывает лист (data-close макета, CloseSheet десктопа) — видно, как поднимается защита.
                cardOpen = false
                Task { await model.connectTo(id) }
            },
            favorite: { id, favorite in Task { await model.setFavorite(id, favorite) } },
            rename: { id, name in Task { await model.rename(id, name) } },
            delete: { id in
                cardOpen = false
                Task { await model.delete(id) }
            },
            address: { id in await model.address(id) },
            share: { id in await model.shareLink(id) },
            exit: { id in await model.exit(id) }
        )
    }

    /// Что главная знает сверх состояния туннеля: «Блокировка», сеть, внешний IP (сведения RIPEstat — если о нем спросили на
    /// «Проверке») и скорость туннеля.
    private var homeFacts: HomeFacts {
        var ip = inspector.web
        if model.home.status.localSiteFilter { ip.exit = nil }
        ip.info = inspector.ip.info
        return HomeFacts(blocked: model.blocked, uplink: inspector.uplink, ip: ip, speed: speed.speed,
                         activePing: activeLatency.value(for: activeLatencyContext), paused: model.paused)
    }

    /// Что «Проверка» знает о защите и сети: состояние туннеля и профиля VPN, «Блокировка», «Утечка IP», внешний IP и реальный
    /// IP этой сети, прокси и VPN других приложений, идет ли проверка.
    private var checkInput: CheckInput {
        let state = model.home.status.state
        return CheckInput(
            state: state, system: model.systemVpn, error: model.home.status.error, blocked: model.blocked, leak: homeFacts.leak(state),
            killSwitch: model.settings.killSwitch, core: model.coreVersion, ip: inspector.ip, direct: inspector.web.direct, proxy: check.findings.proxy,
            running: check.findings.running, localSiteFilter: model.home.status.localSiteFilter,
            sessionKey: "\(model.home.status.serverId ?? ""):\(model.home.status.since?.timeIntervalSince1970 ?? 0):\(model.home.status.localSiteFilter)",
            stateStartedAt: model.reportStateStartedAt
        )
    }

    /// Журнал туннеля обновляется, пока «Проверка» на экране.
    private var journalWanted: Bool {
        tab == .check && !adding && phase == .active
    }


    /// «Проверить», открытие «Проверки» и смена состояния защиты на ней: прокси и VPN других приложений, внешний IP, журнал,
    /// затем задержка (`CheckModel`).
    private func runChecks() {
        model.refreshLog()
        Task {
            await check.run(
                connected: { model.home.status.state == .connected && !model.home.status.localSiteFilter },
                measureIp: { await measureIpNow() }, toServer: { await model.serverDelay() }
            )
        }
    }

    /// Скорость нужна, пока главная на экране под защитой.
    private var speedWanted: Bool {
        tab == .home && !adding && phase == .active && model.home.status.state == .connected
    }

    private var activeLatencyContext: String? {
        ActiveLatencyMeter.context(
            status: model.home.status, visible: tab == .home && !adding && !model.welcome && account.allowed,
            active: phase == .active, paused: model.paused != nil, blocked: model.blocked,
            leak: HomeFacts(ip: inspector.web).leak(model.home.status.state), epoch: model.latencyEpoch
        )
    }

    /// Внешний IP для главной: под защитой — адрес выхода (он же проверка утечки), без защиты и в «Ошибке» без туннеля —
    /// реальный. В «Подключении», «Переподключении» и «Блокировке» мерить нечего: прямой путь закрыт, а выхода еще нет. Под
    /// защитой сам — только с «Проверять утечки после подключения» (решение 749), иначе — кнопкой «Проверить».
    private func measureWebIp(asked: Bool = false) {
        let state = model.home.status.state
        guard state == .connected || state == .off || (state == .error && !model.blocked) else {
            return
        }

        guard asked || state != .connected || model.home.status.localSiteFilter || model.settings.tunnel.checkLeaks else {
            return
        }

        Task { await inspector.measureIp(protected: state == .connected && !model.home.status.localSiteFilter) }
    }

    /// То же, но с ожиданием итога — для «Проверки»: строка «IP для сайтов» ждет замера.
    private func measureIpNow() async {
        let state = model.home.status.state
        guard state == .connected || state == .off || (state == .error && !model.blocked) else {
            return
        }

        await inspector.measureIp(protected: state == .connected && !model.home.status.localSiteFilter)
    }

    /// Кнопка-щит: подключаться не к чему — серверов нет (добавить) или ни один не выбран (к списку: сервер выбирает только
    /// пользователь). В «Блокировке» снять защиту — открыть сайтам реальный IP: сначала вопрос (доска 18), как у десктопа.
    private func power() {
        if model.home.status.localSiteFilter, blockPin.pin != nil {
            powerPin = .prompt(PinAsk(title: model.texts.text(key: "block.local.stop") ?? "",
                                      text: model.texts.text(key: "block.local.stop.guard") ?? "") {
                Task { await model.togglePower() }
            })
            return
        }
        switch model.home.power {
        case .toggle:
            if model.blocked {
                layers.confirm(HomeDialogs.unprotect(model.texts)) {
                    Task { await model.togglePower() }
                }
            } else {
                Task { await model.togglePower() }
            }
        case .add:
            adding = true
        case .choose:
            tab = .servers
            cardOpen = false
        }
    }

    /// «Вход в Wi-Fi» (главная, «Защита и утечки»): защита выключена — пауза не нужна; иначе вопрос, как у десктопа (доска 18):
    /// «Открыть на 5 минут» — опасная вторая кнопка (решение 557).
    private func askPause() {
        if model.home.status.localSiteFilter {
            power()
            return
        }
        guard !model.home.off || model.blocked else {
            layers.show(model.texts.pauseOff)
            return
        }

        layers.confirm(HomeDialogs.pause(model.texts)) {
            Task { await model.pause() }
        }
    }

    /// «Назад» из «Добавить профиль» — туда, откуда открыли (вкладка и страница настроек остались прежними), как Back десктопа.
    private func closeImport() {
        adding = false
        importing.reset()
    }

    /// «Добавить» сохранило серверы: итог подсказкой сверху («Добавлено N»), экран «Добавить профиль» сброшен, а вкладка и
    /// страница настроек — те, откуда открыли: главная, «Серверы» или «Профили и подписки» (DECISIONS.md, п. 21.7). Первый
    /// сервер уже выбран, если выбора не было (ImportFlow).
    private func imported(_ result: AddResult, existing: String?) {
        layers.show(ImportLook.added(result, existing: existing, model.texts))
        closeImport()
        layers.closeMenu()
    }
}

extension PgTexts {
    /// Тексты на языке приложения: системный выбор языка для приложения (Настройки → Private Gateway → Язык) или первый из
    /// предпочитаемых языков iPhone; русский или английский, иначе английский — как values и values-ru у Android.
    static let current = PgTexts(PgTexts.language(for: Bundle.main.preferredLocalizations + Locale.preferredLanguages))
}

/// Вопрос «Разрешить уведомления?» (доска 26): основная — «Разрешить», вторая — «Не сейчас».
enum NotificationsLook {
    static func dialog(_ texts: PgTexts) -> PgDialog {
        PgDialog(
            kind: .info, icon: PgIcons.shield, detail: PgIcons.markAlert, title: texts.dialogNotificationsTitle,
            text: texts.dialogNotificationsText, primary: texts.dialogNotificationsAllow, secondary: texts.dialogNotificationsLater
        )
    }
}
