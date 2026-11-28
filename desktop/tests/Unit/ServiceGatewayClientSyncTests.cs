using System.Threading.Channels;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Time.Testing;
using PrivateGateway.Client.Application.Connection;
using PrivateGateway.Client.Application.Settings;
using PrivateGateway.Client.Contracts;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Core.Platform;
using PrivateGateway.Client.Core.Servers;
using PrivateGateway.Client.Core.Settings;
using PrivateGateway.Client.Infrastructure.Service;
using V1 = PrivateGateway.Client.Contracts.V1;

namespace PrivateGateway.Client.Tests.Unit;

/// <summary>Никаких сокетов: ответы RPC и задержанный WatchStatus задаются независимо, как два разных канала IPC.</summary>
public sealed class ServiceGatewayClientSyncTests
{
    private static readonly DateTimeOffset Started = DateTimeOffset.UnixEpoch.AddHours(1);
    private static readonly ServerProfile Server = new("srv", "Сервер", "", ProxyProtocol.Vless,
        TransportSecurity.Reality, "203.0.113.10", 443, "tcp", null);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Latency_uses_progress_stream_and_falls_back_only_when_the_old_service_lacks_it(bool oldService)
    {
        var calls = new FakeCalls(ConnectionStatus.Initial(Started), accepted: false) { LegacyLatencyOnly = oldService };
        var definition = new ServerDefinition("Тест", "", ProxyProtocol.Vless, "203.0.113.10", 443,
            TransportOptions.Tcp, SecurityOptions.None, ProtocolOptions.Empty,
            new ServerCredentials(Uuid: "11111111-2222-3333-4444-555555555555"));
        using var client = new ServiceGatewayClient(GrpcChannel.ForAddress("http://127.0.0.1"), ServiceKind.Installed,
            _ => definition, () => AppSettings.Default, new FakeTimeProvider(Started), calls: calls);
        var results = new List<KeyValuePair<string, LatencyResult>>();

        await foreach (var item in client.MeasureLatencyProgressAsync(["srv"], TestContext.Current.CancellationToken))
        {
            results.Add(item);
        }

        var result = results.ShouldHaveSingleItem();
        result.Key.ShouldBe("srv");
        result.Value.Milliseconds.ShouldBe(77);
        calls.LatencyStreamReads.ShouldBe(1);
        calls.LatencyUnaryReads.ShouldBe(oldService ? 1 : 0, "новая служба не должна повторять всю серию после потока");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Latency_after_sign_out_or_pending_cleanup_reads_no_profile_secrets_and_makes_no_measurement_rpc(bool signedOut, bool pending)
    {
        var calls = new FakeCalls(ConnectionStatus.Initial(Started), accepted: false);
        var reads = 0;
        using var client = new ServiceGatewayClient(GrpcChannel.ForAddress("http://127.0.0.1"), ServiceKind.Installed,
            _ => { reads++; return null; }, () => AppSettings.Default with { AccountSignedOut = signedOut, AccountNetworkResetPending = pending },
            new FakeTimeProvider(Started), calls: calls);

        (await client.MeasureLatencyAsync(["srv"], TestContext.Current.CancellationToken)).ShouldBeEmpty();
        await foreach (var _ in client.MeasureLatencyProgressAsync(["srv"], TestContext.Current.CancellationToken))
        {
            Assert.Fail("после выхода фоновых результатов быть не должно");
        }

        reads.ShouldBe(0);
        calls.LatencyStreamReads.ShouldBe(0);
        calls.LatencyUnaryReads.ShouldBe(0);
    }

    [Fact]
    public async Task Switching_during_a_latency_stream_propagates_token_cancellation_instead_of_a_grpc_error()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var calls = new FakeCalls(ConnectionStatus.Initial(Started), accepted: false) { CancelLatency = stop.Cancel };
        var definition = new ServerDefinition("Тест", "", ProxyProtocol.Vless, "203.0.113.10", 443,
            TransportOptions.Tcp, SecurityOptions.None, ProtocolOptions.Empty,
            new ServerCredentials(Uuid: "11111111-2222-3333-4444-555555555555"));
        using var client = new ServiceGatewayClient(GrpcChannel.ForAddress("http://127.0.0.1"), ServiceKind.Installed,
            _ => definition, () => AppSettings.Default, new FakeTimeProvider(Started), calls: calls);
        await using var stream = client.MeasureLatencyProgressAsync(["srv"], stop.Token).GetAsyncEnumerator(stop.Token);

        var error = await Should.ThrowAsync<OperationCanceledException>(async () => await stream.MoveNextAsync());

        error.CancellationToken.ShouldBe(stop.Token);
        calls.LatencyUnaryReads.ShouldBe(0, "отмена не запускает серию заново через старый RPC");
    }

    [Theory]
    [InlineData("vless/encryption-mlkem", false)]
    [InlineData("vless/encryption-mlkem", true)]
    [InlineData("vless/xhttp-extra", false)]
    [InlineData("vless/xhttp-extra", true)]
    public async Task Latency_never_silently_drops_extended_fields_when_falling_back_to_the_old_unary_rpc(string fixture, bool supported)
    {
        var calls = new FakeCalls(ConnectionStatus.Initial(Started), accepted: false)
        {
            LegacyLatencyOnly = true,
            SupportsExtendedTransport = supported,
        };
        var definition = XrayConfigTests.Link(fixture);
        using var client = new ServiceGatewayClient(GrpcChannel.ForAddress("http://127.0.0.1"), ServiceKind.Installed,
            _ => definition, () => AppSettings.Default, new FakeTimeProvider(Started), calls: calls);
        var results = new List<KeyValuePair<string, LatencyResult>>();

        await foreach (var item in client.MeasureLatencyProgressAsync(["srv"], TestContext.Current.CancellationToken))
        {
            results.Add(item);
        }

        var result = results.ShouldHaveSingleItem().Value;
        if (supported)
        {
            result.Milliseconds.ShouldBe(77);
            calls.LatencyUnaryReads.ShouldBe(1);
        }
        else
        {
            result.Failure.ShouldBe(LatencyFailure.Unsupported);
            calls.LatencyStreamReads.ShouldBe(0);
            calls.LatencyUnaryReads.ShouldBe(0, "старой службе нельзя передать профиль, который она поймет лишь частично");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Connect_refreshes_the_previous_error_before_returning_even_if_watch_is_delayed(bool accepted)
    {
        var previous = Snapshot(ConnectionState.Error, Started, ErrorCodes.OtherVpn);
        var current = Snapshot(accepted ? ConnectionState.Connected : ConnectionState.Error, Started.AddSeconds(1),
            accepted ? null : ErrorCodes.ServerNotFound);
        var calls = new FakeCalls(current, accepted);
        calls.Send(previous);
        using var client = Client(calls);
        client.Status.ErrorCode.ShouldBe(ErrorCodes.OtherVpn, "поток успел сообщить старую ошибку до новой попытки");

        await client.ConnectAsync(Server, TestContext.Current.CancellationToken);

        client.Status.ShouldBe(current);
        calls.StatusReads.ShouldBe(1, "снимок читается после любого ответа Connect, а не только отказа");
    }

    [Fact]
    public async Task An_old_watch_snapshot_does_not_replace_the_newer_snapshot_read_after_connect()
    {
        var previous = Snapshot(ConnectionState.Error, Started, ErrorCodes.OtherVpn);
        var current = Snapshot(ConnectionState.Connected, Started.AddSeconds(1));
        var calls = new FakeCalls(current, accepted: true);
        calls.Send(previous);
        using var client = Client(calls);
        await client.ConnectAsync(Server, TestContext.Current.CancellationToken);
        var received = new List<ConnectionStatus>();
        var marker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.StatusChanged += (_, status) =>
        {
            received.Add(status);
            if (status.Traffic.LatencyMs == 11)
            {
                marker.TrySetResult();
            }
        };

        calls.Send(previous);
        calls.Send(current with { Traffic = TrafficStats.Empty with { LatencyMs = 11 } });
        await marker.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        received.ShouldAllBe(s => s.State == ConnectionState.Connected, "очередь старого WatchStatus не откатывает новое состояние");
        client.Status.ErrorCode.ShouldBeNull();
    }

    [Fact]
    public async Task Captive_pause_resume_and_disconnect_apply_the_status_before_returning_to_the_window()
    {
        var actual = Snapshot(ConnectionState.Connected, Started) with { LocalProxyPort = 2080, UserProxyManagedByWindow = true };
        var calls = new FakeCalls(actual, accepted: true);
        calls.Send(actual);
        using var client = Client(calls);
        var proxy = new ProxyStub();
        var original = proxy.Read();
        using var controller = new UserProxyController(new SettingsService(new MemorySettings()), client, proxy, new MemoryBackup(), new FakeTimeProvider(Started));
        controller.Start();
        controller.Status.State.ShouldBe(UserProxyState.Applied);

        (await client.PauseForCaptivePortalAsync(TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken)).ShouldBeTrue();
        client.Status.IsPaused.ShouldBeTrue();
        proxy.Read().ShouldBe(original, "страница входа открывается сразу после await — прокси уже должен быть возвращен");

        await client.ResumeProtectionAsync(TestContext.Current.CancellationToken);
        client.Status.IsPaused.ShouldBeFalse();
        controller.Status.ShouldBe(new UserProxyStatus(UserProxyState.Applied, 2080));

        await client.DisconnectAsync(TestContext.Current.CancellationToken);
        client.Status.State.ShouldBe(ConnectionState.Off);
        proxy.Read().ShouldBe(original, "обычное отключение тоже не ждет задержанного WatchStatus");
    }

    [Fact]
    public async Task The_first_real_off_is_announced_even_if_it_equals_the_windows_initial_snapshot()
    {
        var initial = ConnectionStatus.Initial(Started);
        var calls = new FakeCalls(initial, accepted: true);
        using var client = Client(calls);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.StatusChanged += (_, _) => received.TrySetResult();
        client.HasReceivedStatus.ShouldBeFalse();

        calls.Send(initial);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        client.HasReceivedStatus.ShouldBeTrue("контроллер теперь вправе считать Off ответом службы и вернуть старый прокси");
        client.Status.ShouldBe(initial);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Drop_rejects_an_old_service_reply_or_a_remaining_strict_block(bool confirmed, bool strictBlock)
    {
        var calls = new FakeCalls(Snapshot(ConnectionState.Connected, Started), accepted: true)
        {
            NetworkRestored = confirmed,
            RemainingStrictBlock = strictBlock,
        };
        using var client = Client(calls);

        await Should.ThrowAsync<IOException>(() => client.DropProtectionAsync(TestContext.Current.CancellationToken));

        calls.DisconnectDeadline.ShouldNotBeNull("недоступная служба не должна бесконечно удерживать вход");
    }

    [Fact]
    public async Task Drop_accepts_only_a_confirmed_restore_and_a_fresh_off_snapshot()
    {
        var calls = new FakeCalls(Snapshot(ConnectionState.Connected, Started), accepted: true) { NetworkRestored = true };
        using var client = Client(calls);

        await client.DropProtectionAsync(TestContext.Current.CancellationToken);

        (client.Status.State, client.Status.StrictBlock, calls.StatusReads).ShouldBe((ConnectionState.Off, false, 1));
    }

    private static ConnectionStatus Snapshot(ConnectionState state, DateTimeOffset since, string? error = null) =>
        ConnectionStatus.Initial(since) with { State = state, Mode = ConnectionMode.Proxy, ErrorCode = error };

    [Theory]
    [InlineData(StatusCode.Unavailable, "service_no_reply")]
    [InlineData(StatusCode.Unimplemented, "unsupported")]
    [InlineData(StatusCode.Internal, "check_failed")]
    [InlineData(StatusCode.PermissionDenied, "access_denied")]
    [InlineData(StatusCode.DeadlineExceeded, "timeout")]
    public async Task Failed_diagnostics_are_finished_unknown_results_without_changing_the_live_tunnel(StatusCode code, string reason)
    {
        var connected = Snapshot(ConnectionState.Connected, Started);
        var calls = new FakeCalls(connected, accepted: true) { CheckFailure = code };
        calls.Send(connected);
        using var client = Client(calls);

        var report = await client.RunChecksAsync(TestContext.Current.CancellationToken);

        report.Results.Count.ShouldBe(OperatingSystem.IsWindows() ? 9 : 8);
        report.Results.ShouldAllBe(result => result.State == CheckState.Warning && result.Reason == reason);
        client.Status.ShouldBe(connected, "отказ одного RPC не заменяет действующий поток состояния службы");
    }

    [Fact]
    public async Task Cancelled_diagnostics_propagate_cancellation_instead_of_claiming_the_service_is_stopped()
    {
        var calls = new FakeCalls(Snapshot(ConnectionState.Connected, Started), accepted: true) { CheckFailure = StatusCode.Cancelled };
        using var client = Client(calls);
        using var stop = new CancellationTokenSource();
        stop.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => client.RunChecksAsync(stop.Token));
        client.Journal.ShouldBeEmpty("отмена пользователя не является ошибкой диагностики");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Diagnostic_failure_records_the_operation_and_status_without_private_rpc_details(bool comparison)
    {
        const string privateDetail = "private-diagnostic-canary https://example.com/private-path";
        var calls = new FakeCalls(Snapshot(ConnectionState.Connected, Started), accepted: true)
        {
            CheckFailure = StatusCode.Internal,
            CompareFailure = StatusCode.Internal,
            FailureDetail = privateDetail,
        };
        using var client = Client(calls);
        var notifications = new List<JournalEntry>();
        client.JournalAdded += (_, entry) => notifications.Add(entry);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (comparison)
            {
                (await client.CompareNetworkAsync(TestContext.Current.CancellationToken)).ShouldBeNull();
            }
            else
            {
                await client.RunChecksAsync(TestContext.Current.CancellationToken);
            }
        }

        client.Journal.Count.ShouldBe(1, "одинаковая ошибка подряд не должна заполнять журнал");
        notifications.Count.ShouldBe(1);
        var message = client.Journal[0].Message;
        message.ShouldContain(comparison ? "CompareNetwork" : "RunChecks");
        message.ShouldContain("Internal");
        message.ShouldNotContain(privateDetail);
        message.ShouldNotContain("example.com");
        client.Journal[0].Level.ShouldBe(JournalLevel.Warning);
    }

    [Fact]
    public async Task Cancelled_network_comparison_does_not_become_an_unavailable_service()
    {
        var calls = new FakeCalls(Snapshot(ConnectionState.Connected, Started), accepted: true) { CompareFailure = StatusCode.Cancelled };
        using var client = Client(calls);
        using var stop = new CancellationTokenSource();
        stop.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => client.CompareNetworkAsync(stop.Token));
        client.Journal.ShouldBeEmpty();
    }

    private static ServiceGatewayClient Client(FakeCalls calls) => new(GrpcChannel.ForAddress("http://127.0.0.1"),
        ServiceKind.Installed, _ => null, () => AppSettings.Default with { Mode = ConnectionMode.Proxy },
        new FakeTimeProvider(Started), calls: calls);

    private sealed class FakeCalls(ConnectionStatus actual, bool accepted) : CallInvoker
    {
        private readonly Channel<V1.Status> _statuses = Channel.CreateUnbounded<V1.Status>();
        private ConnectionStatus _actual = actual;
        private readonly ConnectionStatus _connected = actual;
        public int StatusReads { get; private set; }
        public bool LegacyLatencyOnly { get; init; }
        public Action? CancelLatency { get; init; }
        public bool SupportsExtendedTransport { get; init; }
        public int LatencyStreamReads { get; private set; }
        public int LatencyUnaryReads { get; private set; }
        public StatusCode? CheckFailure { get; init; }
        public StatusCode? CompareFailure { get; init; }
        public string FailureDetail { get; init; } = "Сбой проверки";
        public bool NetworkRestored { get; init; }
        public bool RemainingStrictBlock { get; init; }
        public DateTime? DisconnectDeadline { get; private set; }
        public void Send(ConnectionStatus status) => _statuses.Writer.TryWrite(status.ToContract()).ShouldBeTrue();

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host,
            CallOptions options, TRequest request)
        {
            if (method.Name == "RunChecks" && CheckFailure is { } code)
            {
                throw new RpcException(new Status(code, FailureDetail));
            }

            if (method.Name == "CompareNetwork" && CompareFailure is { } compareCode)
            {
                throw new RpcException(new Status(compareCode, FailureDetail));
            }

            object reply = method.Name switch
            {
                "Connect" => new V1.ConnectReply { Accepted = accepted },
                "GetStatus" => ReadStatus(),
                "PauseForCaptivePortal" => Pause((V1.CaptivePauseRequest)(object)request),
                "Disconnect" => Disconnect(options),
                "MeasureLatency" => ReadLatency((V1.MeasureLatencyRequest)(object)request),
                "GetServiceInfo" => ReadInfo(),
                _ => throw new NotSupportedException(method.Name),
            };
            return new AsyncUnaryCall<TResponse>(Task.FromResult((TResponse)reply), Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess, () => new Metadata(), () => { });
        }

        private V1.MeasureLatencyReply ReadLatency(V1.MeasureLatencyRequest request)
        {
            LatencyUnaryReads++;
            var reply = new V1.MeasureLatencyReply();
            reply.Results.AddRange(request.Targets.Select(target => new LatencyResult(77, null).ToContract(target.Id)));
            return reply;
        }

        private V1.ServiceInfo ReadInfo()
        {
            var info = new V1.ServiceInfo { ServiceVersion = "0.3.1", ApiVersion = "1", Os = "test" };
            if (SupportsExtendedTransport)
            {
                info.Capabilities.Add("extended-transports-v1");
            }
            return info;
        }

        private V1.Status ReadStatus()
        {
            StatusReads++;
            return _actual.ToContract();
        }

        private V1.CaptivePauseReply Pause(V1.CaptivePauseRequest request)
        {
            _actual = request.Cancel ? _connected : _connected with
            {
                CaptivePauseUntil = Started.AddMinutes(5),
                LocalProxyPort = null,
                UserProxyManagedByWindow = false,
            };
            return new V1.CaptivePauseReply
            {
                Until = _actual.CaptivePauseUntil is { } until ? Timestamp.FromDateTimeOffset(until) : null,
            };
        }

        private V1.DisconnectReply Disconnect(CallOptions options)
        {
            DisconnectDeadline = options.Deadline;
            _actual = _connected with { State = ConnectionState.Off, LocalProxyPort = null, UserProxyManagedByWindow = false, StrictBlock = RemainingStrictBlock };
            return new V1.DisconnectReply { NetworkRestored = NetworkRestored };
        }

        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method,
            string? host, CallOptions options, TRequest request)
        {
            if (method.Name == "MeasureLatencyProgress")
            {
                LatencyStreamReads++;
                return new AsyncServerStreamingCall<TResponse>(new LatencyReader<TResponse>(LegacyLatencyOnly, CancelLatency,
                    ((V1.MeasureLatencyRequest)(object)request).Targets.Select(target => new LatencyResult(77, null).ToContract(target.Id)).ToArray()),
                    Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(), () => { });
            }
            return new AsyncServerStreamingCall<TResponse>(new Reader<TResponse>(method.Name == "WatchStatus" ? _statuses.Reader : null),
                Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(), () => { });
        }

        public override TResponse BlockingUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host,
            CallOptions options, TRequest request) => throw new NotSupportedException();

        public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method,
            string? host, CallOptions options) => throw new NotSupportedException();

        public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method,
            string? host, CallOptions options) => throw new NotSupportedException();
    }

    private sealed class LatencyReader<T>(bool legacy, Action? cancel, IReadOnlyList<V1.LatencyResult> results) : IAsyncStreamReader<T>
    {
        private int _index;
        public T Current { get; private set; } = default!;
        public Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cancel is not null)
            {
                cancel();
                throw new RpcException(new Status(StatusCode.Cancelled, "поток отменен при переключении"));
            }
            if (legacy)
            {
                throw new RpcException(new Status(StatusCode.Unimplemented, "старая служба"));
            }
            if (_index >= results.Count)
            {
                return Task.FromResult(false);
            }
            Current = (T)(object)results[_index++];
            return Task.FromResult(true);
        }
    }

    private sealed class Reader<T>(ChannelReader<V1.Status>? reader) : IAsyncStreamReader<T>
    {
        public T Current { get; private set; } = default!;

        public async Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            if (reader is null)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return false;
            }

            Current = (T)(object)await reader.ReadAsync(cancellationToken);
            return true;
        }
    }

    private sealed class MemorySettings : ISettingsStore
    {
        public AppSettings Load() => AppSettings.Default with
        {
            Mode = ConnectionMode.Proxy,
            Connection = AppSettings.Default.Connection with { SystemProxy = true },
        };
        public void Save(AppSettings settings) { }
    }

    private sealed class MemoryBackup : IUserProxyBackupStore
    {
        private UserProxyBackup? _snapshot;
        public UserProxyBackup? Read() => _snapshot;
        public void Write(UserProxyBackup snapshot) => _snapshot = snapshot;
        public void Delete() => _snapshot = null;
    }

    private sealed class ProxyStub : ISystemProxy
    {
        private SystemProxySnapshot _current = new(new Dictionary<string, string?> { ["ProxyEnable"] = "0" });
        public string Name => "стенд";
        public SystemProxySnapshot Read() => _current;
        public void Enable(int port) => _current = CurrentUserWindowsProxy.ForPort(port);
        public void Restore(SystemProxySnapshot previous) => _current = previous;
        public SystemProxySnapshot? Expected(int port) => CurrentUserWindowsProxy.ForPort(port);
    }
}
