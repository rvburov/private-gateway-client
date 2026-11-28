using System.Net;
using System.Reflection;
using PrivateGateway.Client.Contracts;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Core.Platform;
using PrivateGateway.Client.Core.Servers;
using PrivateGateway.Client.Network.Xray;
using PrivateGateway.Client.Service;
using PrivateGateway.Client.Service.Cores;
using V1 = PrivateGateway.Client.Contracts.V1;

namespace PrivateGateway.Client.Tests.Network;

public sealed class GatewayStrictLatencyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pg-strict-latency-" + Guid.NewGuid().ToString("N"));

    public GatewayStrictLatencyTests() => Directory.CreateDirectory(_root);

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task A_fresh_profile_probe_under_the_strict_block_keeps_user_traffic_closed_and_restores_the_original_policy(bool byName, bool mapped, bool connected)
    {
        Assert.SkipWhen(XrayKit.Xray is null, "нет сборки Xray — scripts/get-xray.sh");
        using var site = new LocalSite("204");
        var port = XrayKit.FreePort();
        var (original, config) = XrayKit.Pair(byName ? "vless-ws-tls" : "vless", port);
        using var server = await XrayKit.Start(config, port);
        var candidate = byName ? original with { Host = "candidate.example.com" } : mapped ? original with { Host = "::ffff:127.0.0.1" } : original;
        var firewall = new Firewall();
        var policies = firewall.Policies;
        var names = new List<string>();
        var sockets = new List<IPEndPoint>();
        var boot = Path.Combine(_root, "boot.json");
        var preserved = new KillSwitchPolicy(null, [new KillSwitchEndpoint(IPAddress.Parse("198.51.100.9"), 8443)], Persistent: true);
        BootBlock.Save(boot, new HeldBlock(preserved, "previous.example.com", Boot: true, Strict: true));
        await using var gateway = new Gateway(new GatewayOptions(XrayKit.Xray, true, site.Url,
            KillSwitch: firewall, BootBlock: boot, Doh: new Uri("https://1.1.1.1/dns-query"),
            Resolve: (_, _) => throw new InvalidOperationException("DNS ОС под блоком использовать нельзя"),
            LookupPastBlock: (_, host, mark, _) =>
            {
                names.Add(host);
                mark.ShouldBe(Gateway.LookupMark);
                firewall.Last.Lookup.ShouldNotBeNull().Endpoints.ShouldBe([new KillSwitchEndpoint(IPAddress.Parse("1.1.1.1"), 443)]);
                return Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Loopback]);
            },
            DiagnosticConnect: async (endpoint, adapter, mark, token) =>
            {
                mark.ShouldBe(Gateway.DiagnosticMark);
                var permission = firewall.Last.Lookup.ShouldNotBeNull();
                permission.Mark.ShouldBe(Gateway.DiagnosticMark);
                permission.Endpoints.ShouldContain(new KillSwitchEndpoint(endpoint.Address, endpoint.Port));
                permission.Endpoints.ShouldNotContain(new KillSwitchEndpoint(IPAddress.Loopback, site.Url.Port),
                    "сама служба открывает только транспорт профиля, а не проверочный сайт в обход него");
                sockets.Add(endpoint);
                return await DiagnosticProxy.ConnectMarkedAsync(endpoint, null, 0, token);
            }), TimeProvider.System, new ServiceJournal(TimeProvider.System));
        if (connected)
        {
            ConnectedSnapshot(gateway);
        }
        var request = new V1.MeasureLatencyRequest();
        request.Targets.Add(new V1.LatencyTarget { Id = "candidate", Server = candidate.ToContract("candidate") });

        var reply = await gateway.MeasureLatencyAsync(request, TestContext.Current.CancellationToken);

        reply.Results.ShouldHaveSingleItem().Reachable.ShouldBeTrue();
        reply.Results[0].Route.ShouldBe("direct");
        reply.Results[0].CheckedAtUnixMs.ShouldBeGreaterThan(0);
        gateway.Status.State.ShouldBe(connected ? ConnectionState.Connected : ConnectionState.Blocked);
        gateway.Status.StrictBlock.ShouldBe(!connected);
        firewall.Disables.ShouldBe(0);
        firewall.Enabled.ShouldBeTrue();
        firewall.Last.Lookup.ShouldBeNull();
        firewall.Last.Servers.ShouldBe(preserved.Servers);
        policies.ShouldAllBe(policy => policy.Servers.SequenceEqual(preserved.Servers), "общего разрешения адресам не добавляли");
        sockets.ShouldNotBeEmpty();
        sockets.ShouldAllBe(endpoint => endpoint.Equals(new IPEndPoint(IPAddress.Loopback, port)));
        names.ShouldBe(byName ? ["candidate.example.com"] : []);
        site.Requests.ShouldBe(2);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Cancellation_or_a_new_user_intent_under_the_strict_block_closes_the_bridge_and_restores_permissions(bool newIntent, bool connected)
    {
        Assert.SkipWhen(XrayKit.Xray is null, "нет сборки Xray — scripts/get-xray.sh");
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var candidate = XrayKit.Pair("vless", ((IPEndPoint)listener.LocalEndpoint).Port).Server;
            var firewall = new Firewall();
            var boot = Path.Combine(_root, "boot.json");
            BootBlock.Save(boot, new HeldBlock(new KillSwitchPolicy(null, [], Persistent: true), "previous.example.com", Boot: true, Strict: true));
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var gateway = new Gateway(new GatewayOptions(XrayKit.Xray, true, new Uri("https://example.com/"),
                KillSwitch: firewall, BootBlock: boot, DiagnosticConnect: async (endpoint, adapter, mark, token) =>
                {
                    var socket = await DiagnosticProxy.ConnectMarkedAsync(endpoint, null, 0, token);
                    opened.TrySetResult();
                    return socket;
                }), TimeProvider.System, new ServiceJournal(TimeProvider.System));
            if (connected)
            {
                ConnectedSnapshot(gateway);
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var request = new V1.MeasureLatencyRequest();
            request.Targets.Add(new V1.LatencyTarget { Id = "silent", Server = candidate.ToContract("silent") });
            var measuring = gateway.MeasureLatencyAsync(request, stop.Token);
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            if (newIntent)
            {
                await gateway.DisconnectAsync(keepBlock: true, TestContext.Current.CancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                (await measuring.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Results.ShouldBeEmpty();
            }
            else
            {
                await stop.CancelAsync();
                await Should.ThrowAsync<OperationCanceledException>(() => measuring.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            }

            firewall.Last.Lookup.ShouldBeNull();
            firewall.Last.Servers.ShouldBeEmpty();
            firewall.Disables.ShouldBe(0);
            gateway.Status.State.ShouldBe(connected && !newIntent ? ConnectionState.Connected : ConnectionState.Blocked);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Theory]
    [InlineData("vless", 9)]
    [InlineData("vless-xhttp", 20)]
    public async Task A_queued_profile_starts_before_the_first_eight_have_all_finished_under_vpn(string transport, int count)
    {
        Assert.SkipWhen(XrayKit.Xray is null, "нет сборки Xray — scripts/get-xray.sh");
        using var site = new LocalSite("204");
        var port = XrayKit.FreePort();
        var (alive, config) = XrayKit.Pair(transport, port);
        using var server = await XrayKit.Start(config, port);
        var silent = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        try
        {
            var firewall = new Firewall();
            var boot = Path.Combine(_root, "queue-boot.json");
            BootBlock.Save(boot, new HeldBlock(new KillSwitchPolicy(null, [], Persistent: true), "previous.example.com", Boot: true, Strict: true));
            await using var gateway = new Gateway(new GatewayOptions(XrayKit.Xray, true, site.Url, KillSwitch: firewall, BootBlock: boot,
                DiagnosticConnect: (endpoint, _, _, token) => DiagnosticProxy.ConnectMarkedAsync(endpoint, null, 0, token)),
                TimeProvider.System, new ServiceJournal(TimeProvider.System));
            ConnectedSnapshot(gateway);
            var request = new V1.MeasureLatencyRequest
            {
                Connection = (PrivateGateway.Client.Core.Settings.AppSettings.Default with
                { Connection = PrivateGateway.Client.Core.Settings.ConnectionSettings.Default with { ConnectTimeoutSeconds = 30 } }).ToConnection()
            };
            for (var index = 0; index < count; index++)
            {
                var candidate = index == 0 ? alive with { Port = ((IPEndPoint)silent.LocalEndpoint).Port } : alive;
                request.Targets.Add(new V1.LatencyTarget { Id = index.ToString(System.Globalization.CultureInfo.InvariantCulture), Server = candidate.ToContract(string.Empty) });
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            stop.CancelAfter(TimeSpan.FromSeconds(20));
            var seen = new List<string>();
            var last = (count - 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            await foreach (var item in gateway.MeasureLatencyProgressAsync(request, stop.Token))
            {
                seen.Add(item.Id);
                if (item.Id == last)
                {
                    item.Reachable.ShouldBeTrue();
                    break;
                }
            }
            seen.ShouldContain(last);
            seen.ShouldNotContain("0", "тайм-аут первого профиля не задерживает новую работу после освобождения места");
            firewall.Last.Lookup.ShouldBeNull();
            firewall.Disables.ShouldBe(0);
            gateway.Status.State.ShouldBe(ConnectionState.Connected);
        }
        finally
        {
            silent.Stop();
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static void ConnectedSnapshot(Gateway gateway)
    {
        // Только снимок VPN: настоящий TUN машине теста не нужен. Действующий вход намеренно не отвечает:
        // рабочий кандидат должен измеряться независимо от того, может ли старый VPN соединиться с ним.
        var status = ConnectionStatus.Initial(DateTimeOffset.UtcNow).MoveTo(ConnectionState.Connecting, DateTimeOffset.UtcNow)
            .MoveTo(ConnectionState.Connected, DateTimeOffset.UtcNow) with
        { ServerId = "active" };
        typeof(Gateway).GetField("_status", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(gateway, status);
        typeof(Gateway).GetField("_probe", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(gateway, new ProbeLink(XrayKit.FreePort(), "test-user", "test-password", 0));
    }

    private sealed class Firewall : IKillSwitch
    {
        public string Name => "diagnostic test firewall";
        public bool Enabled { get; private set; } = true;
        public bool IsEnabled => Enabled;
        public int Disables { get; private set; }
        public List<KillSwitchPolicy> Policies { get; } = [];
        public KillSwitchPolicy Last => Policies[^1];
        public void Enable(KillSwitchPolicy policy)
        {
            Policies.Add(policy);
            Enabled = true;
        }
        public void Disable()
        {
            Disables++;
            Enabled = false;
        }
    }
}
