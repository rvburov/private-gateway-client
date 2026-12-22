using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using PrivateGateway.Client.Core.Servers;
using PrivateGateway.Client.Core.Settings;
using PrivateGateway.Client.Network.SingBox;
using PrivateGateway.Client.Network.Xray;

namespace PrivateGateway.Client.Service.Cores;

/// <summary>
/// Проба связи с сервером через вход работающего ядра: SOCKS5 на 127.0.0.1:<paramref name="Port"/>
/// (в режиме VPN — с паролем туннеля), запрос к <paramref name="Target"/> не дольше <paramref name="Timeout"/>.
/// </summary>
public sealed record ServerProbe(int Port, NetworkCredential? Credentials, Uri Target, TimeSpan Timeout);

/// <summary>
/// Задержка серверов через настоящее ядро, а не пинг адреса: одно ядро на все серверы
/// (<see cref="XrayConfigBuilder.BuildProbe"/>), через вход каждого — запрос HTTP к проверочному
/// адресу. Первый запрос устанавливает соединение, второй измеряет задержку по нему, как на главной.
/// Ответил — сервер доступен; ответ проверочного адреса, а не его код, и есть проверка.
/// </summary>
public static class LatencyProbe
{
    /// <summary>Проверочный адрес по умолчанию: пустой ответ 204, без cookies и без Google.</summary>
    public static readonly Uri DefaultTarget = new("https://cp.cloudflare.com/generate_204");

    /// <summary>
    /// Проверочный адрес внешнего IP без разрешения имени. Используем GET: на HEAD этот адрес
    /// может перенаправить к домену. При проверке доступности достаточно заголовков ответа.
    /// </summary>
    public static readonly Uri DefaultTrace = new("https://1.1.1.1/cdn-cgi/trace");

    /// <summary>Тот же проверочный адрес по IPv6: ответил через сервер — сервер открывает IPv6.</summary>
    public static readonly Uri DefaultTrace6 = new("https://[2606:4700:4700::1111]/cdn-cgi/trace");

    /// <summary>DoH в формате JSON — найти адрес сервера по имени через туннель (служба, пока туннель поднят).</summary>
    public static readonly Uri DefaultDoh = new("https://1.1.1.1/dns-query");

    private static readonly string[] DohTypes = ["A", "AAAA"];

    /// <summary>Сколько серверов проверяется одновременно.</summary>
    public const int MaxParallel = 8;

    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Задержка каждого из <paramref name="servers"/>. Hysteria2 и TUIC — через ретранслятор <paramref name="singBox"/>
    /// (<see cref="CoreRelay"/>); null или нет сборки — у них «не поддерживается».
    /// </summary>
    public static Task<IReadOnlyList<LatencyResult>> MeasureAsync(
        string xray,
        string? singBox,
        IReadOnlyList<ServerDefinition> servers,
        ConnectionSettings connection,
        Uri target,
        TimeSpan timeout,
        TimeProvider time,
        CancellationToken cancellationToken = default) =>
        MeasureAsync(xray, singBox, servers, connection, target, timeout, time, null, cancellationToken);

    /// <summary>То же, с безопасными подробностями обеих проб после окончательного отказа профиля.</summary>
    public static Task<IReadOnlyList<LatencyResult>> MeasureAsync(
        string xray,
        string? singBox,
        IReadOnlyList<ServerDefinition> servers,
        ConnectionSettings connection,
        Uri target,
        TimeSpan timeout,
        TimeProvider time,
        Action<int, IReadOnlyList<ProbeReachability>>? reportFailure,
        CancellationToken cancellationToken = default) =>
        MeasureProgressAsync(xray, singBox, servers, connection, target, timeout, time, reportFailure,
            cancellationToken: cancellationToken);

    /// <summary>Расширенный замер: поток готовых профилей и явно заданный защищенный путь к кандидатам.</summary>
    public static async Task<IReadOnlyList<LatencyResult>> MeasureProgressAsync(
        string xray,
        string? singBox,
        IReadOnlyList<ServerDefinition> servers,
        ConnectionSettings connection,
        Uri target,
        TimeSpan timeout,
        TimeProvider time,
        Action<int, IReadOnlyList<ProbeReachability>>? reportFailure = null,
        Action<int, LatencyResult>? reportResult = null,
        XrayProbeUpstream? upstream = null,
        string? outside = null,
        TimeSpan? retryTimeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(servers);
        ArgumentNullException.ThrowIfNull(time);
        var ports = servers.Select(_ => LocalPort.FreeForTcpAndUdp()).ToList();
        var relays = servers.Select(server => CoreRelay.LinkFor(server, singBox)).ToList();

        // Входы замера — с паролем на этот замер: служба работает от SYSTEM или root, и без пароля любая программа на машине,
        // пока идет замер, прошла бы через них к серверам в обход правил.
        var account = new SocksAccount(VpnTunnel.Secret(), VpnTunnel.Secret());
        var probe = XrayConfigBuilder.BuildProbe(servers, ports, connection, relays, account, outside, upstream);
        var results = probe.Rejections
            .Select((r, i) => r is null ? null : upstream is not null && TransportParameterRules.RequiresUdpProbe(servers[i])
                ? new LatencyResult(null, LatencyFailure.CoreFailed, "ProtectedProbeUnavailable")
                : LatencyResult.Failed(LatencyFailure.Unsupported))
            .ToArray();
        for (var i = 0; i < results.Length; i++)
        {
            if (results[i] is { } result)
            {
                reportResult?.Invoke(i, result);
            }
        }
        if (probe.Config is not { } config)
        {
            return Done(results);
        }

        var checkedIndexes = Enumerable.Range(0, servers.Count).Where(i => results[i] is null).ToList();
        CoreProcess core;
        Func<bool> relayReady;
        try
        {
            core = CoreRelay.StartXray(xray, config, singBox,
                [.. checkedIndexes.Where(i => relays[i] is not null).Select(i => new RelayRoute(servers[i], relays[i]!))], CoreLogLevel.Warning, out relayReady);
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception)
        {
            return CoreUnavailable();
        }
        using var owned = core;
        try
        {
            if (!await WaitForPortsAsync(core, [.. checkedIndexes.Select(i => ports[i])], relayReady, time, cancellationToken).ConfigureAwait(false))
            {
                return CoreUnavailable();
            }

            await Parallel.ForEachAsync(
                checkedIndexes,
                new ParallelOptions { MaxDegreeOfParallelism = MaxParallel, CancellationToken = cancellationToken },
                async (i, token) =>
                {
                    var result = await RequestAsync(ports[i], target, timeout, time, token, new NetworkCredential(account.User, account.Password),
                        attempts => reportFailure?.Invoke(i, attempts), retryTimeout).ConfigureAwait(false);
                    results[i] = result;
                    reportResult?.Invoke(i, result);
                })
                .ConfigureAwait(false);
            return Done(results);
        }
        finally
        {
            await core.StopAsync(cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }

        LatencyResult[] CoreUnavailable()
        {
            foreach (var i in checkedIndexes)
            {
                results[i] = LatencyResult.Failed(LatencyFailure.CoreFailed);
                reportResult?.Invoke(i, results[i]!);
            }
            return Done(results);
        }
    }

    /// <summary>Отвечает ли сервер: любой ответ HTTP через ядро — да; нет ответа за время пробы — нет.</summary>
    public static async Task<bool> ReachesAsync(ServerProbe probe, CancellationToken cancellationToken = default)
    {
        return (await CheckAsync(probe, cancellationToken).ConfigureAwait(false)).Reached;
    }

    /// <summary>
    /// Та же проба с причиной отказа для журнала. Любой HTTP-код считается ответом, как в <see cref="ReachesAsync"/>:
    /// отказ самого проверочного сайта не объявляется потерей VPN. Отмена вызывающего остается отменой, а не таймаутом.
    /// </summary>
    public static async Task<ProbeReachability> CheckAsync(ServerProbe probe, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(probe);
        using var http = Client(probe);
        return await CheckAsync(http, probe, cancellationToken).ConfigureAwait(false);
    }

    internal static HttpClient Client(ServerProbe probe) => new(new SocketsHttpHandler
    {
        Proxy = new FixedProxy(new Uri($"socks5://127.0.0.1:{probe.Port}")) { Credentials = probe.Credentials },
        UseProxy = true,
        AllowAutoRedirect = false,
        UseCookies = false,
    })
    { Timeout = probe.Timeout };

    private static async Task<ProbeReachability> CheckAsync(HttpClient http, ServerProbe probe, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync(probe.Target, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            return ProbeReachability.Responded(response.StatusCode);
        }
        catch (HttpRequestException error)
        {
            return ProbeReachability.Failed(error);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ProbeReachability.TimedOut();
        }
    }

    /// <summary>
    /// Внешний IP по ответу проверочного адреса (строка «ip=…»): через вход ядра (порт не 0) — IP выхода сервера;
    /// при порте 0 — без прокси, как у любой программы: до туннеля — реальный IP, в туннеле — IP, который видят
    /// сайты. Нет ответа или IP в нем — null.
    /// </summary>
    public static async Task<string?> ExitIpAsync(ServerProbe probe, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(probe);
        using var handler = new SocketsHttpHandler
        {
            Proxy = probe.Port == 0 ? null : new FixedProxy(new Uri($"socks5://127.0.0.1:{probe.Port}")) { Credentials = probe.Credentials },
            UseProxy = probe.Port != 0,
            AllowAutoRedirect = false,
            UseCookies = false,
        };
        using var http = new HttpClient(handler) { Timeout = probe.Timeout };
        try
        {
            return TraceIp(await http.GetStringAsync(probe.Target, cancellationToken).ConfigureAwait(false));
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Адреса имени — запросами DoH (JSON, A и AAAA) через вход ядра <paramref name="probe"/>: через сервер, мимо DNS ОС.
    /// Нет ответа — пусто.
    /// </summary>
    public static async Task<IReadOnlyList<IPAddress>> LookupAsync(ServerProbe probe, string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(probe);
        using var handler = new SocketsHttpHandler
        {
            Proxy = new FixedProxy(new Uri($"socks5://127.0.0.1:{probe.Port}")) { Credentials = probe.Credentials },
            UseProxy = true,
            AllowAutoRedirect = false,
            UseCookies = false,
        };
        using var http = new HttpClient(handler) { Timeout = probe.Timeout };
        return await QueryAsync(http, probe.Target, name, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Адреса имени — запросами DoH (JSON, A и AAAA) напрямую, мимо туннеля и DNS ОС: поиск самой службы под блоком при обрыве.
    /// Сокет на Linux помечен <paramref name="mark"/> — по метке его пропускает блок (метку ставит только root). Нет ответа — пусто.
    /// </summary>
    public static async Task<IReadOnlyList<IPAddress>> LookupDirectAsync(Uri doh, string name, uint mark, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(doh);
        using var handler = Marked(mark);
        using var http = new HttpClient(handler) { Timeout = timeout };
        return await QueryAsync(http, doh, name, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Тот же DoH самой службы с привязкой к физической карте, когда локальный фильтр держит свой TUN.</summary>
    public static async Task<IReadOnlyList<IPAddress>> LookupBoundDirectAsync(Uri doh, string name, uint mark, string? adapter, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(doh);
        using var handler = Marked(mark, adapter);
        using var http = new HttpClient(handler) { Timeout = timeout };
        return await QueryAsync(http, doh, name, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Реальный IP напрямую, мимо туннеля, по ответу проверочного адреса <paramref name="trace"/> (строка «ip=…»): замер самой
    /// службы под блоком при обрыве. Сокет на Linux помечен <paramref name="mark"/>, как у <see cref="LookupDirectAsync"/>.
    /// Нет ответа или IP в нем — null.
    /// </summary>
    public static Task<string?> ExitIpDirectAsync(Uri trace, uint mark, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        ExitIpDirectAsync(trace, mark, null, timeout, cancellationToken);

    /// <summary>
    /// То же, но сокет IPv4 привязан к карте <paramref name="adapter"/> (<see cref="DnsProbe.BindTo"/>): запрос идет ее маршрутом
    /// и мимо поднятого туннеля — замер реального IP после смены сети под туннелем (решение 608). null — без привязки.
    /// </summary>
    public static async Task<string?> ExitIpDirectAsync(Uri trace, uint mark, string? adapter, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(trace);
        using var handler = Marked(mark, adapter);
        using var http = new HttpClient(handler) { Timeout = timeout };
        try
        {
            return TraceIp(await http.GetStringAsync(trace, cancellationToken).ConfigureAwait(false));
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Прямые соединения без прокси; на Linux сокет помечен <paramref name="mark"/> — по метке его пропускает блок; с
    /// <paramref name="adapter"/> — сокет IPv4 привязан к этой карте (мимо TUN).
    /// </summary>
    private static SocketsHttpHandler Marked(uint mark, string? adapter = null) => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectCallback = async (context, token) =>
        {
            var family = IPAddress.TryParse(context.DnsEndPoint.Host.Trim('[', ']'), out var address) ? address.AddressFamily : AddressFamily.InterNetwork;
            var socket = adapter is null
                ? new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true }
                : new Socket(family, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                if (OperatingSystem.IsLinux() && mark != 0)
                {
                    // SOL_SOCKET = 1, SO_MARK = 36.
                    socket.SetRawSocketOption(1, 36, BitConverter.GetBytes(mark));
                }

                if (adapter is not null)
                {
                    DnsProbe.BindTo(socket, adapter);
                }

                await socket.ConnectAsync(context.DnsEndPoint, token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    private static async Task<IReadOnlyList<IPAddress>> QueryAsync(HttpClient http, Uri doh, string name, CancellationToken cancellationToken)
    {
        var answers = await Task.WhenAll(DohTypes.Select(async type =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(doh, $"?name={Uri.EscapeDataString(name)}&type={type}"));
            request.Headers.Accept.ParseAdd("application/dns-json");
            try
            {
                using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                return response.IsSuccessStatusCode ? DohAnswers(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)) : [];
            }
            catch (HttpRequestException)
            {
                return [];
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return [];
            }
        })).ConfigureAwait(false);
        return [.. answers.SelectMany(a => a)];
    }

    /// <summary>Адреса из ответа DoH в формате JSON (записи раздела Answer с адресом — A и AAAA); не разобрать — пусто.</summary>
    public static IReadOnlyList<IPAddress> DohAnswers(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || (root.TryGetProperty("Status", out var status)
                    && (status.ValueKind != JsonValueKind.Number || !status.TryGetInt32(out var code) || code != 0))
                || !root.TryGetProperty("Answer", out var answer) || answer.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var addresses = new List<IPAddress>();
            foreach (var item in answer.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("data", out var data)
                    || data.ValueKind != JsonValueKind.String || !IPAddress.TryParse(data.GetString(), out var ip))
                {
                    continue;
                }

                if (item.TryGetProperty("type", out var type) && (type.ValueKind != JsonValueKind.Number
                    || !type.TryGetInt32(out var kind) || kind != (ip.AddressFamily == AddressFamily.InterNetwork ? 1 : 28)))
                {
                    continue;
                }
                addresses.Add(ip);
            }
            return addresses;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>IP из ответа проверочного адреса: строка «ip=…»; нет ее или в ней не адрес — null.</summary>
    public static string? TraceIp(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("ip=", StringComparison.Ordinal)).Select(l => l[3..])
            .FirstOrDefault(v => IPAddress.TryParse(v, out _));
    }

    public static async Task<LatencyResult> RequestAsync(int port, Uri target, TimeSpan timeout, TimeProvider time, CancellationToken cancellationToken,
        NetworkCredential? credentials = null, Action<IReadOnlyList<ProbeReachability>>? reportFailure = null, TimeSpan? retryTimeout = null)
    {
        var attempts = new List<ProbeReachability>(2);
        // Один повтор: другой контрольный адрес по IP исключает сбой DNS первого сайта. Оба запроса только через SOCKS.
        foreach (var endpoint in new[] { target, target == DefaultTarget ? DefaultTrace : target })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var budget = attempts.Count > 0 && attempts[^1].Failure == ProbeFailure.Timeout && retryTimeout is { } extended && extended > timeout ? extended : timeout;
            var probe = new ServerProbe(port, credentials, endpoint, budget);
            using var http = Client(probe);
            var result = await CheckAsync(http, probe, cancellationToken).ConfigureAwait(false);
            var started = time.GetTimestamp();
            if (result.Reached)
            {
                result = (await CheckAsync(http, probe, cancellationToken).ConfigureAwait(false)) with { Stage = ProbeStage.OpenConnection };
            }
            attempts.Add(result);
            if (result.Reached)
            {
                return LatencyResult.Of(time.GetElapsedTime(started));
            }
        }

        // Отказ первой пробы с успешным повтором — доступный профиль, предупреждение не нужно. После полного отказа
        // сохраняются обе безопасные категории: последнее значение остается совместимым с IPC и прежними карточками.
        cancellationToken.ThrowIfCancellationRequested();
        reportFailure?.Invoke(attempts.ToArray());
        return new LatencyResult(null, LatencyFailure.NoResponse, attempts[^1].Failure?.ToString());
    }

    private static LatencyResult[] Done(LatencyResult?[] results) => [.. results.Select(r => r!)];

    /// <summary>
    /// Ждать, пока ядро откроет все входы, а ретранслятор Hysteria2 и TUIC, если он есть, скажет, что готов; false — ядро вышло
    /// или не успело.
    /// </summary>
    private static async Task<bool> WaitForPortsAsync(CoreProcess core, IReadOnlyList<int> ports, Func<bool> relayReady, TimeProvider time,
        CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        var pending = new Queue<int>(ports);
        while (pending.Count > 0 || !relayReady())
        {
            if (core.HasExited || time.GetElapsedTime(started) > StartTimeout)
            {
                return false;
            }

            if (pending.TryPeek(out var port))
            {
                try
                {
                    using var client = new TcpClient();
                    await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken).ConfigureAwait(false);
                    pending.Dequeue();
                    continue;
                }
                catch (SocketException)
                {
                    // Еще не открыт.
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), time, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>Фиксированный прокси для всех адресов, включая localhost: у проверки нет прямого запасного пути.</summary>
    internal sealed class FixedProxy(Uri proxy) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }

        public Uri GetProxy(Uri destination) => proxy;

        public bool IsBypassed(Uri host) => false;
    }
}
