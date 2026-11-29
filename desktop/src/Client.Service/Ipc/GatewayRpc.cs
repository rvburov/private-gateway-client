using System.Threading.Channels;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Hosting;
using PrivateGateway.Client.Contracts;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Core.Inspector;
using PrivateGateway.Client.Service.Updates;
using V1 = PrivateGateway.Client.Contracts.V1;

namespace PrivateGateway.Client.Service.Ipc;

/// <summary>
/// gRPC-обертка над <see cref="Gateway"/>, <see cref="ServiceJournal"/>, <see cref="UpdateChecker"/> и <see cref="UpdateInstaller"/>: перевод контракта,
/// потоки WatchStatus и WatchLog. Сама ничего не решает — решает служба. Служба останавливается — потоки
/// закрываются сразу: интерфейс узнает об этом без ожидания и остановка не ждет окон.
/// </summary>
public sealed class GatewayRpc(
    Gateway gateway, ServiceJournal journal, V1.ServiceInfo info, UpdateChecker updates, UpdateInstaller installer, IHostApplicationLifetime lifetime)
    : V1.GatewayService.GatewayServiceBase
{
    /// <summary>Как часто служба шлет счетчики трафика.</summary>
    public static readonly TimeSpan TrafficEvery = TimeSpan.FromSeconds(1);

    public override Task<V1.ServiceInfo> GetServiceInfo(V1.GetServiceInfoRequest request, ServerCallContext context) => Task.FromResult(info);

    public override async Task<V1.SubscriptionDownloadReply> DownloadSubscription(V1.SubscriptionDownloadRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Address.Length > 8192 || !Uri.TryCreate(request.Address, UriKind.Absolute, out var address)
            || address.Scheme is not ("https" or "http"))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Нужен адрес подписки http(s)"));
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, lifetime.ApplicationStopping);
        return (await gateway.DownloadSubscriptionAsync(address, stop.Token).ConfigureAwait(false)).ToContract();
    }

    public override Task<V1.Status> GetStatus(V1.GetStatusRequest request, ServerCallContext context) =>
        Task.FromResult(StatusForClient(gateway.Status, SupportsLocalFilter(context)));

    /// <summary>Старое окно видит отсутствие VPN-защиты, а не ложное зеленое состояние фильтра.</summary>
    public static V1.Status StatusForClient(ConnectionStatus status, bool supportsLocalFilter)
    {
        ArgumentNullException.ThrowIfNull(status);
        return status.LocalSiteFilter && !supportsLocalFilter && status.State != ConnectionState.Off
            ? (status with
            {
                State = ConnectionState.Error,
                Mode = ConnectionMode.Proxy,
                LocalSiteFilter = false,
                ErrorCode = ErrorCodes.LocalFilterClientUnsupported,
                ServerId = null,
                StrictBlock = false,
                CaptivePauseUntil = null,
                LocalProxyPort = null,
                UserProxyManagedByWindow = false,
                Protection = ProtectionChecks.For(ConnectionState.Off, ConnectionMode.Proxy),
            }).ToContract()
            : status.ToContract();
    }

    private static bool SupportsLocalFilter(ServerCallContext context) => context?.RequestHeaders.Any(header =>
        header.Key == GatewayCapabilities.Header && header.Value == GatewayCapabilities.LocalSiteFilter) == true;

    /// <summary>Сначала текущее состояние, потом каждое новое — пока интерфейс слушает.</summary>
    public override async Task WatchStatus(V1.WatchStatusRequest request, IServerStreamWriter<V1.Status> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, lifetime.ApplicationStopping);
        var (current, updates) = gateway.Watch(stop.Token);
        try
        {
            await responseStream.WriteAsync(StatusForClient(current, SupportsLocalFilter(context)), stop.Token).ConfigureAwait(false);
            await foreach (var status in updates.ReadAllAsync(stop.Token).ConfigureAwait(false))
            {
                await responseStream.WriteAsync(StatusForClient(status, SupportsLocalFilter(context)), stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Интерфейс закрылся или служба останавливается.
        }
        finally
        {
            // Подписка снимается и тогда, когда запись оборвалась ошибкой.
            await stop.CancelAsync().ConfigureAwait(false);
        }
    }

    public override Task<V1.ConnectReply> Connect(V1.ConnectRequest request, ServerCallContext context) =>
        gateway.ConnectAsync(request, context?.CancellationToken ?? default);

    public override Task<V1.ConnectReply> StartSiteFilter(V1.ConnectRequest request, ServerCallContext context) =>
        gateway.StartSiteFilterAsync(request, context?.CancellationToken ?? default);

    public override Task<V1.BlockedSitesReply> GetBlockedSites(V1.GetBlockedSitesRequest request, ServerCallContext context)
    {
        var reply = new V1.BlockedSitesReply();
        reply.Sites.AddRange(gateway.GetBlockedSites().Select(site => new V1.BlockedSite
        {
            Host = site.Host,
            Count = (uint)site.Count,
            LastSeen = Timestamp.FromDateTimeOffset(site.LastSeen),
        }));
        return Task.FromResult(reply);
    }

    public override async Task<V1.DisconnectReply> Disconnect(V1.DisconnectRequest request, ServerCallContext context)
    {
        await gateway.DisconnectAsync(request?.KeepBlock == true, context?.CancellationToken ?? default).ConfigureAwait(false);
        return new V1.DisconnectReply { NetworkRestored = request?.KeepBlock != true };
    }

    public override Task<V1.MeasureLatencyReply> MeasureLatency(V1.MeasureLatencyRequest request, ServerCallContext context) =>
        gateway.MeasureLatencyAsync(request, context?.CancellationToken ?? default);

    public override async Task MeasureLatencyProgress(V1.MeasureLatencyRequest request, IServerStreamWriter<V1.LatencyResult> responseStream,
        ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, lifetime.ApplicationStopping);
        await foreach (var result in gateway.MeasureLatencyProgressAsync(request, stop.Token).ConfigureAwait(false))
        {
            await responseStream.WriteAsync(result, stop.Token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Лента сайта — данные окна, которые служба проверяет сама (подписи манифестов, адрес файлов). Канал не задан —
    /// ошибка окна: служба не угадывает, какие выпуски ему нужны.
    /// </summary>
    public override Task<V1.UpdateOffer> CheckForUpdate(V1.CheckForUpdateRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Channel == V1.UpdateChannel.Unspecified)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Канал обновлений не задан"));
        }

        // Ставит установленная служба программы из установщика — и только выпуск, на файл которого сайт дал ссылку.
        var offer = updates.Check(request.Channel.ToCore(), request.SiteFeed.Span);
        return Task.FromResult((offer with { Installable = offer.Installable && installer.Kind is not null }).ToContract());
    }

    /// <summary>
    /// Скачать то, что служба сама нашла последней проверкой (обновление или откат); другая версия — отказ. Ссылка на файл —
    /// из свежей ленты окна, сверка — с найденным манифестом.
    /// </summary>
    public override async Task DownloadUpdate(V1.DownloadUpdateRequest request, IServerStreamWriter<V1.UpdateDownload> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseStream);
        var cancellation = context?.CancellationToken ?? default;
        if (updates.Found?.Version != request.Version && updates.Rollback?.Version != request.Version && updates.Pending?.Version != request.Version)
        {
            await responseStream.WriteAsync(new V1.UpdateDownload { Error = "сначала проверьте обновления: служба не находила " + request.Version }, cancellation)
                .ConfigureAwait(false);
            return;
        }

        var url = installer.Kind is { } kind ? updates.Link(request.Version, kind.Asset, request.SiteFeed.Span) : null;
        if (Known(request.Version) is not { } manifest)
        {
            await responseStream.WriteAsync(new V1.UpdateDownload { Error = "обновление не подтверждено свежей лентой — проверьте обновления" }, cancellation)
                .ConfigureAwait(false);
            return;
        }

        if (!request.SiteFeed.IsEmpty && url is null)
        {
            await responseStream.WriteAsync(new V1.UpdateDownload { Error = "нет ссылки на разрешенный файл в ленте сайта — проверьте обновления" }, cancellation)
                .ConfigureAwait(false);
            return;
        }
        await foreach (var progress in installer.DownloadAsync(manifest, url,
            () => updates.RememberDownload(manifest.Version, installer.StateFolder), cancellation).ConfigureAwait(false))
        {
            await responseStream.WriteAsync(progress.ToContract(), cancellation).ConfigureAwait(false);
        }
    }

    public override Task<V1.PendingUpdateReply> RestoreUpdate(V1.RestoreUpdateRequest request, ServerCallContext context)
    {
        var pending = updates.RestoreDownload(installer);
        return Task.FromResult(pending is null ? new V1.PendingUpdateReply()
            : new V1.PendingUpdateReply { Offer = pending.Offer.ToContract(), Progress = pending.Progress.ToContract() });
    }

    /// <summary>Поставить скачанное обновление (или откат) той версии, что служба нашла; ответ — номер процесса установщика.</summary>
    public override Task<V1.InstallUpdateReply> InstallUpdate(V1.InstallUpdateRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Known(request.Version) is not { } manifest)
        {
            return Task.FromResult(new V1.InstallUpdateReply { Error = "служба не находила " + request.Version });
        }

        try
        {
            return Task.FromResult(new V1.InstallUpdateReply { InstallerPid = installer.Install(manifest) });
        }
        catch (IOException e)
        {
            journal.Add(JournalLevel.Warning, "update", $"Обновление {manifest.Version} не поставлено: {e.Message}");
            return Task.FromResult(new V1.InstallUpdateReply { Error = e.Message });
        }
    }

    // Найденное обновление или прежняя версия для отката — только то, что служба сама нашла и проверила.
    private Core.Updates.UpdateManifest? Known(string version) => updates.Authorized(version);

    /// <summary>Защиту служба применит при следующем подключении: в режиме прокси менять на ходу нечего.</summary>
    public override Task<V1.ApplyProtectionReply> ApplyProtection(V1.ProtectionSettings request, ServerCallContext context) =>
        Task.FromResult(new V1.ApplyProtectionReply());

    /// <summary>
    /// Пауза для входа в Wi-Fi (в «Защищено», «Блокировке», «Подключении», «Переподключении» и «Ошибке», где сеть закрыта) или
    /// «Вернуть защиту» / «Закрыть сеть» (<c>cancel</c>); паузы не вышло — ответ без срока.
    /// </summary>
    public override async Task<V1.CaptivePauseReply> PauseForCaptivePortal(V1.CaptivePauseRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Cancel)
        {
            await gateway.ResumeAsync(context?.CancellationToken ?? default).ConfigureAwait(false);
            return new V1.CaptivePauseReply();
        }

        var until = await gateway.PauseAsync(request.Duration?.ToTimeSpan() ?? TimeSpan.Zero, context?.CancellationToken ?? default)
            .ConfigureAwait(false);
        return new V1.CaptivePauseReply { Until = until is { } at ? Timestamp.FromDateTimeOffset(at) : null };
    }

    // Снимок сети читает ОС: чтение маршрутов внешней программой — не в потоке Kestrel.
    public override Task<V1.NetworkSnapshot> InspectNetwork(V1.InspectNetworkRequest request, ServerCallContext context) =>
        Task.Run(() => gateway.InspectNetwork().ToContract(), context.CancellationToken);

    /// <summary>Только IP: имя или пустая строка — отказ, служба не ищет адрес по имени ради окна.</summary>
    public override async Task<V1.AddressInfo> DescribeAddress(V1.DescribeAddressRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!System.Net.IPAddress.TryParse(request.Address, out var address))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Не адрес IP"));
        }

        return (await gateway.DescribeAddressAsync(address, context?.CancellationToken ?? default).ConfigureAwait(false)).ToContract();
    }

    /// <summary>
    /// Узел — только IP или имя хоста (<see cref="ProbeTarget.Normalize"/>), порт TCP и TLS — 1–65535; другое — отказ:
    /// служба не принимает ни команд, ни адресов с путями.
    /// </summary>
    public override async Task RunProbe(V1.ProbeRequest request, IServerStreamWriter<V1.ProbeStep> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseStream);
        if (request.Kind == V1.ProbeKind.Unspecified || ProbeTarget.Normalize(request.Target) is not { } target
            || request.Kind is V1.ProbeKind.Tcp or V1.ProbeKind.Tls && request.Port is < 1 or > ProbeTarget.MaxPort)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Замер, узел или порт не заданы"));
        }

        var cancellation = context?.CancellationToken ?? default;
        await foreach (var step in gateway.ProbeAsync(request.Kind.ToCore(), target, request.Port, cancellation).ConfigureAwait(false))
        {
            await responseStream.WriteAsync(step.ToContract(), cancellation).ConfigureAwait(false);
        }
    }

    // Сокеты читает ОС (на macOS — внешняя программа): не в потоке Kestrel.
    public override Task<V1.ConnectionList> ListConnections(V1.ListConnectionsRequest request, ServerCallContext context) =>
        Task.Run(() =>
        {
            var list = new V1.ConnectionList();
            list.Connections.AddRange(gateway.ListConnections().Select(c => c.ToContract()));
            return list;
        }, context.CancellationToken);

    /// <summary>Счетчики раз в секунду, пока окно слушает; служба останавливается — поток закрывается.</summary>
    public override async Task WatchTraffic(V1.WatchTrafficRequest request, IServerStreamWriter<V1.TrafficSample> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, lifetime.ApplicationStopping);
        try
        {
            while (true)
            {
                await responseStream.WriteAsync(gateway.TrafficNow().ToContract(), stop.Token).ConfigureAwait(false);
                await Task.Delay(TrafficEvery, stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Окно закрыло страницу или служба останавливается.
        }
    }

    public override async Task<V1.NetworkComparison> CompareNetwork(V1.CompareNetworkRequest request, ServerCallContext context) =>
        (await gateway.CompareNetworkAsync(context?.CancellationToken ?? default).ConfigureAwait(false)).ToContract();

    public override async Task<V1.CheckEntriesReply> CheckEntries(V1.CheckEntriesRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (entries, clients) = await gateway.CheckEntriesAsync(request.Addresses, context?.CancellationToken ?? default).ConfigureAwait(false);
        var reply = new V1.CheckEntriesReply();
        reply.Entries.AddRange(entries.Select(e => new V1.EntryCheck { Address = e.Address, Listens = e.Listens, Process = e.Process ?? string.Empty }));
        reply.Clients.AddRange(clients.Select(c => c.ToContract()));
        return reply;
    }

    public override Task<V1.ForeignProxyReply> ReportForeignProxy(V1.ForeignProxyReport request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.FromResult(new V1.ForeignProxyReply { Stopped = gateway.ForeignProxyAppeared(request.Address) });
    }

    public override async Task<V1.DelayBreakdown> MeasureDelay(V1.MeasureDelayRequest request, ServerCallContext context)
    {
        var delay = await gateway.MeasureDelayAsync(context?.CancellationToken ?? default).ConfigureAwait(false);
        return new V1.DelayBreakdown
        {
            ToServerMs = delay.ToServerMs ?? 0,
            ThroughServerMs = delay.ThroughServerMs ?? 0,
            NewConnectionMs = delay.NewConnectionMs ?? 0,
            MeasuredAt = Timestamp.FromDateTimeOffset(delay.MeasuredAt),
        };
    }

    public override async Task<V1.MeasureIpReply> MeasureIp(V1.MeasureIpRequest request, ServerCallContext context)
    {
        await gateway.MeasureIpAsync().ConfigureAwait(false);
        return new V1.MeasureIpReply();
    }

    /// <summary>
    /// Проверки «Проверки»: служба и ядро, весь трафик и блок — по состоянию, IP для сайтов, IPv6 и DNS — замером
    /// (<see cref="Gateway.CheckExitAsync"/>, <see cref="Gateway.CheckIpv6Async"/>, <see cref="Gateway.CheckDnsAsync"/>), другие VPN —
    /// по маршрутам.
    /// </summary>
    public override async Task<V1.CheckReport> RunChecks(V1.RunChecksRequest request, ServerCallContext context)
    {
        var cancellationToken = context?.CancellationToken ?? default;
        var started = gateway.CaptureDiagnosticSnapshot();
        // Отказы независимы: например, недоступная проба IPv6 не скрывает работающую службу и результат IPv4.
        Task<(CheckState State, string? Reason)> Probe(string operation, Func<Task<(CheckState State, string? Reason)>> run) =>
            DiagnosticFailure.RunAsync(journal, operation, run,
                error => (CheckState.Warning, (string?)DiagnosticFailure.Reason(error)), cancellationToken);

        var probes = await Task.WhenAll(
            Probe("exit_ip", () => gateway.CheckExitAsync(cancellationToken: cancellationToken)),
            Probe("ipv6", () => gateway.CheckIpv6Async(cancellationToken)),
            Probe("dns", () => gateway.CheckDnsAsync(cancellationToken))).ConfigureAwait(false);
        var other = DiagnosticFailure.Run<(IReadOnlyList<string>? Adapters, string? Reason)>(journal, "other_vpn",
            () => (gateway.DiagnosticOtherVpnAdapters(), null), error => (null, DiagnosticFailure.Reason(error)), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var status = gateway.Status;
        var sameSession = gateway.IsDiagnosticSnapshotCurrent(started);
        var (exitState, exitReason) = sameSession ? probes[0] : (CheckState.Warning, "session_changed");
        var (ipv6State, ipv6Reason) = sameSession ? probes[1] : (CheckState.Warning, "session_changed");
        var (dnsState, dnsReason) = sameSession ? probes[2] : (CheckState.Warning, "session_changed");
        var report = new V1.CheckReport { FinishedAt = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow) };
        report.Results.Add(new V1.CheckResult { Id = DiagnosticCheck.Service.ToContractId(), State = V1.CheckState.Ok });
        report.Results.Add(new V1.CheckResult
        {
            Id = DiagnosticCheck.Core.ToContractId(),
            State = status.State switch
            {
                ConnectionState.Connected => V1.CheckState.Ok,
                ConnectionState.Connecting or ConnectionState.Reconnecting => V1.CheckState.Waiting,
                ConnectionState.Error when status.ErrorCode == ErrorCodes.KillSwitchFailed
                    && status.Protection.KillSwitch == CheckState.Warning => V1.CheckState.Warning,
                ConnectionState.Error or ConnectionState.Blocked => V1.CheckState.Stopped,
                _ => V1.CheckState.Off,
            },
        });
        report.Results.Add(new V1.CheckResult
        {
            Id = DiagnosticCheck.AllTraffic.ToContractId(),
            State = status.Protection.AllTraffic.ToContract(),
            Reason = status.Mode == ConnectionMode.Proxy ? "system_proxy" : gateway.AllTrafficReason ?? string.Empty,
        });
        report.Results.Add(new V1.CheckResult { Id = DiagnosticCheck.KillSwitch.ToContractId(), State = status.Protection.KillSwitch.ToContract() });
        if (OperatingSystem.IsWindows())
        {
            var machines = gateway.VirtualMachines;
            report.Results.Add(new V1.CheckResult
            {
                Id = DiagnosticCheck.VirtualMachines.ToContractId(), State = machines.State.ToContract(), Reason = machines.Reason,
            });
        }
        report.Results.Add(new V1.CheckResult { Id = DiagnosticCheck.Dns.ToContractId(), State = dnsState.ToContract(), Reason = dnsReason ?? string.Empty });
        report.Results.Add(new V1.CheckResult { Id = DiagnosticCheck.Ipv6.ToContractId(), State = ipv6State.ToContract(), Reason = ipv6Reason ?? string.Empty });
        report.Results.Add(new V1.CheckResult { Id = DiagnosticCheck.ExitIp.ToContractId(), State = exitState.ToContract(), Reason = exitReason ?? string.Empty });
        report.Results.Add(new V1.CheckResult
        {
            Id = DiagnosticCheck.OtherVpn.ToContractId(),
            State = sameSession && other.Adapters is { Count: 0 } ? V1.CheckState.Ok : V1.CheckState.Warning,
            Reason = !sameSession ? "session_changed" : other.Reason ?? (other.Adapters is null ? "incomplete"
                : other.Adapters.Count == 0 ? string.Empty : "vpn_adapter"),
            Details = sameSession && other.Adapters is { } adapters ? string.Join(", ", adapters) : string.Empty,
        });

        return report;
    }

    /// <summary>Сколько записей журнала ждут окно, которое не успевает их читать: дальше старые выпадают, и окно узнает, сколько.</summary>
    public const int LogBuffer = 1000;

    /// <summary>
    /// Последние записи и новые по мере появления; секреты уже скрыты журналом. Очередь ограничена (<see cref="LogBuffer"/>):
    /// зависшее окно не растит память службы, а выпавшие записи — одной строкой «пропущено N».
    /// </summary>
    public override async Task WatchLog(V1.WatchLogRequest request, IServerStreamWriter<V1.LogEntry> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, lifetime.ApplicationStopping);
        var dropped = 0;
        var updates = Channel.CreateBounded<JournalEntry>(
            new BoundedChannelOptions(LogBuffer) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest },
            _ => Interlocked.Increment(ref dropped));
        void OnAdded(object? sender, JournalEntry entry) => updates.Writer.TryWrite(entry);
        journal.Added += OnAdded;
        try
        {
            foreach (var entry in journal.Tail(request.Tail))
            {
                await responseStream.WriteAsync(Entry(entry), stop.Token).ConfigureAwait(false);
            }

            await foreach (var entry in updates.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
            {
                if (Interlocked.Exchange(ref dropped, 0) is var lost and > 0)
                {
                    await responseStream.WriteAsync(Entry(new JournalEntry(entry.Time, JournalLevel.Warning, "service",
                        $"Пропущено записей журнала: {lost} — окно не успевало их читать")), stop.Token).ConfigureAwait(false);
                }

                await responseStream.WriteAsync(Entry(entry), stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Интерфейс закрылся или служба останавливается.
        }
        finally
        {
            journal.Added -= OnAdded;
        }
    }

    private static V1.LogEntry Entry(JournalEntry entry) => new()
    {
        Time = Timestamp.FromDateTimeOffset(entry.Time),
        Level = entry.Level.ToContract(),
        Source = entry.Source,
        Message = entry.Message,
    };
}
