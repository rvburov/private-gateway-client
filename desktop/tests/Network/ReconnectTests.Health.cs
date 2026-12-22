using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Core.Platform;
using PrivateGateway.Client.Service;
using PrivateGateway.Client.Service.Cores;
using V1 = PrivateGateway.Client.Contracts.V1;

namespace PrivateGateway.Client.Tests.Network;

public sealed partial class ReconnectTests
{
    private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    private static T Member<T>(Gateway gateway, string name) =>
        (T)typeof(Gateway).GetField(name, PrivateInstance)!.GetValue(gateway)!;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Second_probe_uses_the_same_tunnel_and_only_the_default_site_has_an_ip_alternative(bool standard)
    {
        var calls = new ConcurrentQueue<ServerProbe>();
        var target = standard ? LatencyProbe.DefaultTarget : new Uri("https://test.example.org/probe");
        Task<bool> Probe(ServerProbe probe, CancellationToken cancellationToken)
        {
            calls.Enqueue(probe);
            return calls.Count == 1 ? Task.FromException<bool>(new TaskCanceledException("private timeout")) : Task.FromResult(true);
        }

        await using var rig = await ProxyRig.CreateAsync(OfflineTiming, probe: Probe, target: target);
        using var watch = rig.Service.Client.WatchStatus(new V1.WatchStatusRequest(), cancellationToken: Ct);
        await rig.Service.Client.ConnectAsync(ServiceIpcTests.Request(rig.Definition, XrayKit.FreePort()), cancellationToken: Ct);
        await ServiceIpcTests.ReadUntilAsync(watch, s => s.State == V1.ConnectionState.Connected, rig.Service.Journal);
        var pair = calls.ToArray();
        pair.Length.ShouldBe(2);
        pair[0].Target.ShouldBe(target);
        pair[1].Target.ShouldBe(standard ? LatencyProbe.DefaultTrace : target);
        pair[0].Port.ShouldBeGreaterThan(0);
        pair[1].Port.ShouldBe(pair[0].Port);
        pair[1].Credentials.ShouldNotBeNull().UserName.ShouldBe(pair[0].Credentials.ShouldNotBeNull().UserName);
        pair[1].Timeout.ShouldBe(pair[0].Timeout);
        Attempts(rig.Service).ShouldBe(0);
        rig.Service.Journal.Tail(ServiceJournal.Capacity).ShouldNotContain(e => e.Message.Contains("private timeout", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_route_read_failure_during_a_network_notification_keeps_the_service_running()
    {
        var events = new FakeNetwork();
        var routes = new UnstableRoutes();
        await using var rig = await ProxyRig.CreateAsync(OfflineTiming, events, routes, probe: (_, _) => Task.FromResult(true));
        var gateway = rig.Service.Gateway;
        await rig.Service.Client.ConnectAsync(ServiceIpcTests.Request(rig.Definition, XrayKit.FreePort()), cancellationToken: Ct);
        await WaitOfflineStateAsync(gateway, s => s.State == ConnectionState.Connected);
        var pid = CoreProcessId(rig.Service);
        routes.Fail = true;
        events.Raise();
        routes.Fail = false;
        events.Raise();
        gateway.Status.State.ShouldBe(ConnectionState.Connected);
        CoreProcessId(rig.Service).ShouldBe(pid);
        var journal = rig.Service.Journal.Tail(ServiceJournal.Capacity);
        journal.ShouldContain(e => e.Message.Contains("другой VPN не проверен (Win32Exception)", StringComparison.Ordinal));
        journal.ShouldNotContain(e => e.Message.Contains("private-route", StringComparison.Ordinal));
    }

    private sealed class UnstableRoutes : IRouteTable
    {
        public bool Fail { get; set; }
        public IReadOnlyList<DefaultRoute> DefaultRoutes() => Fail ? throw new System.ComponentModel.Win32Exception(5, "private-route") : [];
    }

    [Fact]
    public async Task Late_failure_from_the_previous_network_cannot_restart_a_healthy_tunnel()
    {
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<bool> Probe(ServerProbe probe, CancellationToken cancellationToken) => Interlocked.Increment(ref calls) switch
        {
            1 or 3 => Task.FromResult(true),
            2 => pending.Task,
            _ => Task.FromResult(false),
        };

        var events = new FakeNetwork();
        await using var rig = await ProxyRig.CreateAsync(OfflineTiming, events, probe: Probe);
        var gateway = rig.Service.Gateway;
        await rig.Service.Client.ConnectAsync(ServiceIpcTests.Request(rig.Definition, XrayKit.FreePort()), cancellationToken: Ct);
        await WaitOfflineStateAsync(gateway, s => s.State == ConnectionState.Connected);
        var pid = CoreProcessId(rig.Service);
        var check = typeof(Gateway).GetMethod("CheckNowAsync", PrivateInstance)!;
        var older = (Task)check.Invoke(gateway, [Member<int>(gateway, "_session"), Member<int>(gateway, "_watch")])!;
        try
        {
            Volatile.Read(ref calls).ShouldBe(2);
            events.Raise();
            Volatile.Read(ref calls).ShouldBe(3);
        }
        finally
        {
            pending.TrySetResult(false);
        }

        await older.WaitAsync(TimeSpan.FromSeconds(3), Ct);
        Volatile.Read(ref calls).ShouldBe(3, "запоздавшая ошибка больше не требует повторной пробы");
        gateway.Status.State.ShouldBe(ConnectionState.Connected);
        CoreProcessId(rig.Service).ShouldBe(pid);
    }

    [Fact]
    public async Task Late_process_notification_is_ignored_even_when_a_restart_kept_the_session()
    {
        await using var rig = await ProxyRig.CreateAsync(Fast with { Every = TimeSpan.FromHours(1) });
        var gateway = rig.Service.Gateway;
        using var watch = rig.Service.Client.WatchStatus(new V1.WatchStatusRequest(), cancellationToken: Ct);
        await rig.Service.Client.ConnectAsync(ServiceIpcTests.Request(rig.Definition, XrayKit.FreePort()), cancellationToken: Ct);
        await ServiceIpcTests.ReadUntilAsync(watch, s => s.State == V1.ConnectionState.Connected);
        var old = Member<CoreProcess>(gateway, "_core");
        var session = Member<int>(gateway, "_session");
        using (var process = Process.GetProcessById(old.Id))
        {
            process.Kill();
        }

        await ServiceIpcTests.ReadUntilAsync(watch, s => s.State == V1.ConnectionState.Reconnecting);
        await ServiceIpcTests.ReadUntilAsync(watch, s => s.State == V1.ConnectionState.Connected, rig.Service.Journal);
        var pid = CoreProcessId(rig.Service);
        pid.ShouldNotBe(old.Id);
        Member<int>(gateway, "_session").ShouldBe(session);
        var late = typeof(Gateway).GetMethod("LostAsync", PrivateInstance)!;
        await (Task)late.Invoke(gateway, [session, ErrorCodes.CoreFailed, "late exit", old, null, null])!;

        gateway.Status.State.ShouldBe(ConnectionState.Connected);
        CoreProcessId(rig.Service).ShouldBe(pid);
        Attempts(rig.Service).ShouldBe(1);
        rig.Service.Journal.Tail(ServiceJournal.Capacity).ShouldContain(e => e.Message.Contains("Ядро остановилось, код", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_exit_during_proxy_activation_rolls_back_the_proxy_without_publishing_connected()
    {
        RunningService? service = null;
        var proxy = new NetworkDroppingProxy(() =>
        {
            using var process = Process.GetProcessById(CoreProcessId(service!));
            process.Kill();
            process.WaitForExit(TimeSpan.FromSeconds(5)).ShouldBeTrue();
        });
        var backup = Path.Combine(Path.GetTempPath(), "pg-test-start-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            await using var rig = await ProxyRig.CreateAsync(OfflineTiming, systemProxy: (proxy, backup));
            service = rig.Service;
            using var watch = service.Client.WatchStatus(new V1.WatchStatusRequest(), cancellationToken: Ct);
            var request = ServiceIpcTests.Request(rig.Definition, XrayKit.FreePort(), systemProxy: true);
            request.Connection.Reconnect = V1.ReconnectPolicy.Never;
            await service.Client.ConnectAsync(request, cancellationToken: Ct);
            var states = await ServiceIpcTests.ReadUntilAsync(watch, s => s.State == V1.ConnectionState.Error, service.Journal);
            states.ShouldNotContain(s => s.State == V1.ConnectionState.Connected);
            states[^1].Error.Code.ShouldBe(ErrorCodes.CoreFailed);
            proxy.Enables.ShouldBe(1);
            proxy.Port.ShouldBeNull();
            File.Exists(backup).ShouldBeFalse();
        }
        finally
        {
            File.Delete(backup);
        }
    }

    [Fact]
    public async Task Failure_to_stop_the_core_while_going_offline_does_not_lose_the_retry_loop()
    {
        var events = new FakeNetwork();
        var network = Wifi;
        await using var rig = await ProxyRig.CreateAsync(OfflineTiming, events, currentNetwork: () => network);
        var gateway = rig.Service.Gateway;
        await rig.Service.Client.ConnectAsync(ServiceIpcTests.Request(rig.Definition, XrayKit.FreePort()), cancellationToken: Ct);
        await WaitOfflineStateAsync(gateway, s => s.State == ConnectionState.Connected);
        var core = Member<CoreProcess>(gateway, "_core");
        var field = typeof(CoreProcess).GetField("_process", PrivateInstance)!;
        var original = (Process)field.GetValue(core)!;
        using var unavailable = new Process();
        field.SetValue(core, unavailable);
        try
        {
            network = NetworkInfo.Unknown;
            events.Raise();
            await WaitOfflineStateAsync(gateway, s => s.State == ConnectionState.Reconnecting && s.NetworkUnavailable);
            rig.Service.Journal.Tail(ServiceJournal.Capacity).ShouldContain(e =>
                e.Message.Contains("Остановка при потере сети не завершена", StringComparison.Ordinal));
        }
        finally
        {
            field.SetValue(core, original);
        }

        network = Wifi;
        events.Raise();
        await WaitOfflineStateAsync(gateway, s => s.State == ConnectionState.Connected);
        CoreProcessId(rig.Service).ShouldNotBe(core.Id);
        Attempts(rig.Service).ShouldBe(1);
    }
}
