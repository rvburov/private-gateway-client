using System.Net;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Core.Platform;
using PrivateGateway.Client.Core.Servers;
using PrivateGateway.Client.Core.Settings;
using PrivateGateway.Client.Network.Xray;
using PrivateGateway.Client.Service.Cores;

namespace PrivateGateway.Client.Service;

public sealed partial class Gateway
{
    /// <summary>Метка только диагностических TCP-сокетов службы; обычные программы ее поставить не могут.</summary>
    public const uint DiagnosticMark = 0x5049;

    /// <summary>
    /// Свежая проверка под блоком, в том числе с VPN: только служба через одноразовый парольный мост к точным адресам профилей.
    /// Правила пользовательского трафика, системный DNS и маршруты не меняются. Новый Connect/Disconnect отменяет
    /// измерение до взятия им _switch; исключение возвращается к прежней политике до освобождения замка.
    /// </summary>
    private async Task<IReadOnlyList<LatencyResult>?> MeasureProtectedLatencyAsync(List<ServerDefinition> servers, List<int> ordinals,
        ConnectionSettings connection, long check, Func<bool> current, Action<int, LatencyResult> progress, CancellationToken cancellationToken)
    {
        var generation = Volatile.Read(ref _connectGeneration);
        await _switch.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!current() || !IsLatestConnect(generation))
            {
                return null;
            }
            var adapter = VpnTunnel.OutsideInterface(_options.Routes);
            if (_options.KillSwitch is not { } firewall || _held is not { } held
                || Volatile.Read(ref _tunnel) is not null && adapter is null && _options.TunnelNetns is null
                || !_blocking || Environment.ProcessPath is not { Length: > 0 } program)
            {
                return servers.Select((_, index) => Publish(index, Unavailable())).ToArray();
            }
            if (_options.XrayPath is not { } xray || !File.Exists(xray))
            {
                return servers.Select((_, index) => Publish(index, LatencyResult.Failed(LatencyFailure.CoreFailed))).ToArray();
            }

            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2), _time);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            var results = new LatencyResult?[servers.Count];
            var cache = new Dictionary<string, IReadOnlyList<IPAddress>?>(StringComparer.OrdinalIgnoreCase);
            var timeout = TimeSpan.FromSeconds(Math.Clamp(connection.ConnectTimeoutSeconds, 5, 30));
            var localFilterCore = Status.LocalSiteFilter ? Volatile.Read(ref _core) : null;
            var watching = WatchIntentAsync();
            try
            {
                // Имена закрепляем до старта сокетов: временное DNS-разрешение не отзывает права выполняемой пробы.
                var plans = new List<(int Index, Dictionary<TransportEndpoint, IReadOnlyList<IPAddress>> Allowed)>();
                for (var index = 0; index < servers.Count; index++)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    var server = servers[index];
                    if (TransportParameterRules.RequiresUdpProbe(server))
                    {
                        results[index] = Publish(index, new LatencyResult(null, LatencyFailure.CoreFailed, "ProtectedProbeUnavailable"));
                        continue;
                    }
                    var allowed = new Dictionary<TransportEndpoint, IReadOnlyList<IPAddress>>();
                    var endpoints = new[] { new TransportEndpoint(server.Host, server.Port) }
                        .Concat(TransportParameterRules.DownloadEndpoints(server)).Distinct().ToArray();
                    foreach (var endpoint in endpoints)
                    {
                        if (!cache.TryGetValue(endpoint.Host, out var addresses))
                        {
                            addresses = await ResolveEndpointAsync(endpoint.Host).ConfigureAwait(false);
                            cache[endpoint.Host] = addresses;
                        }
                        if (addresses is null || addresses.Count == 0)
                        {
                            results[index] = Publish(index, addresses is null ? Unavailable()
                                : new LatencyResult(null, LatencyFailure.NoResponse, "NameResolution"));
                            break;
                        }
                        allowed[endpoint] = addresses;
                    }
                    if (results[index] is null)
                    {
                        if (allowed.Values.Sum(addresses => addresses.Count) > DiagnosticProxy.MaxEndpoints)
                        {
                            results[index] = Publish(index, Unavailable());
                        }
                        else
                        {
                            plans.Add((index, allowed));
                        }
                    }
                }

                using var permissions = new SemaphoreSlim(1);
                var active = new Dictionary<int, Dictionary<TransportEndpoint, IReadOnlyList<IPAddress>>>();
                HashSet<KillSwitchEndpoint>? applied = null;
                var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await Parallel.ForEachAsync(Enumerable.Range(0, plans.Count),
                    new ParallelOptions { MaxDegreeOfParallelism = LatencyProbe.MaxParallel, CancellationToken = stop.Token },
                    async (position, token) =>
                    {
                        await using var permission = await AcquireAsync(position, token).ConfigureAwait(false);
                        var index = plans[position].Index;
                        if (permission is null)
                        {
                            results[index] = Publish(index, Unavailable());
                            return;
                        }
                        // Ядро и мост принадлежат одной пробе. Их закрытие освобождает и XHTTP-пул,
                        // который иначе сохраняет физические соединения завершенных профилей.
                        await using var bridge = new DiagnosticProxy(plans[position].Allowed, adapter, DiagnosticMark, timeout, _options.DiagnosticConnect);
                        await LatencyProbe.MeasureProgressAsync(xray, _options.SingBoxPath, [servers[index]], connection,
                            _options.LatencyTarget, LatencyTimeout, _time,
                            reportFailure: (_, failed) =>
                            {
                                if (!current() || !IsLatestConnect(generation) || stop.IsCancellationRequested)
                                {
                                    return;
                                }
                                var server = servers[index];
                                var tcp = bridge.TransportConnected(new TransportEndpoint(server.Host, server.Port)) switch
                                { true => "TCP отвечает", false => "TCP не ответил", _ => "TCP не измерен" };
                                _journal.Add(JournalLevel.Warning, "service",
                                    $"Замер профиля #{ordinals[index]} ({server.Protocol}/{server.Transport.Kind}/{server.Security.Kind}; прямой мост службы; {tcp}; проверка {check}): "
                                    + string.Join("; ", failed.Select((attempt, number) => $"попытка {number + 1}: {attempt.Description}")));
                            },
                            reportResult: (_, result) => results[index] = Publish(index, result),
                            upstream: bridge.Upstream, retryTimeout: timeout, cancellationToken: token).ConfigureAwait(false);
                    }).ConfigureAwait(false);

                async Task<IAsyncDisposable?> AcquireAsync(int position, CancellationToken token)
                {
                    while (true)
                    {
                        Task available;
                        await permissions.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            var next = Allowed(active.Values.Append(plans[position].Allowed));
                            if (next.Values.Sum(addresses => addresses.Count) <= DiagnosticProxy.MaxEndpoints)
                            {
                                if (!SetPermission(next))
                                {
                                    await stop.CancelAsync().ConfigureAwait(false);
                                    return null;
                                }
                                active.Add(position, plans[position].Allowed);
                                return new LatencyPermission(() => ReleaseAsync(position));
                            }
                            available = changed.Task;
                        }
                        finally
                        {
                            permissions.Release();
                        }
                        await available.WaitAsync(token).ConfigureAwait(false);
                    }
                }

                async Task ReleaseAsync(int position)
                {
                    await permissions.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        active.Remove(position);
                        var next = Allowed(active.Values);
                        if (!SetPermission(next))
                        {
                            await stop.CancelAsync().ConfigureAwait(false);
                        }
                        var previous = changed;
                        changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        previous.TrySetResult();
                    }
                    finally
                    {
                        permissions.Release();
                    }
                }

                bool SetPermission(Dictionary<TransportEndpoint, IReadOnlyList<IPAddress>> allowed)
                {
                    var endpoints = allowed.SelectMany(pair => pair.Value.Select(address => new KillSwitchEndpoint(address, pair.Key.Port))).Distinct().ToArray();
                    if (applied?.SetEquals(endpoints) == true)
                    {
                        return true;
                    }
                    var lookup = endpoints.Length == 0 ? null : new ServiceLookup(program, DiagnosticMark, endpoints);
                    if (!Try(() => { firewall.Enable(held.Policy with { Lookup = lookup }); return true; }, "Права диагностических сокетов не обновились"))
                    {
                        return false;
                    }
                    applied = endpoints.ToHashSet();
                    return true;
                }

                static Dictionary<TransportEndpoint, IReadOnlyList<IPAddress>> Allowed(IEnumerable<Dictionary<TransportEndpoint, IReadOnlyList<IPAddress>>> sources) =>
                    sources.SelectMany(source => source).GroupBy(pair => pair.Key)
                        .ToDictionary(group => group.Key, group => (IReadOnlyList<IPAddress>)group.SelectMany(pair => pair.Value).Distinct().ToArray());

                return current() && IsLatestConnect(generation) ? results.Select(result => result ?? Unavailable()).ToArray() : null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Новое намерение пользователя или общий срок; готовое уже показано, оставшееся не объявляется отказом серверов.
                return null;
            }
            finally
            {
                await stop.CancelAsync().ConfigureAwait(false);
                await watching.ConfigureAwait(false);
                // Не сохраняем временное исключение в BootBlock. Даже отказ проверки не выключает сам блок.
                Try(() => { firewall.Enable(held.Policy); return true; }, "Прежний блок после диагностики не вернулся");
            }

            async Task WatchIntentAsync()
            {
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(100), _time, stop.Token).ConfigureAwait(false);
                        if (!current() || !IsLatestConnect(generation) || localFilterCore?.HasExited == true)
                        {
                            await stop.CancelAsync().ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                }
            }

            async Task<IReadOnlyList<IPAddress>?> ResolveEndpointAsync(string host)
            {
                if (IPAddress.TryParse(host.Trim('[', ']'), out var literal))
                {
                    return [ProbeAddress(literal)];
                }
                if (_options.Doh is not { } doh || !IPAddress.TryParse(doh.Host.Trim('[', ']'), out var dohAddress))
                {
                    return null;
                }
                var lookup = new ServiceLookup(program, LookupMark, [new KillSwitchEndpoint(dohAddress, doh.Port)]);
                if (!Try(() => { firewall.Enable(held.Policy with { Lookup = lookup }); return true; }, "Исключение для поиска адреса диагностического профиля не встало"))
                {
                    return null;
                }
                try
                {
                    var found = _options.LookupPastBlock is { } lookupProbe
                        ? await lookupProbe(doh, host, LookupMark, stop.Token).ConfigureAwait(false)
                        : await LatencyProbe.LookupBoundDirectAsync(doh, host, LookupMark, adapter, Timing.ProbeTimeout, stop.Token).ConfigureAwait(false);
                    return [.. PickAddresses(found.Select(ProbeAddress), _request?.Protection ?? ProtectionSettings.Default).Take(2)];
                }
                finally
                {
                    Try(() => { firewall.Enable(held.Policy); return true; }, "Блок после поиска диагностического адреса не вернулся");
                }
            }
        }
        finally
        {
            _switch.Release();
        }

        LatencyResult Publish(int index, LatencyResult result)
        {
            var stamped = Stamp(result, "direct");
            if (current() && IsLatestConnect(generation) && !cancellationToken.IsCancellationRequested)
            {
                progress(index, stamped);
            }
            return stamped;
        }

        static LatencyResult Unavailable() => new(null, LatencyFailure.CoreFailed, "ProtectionBlocked");
    }

    private sealed class LatencyPermission(Func<Task> release) : IAsyncDisposable
    {
        private int _disposed;
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                await release().ConfigureAwait(false);
            }
        }
    }

    private static IPAddress ProbeAddress(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
