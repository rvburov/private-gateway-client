using System.Net;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Core.Inspector;
using PrivateGateway.Client.Core.Servers;
using PrivateGateway.Client.Core.Settings;
using PrivateGateway.Client.Core.Updates;

namespace PrivateGateway.Client.Application.Connection;

/// <summary>
/// Связь интерфейса со службой. Интерфейс сам сеть не трогает: подключение, проверки и пинг —
/// просьбы к службе, а состояние приходит от нее же (<see cref="StatusChanged"/>).
/// </summary>
public interface IGatewayClient
{
    /// <summary>Последнее состояние, присланное службой.</summary>
    ConnectionStatus Status { get; }

    /// <summary>Новое состояние от службы. Может прийти из любого потока.</summary>
    event EventHandler<ConnectionStatus>? StatusChanged;

    /// <summary>Какая служба отвечает окну: установленная, пользователя, никакой или имитация.</summary>
    ServiceKind Service { get; }

    /// <summary>Получен хотя бы один настоящий статус службы; начальный Off окна еще ничего не подтверждает.</summary>
    bool HasReceivedStatus => false;

    /// <summary>Служба уже отвечает и действующий аккаунт разрешает фоновые замеры; само VPN это не включает.</summary>
    bool CanAutomaticallyMeasureLatency => HasReceivedStatus;

    /// <summary>Последний подтвержденный вход, на который окно направило пользовательский прокси; сохраняется при переподключении.</summary>
    int? ManagedUserProxyPort => Status.UserProxyManagedByWindow ? Status.LocalProxyPort : null;

    Task ConnectAsync(ServerProfile server, CancellationToken cancellationToken = default);

    /// <summary>Явно включить локальный фильтр сайтов без удаленного сервера; старая служба — false.</summary>
    Task<bool> StartSiteFilterAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>Реально заблокированные адреса за сегодня; старая служба или обрыв — null, не пустой успех.</summary>
    Task<IReadOnlyList<BlockedSite>?> GetBlockedSitesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<BlockedSite>?>(null);

    /// <summary>Диагностика импорта без адреса, имени профиля и текста исключения.</summary>
    void ReportSubscriptionAttempt(DownloadFailure? failure, int? statusCode, int attempt, TimeSpan elapsed, bool throughCore) { }


    /// <summary>Подписка только через сервер активной VPN- или прокси-сессии, независимо от системного прокси и раздельных маршрутов.</summary>
    Task<SubscriptionDownload> DownloadSubscriptionAsync(Uri address, CancellationToken cancellationToken = default) =>
        Task.FromResult(SubscriptionDownload.Failed(DownloadFailure.Connection));

    /// <summary>Что служба говорит о себе: версия, контракт, ядра; службы нет или она не ответила — null.</summary>
    Task<ServiceDetails?> GetDetailsAsync(CancellationToken cancellationToken = default) => Task.FromResult<ServiceDetails?>(null);

    /// <summary>
    /// Есть ли обновление программы в канале <paramref name="channel"/> — ищет служба по ленте сайта
    /// <paramref name="siteFeed"/> (ее берет окно своим входом в аккаунт; подпись, раскатка проверяет служба); null — ленты
    /// нет. <paramref name="force"/> — кнопка «Проверить». Службы нет, она старая или не ответила — null.
    /// </summary>
    Task<UpdateOffer?> CheckForUpdateAsync(UpdateChannel channel, bool force, byte[]? siteFeed, CancellationToken cancellationToken = default) =>
        Task.FromResult<UpdateOffer?>(null);

    /// <summary>Ранее начатая загрузка без запроса сайта; старая служба или отсутствие сохраненного задания — null.</summary>
    Task<PendingUpdate?> RestoreUpdateAsync(CancellationToken cancellationToken = default) => Task.FromResult<PendingUpdate?>(null);

    /// <summary>
    /// Скачать обновление <paramref name="version"/>, найденное службой, по ссылке из свежей ленты сайта
    /// <paramref name="siteFeed"/> (билеты на файлы живут 30 минут): ход загрузки, последнее — готово (файл сверен с
    /// подписанным манифестом) или отказ. Службы нет или она старая — пусто.
    /// </summary>
    IAsyncEnumerable<UpdateProgress> DownloadUpdateAsync(string version, byte[]? siteFeed, CancellationToken cancellationToken = default) =>
        AsyncEnumerable.Empty<UpdateProgress>();

    /// <summary>
    /// Сетевой инспектор: адаптеры, адреса, шлюзы, DNS, DHCP и маршруты машины — читает служба (в окне сеть запрещена) и
    /// ничего не меняет. Службы нет, она старая или не ответила — null.
    /// </summary>
    Task<NetworkSnapshot?> InspectNetworkAsync(CancellationToken cancellationToken = default) => Task.FromResult<NetworkSnapshot?>(null);

    /// <summary>
    /// Что известно об адресе в интернете — провайдер, сеть, примерное место (RIPEstat): спрашивает служба, только по просьбе
    /// пользователя. Службы нет, она старая или не ответила — null.
    /// </summary>
    Task<AddressInfo?> DescribeAddressAsync(IPAddress address, CancellationToken cancellationToken = default) => Task.FromResult<AddressInfo?>(null);

    /// <summary>
    /// Измерить внешний IP по просьбе пользователя: под защитой — адрес выхода, защита выключена или на паузе — реальный.
    /// Итог приходит в <see cref="Status"/>; службы нет — ничего.
    /// </summary>
    Task MeasureIpAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>
    /// Замер до узла пользователя — пинг, трассировка, поиск имени, TCP, TLS: меряет служба, по строке на эхо, участок или
    /// адрес. Узел — уже проверенный <see cref="ProbeTarget.Normalize"/>. Службы нет, она старая или оборвала связь —
    /// поток кончается; пустой поток — служба не ответила.
    /// </summary>
    IAsyncEnumerable<ProbeStep> ProbeAsync(ProbeKind kind, string target, int port, CancellationToken cancellationToken = default) =>
        AsyncEnumerable.Empty<ProbeStep>();

    /// <summary>Сокеты машины с процессами — читает служба. Службы нет, она старая или не ответила — null.</summary>
    Task<IReadOnlyList<NetworkConnection>?> ListConnectionsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<NetworkConnection>?>(null);

    /// <summary>Счетчики трафика адаптеров раз в секунду, пока окно слушает; службы нет или связь оборвалась — поток кончается.</summary>
    IAsyncEnumerable<TrafficSample> WatchTrafficAsync(CancellationToken cancellationToken = default) => AsyncEnumerable.Empty<TrafficSample>();

    /// <summary>
    /// До и после VPN: «до» служба сняла при включении защиты, «сейчас» мерит по этой просьбе (адреса для сайтов, WebRTC,
    /// маршрут, DNS). Службы нет, она старая или не ответила — null.
    /// </summary>
    Task<NetworkComparison?> CompareNetworkAsync(CancellationToken cancellationToken = default) => Task.FromResult<NetworkComparison?>(null);

    /// <summary>
    /// «Что на этом компьютере может мешать» (решение 508): слушают ли входы прокси <paramref name="addresses"/> («узел:порт») и
    /// кто, и какие другие программы VPN и прокси сейчас работают. Служба старее окна или ее нет — null.
    /// </summary>
    Task<InterferenceProbe?> CheckEntriesAsync(IReadOnlyList<string> addresses, CancellationToken cancellationToken = default) =>
        Task.FromResult<InterferenceProbe?>(null);

    /// <summary>«Задержка» (решение 509): до сервера, через сервер и по новому соединению. Службы нет или она старее окна — null.</summary>
    Task<DelayBreakdown?> MeasureDelayAsync(CancellationToken cancellationToken = default) => Task.FromResult<DelayBreakdown?>(null);

    /// <summary>Поставить скачанное обновление: служба запускает установщик ОС; ответ — номер его процесса, не вышло — null.</summary>
    Task<int?> InstallUpdateAsync(string version, CancellationToken cancellationToken = default) => Task.FromResult<int?>(null);

    /// <summary>
    /// Подключиться, хотя служба нашла другую программу VPN или прокси. Выбор действует до отключения — переподключения и
    /// смена настроек на ходу его не спрашивают снова. Где другие программы не проверяются (имитация), — обычное подключение.
    /// Окно само так не подключается (решение 507): для этого — настройка «Разрешить работу рядом с другим VPN».
    /// </summary>
    Task ConnectDespiteOtherVpnAsync(ServerProfile server, CancellationToken cancellationToken = default) =>
        ConnectAsync(server, cancellationToken);

    Task DisconnectAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Выключить защиту и открыть сеть — и в строгом режиме, где <see cref="DisconnectAsync"/> оставляет блок без туннеля.
    /// Так защиту выключает потеря доступа к аккаунту сайта и выход из него (решение 634): без доступа защиты быть не может,
    /// а закрытая сеть не пустила бы войти снова. Где строгого режима нет, — то же, что <see cref="DisconnectAsync"/>.
    /// </summary>
    Task DropProtectionAsync(CancellationToken cancellationToken = default) => DisconnectAsync(cancellationToken);

    /// <summary>Доступ к аккаунту сайта появился (вход): снять с экрана прежний отказ PGC-ACC-001; отказа нет — ничего.</summary>
    void AccessGranted()
    {
    }

    /// <summary>
    /// Пауза для входа в Wi-Fi отеля или кафе: на <paramref name="duration"/> трафик идет мимо
    /// туннеля, чтобы открылась страница авторизации сети; потом защита возвращается сама. Только по
    /// явному действию пользователя. Защита выключена — паузе нечего снимать, ничего не происходит.
    /// </summary>
    /// <returns>Началась ли пауза: служба может ответить, что менять нечего (режим прокси без системного прокси).</returns>
    Task<bool> PauseForCaptivePortalAsync(TimeSpan duration, CancellationToken cancellationToken = default);

    /// <summary>Вернуть защиту раньше конца паузы.</summary>
    Task ResumeProtectionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Проверки защиты (служба, ядро, весь трафик, блок при обрыве, DNS, IPv6, внешний IP, другие
    /// VPN). Только читают состояние; заодно обновляют время проверки на главном экране.
    /// </summary>
    Task<DiagnosticReport> RunChecksAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Задержка через каждый сервер — меряет служба через ядро. В ответе только измеренные; службы
    /// нет (имитация, обрыв) — пусто, и прежние значения остаются.
    /// </summary>
    Task<IReadOnlyDictionary<string, LatencyResult>> MeasureLatencyAsync(IReadOnlyList<string> serverIds, CancellationToken cancellationToken = default);

    /// <summary>Готовые результаты по одному; старые реализации отдают свой общий ответ в конце.</summary>
    async IAsyncEnumerable<KeyValuePair<string, LatencyResult>> MeasureLatencyProgressAsync(IReadOnlyList<string> serverIds,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var result in await MeasureLatencyAsync(serverIds, cancellationToken).ConfigureAwait(false))
        {
            yield return result;
        }
    }

    /// <summary>Последние записи журнала службы, от старых к новым; секреты уже скрыты.</summary>
    IReadOnlyList<JournalEntry> Journal { get; }

    /// <summary>Новая запись журнала службы. Может прийти из любого потока.</summary>
    event EventHandler<JournalEntry>? JournalAdded;
}
