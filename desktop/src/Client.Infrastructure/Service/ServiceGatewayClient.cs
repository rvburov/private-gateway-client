using System.Net;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using PrivateGateway.Client.Application.Connection;
using PrivateGateway.Client.Contracts;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Core.Inspector;
using PrivateGateway.Client.Core.Servers;
using PrivateGateway.Client.Core.Settings;
using PrivateGateway.Client.Core.Updates;
using V1 = PrivateGateway.Client.Contracts.V1;

namespace PrivateGateway.Client.Infrastructure.Service;

/// <summary>
/// Настоящая служба по IPC. Состояние и журнал приходят потоками WatchStatus и WatchLog (обрыв —
/// переподключение через 2 с); Connect собирает запрос из описания сервера с ключами и текущих
/// настроек. Отказ — состояние самой службы («Ошибка» с ее кодом); служба не отвечает или пропала
/// связь с ней — «Ошибка» с кодом «служба не запущена».
/// </summary>
public sealed class ServiceGatewayClient : IGatewayClient, IDisposable
{
    /// <summary>Сколько последних записей журнала службы держит интерфейс.</summary>
    public const int JournalLimit = 200;

    /// <summary>
    /// Как часто окно смотрит системный прокси, пока «Защищено» (решение 511): реестр Windows читается мгновенно, на Linux и
    /// macOS — короткой программой (gsettings, scutil); другая программа, включенная рядом, замечается за это время.
    /// </summary>
    public static readonly TimeSpan ProxyWatch = TimeSpan.FromSeconds(5);

    /// <summary>Проверка возможностей службы не удерживает подключение к внешнему прокси бесконечно.</summary>
    public static readonly TimeSpan ExternalProxyHandshakeTimeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(2);

    private readonly GrpcChannel _channel;
    private readonly V1.GatewayService.GatewayServiceClient _client;
    private readonly Func<string, ServerDefinition?> _definitions;
    private readonly Func<AppSettings> _settings;
    private readonly Func<ServerProfile?>? _selectedTarget;
    private long _connectIntent;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stop = new();

    // Токен взят заранее: потоки дочитывают после Dispose, а у закрытого источника токен уже не взять.
    private readonly CancellationToken _stopping;
    private readonly Lock _gate = new();
    private readonly List<JournalEntry> _journal = [];
    private ConnectionStatus _status;

    private readonly Func<UserProxy?>? _userProxy;
    private readonly TimeSpan _proxyWatch;
    private int _watchingProxy;
    private readonly bool _manageUserProxy;
    private volatile bool _receivedStatus;
    private DateTimeOffset? _lastServiceSince;
    private int _ownedProxyPort;

    // Подключиться вопреки другому VPN (ConnectDespiteOtherVpnAsync): до отключения другой VPN не мешает подключаться.
    private volatile bool _allowOtherVpn;

    /// <param name="channel">Канал до службы (<see cref="IpcChannel"/>); клиент его закрывает.</param>
    /// <param name="service">Какая это служба: установленная или пользователя.</param>
    /// <param name="definitions">Описание сервера с ключами по id — из хранилища (ключи — из хранилища ОС).</param>
    /// <param name="settings">Текущие настройки: режим, защита, подключение, маршрутизация.</param>
    /// <param name="time">Часы программы.</param>
    /// <param name="userProxy">
    /// Системный прокси пользователя окна (<see cref="IUserProxySettings.Read"/>): поставленный другой программой уходит службе в
    /// запросе подключения — сама установленная служба его не видит; null — не передавать.
    /// </param>
    /// <param name="proxyWatch">
    /// Как часто, пока «Защищено», смотреть системный прокси пользователя: поставила его другая программа — служба об этом узнает
    /// (<see cref="ReportForeignProxyAsync"/>); по умолчанию — <see cref="ProxyWatch"/>.
    /// </param>
    /// <param name="manageUserProxy">Окно Windows умеет управлять HKCU; служба должна подтвердить эту возможность.</param>
    /// <param name="calls">Вызовы IPC; null — настоящий канал. Подмена нужна детерминированным тестам без сокетов.</param>
    /// <param name="selectedTarget">Актуальная цель режима; старое подключение после ожидания IPC не отправляется.</param>
    public ServiceGatewayClient(GrpcChannel channel, ServiceKind service, Func<string, ServerDefinition?> definitions, Func<AppSettings> settings,
        TimeProvider time, Func<UserProxy?>? userProxy = null, TimeSpan? proxyWatch = null, bool manageUserProxy = false, CallInvoker? calls = null,
        Func<ServerProfile?>? selectedTarget = null)
    {
        _userProxy = userProxy;
        _manageUserProxy = manageUserProxy;
        _proxyWatch = proxyWatch ?? ProxyWatch;
        _channel = channel;
        Service = service;
        _client = new V1.GatewayService.GatewayServiceClient(calls ?? channel.CreateCallInvoker());
        _definitions = definitions;
        _settings = settings;
        _selectedTarget = selectedTarget;
        _time = time;
        _stopping = _stop.Token;
        _status = ConnectionStatus.Initial(time.GetUtcNow());
        _ = WatchStatusAsync();
        _ = WatchLogAsync();
    }

    public ConnectionStatus Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    public ServiceKind Service { get; }

    public bool HasReceivedStatus => _receivedStatus;

    private static Metadata StatusHeaders() => new() { { GatewayCapabilities.Header, GatewayCapabilities.LocalSiteFilter } };

    public bool CanAutomaticallyMeasureLatency => HasReceivedStatus && !_settings().AccountSignedOut && !_settings().AccountNetworkResetPending;

    public async Task<bool> StartSiteFilterAsync(CancellationToken cancellationToken = default)
    {
        var settings = _settings();
        var intent = Interlocked.Increment(ref _connectIntent);
        if (!settings.Routing.HasSiteBlocks || settings.AccountSignedOut || settings.AccountNetworkResetPending)
        {
            return false;
        }
        var foreign = await ForeignProxyAsync(settings).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (intent != Volatile.Read(ref _connectIntent) || ProtectionSync.Affects(settings, _settings())
            || _settings().AccountSignedOut || _settings().AccountNetworkResetPending)
        {
            return false;
        }
        var accepted = false;
        try
        {
            var reply = await _client.StartSiteFilterAsync(new V1.ConnectRequest
            {
                Mode = V1.Mode.Vpn,
                Protection = settings.ToContract(),
                Connection = settings.ToConnection(),
                Routing = settings.ToRouting(),
                AllowOtherVpn = settings.Protection.AllowOtherVpn,
                ForeignProxy = foreign,
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
            var status = await _client.GetStatusAsync(new V1.GetStatusRequest(), headers: StatusHeaders(), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (intent == Volatile.Read(ref _connectIntent) && !_settings().AccountSignedOut && !_settings().AccountNetworkResetPending)
            {
                Apply(status.ToCore());
            }
            accepted = reply.Accepted;
        }
        catch (RpcException)
        {
            // Старой службе этот метод неизвестен: никакого запасного обычного Connect к выбранному серверу.
        }
        finally
        {
            if (_settings().AccountSignedOut || _settings().AccountNetworkResetPending)
            {
                // Ответ Start мог прийти после отключения при выходе: снимаем и эту позднюю защиту.
                // Отмена окна не должна отменить подтвержденное восстановление сети аккаунта.
                accepted = false;
                await DropProtectionAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        return accepted;
    }

    public async Task<IReadOnlyList<BlockedSite>?> GetBlockedSitesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var reply = await _client.GetBlockedSitesAsync(new V1.GetBlockedSitesRequest(), cancellationToken: cancellationToken).ConfigureAwait(false);
            return [.. reply.Sites.Where(site => site.LastSeen is not null && SitePattern.Normalize(site.Host) == site.Host
                && !site.Host.Contains('/', StringComparison.Ordinal) && site.Count > 0)
                .Take(250).Select(site => new BlockedSite(site.Host, (int)Math.Min(site.Count, int.MaxValue), site.LastSeen.ToDateTimeOffset()))];
        }
        catch (RpcException)
        {
            return null;
        }
    }

    public int? ManagedUserProxyPort => Volatile.Read(ref _ownedProxyPort) is > 0 and var port ? port : null;

    public event EventHandler<ConnectionStatus>? StatusChanged;

    public IReadOnlyList<JournalEntry> Journal
    {
        get
        {
            lock (_gate)
            {
                return [.. _journal];
            }
        }
    }

    public event EventHandler<JournalEntry>? JournalAdded;

    public async Task ConnectAsync(ServerProfile server, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        var settings = _settings();
        var intent = Interlocked.Increment(ref _connectIntent);
        var forward = ForwardProxyRules.IsForwardProxy(server.Protocol);
        if (!IsCurrentIntent(server, settings, intent))
        {
            return;
        }

        var definition = _definitions(server.Id);
        var extendedTransport = definition is not null && (definition.Transport.ExtraJson is not null
            || definition.Options.Encryption is not (null or "none"));
        var details = _manageUserProxy || forward || extendedTransport ? await ConnectDetailsAsync(cancellationToken).ConfigureAwait(false) : null;
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsCurrentIntent(server, settings, intent))
        {
            return;
        }

        if (forward && details is null)
        {
            Unreachable(server.Id, settings.Mode);
            return;
        }

        if (forward && details?.SupportsExternalProxy != true)
        {
            await RejectUnsupportedAsync(server, settings, intent, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (extendedTransport && details is null)
        {
            Unreachable(server.Id, settings.Mode);
            return;
        }

        if (extendedTransport && details?.Capabilities?.Contains("extended-transports-v1", StringComparer.Ordinal) != true)
        {
            await RejectUnsupportedAsync(server, settings, intent, cancellationToken, ErrorCodes.ExtendedTransportUnsupported).ConfigureAwait(false);
            return;
        }

        var foreignProxy = await ForeignProxyAsync(settings).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsCurrentIntent(server, settings, intent))
        {
            return;
        }

        var windowProxy = _manageUserProxy && details?.Capabilities
            ?.Contains("user-proxy-window-v1", StringComparer.Ordinal) == true;
        var request = new V1.ConnectRequest
        {
            // Описания нет (сервер удален) — запрос без сервера: служба откажет и остановит прежнее подключение.
            Server = definition?.ToContract(server.Id),
            Mode = settings.Mode.ToContract(),
            Protection = settings.ToContract(),
            Connection = settings.ToConnection(),
            Routing = settings.ToRouting(),
            AllowOtherVpn = _allowOtherVpn || settings.Protection.AllowOtherVpn,
            ForeignProxy = foreignProxy,
            UserProxyManagedByWindow = windowProxy,
        };
        try
        {
            // Ответ Connect не содержит снимка. После принятой попытки WatchStatus тоже может еще хранить прежнюю
            // ошибку: окно принимает решение сразу после await, поэтому актуальный статус читается при любом ответе.
            await _client.ConnectAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);
            var current = await _client.GetStatusAsync(new V1.GetStatusRequest(), headers: StatusHeaders(), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (IsCurrentIntent(server, settings, intent))
            {
                Apply(current.ToCore());
            }
        }
        catch (RpcException)
        {
            if (IsCurrentIntent(server, settings, intent))
            {
                Unreachable(server.Id, settings.Mode);
            }
        }
    }

    private bool IsCurrentIntent(ServerProfile server, AppSettings settings, long intent) =>
        !_stopping.IsCancellationRequested && intent == Volatile.Read(ref _connectIntent) && !ProtectionSync.Affects(settings, _settings())
        && (_selectedTarget is null || _selectedTarget()?.Id == server.Id);

    private async Task<ServiceDetails?> ConnectDetailsAsync(CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(ExternalProxyHandshakeTimeout, _time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping, deadline.Token);
        try
        {
            using var call = _client.GetServiceInfoAsync(new V1.GetServiceInfoRequest(), cancellationToken: stop.Token);
            return (await call.ResponseAsync.WaitAsync(stop.Token).ConfigureAwait(false)).ToCore();
        }
        catch (RpcException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
        }
    }

    private async Task RejectUnsupportedAsync(ServerProfile server, AppSettings settings, long intent, CancellationToken cancellationToken,
        string errorCode = ErrorCodes.ExternalProxyUnsupported)
    {
        using var deadline = new CancellationTokenSource(ExternalProxyHandshakeTimeout, _time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping, deadline.Token);
        try
        {
            // Старую сессию нужно действительно остановить; оба RPC разделяют один предел ожидания.
            using var disconnect = _client.DisconnectAsync(Disconnect(settings), cancellationToken: stop.Token);
            await disconnect.ResponseAsync.WaitAsync(stop.Token).ConfigureAwait(false);
            using var snapshot = _client.GetStatusAsync(new V1.GetStatusRequest(), headers: StatusHeaders(), cancellationToken: stop.Token);
            var stopped = await snapshot.ResponseAsync.WaitAsync(stop.Token).ConfigureAwait(false);
            if (IsCurrentIntent(server, settings, intent))
            {
                Apply(stopped.ToCore());
                LocalFailure(server.Id, settings.Mode, errorCode);
            }
        }
        catch (RpcException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsCurrentIntent(server, settings, intent))
            {
                Unreachable(server.Id, settings.Mode);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (IsCurrentIntent(server, settings, intent))
            {
                // Остановку не подтвердили: нельзя обещать отсутствие прежнего подключения.
                Unreachable(server.Id, settings.Mode);
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Системный прокси другой программы — «адрес:порт» для службы (она проверит, слушает ли его вход на этой машине); свой,
    /// скрипт автонастройки или прокси нет — пусто. На Linux и macOS его читает отдельная программа — в фоне.
    /// </summary>
    private async Task<string> ForeignProxyAsync(AppSettings settings)
    {
        if (_userProxy is not { } read)
        {
            return string.Empty;
        }

        var proxy = await Task.Run(read).ConfigureAwait(false);
        return proxy is { IsScript: false } && proxy.IsForeign(settings, ManagedUserProxyPort)
            ? ProxyAddress.Endpoint(proxy.Address) ?? string.Empty : string.Empty;
    }

    public async Task<ServiceDetails?> GetDetailsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return (await _client.GetServiceInfoAsync(new V1.GetServiceInfoRequest(), cancellationToken: cancellationToken).ConfigureAwait(false)).ToCore();
        }
        catch (RpcException)
        {
            return null;
        }
    }

    /// <summary>
    /// Лента сайта уходит службе как есть — проверяет ее служба. Служба без CheckForUpdate (старая) или без связи — null:
    /// окно скажет, что проверить не удалось.
    /// </summary>
    public async Task<UpdateOffer?> CheckForUpdateAsync(UpdateChannel channel, bool force, byte[]? siteFeed, CancellationToken cancellationToken = default)
    {
        try
        {
            var reply = await _client.CheckForUpdateAsync(new V1.CheckForUpdateRequest { Channel = channel.ToContract(), Force = force, SiteFeed = Feed(siteFeed) },
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return reply.ToCore();
        }
        catch (RpcException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            // Ответ не по контракту.
            return null;
        }
    }

    /// <summary>Служба без инспектора (старая) или без связи — null.</summary>
    public async Task<NetworkSnapshot?> InspectNetworkAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return (await _client.InspectNetworkAsync(new V1.InspectNetworkRequest(), cancellationToken: cancellationToken).ConfigureAwait(false)).ToCore();
        }
        catch (RpcException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            // Ответ не по контракту.
            return null;
        }
    }

    /// <summary>Служба без этого вызова (старая) или без связи — null.</summary>
    public async Task<AddressInfo?> DescribeAddressAsync(IPAddress address, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        try
        {
            return (await _client.DescribeAddressAsync(new V1.DescribeAddressRequest { Address = address.ToString() }, cancellationToken: cancellationToken)
                .ConfigureAwait(false)).ToCore();
        }
        catch (RpcException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            // Ответ не по контракту.
            return null;
        }
    }

    public async Task<SubscriptionDownload> DownloadSubscriptionAsync(Uri address, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        try
        {
            return (await _client.DownloadSubscriptionAsync(new V1.SubscriptionDownloadRequest { Address = address.AbsoluteUri },
                cancellationToken: cancellationToken).ConfigureAwait(false)).ToCore();
        }
        catch (RpcException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (RpcException) when (!cancellationToken.IsCancellationRequested)
        {
            // Старая служба или обрыв: прямой повтор запрещен.
            return SubscriptionDownload.Failed(DownloadFailure.Connection);
        }
    }

    /// <summary>Служба без этого вызова (старая) или без связи — null.</summary>
    public async Task<DelayBreakdown?> MeasureDelayAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var reply = await _client.MeasureDelayAsync(new V1.MeasureDelayRequest(), cancellationToken: cancellationToken).ConfigureAwait(false);
            return new DelayBreakdown(Positive(reply.ToServerMs), Positive(reply.ThroughServerMs), Positive(reply.NewConnectionMs),
                reply.MeasuredAt?.ToDateTimeOffset() ?? _time.GetUtcNow());
        }
        catch (RpcException)
        {
            return null;
        }

        static int? Positive(int value) => value > 0 ? value : null;
    }

    /// <summary>Служба без этого вызова (старая) или без связи — null.</summary>
    public async Task<InterferenceProbe?> CheckEntriesAsync(IReadOnlyList<string> addresses, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        try
        {
            var request = new V1.CheckEntriesRequest();
            request.Addresses.AddRange(addresses);
            var reply = await _client.CheckEntriesAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);
            return new InterferenceProbe([.. reply.Entries.Select(e => new EntryCheck(e.Address, e.Listens, e.Process.Length > 0 ? e.Process : null))],
                reply.Clients.ToCore());
        }
        catch (RpcException)
        {
            return null;
        }
    }

    /// <summary>Служба без этого вызова (старая) или без связи — null.</summary>
    public async Task<NetworkComparison?> CompareNetworkAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return (await _client.CompareNetworkAsync(new V1.CompareNetworkRequest(), cancellationToken: cancellationToken).ConfigureAwait(false)).ToCore();
        }
        catch (RpcException error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            NoteDiagnosticFailure("CompareNetwork", error);
            return null;
        }
        catch (ArgumentException error)
        {
            // Ответ не по контракту.
            cancellationToken.ThrowIfCancellationRequested();
            NoteDiagnosticFailure("CompareNetwork", error);
            return null;
        }
    }

    /// <summary>Служба без этого вызова (старая) или без связи — null; строки не по контракту пропускаются.</summary>
    public async Task<IReadOnlyList<NetworkConnection>?> ListConnectionsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var list = await _client.ListConnectionsAsync(new V1.ListConnectionsRequest(), cancellationToken: cancellationToken).ConfigureAwait(false);
            return [.. list.Connections.Select(c => c.ToCore()).OfType<NetworkConnection>()];
        }
        catch (RpcException)
        {
            return null;
        }
    }

    /// <summary>Служба без этого вызова (старая) или обрыв связи — поток кончается.</summary>
    public async IAsyncEnumerable<TrafficSample> WatchTrafficAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var call = _client.WatchTraffic(new V1.WatchTrafficRequest(), cancellationToken: cancellationToken);
        var stream = call.ResponseStream;
        while (true)
        {
            TrafficSample sample;
            try
            {
                if (!await stream.MoveNext(cancellationToken).ConfigureAwait(false))
                {
                    yield break;
                }

                sample = stream.Current.ToCore();
            }
            catch (RpcException)
            {
                yield break;
            }

            yield return sample;
        }
    }

    /// <summary>Служба без замеров (старая), отказ или обрыв связи — поток кончается; отмена окном — тоже.</summary>
    public async IAsyncEnumerable<ProbeStep> ProbeAsync(ProbeKind kind, string target, int port,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var call = _client.RunProbe(new V1.ProbeRequest { Kind = kind.ToContract(), Target = target, Port = port }, cancellationToken: cancellationToken);
        var stream = call.ResponseStream;
        while (true)
        {
            ProbeStep step;
            try
            {
                if (!await stream.MoveNext(cancellationToken).ConfigureAwait(false))
                {
                    yield break;
                }

                step = stream.Current.ToCore();
            }
            catch (RpcException)
            {
                yield break;
            }

            yield return step;
        }
    }

    /// <summary>Служба без этого вызова (старая) или без связи — ничего: IP останется прежним.</summary>
    public async Task MeasureIpAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _client.MeasureIpAsync(new V1.MeasureIpRequest(), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RpcException)
        {
            // Нет связи или старая служба.
        }
    }

    public async Task<PendingUpdate?> RestoreUpdateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var reply = await _client.RestoreUpdateAsync(new V1.RestoreUpdateRequest(), cancellationToken: cancellationToken).ConfigureAwait(false);
            return reply.Offer is not null && reply.Progress is not null
                ? new PendingUpdate(reply.Offer.ToCore(), reply.Progress.ToCore()) : null;
        }
        catch (RpcException)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public async IAsyncEnumerable<UpdateProgress> DownloadUpdateAsync(string version, byte[]? siteFeed,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var call = _client.DownloadUpdate(new V1.DownloadUpdateRequest { Version = version, SiteFeed = Feed(siteFeed) }, cancellationToken: cancellationToken);
        var stream = call.ResponseStream;
        while (true)
        {
            UpdateProgress progress;
            try
            {
                if (!await stream.MoveNext(cancellationToken).ConfigureAwait(false))
                {
                    yield break;
                }

                progress = stream.Current.ToCore();
            }
            catch (RpcException e)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    NoteDiagnosticFailure("DownloadUpdate", e, update: true);
                }

                progress = new UpdateProgress(0, 0, Error: e.StatusCode == StatusCode.Cancelled ? "связь со службой прервана" : e.Status.Detail)
                {
                    Retryable = true,
                };
            }
            catch (OperationCanceledException e)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    NoteDiagnosticFailure("DownloadUpdate", e, update: true);
                }

                progress = new UpdateProgress(0, 0, Error: "загрузка отменена") { Retryable = true };
            }

            yield return progress;
            if (progress.Ready || progress.Failed)
            {
                yield break;
            }
        }
    }

    // Ленты нет — пустое поле: служба ответит «ленты нет».
    private static Google.Protobuf.ByteString Feed(byte[]? siteFeed) =>
        siteFeed is null ? Google.Protobuf.ByteString.Empty : Google.Protobuf.ByteString.CopyFrom(siteFeed);

    public async Task<int?> InstallUpdateAsync(string version, CancellationToken cancellationToken = default)
    {
        try
        {
            var reply = await _client.InstallUpdateAsync(new V1.InstallUpdateRequest { Version = version }, cancellationToken: cancellationToken).ConfigureAwait(false);
            return reply.InstallerPid > 0 ? reply.InstallerPid : null;
        }
        catch (RpcException e)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                NoteDiagnosticFailure("InstallUpdate", e, update: true);
            }

            return null;
        }
    }

    public Task ConnectDespiteOtherVpnAsync(ServerProfile server, CancellationToken cancellationToken = default)
    {
        _allowOtherVpn = true;
        return ConnectAsync(server, cancellationToken);
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default) => DisconnectAsync(Disconnect(_settings()), cancellationToken);

    public async Task DropProtectionAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _connectIntent);
        _allowOtherVpn = false;
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            var reply = await _client.DisconnectAsync(Drop(), deadline: deadline, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!reply.NetworkRestored)
            {
                throw new IOException("Служба не подтвердила восстановление сети; может требоваться обновление службы");
            }
            var status = (await _client.GetStatusAsync(new V1.GetStatusRequest(), headers: StatusHeaders(), deadline: deadline,
                cancellationToken: cancellationToken).ConfigureAwait(false)).ToCore();
            Apply(status);
            if (status.State != ConnectionState.Off || status.StrictBlock)
            {
                throw new IOException("Служба не подтвердила снятие защиты");
            }
        }
        catch (RpcException e)
        {
            throw new IOException("Служба не подтвердила восстановление сети", e);
        }
    }

    private async Task DisconnectAsync(V1.DisconnectRequest request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _connectIntent);
        _allowOtherVpn = false;
        try
        {
            await _client.DisconnectAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);
            Apply((await _client.GetStatusAsync(new V1.GetStatusRequest(), headers: StatusHeaders(), cancellationToken: cancellationToken).ConfigureAwait(false)).ToCore());
        }
        catch (RpcException)
        {
            // Службы нет — и защиты через нее нет; состояние обновится, когда она вернется.
        }
    }

    /// <summary>Запрос отключения: в строгом режиме защита выключается, а сеть остается закрытой.</summary>
    public static V1.DisconnectRequest Disconnect(AppSettings settings) => new() { KeepBlock = ConnectionController.KeepsBlock(settings) };

    /// <summary>Запрос выключения без доступа к аккаунту: без <c>keep_block</c> — служба снимает и блок строгого режима.</summary>
    public static V1.DisconnectRequest Drop() => new() { KeepBlock = false };

    /// <summary>Пауза началась — в ответе службы есть срок; службы нет — паузы нет.</summary>
    public async Task<bool> PauseForCaptivePortalAsync(TimeSpan duration, CancellationToken cancellationToken = default)
    {
        try
        {
            var reply = await _client.PauseForCaptivePortalAsync(new V1.CaptivePauseRequest { Duration = Duration.FromTimeSpan(duration) },
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (reply.Until is not null)
            {
                Apply((await _client.GetStatusAsync(new V1.GetStatusRequest(), headers: StatusHeaders(), cancellationToken: cancellationToken).ConfigureAwait(false)).ToCore());
            }

            return reply.Until is not null;
        }
        catch (RpcException)
        {
            return false;
        }
    }

    public async Task ResumeProtectionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _client.PauseForCaptivePortalAsync(new V1.CaptivePauseRequest { Cancel = true }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            Apply((await _client.GetStatusAsync(new V1.GetStatusRequest(), headers: StatusHeaders(), cancellationToken: cancellationToken).ConfigureAwait(false)).ToCore());
        }
        catch (RpcException)
        {
        }
    }

    /// <summary>Отказ проверок не доказывает остановку VPN: состояние приходит отдельным потоком.</summary>
    public async Task<DiagnosticReport> RunChecksAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var report = await _client.RunChecksAsync(new V1.RunChecksRequest(), cancellationToken: cancellationToken).ConfigureAwait(false);
            return new DiagnosticReport(
                [.. report.Results
                    .Where(r => ContractMapping.ToCoreCheck(r.Id) is not null && r.State != V1.CheckState.Unspecified)
                    .Select(r => new DiagnosticResult(ContractMapping.ToCoreCheck(r.Id)!.Value, r.State.ToCore(), r.Reason is { Length: > 0 } reason ? reason : null))],
                report.FinishedAt?.ToDateTimeOffset() ?? _time.GetUtcNow());
        }
        catch (RpcException error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            NoteDiagnosticFailure("RunChecks", error);
            var reason = error.StatusCode switch
            {
                StatusCode.Unimplemented => "unsupported",
                StatusCode.DeadlineExceeded or StatusCode.Cancelled => "timeout",
                StatusCode.Unavailable => "service_no_reply",
                StatusCode.Unauthenticated or StatusCode.PermissionDenied => "access_denied",
                _ => "check_failed",
            };
            return FailedChecks(reason);
        }
        catch (ArgumentException error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            NoteDiagnosticFailure("RunChecks", error);
            return FailedChecks("check_failed");
        }
    }

    private DiagnosticReport FailedChecks(string reason) => new([.. System.Enum.GetValues<DiagnosticCheck>()
        .Where(check => check != DiagnosticCheck.VirtualMachines || OperatingSystem.IsWindows())
        .Select(check => new DiagnosticResult(check, CheckState.Warning, reason))], _time.GetUtcNow());

    // Содержимое исключения RPC может включать адреса или ключи. В экспорт попадают только операция и код/тип.
    private void NoteDiagnosticFailure(string operation, Exception error, bool update = false)
    {
        var detail = error is RpcException rpc ? $"RPC {rpc.StatusCode}"
            : $"{error.GetType().Name}, HResult=0x{error.HResult:X8}";
        var message = $"{(update ? "Обновление" : "Проверка")} {operation}: {detail}";
        JournalEntry entry;
        lock (_gate)
        {
            if (_journal.Count > 0 && _journal[^1].Message == message)
            {
                return;
            }

            entry = new JournalEntry(_time.GetUtcNow(), JournalLevel.Warning, "window", message);
            _journal.Add(entry);
            TrimJournal();
        }

        JournalAdded?.Invoke(this, entry);
    }

    public async Task<IReadOnlyDictionary<string, LatencyResult>> MeasureLatencyAsync(IReadOnlyList<string> serverIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serverIds);
        cancellationToken.ThrowIfCancellationRequested();
        var settings = _settings();
        if (settings.AccountSignedOut || settings.AccountNetworkResetPending)
        {
            return new Dictionary<string, LatencyResult>();
        }
        var request = new V1.MeasureLatencyRequest { Connection = settings.ToConnection() };
        foreach (var id in serverIds.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_definitions(id) is { } definition)
            {
                request.Targets.Add(new V1.LatencyTarget { Id = id, Host = definition.Host, Port = (uint)definition.Port, Server = definition.ToContract(id) });
            }
        }

        var unavailable = await RemoveUnsupportedLatencyTargetsAsync(request, cancellationToken).ConfigureAwait(false);
        if (_settings().AccountSignedOut || _settings().AccountNetworkResetPending)
        {
            return new Dictionary<string, LatencyResult>();
        }
        if (request.Targets.Count == 0)
        {
            return unavailable;
        }

        try
        {
            var reply = await _client.MeasureLatencyAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (_settings().AccountSignedOut || _settings().AccountNetworkResetPending)
            {
                return new Dictionary<string, LatencyResult>();
            }
            var known = request.Targets.Select(target => target.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var result in reply.Results)
            {
                if (IsValidLatency(result) && known.Remove(result.Id))
                {
                    unavailable[result.Id] = result.ToCore();
                }
            }
            return unavailable;
        }
        catch (RpcException)
        {
            return unavailable;
        }
    }

    public async IAsyncEnumerable<KeyValuePair<string, LatencyResult>> MeasureLatencyProgressAsync(IReadOnlyList<string> serverIds,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serverIds);
        cancellationToken.ThrowIfCancellationRequested();
        var settings = _settings();
        if (settings.AccountSignedOut || settings.AccountNetworkResetPending)
        {
            yield break;
        }
        var request = new V1.MeasureLatencyRequest { Connection = settings.ToConnection() };
        foreach (var id in serverIds.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_definitions(id) is { } definition)
            {
                request.Targets.Add(new V1.LatencyTarget { Id = id, Host = definition.Host, Port = (uint)definition.Port, Server = definition.ToContract(id) });
            }
        }

        var unavailable = await RemoveUnsupportedLatencyTargetsAsync(request, cancellationToken).ConfigureAwait(false);
        if (_settings().AccountSignedOut || _settings().AccountNetworkResetPending)
        {
            yield break;
        }
        foreach (var item in unavailable)
        {
            yield return item;
        }
        if (request.Targets.Count == 0)
        {
            yield break;
        }

        var known = request.Targets.Select(target => target.Id).ToHashSet(StringComparer.Ordinal);
        var legacy = false;
        using (var call = _client.MeasureLatencyProgress(request, cancellationToken: cancellationToken))
        {
            while (true)
            {
                if (_settings().AccountSignedOut || _settings().AccountNetworkResetPending)
                {
                    yield break;
                }
                V1.LatencyResult item;
                try
                {
                    if (!await call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false))
                    {
                        yield break;
                    }
                    item = call.ResponseStream.Current;
                }
                catch (RpcException error) when (error.StatusCode == StatusCode.Unimplemented)
                {
                    legacy = true;
                    break;
                }
                catch (RpcException error) when (cancellationToken.IsCancellationRequested)
                {
                    // gRPC завершает отмененный поток RpcException, а каталог ожидает обычную отмену.
                    // Смена сервера во время замера не должна уронить команду окна.
                    throw new OperationCanceledException("Замер серверов отменен", error, cancellationToken);
                }
                catch (RpcException)
                {
                    yield break;
                }

                if (_settings().AccountSignedOut || _settings().AccountNetworkResetPending)
                {
                    yield break;
                }
                if (IsValidLatency(item) && known.Remove(item.Id))
                {
                    yield return new KeyValuePair<string, LatencyResult>(item.Id, item.ToCore());
                }
            }
        }

        if (legacy)
        {
            foreach (var item in await MeasureLatencyAsync([.. request.Targets.Select(target => target.Id)], cancellationToken).ConfigureAwait(false))
            {
                yield return item;
            }
        }
    }

    private static bool IsValidLatency(V1.LatencyResult result) => result.Reachable
        || result.Failure is V1.LatencyFailure.Unsupported or V1.LatencyFailure.NoResponse or V1.LatencyFailure.CoreFailed;

    private async Task<Dictionary<string, LatencyResult>> RemoveUnsupportedLatencyTargetsAsync(V1.MeasureLatencyRequest request, CancellationToken cancellationToken)
    {
        var extended = request.Targets.Where(target => target.Server?.Transport?.ExtraJson is { Length: > 0 }
            || target.Server?.Vless?.Encryption is { Length: > 0 } encryption && encryption != "none").ToArray();
        var unavailable = new Dictionary<string, LatencyResult>(StringComparer.Ordinal);
        if (extended.Length == 0)
        {
            return unavailable;
        }
        var details = await ConnectDetailsAsync(cancellationToken).ConfigureAwait(false);
        if (details?.Capabilities?.Contains("extended-transports-v1", StringComparer.Ordinal) == true)
        {
            return unavailable;
        }
        foreach (var target in extended)
        {
            request.Targets.Remove(target);
            unavailable[target.Id] = new LatencyResult(null, details is null ? LatencyFailure.CoreFailed : LatencyFailure.Unsupported,
                CheckedAt: _time.GetUtcNow());
        }
        return unavailable;
    }

    public void Dispose()
    {
        Interlocked.Increment(ref _connectIntent);
        _stop.Cancel();
        _channel.Dispose();
        _stop.Dispose();
    }

    /// <summary>
    /// Служба не ответила на Connect — «Подключение» и сразу «Ошибка» с кодом «служба не запущена»:
    /// так интерфейс показывает причину, а следующее нажатие снова подключает.
    /// </summary>
    private void Unreachable(string serverId, ConnectionMode mode)
    {
        ConnectionStatus status;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var current = _status with { Mode = mode, ServerId = serverId };
            if (!ConnectionStateMachine.CanMove(current.State, ConnectionState.Error))
            {
                current = current.MoveTo(ConnectionState.Connecting, now);
            }

            status = _status = NoService((current with { ErrorCode = ErrorCodes.ServiceNotRunning }).MoveTo(ConnectionState.Error, now));
        }

        StatusChanged?.Invoke(this, status);
    }

    /// <summary>Локальный отказ после подтвержденного отключения старой службы, без выдуманной сетевой пробы.</summary>
    private void LocalFailure(string serverId, ConnectionMode mode, string code)
    {
        ConnectionStatus status;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var current = _status with { Mode = mode, ServerId = serverId };
            if (!ConnectionStateMachine.CanMove(current.State, ConnectionState.Error))
            {
                current = current.MoveTo(ConnectionState.Connecting, now);
            }

            status = _status = (current with { ErrorCode = code }).MoveTo(ConnectionState.Error, now);
        }

        StatusChanged?.Invoke(this, status);
    }

    private async Task WatchStatusAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                using var call = _client.WatchStatus(new V1.WatchStatusRequest(), headers: StatusHeaders(), cancellationToken: _stopping);
                while (await call.ResponseStream.MoveNext(_stopping).ConfigureAwait(false))
                {
                    Apply(call.ResponseStream.Current.ToCore());
                }
            }
            catch (RpcException)
            {
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                // Клиент закрыт.
                return;
            }

            Lost();
            await Pause().ConfigureAwait(false);
        }
    }

    private void Apply(ConnectionStatus status)
    {
        lock (_gate)
        {
            if (_lastServiceSince is { } known && status.Since < known)
            {
                return;
            }

            if (_receivedStatus && status == _status)
            {
                return;
            }

            _status = status;
            _receivedStatus = true;
            _lastServiceSince = status.Since;
            if (status is { UserProxyManagedByWindow: true, LocalProxyPort: > 0 and var activePort })
            {
                Volatile.Write(ref _ownedProxyPort, activePort);
            }
            else if (status.State is ConnectionState.Off or ConnectionState.Connected || status.IsPaused)
            {
                Volatile.Write(ref _ownedProxyPort, 0);
            }
        }

        StatusChanged?.Invoke(this, status);
        if (status.State == ConnectionState.Connected && _userProxy is not null && Interlocked.Exchange(ref _watchingProxy, 1) == 0)
        {
            _ = WatchProxyAsync();
        }
    }

    /// <summary>
    /// Пока «Защищено» — системный прокси пользователя: поставила его другая программа (VPN- или прокси-клиент, включенный
    /// рядом) — служба проверит, слушает ли его вход другая программа, и остановит подключение (решение 511). Разрешена работа
    /// рядом с другим VPN — не смотрит.
    /// </summary>
    private async Task WatchProxyAsync()
    {
        try
        {
            while (Status.State == ConnectionState.Connected)
            {
                await Task.Delay(_proxyWatch, _time, _stopping).ConfigureAwait(false);
                var settings = _settings();
                if (Status.State != ConnectionState.Connected || _allowOtherVpn || settings.Protection.AllowOtherVpn)
                {
                    continue;
                }

                if (await ForeignProxyAsync(settings).ConfigureAwait(false) is { Length: > 0 } address)
                {
                    await ReportForeignProxyAsync(address).ConfigureAwait(false);
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or IOException or UnauthorizedAccessException
            or System.Security.SecurityException or InvalidOperationException)
        {
            // Окно закрывается или настройку не прочитать — посмотрим при следующем «Защищено».
        }
        finally
        {
            Volatile.Write(ref _watchingProxy, 0);
        }

        // Пока цикл выходил, могло прийти новое «Защищено».
        if (!_stopping.IsCancellationRequested && Status.State == ConnectionState.Connected && Interlocked.Exchange(ref _watchingProxy, 1) == 0)
        {
            _ = WatchProxyAsync();
        }
    }

    /// <summary>Сказать службе о системном прокси другой программы; служба старая (нет вызова) или не отвечает — ничего.</summary>
    private async Task ReportForeignProxyAsync(string address)
    {
        try
        {
            await _client.ReportForeignProxyAsync(new V1.ForeignProxyReport { Address = address }, cancellationToken: _stopping).ConfigureAwait(false);
        }
        catch (RpcException)
        {
            // Служба прежней версии или без связи — подключение идет как было.
        }
    }

    /// <summary>
    /// Поток состояния оборвался: защита через службу больше не подтверждена — «Ошибка» с кодом
    /// «служба не запущена». «Выключено» и уже ошибка не меняются; вернется служба — придет ее состояние.
    /// </summary>
    private void Lost()
    {
        ConnectionStatus status;
        lock (_gate)
        {
            if (_stopping.IsCancellationRequested || _status.State is ConnectionState.Off or ConnectionState.Error)
            {
                return;
            }

            status = _status = NoService((_status with { ErrorCode = ErrorCodes.ServiceNotRunning }).MoveTo(ConnectionState.Error, _time.GetUtcNow()));
        }

        StatusChanged?.Invoke(this, status);
    }

    /// <summary>Что делает служба, неизвестно — окно не обещает защиту: проверки как при выключенной.</summary>
    private static ConnectionStatus NoService(ConnectionStatus status) => status with { Protection = ProtectionChecks.For(ConnectionState.Off) };

    /// <summary>
    /// Журнал службы не идет — в журнал окна строка, почему: иначе «Проверка» и отчет показывают пустой журнал, а «служба
    /// не отвечает» без причины (у пользователя на Windows 2026-10-29). Та же причина подряд — одной строкой.
    /// </summary>
    private void NoteUnreachable(RpcException e)
    {
        var detail = e.Status.Detail is { Length: > 200 } text ? text[..200] : e.Status.Detail;
        var message = $"Нет связи со службой: {e.StatusCode} — {detail}";
        JournalEntry entry;
        lock (_gate)
        {
            if (_journal.Count > 0 && _journal[^1].Message == message)
            {
                return;
            }

            entry = new JournalEntry(_time.GetUtcNow(), JournalLevel.Warning, "window", message);
            _journal.Add(entry);
            TrimJournal();
        }

        JournalAdded?.Invoke(this, entry);
    }

    /// <summary>
    /// Журнал окна — не длиннее <see cref="JournalLimit"/>: уходит самая старая обычная запись, а ошибки и предупреждения
    /// остаются, пока обычных хватает. При подробном «Журнале ядра» события ядер за минуту вытесняли ошибку первой попытки
    /// подключения, и отчет ее уже не показывал (у пользователя на Windows 2026-10-31). Вызывать под _gate.
    /// </summary>
    private void TrimJournal()
    {
        while (_journal.Count > JournalLimit)
        {
            var oldest = _journal.FindIndex(e => !e.IsProblem());
            _journal.RemoveAt(oldest < 0 ? 0 : oldest);
        }
    }

    private async Task WatchLogAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                using var call = _client.WatchLog(new V1.WatchLogRequest { Tail = JournalLimit }, cancellationToken: _stopping);
                lock (_gate)
                {
                    // Хвост журнала приходит заново после каждого переподключения.
                    _journal.Clear();
                }

                while (await call.ResponseStream.MoveNext(_stopping).ConfigureAwait(false))
                {
                    var entry = call.ResponseStream.Current;
                    var journal = new JournalEntry(entry.Time?.ToDateTimeOffset() ?? _time.GetUtcNow(),
                        entry.Level == V1.LogLevel.Unspecified ? JournalLevel.Info : entry.Level.ToCore(), entry.Source, entry.Message);
                    lock (_gate)
                    {
                        _journal.Add(journal);
                        TrimJournal();
                    }

                    JournalAdded?.Invoke(this, journal);
                }
            }
            catch (RpcException e)
            {
                NoteUnreachable(e);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                // Клиент закрыт.
                return;
            }

            await Pause().ConfigureAwait(false);
        }
    }

    private async Task Pause()
    {
        try
        {
            await Task.Delay(Retry, _time, _stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }
}
