using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Core.Platform;
using PrivateGateway.Client.Network.SingBox;

namespace PrivateGateway.Client.Service;

/// <summary>Сеть машины сменилась (другой Wi-Fi, точка доступа, кабель, новый адрес) или машина проснулась.</summary>
public interface INetworkEvents
{
    event EventHandler? Changed;

    /// <summary>Машина проснулась; в событии — сколько она спала.</summary>
    event EventHandler<TimeSpan>? Resumed;
}

/// <summary>
/// События ОС (<see cref="NetworkChange"/>), отобранные по делу: ОС сообщает о любой перемене, в том
/// числе о своем туннеле, который поднимает служба. Поэтому после затишья в 2 с сравнивается отпечаток
/// сети — включенные адаптеры с адресами, кроме петли и своего туннеля; не изменился — события нет.
/// Сон — по часам сна (<see cref="ISuspendClock"/>): раз в <see cref="SleepCheck"/> они сверяются, и выросли больше чем на
/// <see cref="Quiet"/> — машина спала: <see cref="Resumed"/> и сверка отпечатка сети.
/// </summary>
public sealed class SystemNetworkEvents : INetworkEvents, IDisposable
{
    /// <summary>Сколько ждать, пока ОС закончит сообщать об одной перемене.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(2);

    /// <summary>Как часто сверять часы сна: столько после пробуждения служба может о нем не знать.</summary>
    public static readonly TimeSpan SleepCheck = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time;
    private readonly Func<string> _current;
    private readonly ISuspendClock? _sleep;
    private readonly ITimer? _sleepCheck;
    private readonly Lock _gate = new();
    private readonly ServiceJournal? _journal;
    private string? _fingerprint;
    private TimeSpan? _slept;
    private ITimer? _timer;
    private int _generation;
    private bool _disposed;
    private bool _networkReadFailed;
    private bool _clockReadFailed;

    /// <param name="time">Часы затишья.</param>
    /// <param name="fingerprint">Отпечаток сети сейчас (тесты); null — адаптеры машины.</param>
    /// <param name="sleep">Часы сна этой ОС; null — сна служба не видит (его поймают смена сети и проба).</param>
    /// <param name="journal">Куда записать первый сбой чтения ОС, без адресов и текста исключения.</param>
    public SystemNetworkEvents(TimeProvider time, Func<string>? fingerprint = null, ISuspendClock? sleep = null, ServiceJournal? journal = null)
    {
        _time = time;
        _current = fingerprint ?? Current;
        _journal = journal;
        Settled(_generation, initial: true);
        NetworkChange.NetworkAddressChanged += OnSystemChange;
        NetworkChange.NetworkAvailabilityChanged += OnSystemChange;
        if (sleep is not null)
        {
            _sleep = sleep;
            CheckSleep();
            _sleepCheck = time.CreateTimer(_ => CheckSleep(), null, SleepCheck, SleepCheck);
        }
    }

    public event EventHandler? Changed;

    public event EventHandler<TimeSpan>? Resumed;

    /// <summary>
    /// Отпечаток сети: включенные адаптеры, кроме петли и <paramref name="ownAdapter"/>, с их адресами — по
    /// порядку имен и адресов, чтобы тот же набор давал ту же строку. IPv6 — только сетью /64: временные адреса
    /// (RFC 8981) ОС меняет сама внутри той же сети, а на раздаче iPhone их несколько; локальные fe80:: — без смысла
    /// для пути наружу. Иначе каждая их смена была «сменой сети»: служба стирала замер реального IP (под блоком его
    /// заново не измерить — строка на главной пропадала) и проверяла сервер вне очереди (отчет пользователя 2026-11-05).
    /// </summary>
    public static string Fingerprint(IEnumerable<(string Name, bool IsLoopback, IEnumerable<IPAddress> Addresses)> adapters, string? ownAdapter)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        return Format(adapters.Where(a => Include(a.Name, a.IsLoopback, ownAdapter)).Select(a => (a.Name, a.Addresses)));
    }

    /// <summary>У собственного TUN и петли не читаем состояние и адреса: при пересоздании они уже могут исчезнуть.</summary>
    public static string Fingerprint(IEnumerable<NetworkInterface> adapters)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        return Format(adapters
            .Where(n => Include(n.Name, n.NetworkInterfaceType == NetworkInterfaceType.Loopback, SingBoxConfigBuilder.InterfaceName)
                && n.OperationalStatus == OperationalStatus.Up)
            .Select(n => (n.Name, n.GetIPProperties().UnicastAddresses.Select(u => u.Address))));
    }

    private static bool Include(string name, bool loopback, string? ownAdapter) =>
        !loopback && !string.Equals(name, ownAdapter, StringComparison.OrdinalIgnoreCase);

    private static string Format(IEnumerable<(string Name, IEnumerable<IPAddress> Addresses)> adapters)
    {
        return string.Join('\n', adapters
            .Select(a => a.Name + "=" + string.Join(',', a.Addresses
                .Where(x => !x.IsIPv6LinkLocal)
                .Select(Network)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)))
            .Order(StringComparer.Ordinal));

        static string Network(IPAddress address)
        {
            if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6 || address.IsIPv4MappedToIPv6)
            {
                return address.ToString();
            }

            var bytes = address.GetAddressBytes();
            Array.Clear(bytes, 8, 8);
            return new IPAddress(bytes) + "/64";
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
        NetworkChange.NetworkAddressChanged -= OnSystemChange;
        NetworkChange.NetworkAvailabilityChanged -= OnSystemChange;
        _sleepCheck?.Dispose();
    }

    private static string Current() => Fingerprint(NetworkInterface.GetAllNetworkInterfaces());

    /// <summary>ОС сообщила о перемене: отпечаток сравнить, когда она 2 с ни о чем не сообщает.</summary>
    public void Notify()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                Schedule(Quiet, initial: false);
            }
        }
    }

    // Под _gate. Освобождение таймера не отменяет уже начавшееся чтение адаптеров.
    private void Schedule(TimeSpan delay, bool initial)
    {
        var generation = ++_generation;
        _timer?.Dispose();
        _timer = _time.CreateTimer(_ => Settled(generation, initial), null, delay, Timeout.InfiniteTimeSpan);
    }

    private void OnSystemChange(object? sender, EventArgs e) => Notify();

    /// <summary>Часы сна выросли — машина спала: сказать об этом и сверить сеть (после сна она часто другая).</summary>
    private void CheckSleep()
    {
        TimeSpan grown;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            try
            {
                var now = _sleep!.Suspended;
                grown = now - (_slept ?? now);
                _slept = now;
                _clockReadFailed = false;
            }
            catch (Exception e) when (IsReadFailure(e))
            {
                // Следующий такт сравнит часы с последним удачным чтением.
                if (!_clockReadFailed)
                {
                    _clockReadFailed = true;
                    _journal?.Add(JournalLevel.Warning, "service", $"Часы сна не прочитаны ({e.GetType().Name}), проверка будет повторена");
                }
                return;
            }
        }

        if (grown > Quiet)
        {
            Resumed?.Invoke(this, grown);
            Notify();
        }
    }

    // Win32Exception включает NetworkInformationException и SocketException.
    private static bool IsReadFailure(Exception e) =>
        e is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException or PlatformNotSupportedException;

    private void Settled(int generation, bool initial)
    {
        string now;
        try
        {
            now = _current();
        }
        catch (Exception e) when (IsReadFailure(e))
        {
            // Адаптер мог исчезнуть между перечислением и чтением адресов. Не подменяем
            // последний снимок пустой сетью. Нового уведомления от ОС может уже не быть.
            lock (_gate)
            {
                if (_disposed || generation != _generation)
                {
                    return;
                }
                Schedule(_networkReadFailed ? TimeSpan.FromSeconds(30) : Quiet, initial);
                if (_networkReadFailed)
                {
                    return;
                }
                _networkReadFailed = true;
            }
            _journal?.Add(JournalLevel.Warning, "service", $"Снимок сети не получен ({e.GetType().Name}), проверка будет повторена");
            return;
        }
        lock (_gate)
        {
            if (_disposed || generation != _generation)
            {
                return;
            }
            _networkReadFailed = false;
            var previous = _fingerprint;
            _fingerprint = now;
            if (initial || now == previous)
            {
                return;
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
