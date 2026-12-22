using System.Net.NetworkInformation;
using Microsoft.Extensions.Time.Testing;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Core.Platform;
using PrivateGateway.Client.Network.SingBox;
using PrivateGateway.Client.Service;

namespace PrivateGateway.Client.Tests.Network;

public sealed class SystemNetworkEventsTests
{
    [Fact]
    public void Disappearing_tunnel_and_loopback_are_filtered_before_reading_their_properties()
    {
        var tunnel = new DisappearingAdapter(SingBoxConfigBuilder.InterfaceName, NetworkInterfaceType.Ethernet);
        var loopback = new DisappearingAdapter("lo", NetworkInterfaceType.Loopback);
        SystemNetworkEvents.Fingerprint([tunnel, loopback]).ShouldBeEmpty();
        var wifi = new DisappearingAdapter("wifi", NetworkInterfaceType.Wireless80211);
        Should.Throw<NetworkInformationException>(() => SystemNetworkEvents.Fingerprint([wifi]));
    }

    [Theory]
    [InlineData("wifi", 0)]
    [InlineData("ethernet", 1)]
    [InlineData("", 1)]
    public void Failed_snapshot_keeps_the_previous_network_and_retries_without_another_notification(string recovered, int expected)
    {
        var time = new FakeTimeProvider();
        var reads = 0;
        using var events = new SystemNetworkEvents(time, () => ++reads switch
        {
            1 => "wifi",
            2 => throw new NetworkInformationException(),
            _ => recovered,
        });
        var changes = 0;
        events.Changed += (_, _) => changes++;

        events.Notify();
        time.Advance(SystemNetworkEvents.Quiet);
        changes.ShouldBe(0, "отказ ОС при чтении адаптера не подтверждает потерю сети");
        time.Advance(SystemNetworkEvents.Quiet);
        reads.ShouldBe(3);
        changes.ShouldBe(expected);
        time.Advance(TimeSpan.FromMinutes(1));
        reads.ShouldBe(3, "после успешного снимка опрос прекращается");
    }

    [Fact]
    public void Missing_initial_snapshot_is_retried_without_reporting_a_change()
    {
        var time = new FakeTimeProvider();
        string? network = null;
        using var events = new SystemNetworkEvents(time, () => network ?? throw new IOException());
        var changes = 0;
        events.Changed += (_, _) => changes++;

        network = "wifi";
        time.Advance(SystemNetworkEvents.Quiet);
        events.Notify();
        time.Advance(SystemNetworkEvents.Quiet);
        changes.ShouldBe(0, "первая успешная сверка задает точку отсчета");
        network = "ethernet";
        events.Notify();
        time.Advance(SystemNetworkEvents.Quiet);
        changes.ShouldBe(1);
    }

    [Fact]
    public void Repeated_errors_log_only_the_type_once_and_a_new_notification_preempts_the_slow_retry()
    {
        var time = new FakeTimeProvider();
        var journal = new ServiceJournal(time);
        string? network = "wifi";
        using var events = new SystemNetworkEvents(time, () => network ?? throw new InvalidOperationException("private-adapter"), journal: journal);
        var changes = 0;
        events.Changed += (_, _) => changes++;

        network = null;
        events.Notify();
        time.Advance(SystemNetworkEvents.Quiet);
        time.Advance(SystemNetworkEvents.Quiet);
        var warning = journal.Tail(10).Single();
        warning.Level.ShouldBe(JournalLevel.Warning);
        warning.Message.ShouldContain(nameof(InvalidOperationException));
        warning.Message.ShouldNotContain("private-adapter");

        network = "ethernet";
        events.Notify();
        time.Advance(SystemNetworkEvents.Quiet);
        changes.ShouldBe(1);
        network = null;
        events.Notify();
        time.Advance(SystemNetworkEvents.Quiet);
        journal.Tail(10).Count.ShouldBe(2, "после восстановления новая ошибка снова видна");
    }

    [Fact]
    public void Outdated_snapshot_cannot_replace_the_current_one()
    {
        var time = new FakeTimeProvider();
        Action? duringRead = null;
        using var events = new SystemNetworkEvents(time, () =>
        {
            duringRead?.Invoke();
            return duringRead is null ? "wifi" : "temporary";
        });
        var changes = 0;
        events.Changed += (_, _) => changes++;

        duringRead = events.Notify;
        events.Notify();
        time.Advance(SystemNetworkEvents.Quiet);
        duringRead = null;
        time.Advance(SystemNetworkEvents.Quiet);
        changes.ShouldBe(0, "во время чтения снова сменилась сеть, нужен свежий снимок");
    }

    [Fact]
    public void Observer_disposed_during_a_failed_read_does_not_restart_its_timer()
    {
        var time = new FakeTimeProvider();
        var reads = 0;
        Action? stop = null;
        using var events = new SystemNetworkEvents(time, () =>
        {
            if (++reads == 1)
            {
                return "wifi";
            }
            stop?.Invoke();
            throw new ObjectDisposedException("adapter");
        });
        stop = events.Dispose;
        events.Notify();
        time.Advance(SystemNetworkEvents.Quiet);
        events.Notify();
        time.Advance(TimeSpan.FromMinutes(1));
        reads.ShouldBe(2);
    }

    [Fact]
    public void Unreadable_sleep_clock_preserves_the_last_successful_reading()
    {
        var time = new FakeTimeProvider();
        var clock = new SleepClock();
        using var events = new SystemNetworkEvents(time, () => "wifi", clock);
        var resumed = new List<TimeSpan>();
        events.Resumed += (_, slept) => resumed.Add(slept);

        clock.Value = TimeSpan.FromMinutes(10);
        time.Advance(SystemNetworkEvents.SleepCheck);
        resumed.ShouldBeEmpty("при запуске часы были недоступны");
        clock.Value = null;
        time.Advance(SystemNetworkEvents.SleepCheck);
        clock.Value = TimeSpan.FromMinutes(12);
        time.Advance(SystemNetworkEvents.SleepCheck);
        resumed.ShouldBe([TimeSpan.FromMinutes(2)]);
    }

    private sealed class SleepClock : ISuspendClock
    {
        public TimeSpan? Value { get; set; }
        public TimeSpan Suspended => Value ?? throw new IOException();
    }

    private sealed class DisappearingAdapter(string name, NetworkInterfaceType type) : NetworkInterface
    {
        public override string Name => name;
        public override NetworkInterfaceType NetworkInterfaceType => type;
        public override OperationalStatus OperationalStatus => throw new NetworkInformationException();
        public override IPInterfaceProperties GetIPProperties() => throw new NetworkInformationException();
    }
}
